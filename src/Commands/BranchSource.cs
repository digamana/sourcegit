using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace SourceGit.Commands
{
    /// <summary>
    ///     Values written by this app when it created a branch:
    ///     `branch.&lt;name&gt;.sourceBranch` (created from a branch) and `branch.&lt;name&gt;.sourceTag` (created from a tag).
    /// </summary>
    public class QueryBranchSourceRecords : Command
    {
        public class Records
        {
            /// <summary>
            ///     Key: local branch name. Value: recorded source branch name.
            /// </summary>
            public Dictionary<string, string> Branches { get; } = new(StringComparer.Ordinal);

            /// <summary>
            ///     Key: local branch name. Value: recorded source tag name.
            /// </summary>
            public Dictionary<string, string> Tags { get; } = new(StringComparer.Ordinal);
        }

        public QueryBranchSourceRecords(string repo)
        {
            WorkingDirectory = repo;
            Context = repo;
            RaiseError = false;
            Args = @"config --get-regexp ^branch\..*\.source(branch|tag)$";
        }

        public async Task<Records> GetResultAsync()
        {
            var records = new Records();
            var rs = await ReadToEndAsync().ConfigureAwait(false);
            if (!rs.IsSuccess)
                return records;

            const string prefix = "branch.";
            const string branchSuffix = ".sourcebranch";
            const string tagSuffix = ".sourcetag";

            var lines = rs.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines)
            {
                var idx = line.IndexOf(' ');
                if (idx <= 0)
                    continue;

                var key = line.Substring(0, idx);
                var value = line.Substring(idx + 1).Trim();
                if (!key.StartsWith(prefix, StringComparison.Ordinal) || string.IsNullOrEmpty(value))
                    continue;

                if (key.EndsWith(branchSuffix, StringComparison.OrdinalIgnoreCase) && key.Length > prefix.Length + branchSuffix.Length)
                    records.Branches[key.Substring(prefix.Length, key.Length - prefix.Length - branchSuffix.Length)] = value;
                else if (key.EndsWith(tagSuffix, StringComparison.OrdinalIgnoreCase) && key.Length > prefix.Length + tagSuffix.Length)
                    records.Tags[key.Substring(prefix.Length, key.Length - prefix.Length - tagSuffix.Length)] = value;
            }

            return records;
        }
    }

    /// <summary>
    ///     All tags: name (without `refs/tags/`) -&gt; the commit it points to (annotated tags are peeled) and, for annotated
    ///     tags, when the tag was created (lightweight tags have no creation time: 0).
    /// </summary>
    public class QueryTagTargets : Command
    {
        public record Target(string Commit, long TaggedTime);

        public QueryTagTargets(string repo)
        {
            WorkingDirectory = repo;
            Context = repo;
            RaiseError = false;
            Args = "for-each-ref --format=%(refname)%00%(objectname)%00%(*objectname)%00%(taggerdate:unix) refs/tags";
        }

        public async Task<Dictionary<string, Target>> GetResultAsync()
        {
            var tags = new Dictionary<string, Target>(StringComparer.Ordinal);
            var rs = await ReadToEndAsync().ConfigureAwait(false);
            if (!rs.IsSuccess)
                return tags;

            foreach (var line in rs.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Trim().Split('\0');
                if (parts.Length != 4 || !parts[0].StartsWith("refs/tags/", StringComparison.Ordinal))
                    continue;

                var commit = string.IsNullOrEmpty(parts[2]) ? parts[1] : parts[2];
                long.TryParse(parts[3], out var taggedTime);
                tags[parts[0].Substring(10)] = new Target(commit, taggedTime);
            }

            return tags;
        }
    }

    /// <summary>
    ///     The oldest surviving reflog entry of a branch.
    /// </summary>
    public class BranchCreationReflog
    {
        /// <summary>
        ///     `X` of `branch: Created from X` (may be `HEAD`, a SHA or a ref name); null if the oldest entry is not a creation entry.
        /// </summary>
        public string CreatedFrom { get; set; } = null;

        /// <summary>
        ///     Unix time of the oldest entry: the branch existed at least since then. 0 when unknown.
        /// </summary>
        public long OldestTime { get; set; } = 0;

        /// <summary>
        ///     True when the oldest entry is an explicit `branch: Created from ...`, so `OldestTime` is the creation time.
        /// </summary>
        public bool IsCreationEntry => CreatedFrom != null;
    }

    /// <summary>
    ///     Reads the oldest reflog entry of a branch (`git reflog show`), extracting `X` from `branch: Created from X`.
    /// </summary>
    public partial class QueryBranchCreationReflog : Command
    {
        [GeneratedRegex(@"^branch: Created from (.+)$")]
        private static partial Regex REG_CREATED_FROM();

        [GeneratedRegex(@"@\{(\d+)\}$")]
        private static partial Regex REG_UNIX_TIME();

        public QueryBranchCreationReflog(string repo, string fullRefName)
        {
            WorkingDirectory = repo;
            Context = repo;
            RaiseError = false;
            Args = $"reflog show --date=unix --format=%gd%x09%gs {fullRefName.Quoted()} --";
        }

        public async Task<BranchCreationReflog> GetResultAsync()
        {
            var result = new BranchCreationReflog();
            var rs = await ReadToEndAsync().ConfigureAwait(false);
            if (!rs.IsSuccess)
                return result;

            var lines = rs.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0)
                return result;

            // Newest entry comes first, so the last line is the oldest (creation) entry.
            var oldest = lines[^1].Trim();
            var tab = oldest.IndexOf('\t');
            if (tab < 0)
                return result;

            var selector = oldest.Substring(0, tab);
            var subject = oldest.Substring(tab + 1).Trim();

            var time = REG_UNIX_TIME().Match(selector);
            if (time.Success && long.TryParse(time.Groups[1].Value, out var unix))
                result.OldestTime = unix;

            var match = REG_CREATED_FROM().Match(subject);
            if (match.Success)
                result.CreatedFrom = match.Groups[1].Value.Trim();

            return result;
        }
    }

    /// <summary>
    ///     `git rev-list --first-parent &lt;head&gt;`: the branch's own line, as drawn as one lane in the commit graph.
    ///     Index 0 is the tip.
    /// </summary>
    public class QueryFirstParentChain : Command
    {
        public QueryFirstParentChain(string repo, string head)
        {
            WorkingDirectory = repo;
            Context = repo;
            RaiseError = false;
            Args = $"rev-list --first-parent {head} --";
        }

        public async Task<List<string>> GetResultAsync()
        {
            var rs = await ReadToEndAsync().ConfigureAwait(false);
            if (!rs.IsSuccess)
                return [];

            var chain = new List<string>();
            foreach (var line in rs.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                chain.Add(line.Trim());
            return chain;
        }
    }

    /// <summary>
    ///     Walks the first-parent chain of `head` and stops at the first commit that is also on another first-parent chain
    ///     (given as SHA -&gt; index). Because the first-parent chain below a commit is unique, both lines are identical
    ///     from that commit on: it is the point where the two lanes of the commit graph join.
    /// </summary>
    public class FindFirstParentJoin : Command
    {
        public class JoinPoint
        {
            public string Commit { get; set; }

            /// <summary>
            ///     Commits on `head`'s own line above the join point.
            /// </summary>
            public int OwnCommits { get; set; }
        }

        public FindFirstParentJoin(string repo, string head, IReadOnlyDictionary<string, int> chain)
        {
            WorkingDirectory = repo;
            Context = repo;
            RaiseError = false;
            Args = $"rev-list --first-parent {head} --";
            _chain = chain;
        }

        /// <summary>
        ///     Returns null when the two lines never join (unrelated histories) or git fails.
        /// </summary>
        public async Task<JoinPoint> GetResultAsync()
        {
            try
            {
                using var proc = new Process();
                proc.StartInfo = CreateGitStartInfo(true);
                proc.Start();

                var own = 0;
                JoinPoint result = null;
                while (await proc.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    var sha = line.Trim();
                    if (_chain.ContainsKey(sha))
                    {
                        result = new JoinPoint() { Commit = sha, OwnCommits = own };
                        break;
                    }

                    own++;
                }

                if (result != null && !proc.HasExited)
                {
                    // Found it: no need to read the rest of a possibly very long history.
                    try
                    {
                        proc.Kill();
                    }
                    catch
                    {
                        // Ignore: the process may have just exited by itself.
                    }
                }

                await proc.WaitForExitAsync().ConfigureAwait(false);
                return result;
            }
            catch
            {
                return null;
            }
        }

        private readonly IReadOnlyDictionary<string, int> _chain;
    }
}
