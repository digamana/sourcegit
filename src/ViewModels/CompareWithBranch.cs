using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SourceGit.ViewModels
{
    /// <summary>
    ///     A branch together with the blob hash of the compared file in that branch (null: the file does not exist there).
    /// </summary>
    public class CompareWithBranchItem
    {
        public Models.Branch Branch { get; }
        public string BlobHash { get; }
        public bool IsMissing => BlobHash == null;
        public string Name => Branch.FriendlyName;

        public CompareWithBranchItem(Models.Branch branch, string blobHash)
        {
            Branch = branch;
            BlobHash = blobHash;
        }
    }

    /// <summary>
    ///     Compares a single file between two branches ("Compare with Branch...").
    ///     Only committed contents are compared (branch heads), never the working copy.
    /// </summary>
    public class CompareWithBranch : ObservableObject
    {
        public string FilePath
        {
            get => _file;
        }

        public string Title
        {
            get => App.Text("CompareWithBranch.Title", Path.GetFileName(_file));
        }

        public bool IsLoading
        {
            get => _isLoading;
            private set
            {
                if (SetProperty(ref _isLoading, value))
                    OnPropertyChanged(nameof(HasNoTargets));
            }
        }

        public bool HasNoTargets
        {
            get => !_isLoading && _targetBranches.Count == 0;
        }

        /// <summary>
        ///     Base branch candidates: always every branch (local and remote), never filtered.
        /// </summary>
        public List<CompareWithBranchItem> BaseBranches
        {
            get => _baseBranches;
            private set => SetProperty(ref _baseBranches, value);
        }

        public CompareWithBranchItem SelectedBase
        {
            get => _selectedBase;
            set
            {
                if (SetProperty(ref _selectedBase, value))
                {
                    UpdateTargetBranches();
                    UpdateDiff();
                }
            }
        }

        /// <summary>
        ///     Target branch candidates, filtered by the check boxes below.
        /// </summary>
        public List<CompareWithBranchItem> TargetBranches
        {
            get => _targetBranches;
            private set
            {
                if (SetProperty(ref _targetBranches, value))
                    OnPropertyChanged(nameof(HasNoTargets));
            }
        }

        public CompareWithBranchItem SelectedTarget
        {
            get => _selectedTarget;
            set
            {
                if (SetProperty(ref _selectedTarget, value))
                    UpdateDiff();
            }
        }

        public bool OnlyShowDifferent
        {
            get => _onlyShowDifferent;
            set
            {
                if (SetProperty(ref _onlyShowDifferent, value))
                    UpdateTargetBranches();
            }
        }

        public bool ShowMissing
        {
            get => _showMissing;
            set
            {
                if (SetProperty(ref _showMissing, value))
                    UpdateTargetBranches();
            }
        }

        public bool IncludeRemotes
        {
            get => _includeRemotes;
            set
            {
                if (SetProperty(ref _includeRemotes, value))
                    UpdateTargetBranches();
            }
        }

        public DiffContext DiffContent
        {
            get => _diffContent;
            private set => SetProperty(ref _diffContent, value);
        }

        public CompareWithBranch(string repo, List<Models.Branch> branches, string file)
        {
            _repo = repo;
            _file = file;

            var sorted = new List<Models.Branch>();
            foreach (var b in branches)
            {
                // Detached HEAD is listed only when it is the current position (no current branch to compare from otherwise).
                if (!b.IsDetachedHead || b.IsCurrent)
                    sorted.Add(b);
            }

            // Current first, then local branches, then remote branches.
            sorted.Sort((l, r) =>
            {
                if (l.IsCurrent != r.IsCurrent)
                    return l.IsCurrent ? -1 : 1;
                if (l.IsLocal != r.IsLocal)
                    return l.IsLocal ? -1 : 1;
                return Models.NumericSort.Compare(l.FriendlyName, r.FriendlyName);
            });

            IsLoading = true;
            Task.Run(async () =>
            {
                // Compare by commit SHA (branch head) so that branch/tag name ambiguity can never matter.
                var revisions = sorted.ConvertAll(x => x.Head);
                var hashes = await new Commands.QueryBlobHashes(_repo, revisions, _file).GetResultAsync().ConfigureAwait(false);

                var items = new List<CompareWithBranchItem>(sorted.Count);
                for (var i = 0; i < sorted.Count; i++)
                    items.Add(new CompareWithBranchItem(sorted[i], hashes[i]));

                Dispatcher.UIThread.Post(() =>
                {
                    _all = items;
                    BaseBranches = items;
                    IsLoading = false;

                    // Default base: the current branch (HEAD).
                    SelectedBase = items.Find(x => x.Branch.IsCurrent) ?? (items.Count > 0 ? items[0] : null);
                });
            });
        }

        private void UpdateTargetBranches()
        {
            var baseItem = _selectedBase;
            var targets = new List<CompareWithBranchItem>();

            foreach (var item in _all)
            {
                if (item == baseItem)
                    continue;

                if (!item.Branch.IsLocal && !_includeRemotes)
                    continue;

                if (item.IsMissing && !_showMissing)
                    continue;

                // Same blob hash (or missing on both sides) means identical committed content.
                if (_onlyShowDifferent && baseItem != null && string.Equals(item.BlobHash, baseItem.BlobHash, StringComparison.Ordinal))
                    continue;

                targets.Add(item);
            }

            var prevTarget = _selectedTarget;
            TargetBranches = targets;
            SelectedTarget = prevTarget != null ? targets.Find(x => x.Branch == prevTarget.Branch) : null;
        }

        private void UpdateDiff()
        {
            if (_selectedBase == null || _selectedTarget == null)
            {
                DiffContent = null;
                return;
            }

            // When the file is missing on one side, git shows the whole file as added / deleted.
            var change = new Models.Change() { Path = _file };
            var option = new Models.DiffOption(_selectedBase.Branch.Head, _selectedTarget.Branch.Head, change);
            DiffContent = new DiffContext(_repo, option, _diffContent);
        }

        private readonly string _repo;
        private readonly string _file;
        private bool _isLoading = false;
        private List<CompareWithBranchItem> _all = [];
        private List<CompareWithBranchItem> _baseBranches = [];
        private CompareWithBranchItem _selectedBase = null;
        private List<CompareWithBranchItem> _targetBranches = [];
        private CompareWithBranchItem _selectedTarget = null;
        private bool _onlyShowDifferent = true;
        private bool _showMissing = false;
        private bool _includeRemotes = false;
        private DiffContext _diffContent = null;
    }
}
