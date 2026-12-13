using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SourceGit.ViewModels
{
    /// <summary>
    ///     The branch currently being viewed in the history page (last branch clicked in the sidebar or in the
    ///     source-branch search results; the current branch by default) and its source branch.
    /// </summary>
    public class ViewedBranchSource : ObservableObject
    {
        public Models.Branch Branch
        {
            get => _branch;
            private set => SetProperty(ref _branch, value);
        }

        public Models.BranchSource Source
        {
            get => _source;
            private set => SetProperty(ref _source, value);
        }

        public bool IsResolving
        {
            get => _isResolving;
            private set => SetProperty(ref _isResolving, value);
        }

        public ViewedBranchSource(Repository repo)
        {
            _repo = repo;
        }

        public void View(Models.Branch branch)
        {
            if (branch == null || branch.IsDetachedHead)
            {
                _cancellation?.Cancel();
                Branch = branch;
                Source = null;
                IsResolving = false;
                return;
            }

            if (_branch == null || !_branch.FullName.Equals(branch.FullName, StringComparison.Ordinal))
                Source = null;

            Branch = branch;
            Resolve();
        }

        /// <summary>
        ///     Called after branches are reloaded: keeps viewing the same branch (by name) if it still exists,
        ///     otherwise falls back to the current branch.
        /// </summary>
        public void OnBranchesRefreshed(List<Models.Branch> branches, Models.Branch current)
        {
            Models.Branch next = null;
            if (_branch != null)
                next = branches.Find(x => x.FullName.Equals(_branch.FullName, StringComparison.Ordinal) && !x.IsDetachedHead);

            View(next ?? current);
        }

        private void Resolve()
        {
            _cancellation?.Cancel();
            _cancellation = new CancellationTokenSource();
            var token = _cancellation.Token;

            var branch = _branch;
            var all = _repo.Branches;
            IsResolving = true;

            Task.Run(async () =>
            {
                Models.BranchSource source;
                try
                {
                    source = await _repo.BranchSources.ResolveAsync(branch, all, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                Dispatcher.UIThread.Post(() =>
                {
                    if (token.IsCancellationRequested)
                        return;

                    Source = source;
                    IsResolving = false;
                });
            }, token);
        }

        private readonly Repository _repo;
        private Models.Branch _branch = null;
        private Models.BranchSource _source = null;
        private bool _isResolving = false;
        private CancellationTokenSource _cancellation = null;
    }
}
