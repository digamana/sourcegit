using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace SourceGit.Commands
{
    /// <summary>
    ///     Every commit a merge brings in (reachable from the merge but not from its first parent), with parents, subject
    ///     and changed files, in one `git log` call.
    /// </summary>
    public partial class QueryMergeLineage : Command
    {
        [GeneratedRegex(@"^([MADT])\s+(.+)$")]
        private static partial Regex REG_FORMAT();

        [GeneratedRegex(@"^([CR])[0-9]{0,4}\s+(.+)$")]
        private static partial Regex REG_RENAME_FORMAT();

        public bool IsTruncated { get; private set; } = false;

        public QueryMergeLineage(string repo, string merge, string firstParent, int maxCount)
        {
            WorkingDirectory = repo;
            Context = repo;
            RaiseError = false;
            _maxCount = maxCount;
            Args = $"log --no-color --topo-order --max-count={maxCount + 1} --format=%x1e%H%x00%P%x00%aN%x00%at%x00%s --name-status -M {merge} ^{firstParent} --";
        }

        public async Task<List<Models.LineageCommit>> GetResultAsync()
        {
            var commits = new List<Models.LineageCommit>();
            try
            {
                using var proc = new Process();
                proc.StartInfo = CreateGitStartInfo(true);
                proc.Start();

                Models.LineageCommit current = null;
                while (await proc.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    if (line.Length > 0 && line[0] == '\x1e')
                    {
                        var parts = line.Substring(1).Split('\0');
                        if (parts.Length != 5)
                        {
                            current = null;
                            continue;
                        }

                        current = new Models.LineageCommit()
                        {
                            SHA = parts[0],
                            Parents = [.. parts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries)],
                            Author = parts[2],
                            Time = ulong.TryParse(parts[3], out var t) ? t : 0,
                            Subject = parts[4],
                        };

                        commits.Add(current);
                        continue;
                    }

                    if (current == null || line.Length == 0)
                        continue;

                    var change = ParseChange(line);
                    if (change != null)
                        current.Changes.Add(change);
                }

                await proc.WaitForExitAsync().ConfigureAwait(false);
            }
            catch
            {
                // Return what was read.
            }

            if (commits.Count > _maxCount)
            {
                IsTruncated = true;
                commits.RemoveRange(_maxCount, commits.Count - _maxCount);
            }

            return commits;
        }

        private static Models.Change ParseChange(string line)
        {
            var match = REG_FORMAT().Match(line);
            if (match.Success)
            {
                var change = new Models.Change() { Path = match.Groups[2].Value };
                switch (match.Groups[1].Value[0])
                {
                    case 'M':
                        change.Set(Models.ChangeState.Modified);
                        break;
                    case 'A':
                        change.Set(Models.ChangeState.Added);
                        break;
                    case 'D':
                        change.Set(Models.ChangeState.Deleted);
                        break;
                    default:
                        change.Set(Models.ChangeState.TypeChanged);
                        break;
                }

                return change;
            }

            match = REG_RENAME_FORMAT().Match(line);
            if (match.Success)
            {
                var renamed = new Models.Change() { Path = match.Groups[2].Value };
                renamed.Set(match.Groups[1].Value == "R" ? Models.ChangeState.Renamed : Models.ChangeState.Copied);
                return renamed;
            }

            return null;
        }

        private readonly int _maxCount;
    }
}
