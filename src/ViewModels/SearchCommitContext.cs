using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SourceGit.ViewModels
{
    public class SearchCommitContext : ObservableObject
    {
        public int Method
        {
            get => _method;
            set
            {
                if (SetProperty(ref _method, value))
                {
                    OnPropertyChanged(nameof(IsSearchingBySourceBranch));
                    OnPropertyChanged(nameof(IsOnlyCurrentBranchVisible));
                    OnPropertyChanged(nameof(HasNoResults));
                    UpdateSuggestions();
                    StartSearch();
                }
            }
        }

        public string Filter
        {
            get => _filter;
            set
            {
                if (SetProperty(ref _filter, value))
                    UpdateSuggestions();
            }
        }

        public bool OnlySearchCurrentBranch
        {
            get => _onlySearchCurrentBranch;
            set
            {
                if (SetProperty(ref _onlySearchCurrentBranch, value))
                    StartSearch();
            }
        }

        public List<object> Suggestions
        {
            get => _suggestions;
            private set => SetProperty(ref _suggestions, value);
        }

        /// <summary>
        ///     "Source branch name" search: the results are branches, not commits.
        /// </summary>
        public bool IsSearchingBySourceBranch
        {
            get => _method == (int)Models.CommitSearchMethod.BySourceBranchName;
        }

        public bool IsOnlyCurrentBranchVisible
        {
            get => _method > (int)Models.CommitSearchMethod.BySHA && !IsSearchingBySourceBranch;
        }

        public bool IsQuerying
        {
            get => _isQuerying;
            private set
            {
                if (SetProperty(ref _isQuerying, value))
                    OnPropertyChanged(nameof(HasNoResults));
            }
        }

        /// <summary>
        ///     Source branches are still being inferred in the background (results may grow).
        /// </summary>
        public bool IsInferringBranchSources
        {
            get => _isInferringBranchSources;
            private set => SetProperty(ref _isInferringBranchSources, value);
        }

        public bool HasNoResults
        {
            get
            {
                if (_isQuerying)
                    return false;

                if (IsSearchingBySourceBranch)
                    return (_branchResults == null || _branchResults.Count == 0) && !_isInferringBranchSources;

                return _results == null || _results.Count == 0;
            }
        }

        public List<Models.Commit> Results
        {
            get => _results;
            private set
            {
                if (SetProperty(ref _results, value))
                    OnPropertyChanged(nameof(HasNoResults));
            }
        }

        public List<Models.BranchSourceSearchResult> BranchResults
        {
            get => _branchResults;
            private set
            {
                if (SetProperty(ref _branchResults, value))
                    OnPropertyChanged(nameof(HasNoResults));
            }
        }

        public Models.BranchSourceSearchResult SelectedBranchResult
        {
            get => _selectedBranchResult;
            set
            {
                if (SetProperty(ref _selectedBranchResult, value) && value != null)
                {
                    _repo.ViewedBranch.View(value.Branch);
                    _histories.NavigateTo(value.Branch.Head);
                }
            }
        }

        public Models.Commit Selected
        {
            get => _selected;
            set
            {
                if (SetProperty(ref _selected, value) && value != null)
                    _histories.NavigateTo(value.SHA);
            }
        }

        public SearchCommitContext(Repository repo, Histories histories)
        {
            _repo = repo;
            _histories = histories;
        }

        public void ClearFilter()
        {
            Filter = string.Empty;
            Selected = null;
            Results = null;
            SelectedBranchResult = null;
            BranchResults = null;
        }

        public void ClearSuggestions()
        {
            Suggestions = null;
        }

        public void StopSearch()
        {
            _histories.IsSearchingCommits = false;
        }

        public void StartSearch()
        {
            Results = null;
            Selected = null;
            BranchResults = null;
            SelectedBranchResult = null;
            Suggestions = null;

            if (_cancellation is { IsCancellationRequested: false })
                _cancellation.Cancel();

            IsInferringBranchSources = false;

            if (string.IsNullOrEmpty(_filter))
            {
                IsQuerying = false;
                return;
            }

            IsQuerying = true;

            _cancellation = new();
            var token = _cancellation.Token;

            if (IsSearchingBySourceBranch)
            {
                StartSearchBySourceBranch(token);
                return;
            }

            Task.Run(async () =>
            {
                var result = new List<Models.Commit>();
                var method = (Models.CommitSearchMethod)_method;

                if (method == Models.CommitSearchMethod.BySHA)
                {
                    var isCommitSHA = await new Commands.IsCommitSHA(_repo.FullPath, _filter)
                        .GetResultAsync()
                        .ConfigureAwait(false);

                    if (isCommitSHA)
                    {
                        var commit = await new Commands.QuerySingleCommit(_repo.FullPath, _filter)
                            .GetResultAsync()
                            .ConfigureAwait(false);

                        commit.IsMerged = await new Commands.IsAncestor(_repo.FullPath, commit.SHA, "HEAD")
                            .GetResultAsync()
                            .ConfigureAwait(false);

                        result.Add(commit);
                    }
                }
                else if (_onlySearchCurrentBranch)
                {
                    result = await new Commands.QueryCommits(_repo.FullPath, _filter, method, true)
                        .GetResultAsync()
                        .ConfigureAwait(false);

                    foreach (var c in result)
                        c.IsMerged = true;
                }
                else
                {
                    result = await new Commands.QueryCommits(_repo.FullPath, _filter, method, false)
                        .GetResultAsync()
                        .ConfigureAwait(false);

                    if (result.Count > 0)
                    {
                        var set = await new Commands.QueryCurrentBranchCommitHashes(_repo.FullPath, result[^1].CommitterTime)
                            .GetResultAsync()
                            .ConfigureAwait(false);

                        foreach (var c in result)
                            c.IsMerged = set.Contains(c.SHA);
                    }
                }

                Dispatcher.UIThread.Post(() =>
                {
                    if (token.IsCancellationRequested)
                        return;

                    IsQuerying = false;
                    if (_histories.IsSearchingCommits)
                    {
                        Results = result;
                        if (method == Models.CommitSearchMethod.BySHA && result.Count == 1)
                            Selected = result[0];
                    }
                });
            }, token);
        }

        public void EndSearch()
        {
            if (_cancellation is { IsCancellationRequested: false })
                _cancellation.Cancel();

            _worktreeFiles = null;
            _authors = null;

            IsQuerying = false;
            IsInferringBranchSources = false;
            Suggestions = null;
            Results = null;
            BranchResults = null;
            GC.Collect();
        }

        /// <summary>
        ///     Lists every branch whose source branch name contains the filter (case-insensitive).
        ///     Recorded / reflog sources are cheap and shown first; inferred sources are filled in afterwards.
        /// </summary>
        private void StartSearchBySourceBranch(CancellationToken token)
        {
            var filter = _filter;
            var all = _repo.Branches;
            var branches = all.FindAll(x => !x.IsDetachedHead);
            var resolver = _repo.BranchSources;

            Task.Run(async () =>
            {
                var matches = new List<Models.BranchSourceSearchResult>();
                var pending = new List<Models.Branch>();

                var known = await resolver.ResolveKnownAsync(branches, all).ConfigureAwait(false);
                foreach (var b in branches)
                {
                    if (known.TryGetValue(b.FullName, out var source) && !source.IsUnknown)
                    {
                        if (IsSourceMatched(source, filter))
                            matches.Add(new Models.BranchSourceSearchResult(b, source));
                    }
                    else
                    {
                        pending.Add(b);
                    }
                }

                var snapshot = new List<Models.BranchSourceSearchResult>(matches);
                Dispatcher.UIThread.Post(() =>
                {
                    if (token.IsCancellationRequested || !_histories.IsSearchingCommits)
                        return;

                    BranchResults = snapshot;
                    IsInferringBranchSources = pending.Count > 0;
                    IsQuerying = false;
                });

                foreach (var b in pending)
                {
                    if (token.IsCancellationRequested)
                        return;

                    Models.BranchSource inferred;
                    try
                    {
                        inferred = await resolver.InferAsync(b, all, token).ConfigureAwait(false);
                        if (known.TryGetValue(b.FullName, out var knownSource))
                            inferred = inferred.WithTag(knownSource.Tag);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    if (!IsSourceMatched(inferred, filter))
                        continue;

                    matches.Add(new Models.BranchSourceSearchResult(b, inferred));
                    var updated = new List<Models.BranchSourceSearchResult>(matches);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!token.IsCancellationRequested && _histories.IsSearchingCommits)
                            BranchResults = updated;
                    });
                }

                Dispatcher.UIThread.Post(() =>
                {
                    if (!token.IsCancellationRequested)
                        IsInferringBranchSources = false;
                });
            }, token);
        }

        private static bool IsSourceMatched(Models.BranchSource source, string filter)
        {
            return source is { IsUnknown: false } && source.Name.Contains(filter, StringComparison.OrdinalIgnoreCase);
        }

        private void UpdateSuggestions()
        {
            if (_method == (int)Models.CommitSearchMethod.ByAuthor)
            {
                if (_authors == null)
                {
                    if (_requestingAuthors)
                        return;

                    _requestingAuthors = true;

                    Task.Run(async () =>
                    {
                        var authors = await new Commands.QueryAuthors(_repo.FullPath)
                            .GetResultAsync()
                            .ConfigureAwait(false);

                        Dispatcher.UIThread.Post(() =>
                        {
                            _requestingAuthors = false;

                            if (_histories.IsSearchingCommits)
                            {
                                _authors = authors;
                                UpdateSuggestions();
                            }
                        });
                    });

                    return;
                }

                if (_authors.Count == 0 || _filter.Length < 2)
                {
                    Suggestions = null;
                    return;
                }

                var matched = new List<object>();
                foreach (var author in _authors)
                {
                    if (author.Name.Contains(_filter, StringComparison.OrdinalIgnoreCase) ||
                        author.Email.Contains(_filter, StringComparison.OrdinalIgnoreCase))
                        matched.Add(author);
                }

                Suggestions = matched;
            }
            else if (_method == (int)Models.CommitSearchMethod.ByPath)
            {
                if (_worktreeFiles == null)
                {
                    if (_requestingWorktreeFiles)
                        return;

                    _requestingWorktreeFiles = true;

                    Task.Run(async () =>
                    {
                        var files = await new Commands.QueryRevisionFileNames(_repo.FullPath, "HEAD")
                            .GetResultAsync()
                            .ConfigureAwait(false);

                        Dispatcher.UIThread.Post(() =>
                        {
                            _requestingWorktreeFiles = false;

                            if (_histories.IsSearchingCommits)
                            {
                                _worktreeFiles = files;
                                UpdateSuggestions();
                            }
                        });
                    });

                    return;
                }

                if (_worktreeFiles.Count == 0 || _filter.Length < 3)
                {
                    Suggestions = null;
                    return;
                }

                var matched = new List<object>();
                foreach (var file in _worktreeFiles)
                {
                    if (file.Contains(_filter, StringComparison.OrdinalIgnoreCase) && file.Length != _filter.Length)
                        matched.Add(file);
                }

                Suggestions = matched;
            }
            else
            {
                Suggestions = null;
                return;
            }
        }

        private Repository _repo = null;
        private Histories _histories = null;
        private CancellationTokenSource _cancellation = null;
        private int _method = (int)Models.CommitSearchMethod.ByMessage;
        private string _filter = string.Empty;
        private bool _onlySearchCurrentBranch = false;
        private bool _isQuerying = false;
        private List<Models.Commit> _results = null;
        private Models.Commit _selected = null;
        private bool _isInferringBranchSources = false;
        private List<Models.BranchSourceSearchResult> _branchResults = null;
        private Models.BranchSourceSearchResult _selectedBranchResult = null;
        private bool _requestingWorktreeFiles = false;
        private List<string> _worktreeFiles = null;
        private bool _requestingAuthors = false;
        private List<Models.User> _authors = null;
        private List<object> _suggestions = null;
    }
}
