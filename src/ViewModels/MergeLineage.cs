using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SourceGit.ViewModels
{
    public enum LineageNodeKind
    {
        Branch,
        PullRequest,
        Commit,
        File,
    }

    /// <summary>
    ///     A node of the "Lineage" tree.
    ///     Branch: a branch merged in (by a merge commit). PullRequest: squashed commits grouped by `(#N)`.
    ///     Commit: a non-merge commit. File: a file changed by a commit (branch view) or by the merge (file view).
    /// </summary>
    public class LineageNode : ObservableObject
    {
        public LineageNodeKind Kind { get; }
        public string Name { get; set; } = string.Empty;

        /// <summary>
        ///     Branch: the line it was merged into, when the merge message says so (`... into develop`).
        /// </summary>
        public string Target { get; set; } = null;

        /// <summary>
        ///     Branch merged from a pull request: `#123`.
        /// </summary>
        public string PullRequest { get; set; } = null;

        /// <summary>
        ///     Commit: the commit. Branch: the merge commit that brought it in. File: the commit that changed it (branch
        ///     view) or null (file view root).
        /// </summary>
        public Models.LineageCommit Commit { get; set; } = null;

        public Models.Change Change { get; set; } = null;

        /// <summary>
        ///     Commit: name of the branch it belongs to.
        /// </summary>
        public string OwnerBranch { get; set; } = null;

        public bool IsRoot { get; set; } = false;
        public bool IsSync { get; set; } = false;

        /// <summary>
        ///     File (branch view): false when this file is not changed in the final result of the merge.
        /// </summary>
        public bool IsInFinalResult { get; set; } = true;

        /// <summary>
        ///     File (file view): changed only in the merge commit itself (e.g. conflict resolution), by no merged commit.
        /// </summary>
        public bool IsOnlyInMerge { get; set; } = false;

        /// <summary>
        ///     Branch / PullRequest: non-merge commits in the whole subtree (sync merges excluded).
        ///     File (file view): commits that changed it.
        /// </summary>
        public int CommitCount { get; set; } = 0;

        public List<LineageNode> AllChildren { get; } = [];

        public bool IsBranch => Kind == LineageNodeKind.Branch;
        public bool IsPullRequest => Kind == LineageNodeKind.PullRequest;
        public bool IsCommit => Kind == LineageNodeKind.Commit;
        public bool IsFile => Kind == LineageNodeKind.File;
        public bool HasPullRequest => !string.IsNullOrEmpty(PullRequest);
        public bool HasTarget => !string.IsNullOrEmpty(Target);
        public bool HasOwnerBranch => !string.IsNullOrEmpty(OwnerBranch);
        public bool IsDimmed => (IsFile && !IsInFinalResult) || IsSync;

        public bool HasCount => CommitCount > 0;
        public string CountText => App.Text("Lineage.Commits", CommitCount);

        public List<LineageNode> Children
        {
            get => _children;
            set => SetProperty(ref _children, value);
        }

        public bool IsExpanded
        {
            get => _isExpanded;
            set => SetProperty(ref _isExpanded, value);
        }

        /// <summary>
        ///     Branch: its source branch, when the branch still exists (resolved in background).
        /// </summary>
        public Models.BranchSource Source
        {
            get => _source;
            set
            {
                if (SetProperty(ref _source, value))
                    OnPropertyChanged(nameof(HasSource));
            }
        }

        public bool HasSource => _source != null;

        public LineageNode(LineageNodeKind kind)
        {
            Kind = kind;
        }

        public bool Matches(string filter)
        {
            if (Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                return true;
            if (Commit != null && (Commit.Subject.Contains(filter, StringComparison.OrdinalIgnoreCase) || Commit.SHA.StartsWith(filter, StringComparison.OrdinalIgnoreCase)))
                return true;
            if (Change != null && Change.Path.Contains(filter, StringComparison.OrdinalIgnoreCase))
                return true;
            return false;
        }

        private List<LineageNode> _children = [];
        private bool _isExpanded = false;
        private Models.BranchSource _source = null;
    }

    /// <summary>
    ///     Builds the lineage trees of a merge from the commits it brings in. Pure logic, no git calls.
    /// </summary>
    public static partial class MergeLineageBuilder
    {
        [GeneratedRegex(@"^Merge pull request #(\d+) from (\S+)")]
        private static partial Regex REG_PULL_REQUEST();

        [GeneratedRegex(@"^Merge (?:remote-tracking )?branch '([^']+)'")]
        private static partial Regex REG_BRANCH();

        [GeneratedRegex(@"^Merge (?:tag|commit) '([^']+)'")]
        private static partial Regex REG_TAG_OR_COMMIT();

        [GeneratedRegex(@" into '?([^'\s]+)'?\s*$")]
        private static partial Regex REG_INTO();

        [GeneratedRegex(@"\(#(\d+)\)")]
        private static partial Regex REG_SQUASHED_PR();

        public class Result
        {
            public LineageNode Root { get; set; }

            /// <summary>
            ///     Non-merge commit SHA -&gt; name of the branch it belongs to.
            /// </summary>
            public Dictionary<string, string> Owners { get; } = new(StringComparer.Ordinal);

            public List<LineageNode> BranchNodes { get; } = [];
        }

        /// <summary>
        ///     Branch view. Walks the first-parent line of each merged parent; a merge met on that line is a sub-branch
        ///     (walked the same way), so the tree can be expanded down to where every piece of work started.
        /// </summary>
        public static Result BuildBranchTree(string mergeSHA, List<Models.LineageCommit> commits, List<Models.Branch> branches, HashSet<string> finalPaths)
        {
            var map = new Dictionary<string, Models.LineageCommit>(StringComparer.Ordinal);
            foreach (var c in commits)
                map.TryAdd(c.SHA, c);

            var result = new Result();
            if (!map.TryGetValue(mergeSHA, out var merge) || !merge.IsMerge)
                return result;

            var visited = new HashSet<string>(StringComparer.Ordinal) { mergeSHA };
            var root = CreateBranchNode(merge, branches);
            root.IsRoot = true;
            root.IsExpanded = true;
            result.Root = root;
            result.BranchNodes.Add(root);

            Fill(root, merge, map, visited, branches, finalPaths, result);
            return result;
        }

        /// <summary>
        ///     File view: every file changed by the merge, with the merged commits that changed it.
        /// </summary>
        public static List<LineageNode> BuildFileTree(List<Models.Change> finalChanges, List<Models.LineageCommit> commits, Dictionary<string, string> owners)
        {
            // Path -> commits that changed it (newest first, as given by git log).
            var byPath = new Dictionary<string, List<(Models.LineageCommit, Models.Change)>>(StringComparer.Ordinal);
            foreach (var c in commits)
            {
                if (c.IsMerge || !owners.ContainsKey(c.SHA))
                    continue;

                foreach (var change in c.Changes)
                {
                    Add(byPath, change.Path, c, change);
                    if (!string.IsNullOrEmpty(change.OriginalPath))
                        Add(byPath, change.OriginalPath, c, change);
                }
            }

            var files = new List<LineageNode>();
            foreach (var final in finalChanges)
            {
                var file = new LineageNode(LineageNodeKind.File) { Name = final.Path, Change = final };
                if (byPath.TryGetValue(final.Path, out var touched))
                {
                    foreach (var (c, change) in touched)
                    {
                        file.AllChildren.Add(new LineageNode(LineageNodeKind.Commit)
                        {
                            Name = c.Subject,
                            Commit = c,
                            Change = change,
                            OwnerBranch = owners[c.SHA],
                        });
                    }
                }

                file.CommitCount = file.AllChildren.Count;
                file.IsOnlyInMerge = file.AllChildren.Count == 0;
                files.Add(file);
            }

            return files;
        }

        private static void Add(Dictionary<string, List<(Models.LineageCommit, Models.Change)>> byPath, string path, Models.LineageCommit c, Models.Change change)
        {
            if (!byPath.TryGetValue(path, out var list))
                byPath.Add(path, list = []);
            if (!list.Exists(x => x.Item1 == c))
                list.Add((c, change));
        }

        private static void Fill(LineageNode node, Models.LineageCommit merge, Dictionary<string, Models.LineageCommit> map, HashSet<string> visited, List<Models.Branch> branches, HashSet<string> finalPaths, Result result)
        {
            // Everything reachable from the line this branch was merged into was already there: not part of this branch.
            var into = Reach(merge.Parents[0], map);

            for (var i = 1; i < merge.Parents.Count; i++)
            {
                var sha = merge.Parents[i];
                while (sha != null && map.TryGetValue(sha, out var c) && !into.Contains(sha) && visited.Add(sha))
                {
                    if (c.IsMerge)
                    {
                        var sub = CreateBranchNode(c, branches);

                        // Sync merge (back-merge): what it brings in was already on the target line, or comes from the
                        // line this branch is merged into (e.g. `Merge branch 'master' into feature`). Not walked, so the
                        // commits stay with the line they belong to.
                        sub.IsSync = true;
                        for (var p = 1; p < c.Parents.Count; p++)
                        {
                            if (map.ContainsKey(c.Parents[p]) && !into.Contains(c.Parents[p]))
                                sub.IsSync = false;
                        }

                        if (!sub.IsSync)
                        {
                            result.BranchNodes.Add(sub);
                            Fill(sub, c, map, visited, branches, finalPaths, result);
                        }

                        node.AllChildren.Add(sub);
                    }
                    else
                    {
                        result.Owners[c.SHA] = node.Name;
                        var commitNode = new LineageNode(LineageNodeKind.Commit) { Name = c.Subject, Commit = c, OwnerBranch = node.Name };
                        foreach (var change in c.Changes)
                        {
                            commitNode.AllChildren.Add(new LineageNode(LineageNodeKind.File)
                            {
                                Name = change.Path,
                                Commit = c,
                                Change = change,
                                IsInFinalResult = finalPaths.Contains(change.Path),
                            });
                        }

                        node.AllChildren.Add(commitNode);
                    }

                    sha = c.Parents.Count > 0 ? c.Parents[0] : null;
                }
            }

            GroupSquashedPullRequests(node, result.Owners);

            var count = 0;
            foreach (var child in node.AllChildren)
            {
                if (child.IsCommit)
                    count++;
                else if (!child.IsSync)
                    count += child.CommitCount;
            }

            node.CommitCount = count;
        }

        /// <summary>
        ///     Commits squashed from pull requests (`title (#123)`) have no merge commit: group them by PR number.
        /// </summary>
        private static void GroupSquashedPullRequests(LineageNode node, Dictionary<string, string> owners)
        {
            var groups = new Dictionary<string, LineageNode>(StringComparer.Ordinal);
            var children = new List<LineageNode>();

            foreach (var child in node.AllChildren)
            {
                if (child.IsCommit && REG_SQUASHED_PR().Match(child.Commit.Subject) is { Success: true } m)
                {
                    var pr = $"#{m.Groups[1].Value}";
                    if (!groups.TryGetValue(pr, out var group))
                    {
                        group = new LineageNode(LineageNodeKind.PullRequest) { Name = $"PR {pr}", PullRequest = pr };
                        groups.Add(pr, group);
                        children.Add(group);
                    }

                    child.OwnerBranch = $"{node.Name} › {group.Name}";
                    owners[child.Commit.SHA] = child.OwnerBranch;
                    group.AllChildren.Add(child);
                    group.CommitCount++;
                    continue;
                }

                children.Add(child);
            }

            if (groups.Count == 0)
                return;

            node.AllChildren.Clear();
            node.AllChildren.AddRange(children);
        }

        private static LineageNode CreateBranchNode(Models.LineageCommit merge, List<Models.Branch> branches)
        {
            var node = new LineageNode(LineageNodeKind.Branch) { Commit = merge };
            var subject = merge.Subject;

            if (REG_PULL_REQUEST().Match(subject) is { Success: true } pr)
            {
                node.PullRequest = $"#{pr.Groups[1].Value}";
                node.Name = pr.Groups[2].Value.Trim('\'', '"');
            }
            else if (REG_BRANCH().Match(subject) is { Success: true } branch)
            {
                node.Name = branch.Groups[1].Value;
            }
            else if (REG_TAG_OR_COMMIT().Match(subject) is { Success: true } tag)
            {
                node.Name = tag.Groups[1].Value;
            }
            else
            {
                // No branch name in the message: an existing branch whose tip is the merged commit, if any.
                var tip = merge.Parents.Count > 1 ? merge.Parents[1] : string.Empty;
                var existing = branches.Find(x => !x.IsDetachedHead && x.Head.Equals(tip, StringComparison.Ordinal));
                node.Name = existing != null ? existing.FriendlyName : App.Text("Lineage.UnnamedBranch", tip.Length > 10 ? tip.Substring(0, 10) : tip);
            }

            if (REG_INTO().Match(subject) is { Success: true } into)
                node.Target = into.Groups[1].Value;

            return node;
        }

        /// <summary>
        ///     Commits of the range reachable from `sha` (following all parents, staying inside the range).
        /// </summary>
        private static HashSet<string> Reach(string sha, Dictionary<string, Models.LineageCommit> map)
        {
            var reached = new HashSet<string>(StringComparer.Ordinal);
            var stack = new Stack<string>();
            stack.Push(sha);

            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                if (!map.TryGetValue(cur, out var c) || !reached.Add(cur))
                    continue;

                foreach (var p in c.Parents)
                    stack.Push(p);
            }

            return reached;
        }
    }

    /// <summary>
    ///     The "Lineage" page of a merge commit: which branches (and commits) the merge brings in, and why each file
    ///     changed.
    /// </summary>
    public class MergeLineage : ObservableObject
    {
        public const int MaxCommits = 5000;

        public bool IsLoading
        {
            get => _isLoading;
            private set => SetProperty(ref _isLoading, value);
        }

        public bool IsTruncated
        {
            get => _isTruncated;
            private set => SetProperty(ref _isTruncated, value);
        }

        public string Summary
        {
            get => _summary;
            private set => SetProperty(ref _summary, value);
        }

        public bool IsByBranch
        {
            get => s_isByBranch;
            set
            {
                if (s_isByBranch != value)
                {
                    s_isByBranch = value;
                    OnPropertyChanged();
                    SelectedNode = null;
                    RefreshVisibleNodes();
                }
            }
        }

        public bool ShowCommits
        {
            get => s_showCommits;
            set
            {
                if (s_showCommits != value)
                {
                    s_showCommits = value;
                    OnPropertyChanged();
                    RefreshVisibleNodes();
                }
            }
        }

        public bool ShowFiles
        {
            get => s_showFiles;
            set
            {
                if (s_showFiles != value)
                {
                    s_showFiles = value;
                    OnPropertyChanged();
                    RefreshVisibleNodes();
                }
            }
        }

        public bool ShowSync
        {
            get => s_showSync;
            set
            {
                if (s_showSync != value)
                {
                    s_showSync = value;
                    OnPropertyChanged();
                    RefreshVisibleNodes();
                }
            }
        }

        public string Filter
        {
            get => _filter;
            set
            {
                if (SetProperty(ref _filter, value))
                    RefreshVisibleNodes();
            }
        }

        public List<LineageNode> Nodes
        {
            get => _nodes;
            private set => SetProperty(ref _nodes, value);
        }

        public LineageNode SelectedNode
        {
            get => _selectedNode;
            set
            {
                if (SetProperty(ref _selectedNode, value))
                    UpdateDetail();
            }
        }

        /// <summary>
        ///     A `DiffContext` (a file of a commit is selected) or the selected `LineageNode` itself.
        /// </summary>
        public object DetailContent
        {
            get => _detailContent;
            private set => SetProperty(ref _detailContent, value);
        }

        /// <summary>
        ///     The selected node, when its commit's diff is shown: the diff gets a header with that commit.
        /// </summary>
        public LineageNode DiffCommitNode
        {
            get => _diffCommitNode;
            private set => SetProperty(ref _diffCommitNode, value);
        }

        public MergeLineage(Repository repo, Models.Commit merge)
        {
            _repo = repo;
            _merge = merge;
            IsLoading = true;

            var branches = repo.Branches;
            Task.Run(async () =>
            {
                var query = new Commands.QueryMergeLineage(repo.FullPath, merge.SHA, merge.Parents[0], MaxCommits);
                var commits = await query.GetResultAsync().ConfigureAwait(false);
                var finalChanges = await new Commands.CompareRevisions(repo.FullPath, merge.Parents[0], merge.SHA).ReadAsync().ConfigureAwait(false);

                var finalPaths = new HashSet<string>(StringComparer.Ordinal);
                foreach (var c in finalChanges)
                    finalPaths.Add(c.Path);

                var built = MergeLineageBuilder.BuildBranchTree(merge.SHA, commits, branches, finalPaths);
                var files = MergeLineageBuilder.BuildFileTree(finalChanges, commits, built.Owners);

                var branchCount = 0;
                foreach (var b in built.BranchNodes)
                {
                    if (!b.IsRoot)
                        branchCount++;
                }

                Dispatcher.UIThread.Post(() =>
                {
                    _branchRoot = built.Root;
                    _fileRoots = files;
                    IsTruncated = query.IsTruncated;
                    Summary = App.Text("Lineage.Summary", built.Owners.Count, branchCount, finalChanges.Count);
                    IsLoading = false;
                    RefreshVisibleNodes();
                    ResolveSources(built.BranchNodes, branches);
                });
            });
        }

        public void ClearFilter()
        {
            Filter = string.Empty;
        }

        public void LocateCommit(LineageNode node)
        {
            if (node?.Commit != null)
                _repo.NavigateToCommit(node.Commit.SHA);
        }

        private void RefreshVisibleNodes()
        {
            var filter = _filter?.Trim() ?? string.Empty;
            var roots = new List<LineageNode>();

            if (IsByBranch)
            {
                if (_branchRoot != null && UpdateVisible(_branchRoot, filter, false))
                    roots.Add(_branchRoot);
            }
            else if (_fileRoots != null)
            {
                foreach (var file in _fileRoots)
                {
                    if (UpdateVisible(file, filter, false))
                        roots.Add(file);
                }
            }

            Nodes = roots;
        }

        /// <summary>
        ///     Recomputes the visible children of `node` from the display options and the filter.
        ///     Returns whether `node` itself is visible.
        /// </summary>
        private bool UpdateVisible(LineageNode node, string filter, bool ancestorMatched)
        {
            if (!IsKindVisible(node))
                return false;

            var selfMatched = ancestorMatched || filter.Length == 0 || node.Matches(filter);
            var visible = new List<LineageNode>();
            var descendantMatched = false;

            foreach (var child in node.AllChildren)
            {
                if (UpdateVisible(child, filter, selfMatched))
                {
                    visible.Add(child);
                    if (filter.Length > 0 && !selfMatched)
                        descendantMatched = true;
                }
            }

            node.Children = visible;

            // Reveal what matched.
            if (filter.Length > 0 && descendantMatched)
                node.IsExpanded = true;

            return selfMatched || visible.Count > 0;
        }

        private bool IsKindVisible(LineageNode node)
        {
            if (!IsByBranch)
                return true;

            return node.Kind switch
            {
                LineageNodeKind.Branch => !node.IsSync || ShowSync,
                LineageNodeKind.PullRequest => true,
                LineageNodeKind.Commit => ShowCommits,
                _ => ShowCommits && ShowFiles,
            };
        }

        private void UpdateDetail()
        {
            var node = _selectedNode;
            DiffCommitNode = null;
            if (node == null)
            {
                DetailContent = null;
                return;
            }

            if (node.Commit != null && node.Change != null && !node.Commit.IsMerge)
            {
                var c = node.Commit;
                var parent = c.Parents.Count > 0 ? c.Parents[0] : Models.EmptyTreeHash.Guess(c.SHA);
                var option = new Models.DiffOption(parent, c.SHA, node.Change);
                DetailContent = new DiffContext(_repo.FullPath, option, _detailContent as DiffContext);
                DiffCommitNode = node;
                return;
            }

            DetailContent = node;
        }

        /// <summary>
        ///     Shows the source branch of merged branches that still exist.
        /// </summary>
        private void ResolveSources(List<LineageNode> nodes, List<Models.Branch> branches)
        {
            var targets = new List<(LineageNode, Models.Branch)>();
            foreach (var node in nodes)
            {
                var b = branches.Find(x => !x.IsDetachedHead && x.FriendlyName.Equals(node.Name, StringComparison.Ordinal));
                if (b != null)
                    targets.Add((node, b));
            }

            if (targets.Count == 0)
                return;

            Task.Run(async () =>
            {
                foreach (var (node, b) in targets)
                {
                    var source = await _repo.BranchSources.ResolveAsync(b, branches).ConfigureAwait(false);
                    Dispatcher.UIThread.Post(() => node.Source = source);
                }
            });
        }

        // View options are kept while browsing other merges.
        private static bool s_isByBranch = true;
        private static bool s_showCommits = false;
        private static bool s_showFiles = false;
        private static bool s_showSync = false;

        private readonly Repository _repo;
        private readonly Models.Commit _merge;
        private bool _isLoading = false;
        private bool _isTruncated = false;
        private string _summary = string.Empty;
        private string _filter = string.Empty;
        private LineageNode _branchRoot = null;
        private List<LineageNode> _fileRoots = null;
        private List<LineageNode> _nodes = [];
        private LineageNode _selectedNode = null;
        private object _detailContent = null;
        private LineageNode _diffCommitNode = null;
    }
}
