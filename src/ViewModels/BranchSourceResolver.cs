using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SourceGit.ViewModels
{
    /// <summary>
    ///     Determines the source branch of a branch. Git does not record it, so we try, in order:
    ///     1. the value recorded by this app (`branch.&lt;name&gt;.sourceBranch`),
    ///     2. the oldest reflog entry (`branch: Created from X`),
    ///     3. an inference from history (the branch whose fork point is closest to this branch's tip).
    ///     Results are cached per branch and only recomputed when the branch gets new commits (its head changes).
    /// </summary>
    public partial class BranchSourceResolver
    {
        public const string ConfigKey = "sourceBranch";
        public const string TagConfigKey = "sourceTag";

        [GeneratedRegex(@"^[0-9a-fA-F]{7,64}$")]
        private static partial Regex REG_SHA();

        public BranchSourceResolver(string repo)
        {
            _repo = repo;
        }

        /// <summary>
        ///     Records the source of a branch that was just created by this app.
        /// </summary>
        public async Task RecordAsync(string newBranchName, Models.Branch source)
        {
            if (source == null || source.IsDetachedHead || string.IsNullOrEmpty(newBranchName))
                return;

            await new Commands.Config(_repo).SetAsync($"branch.{newBranchName}.{ConfigKey}", source.FriendlyName).ConfigureAwait(false);

            var fullName = $"refs/heads/{newBranchName}";
            _known.TryRemove(fullName, out _);
            _inferred.TryRemove(fullName, out _);
        }

        /// <summary>
        ///     Records the tag a branch was just created from by this app. The source branch itself is then inferred.
        /// </summary>
        public async Task RecordTagAsync(string newBranchName, Models.Tag tag)
        {
            if (tag == null || string.IsNullOrEmpty(tag.Name) || string.IsNullOrEmpty(newBranchName))
                return;

            await new Commands.Config(_repo).SetAsync($"branch.{newBranchName}.{TagConfigKey}", tag.Name).ConfigureAwait(false);

            var fullName = $"refs/heads/{newBranchName}";
            _known.TryRemove(fullName, out _);
            _inferred.TryRemove(fullName, out _);
        }

        /// <summary>
        ///     Full resolution (recorded → reflog → inferred) for a single branch.
        /// </summary>
        public async Task<Models.BranchSource> ResolveAsync(Models.Branch branch, List<Models.Branch> all, CancellationToken token = default)
        {
            var known = await ResolveKnownAsync([branch], all).ConfigureAwait(false);
            known.TryGetValue(branch.FullName, out var source);
            if (source is { IsUnknown: false })
                return source;

            // The source branch is unknown, but the tag it was created from may be known: keep it on the inferred result.
            var inferred = await InferAsync(branch, all, token).ConfigureAwait(false);
            return inferred.WithTag(source?.Tag);
        }

        /// <summary>
        ///     Fast phase: only the recorded value and the reflog (no history inference).
        ///     Returns one entry per branch (keyed by full ref name); branches without a record map to `Unknown`.
        /// </summary>
        public async Task<Dictionary<string, Models.BranchSource>> ResolveKnownAsync(List<Models.Branch> branches, List<Models.Branch> all)
        {
            var result = new Dictionary<string, Models.BranchSource>(StringComparer.Ordinal);
            var misses = new List<Models.Branch>();

            foreach (var b in branches)
            {
                if (b.IsDetachedHead)
                    continue;

                if (_known.TryGetValue(b.FullName, out var cached) && cached.Head.Equals(b.Head, StringComparison.Ordinal))
                    result[b.FullName] = MakeSource(cached.Name, cached.Kind, all, cached.Tag);
                else
                    misses.Add(b);
            }

            if (misses.Count == 0)
                return result;

            var records = await new Commands.QueryBranchSourceRecords(_repo).GetResultAsync().ConfigureAwait(false);
            var tags = await new Commands.QueryTagTargets(_repo).GetResultAsync().ConfigureAwait(false);
            var tagsByCommit = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (tagName, target) in tags)
            {
                if (!tagsByCommit.TryGetValue(target.Commit, out var names))
                    tagsByCommit.Add(target.Commit, names = []);
                names.Add(tagName);
            }

            // The reflog is read even for recorded branches: its timing is needed by the inference.
            await ForEachLimitedAsync(misses, async b =>
            {
                var reflog = await new Commands.QueryBranchCreationReflog(_repo, b.FullName).GetResultAsync().ConfigureAwait(false);

                string name = null;
                string tag = null;
                var kind = Models.BranchSourceKind.Unknown;

                // Reflog `branch: Created from X`: X may be a branch or a tag.
                var reflogBranch = NormalizeReflogSource(reflog, all, tags, tagsByCommit, out var reflogTag);

                if (b.IsLocal && records.Branches.TryGetValue(b.Name, out var recorded))
                {
                    name = TrimRefPrefix(recorded);
                    kind = Models.BranchSourceKind.Recorded;
                }

                if (b.IsLocal && records.Tags.TryGetValue(b.Name, out var recordedTag))
                    tag = recordedTag;
                else
                    tag = reflogTag;

                if (string.IsNullOrEmpty(name) || name.Equals(b.FriendlyName, StringComparison.Ordinal))
                {
                    name = reflogBranch;
                    kind = Models.BranchSourceKind.Reflog;
                }

                if (string.IsNullOrEmpty(name) || name.Equals(b.FriendlyName, StringComparison.Ordinal))
                {
                    name = null;
                    kind = Models.BranchSourceKind.Unknown;
                }

                _known[b.FullName] = new KnownEntry(b.Head, name, kind, reflog.OldestTime, reflog.IsCreationEntry, tag);

                lock (result)
                    result[b.FullName] = MakeSource(name, kind, all, tag);
            }, CancellationToken.None).ConfigureAwait(false);

            return result;
        }

        /// <summary>
        ///     Slow phase: infers the source from history. Picks the branch whose fork point (merge-base) is closest
        ///     to the tip of `branch`, i.e. with the fewest commits between the fork point and the tip.
        ///     A tie between several branches yields `Unknown`.
        /// </summary>
        public async Task<Models.BranchSource> InferAsync(Models.Branch branch, List<Models.Branch> all, CancellationToken token = default)
        {
            if (branch.IsDetachedHead)
                return Models.BranchSource.Unknown;

            if (_inferred.TryGetValue(branch.FullName, out var cached) && cached.Head.Equals(branch.Head, StringComparison.Ordinal))
                return MakeSource(cached.Name, Models.BranchSourceKind.Inferred, all);

            // Needed to exclude branches whose (recorded / reflog) source is this branch, to avoid them pointing at each other.
            var known = await ResolveKnownAsync(all, all).ConfigureAwait(false);

            // The branch existed at least since its oldest reflog entry (0: unknown).
            // A branch and its upstream / downstream are the same line, so the earliest of their reflogs counts
            // (e.g. `origin/master` has no reflog, but local `master` tracking it does since `git clone`).
            long existedSince = 0;
            foreach (var b in all)
            {
                var sameLine = b.FullName.Equals(branch.FullName, StringComparison.Ordinal) ||
                    (branch.Upstream is { Length: > 0 } bu && bu.Equals(b.FullName, StringComparison.Ordinal)) ||
                    (b.Upstream is { Length: > 0 } ou && ou.Equals(branch.FullName, StringComparison.Ordinal));
                if (sameLine && _known.TryGetValue(b.FullName, out var info) && info.OldestTime > 0 &&
                    (existedSince == 0 || info.OldestTime < existedSince))
                    existedSince = info.OldestTime;
            }

            var candidates = new List<Models.Branch>();
            foreach (var other in all)
            {
                if (other.IsDetachedHead || other.FullName.Equals(branch.FullName, StringComparison.Ordinal))
                    continue;

                // Explicitly created after this branch already existed: it cannot be where this branch came from.
                if (existedSince > 0 &&
                    _known.TryGetValue(other.FullName, out var otherInfo) &&
                    otherInfo.IsCreationEntry &&
                    otherInfo.OldestTime > existedSince)
                    continue;

                // The branch's own upstream / downstream is the same line of work, not its source.
                if (branch.Upstream is { Length: > 0 } up && up.Equals(other.FullName, StringComparison.Ordinal))
                    continue;
                if (other.Upstream is { Length: > 0 } otherUp && otherUp.Equals(branch.FullName, StringComparison.Ordinal))
                    continue;

                if (known.TryGetValue(other.FullName, out var otherSource) &&
                    !otherSource.IsUnknown &&
                    otherSource.Name.Equals(branch.FriendlyName, StringComparison.Ordinal))
                    continue;

                candidates.Add(other);
            }

            // This branch's own line (its lane in the commit graph), tip first.
            var chain = await new Commands.QueryFirstParentChain(_repo, branch.Head).GetResultAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            var index = new Dictionary<string, int>(chain.Count, StringComparer.Ordinal);
            for (var i = 0; i < chain.Count; i++)
                index.TryAdd(chain[i], i);

            // For each candidate: where does its line join this branch's line?
            //   Distance   = commits on this branch's line above the join point (its own commits since it split off).
            //   OwnCommits = commits on the candidate's line above the join point.
            // `git merge-base` is not used on purpose: after branches merge into each other it returns the latest merge,
            // not the point where the lane started.
            var lanes = new ConcurrentBag<Lane>();
            await ForEachLimitedAsync(candidates, async other =>
            {
                var join = await new Commands.FindFirstParentJoin(_repo, other.Head, index).GetResultAsync().ConfigureAwait(false);
                if (join == null)
                    return;

                lanes.Add(new Lane(other, index[join.Commit], join.OwnCommits));
            }, token).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();

            var groups = new SortedDictionary<int, List<Lane>>();
            foreach (var lane in lanes)
            {
                if (!groups.TryGetValue(lane.Distance, out var group))
                    groups.Add(lane.Distance, group = []);
                group.Add(lane);
            }

            // When this branch was explicitly created (reflog `branch: Created from`), the time rule above already removed
            // branches created after it. Otherwise (remote branches, branches from `git clone`), topology alone cannot tell
            // which of two lines came from the other: treat a line with fewer own commits since the split as derived from
            // this branch, not as its source (a short-lived feature branch is not where `develop` came from).
            var hasCreationEntry = _known.TryGetValue(branch.FullName, out var selfInfo) && selfInfo.IsCreationEntry;

            string name = null;
            foreach (var (distance, group) in groups)
            {
                // Distance 0: this branch's tip is on the other line (same commit, or the other line went further), so this
                // branch has no commits of its own relative to it. Either one may have been created from the other.
                // With a creation time, the time rule above already removed branches created later, so the remaining ones
                // existed first and are source candidates. Without it, the direction cannot be decided.
                if (distance == 0 && !hasCreationEntry)
                    break;

                var best = new List<Models.Branch>();
                foreach (var lane in group)
                {
                    if (hasCreationEntry || lane.OwnCommits >= lane.Distance)
                        best.Add(lane.Branch);
                }

                if (best.Count == 0)
                    continue;

                var tied = new List<Models.Branch>(best);

                // A local branch and its own upstream tied: they are the same line, keep the local one.
                best.RemoveAll(r => !r.IsLocal && tied.Exists(l => l.IsLocal && r.FullName.Equals(l.Upstream, StringComparison.Ordinal)));

                // A tied branch whose recorded / reflog source is another tied branch was derived from it: keep the origin.
                best.RemoveAll(o => known.TryGetValue(o.FullName, out var src) &&
                    !src.IsUnknown &&
                    tied.Exists(x => x != o && x.FriendlyName.Equals(src.Name, StringComparison.Ordinal)));

                // Several lines joined this branch at the same commit (e.g. `develop` and a feature branch that later
                // split from `develop`): keep the trunk among them.
                if (best.Count > 1)
                    best = await KeepTrunksAsync(best, token).ConfigureAwait(false);

                // Still several equally good candidates: cannot decide.
                if (best.Count == 1)
                    name = best[0].FriendlyName;
                break;
            }

            _inferred[branch.FullName] = (branch.Head, name);
            return MakeSource(name, Models.BranchSourceKind.Inferred, all);
        }

        /// <summary>
        ///     Among branches whose lines all pass through the same commit, drops each one that split from another of them
        ///     and has fewer own commits since that split (it is the branch line, the other is the trunk).
        ///     Returns the input unchanged when it cannot narrow it down to one.
        /// </summary>
        private async Task<List<Models.Branch>> KeepTrunksAsync(List<Models.Branch> tied, CancellationToken token)
        {
            if (tied.Count > MaxTiedForTrunkCheck)
                return tied;

            var chains = new Dictionary<Models.Branch, List<string>>();
            await ForEachLimitedAsync(tied, async b =>
            {
                var c = await new Commands.QueryFirstParentChain(_repo, b.Head).GetResultAsync().ConfigureAwait(false);
                lock (chains)
                    chains[b] = c;
            }, token).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();

            var sets = new Dictionary<Models.Branch, HashSet<string>>();
            foreach (var (b, c) in chains)
                sets[b] = new HashSet<string>(c, StringComparer.Ordinal);

            var kept = new List<Models.Branch>();
            foreach (var a in tied)
            {
                var dominated = false;
                foreach (var b in tied)
                {
                    if (a == b || !chains.TryGetValue(a, out var chainA) || !chains.TryGetValue(b, out var chainB))
                        continue;

                    // Own commits of `a` and `b` above the commit where their lines join.
                    var ownA = chainA.FindIndex(sets[b].Contains);
                    if (ownA < 0)
                        continue;

                    var ownB = chainB.IndexOf(chainA[ownA]);
                    if (ownB > ownA)
                    {
                        dominated = true;
                        break;
                    }
                }

                if (!dominated)
                    kept.Add(a);
            }

            return kept.Count == 1 ? kept : tied;
        }

        private static Models.BranchSource MakeSource(string name, Models.BranchSourceKind kind, List<Models.Branch> all, string tag = null)
        {
            if (string.IsNullOrEmpty(name) || kind == Models.BranchSourceKind.Unknown)
                return Models.BranchSource.Unknown.WithTag(tag);

            var exists = all.Exists(x => !x.IsDetachedHead && x.FriendlyName.Equals(name, StringComparison.Ordinal));
            return new Models.BranchSource(name, kind, !exists, tag);
        }

        private static string TrimRefPrefix(string name)
        {
            if (name.StartsWith("refs/heads/", StringComparison.Ordinal))
                return name.Substring(11);
            if (name.StartsWith("refs/remotes/", StringComparison.Ordinal))
                return name.Substring(13);
            return name;
        }

        /// <summary>
        ///     Converts the `X` of `branch: Created from X` into a branch name, or null when it does not name a branch
        ///     (HEAD, a commit SHA, a tag or a revision expression). When X is a tag, it is returned in `tag`.
        ///     This app creates branches from a commit SHA, so a full SHA that exactly one tag points to is reported as that tag,
        ///     but only for an annotated tag that already existed when the branch was created (a lightweight tag has no
        ///     creation time, so a tag added later to the same commit could not be told apart).
        /// </summary>
        private static string NormalizeReflogSource(Commands.BranchCreationReflog reflog, List<Models.Branch> all, Dictionary<string, Commands.QueryTagTargets.Target> tags, Dictionary<string, List<string>> tagsByCommit, out string tag)
        {
            tag = null;
            var raw = reflog.CreatedFrom;
            if (string.IsNullOrEmpty(raw) || raw.Equals("HEAD", StringComparison.Ordinal))
                return null;

            if (raw.StartsWith("refs/heads/", StringComparison.Ordinal) || raw.StartsWith("refs/remotes/", StringComparison.Ordinal))
                return TrimRefPrefix(raw);

            if (raw.StartsWith("refs/tags/", StringComparison.Ordinal))
            {
                tag = raw.Substring(10);
                return null;
            }

            if (raw.StartsWith("refs/", StringComparison.Ordinal))
                return null;

            if (raw.IndexOfAny(['~', '^', '@', ':', ' ']) >= 0)
                return null;

            // Same lookup order as git: a tag wins over a branch with the same short name.
            if (tags.ContainsKey(raw))
            {
                tag = raw;
                return null;
            }

            if (all.Exists(x => !x.IsDetachedHead && x.FriendlyName.Equals(raw, StringComparison.Ordinal)))
                return raw;

            if (REG_SHA().IsMatch(raw))
            {
                if (tagsByCommit.TryGetValue(raw, out var tagged) &&
                    tagged.Count == 1 &&
                    tags[tagged[0]].TaggedTime > 0 &&
                    tags[tagged[0]].TaggedTime <= reflog.OldestTime)
                    tag = tagged[0];
                return null;
            }

            // Looks like a branch name that no longer exists (shown as deleted).
            return raw;
        }

        private static async Task ForEachLimitedAsync<T>(List<T> items, Func<T, Task> action, CancellationToken token)
        {
            if (items.Count == 0)
                return;

            using var gate = new SemaphoreSlim(MaxParallel);
            var tasks = new List<Task>(items.Count);
            foreach (var item in items)
            {
                tasks.Add(Task.Run(async () =>
                {
                    await gate.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        await action(item).ConfigureAwait(false);
                    }
                    finally
                    {
                        gate.Release();
                    }
                }, token));
            }

            try
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Cancelled by caller: results are discarded.
            }
        }

        private const int MaxParallel = 8;
        private const int MaxTiedForTrunkCheck = 16;

        private readonly string _repo;
        private record Lane(Models.Branch Branch, int Distance, int OwnCommits);

        private record KnownEntry(string Head, string Name, Models.BranchSourceKind Kind, long OldestTime, bool IsCreationEntry, string Tag);

        private readonly ConcurrentDictionary<string, KnownEntry> _known = new();
        private readonly ConcurrentDictionary<string, (string Head, string Name)> _inferred = new();
    }
}
