using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading.Tasks;

namespace SourceGit.Commands
{
    /// <summary>
    ///     Queries the blob hash of a file in many revisions at once, using a single
    ///     `git cat-file --batch-check` process. Same result as `git rev-parse rev:path`
    ///     for each revision, without starting one process per revision.
    /// </summary>
    public class QueryBlobHashes
    {
        public QueryBlobHashes(string repo, List<string> revisions, string path)
        {
            _repo = repo;
            _revisions = revisions;
            _path = path;
        }

        /// <summary>
        ///     Returns one entry per revision (same order). An entry is null when the file
        ///     does not exist (or is not a file) in that revision.
        /// </summary>
        public async Task<List<string>> GetResultAsync()
        {
            var result = new List<string>(_revisions.Count);
            if (_revisions.Count == 0)
                return result;

            var input = new StringBuilder();
            foreach (var rev in _revisions)
                input.Append(rev).Append(':').Append(_path).Append('\n');

            var starter = new ProcessStartInfo();
            starter.WorkingDirectory = _repo;
            starter.FileName = Native.OS.GitExecutable;
            starter.Arguments = "--no-pager -c core.quotepath=off cat-file --batch-check=\"%(objectname) %(objecttype)\"";
            starter.UseShellExecute = false;
            starter.CreateNoWindow = true;
            starter.WindowStyle = ProcessWindowStyle.Hidden;
            starter.RedirectStandardInput = true;
            starter.RedirectStandardOutput = true;
            starter.RedirectStandardError = true;
            starter.StandardInputEncoding = new UTF8Encoding(false);
            starter.StandardOutputEncoding = Encoding.UTF8;
            starter.StandardErrorEncoding = Encoding.UTF8;

            try
            {
                using var proc = Process.Start(starter)!;
                var stdOutTask = proc.StandardOutput.ReadToEndAsync();
                var stdErrTask = proc.StandardError.ReadToEndAsync();

                await proc.StandardInput.WriteAsync(input.ToString()).ConfigureAwait(false);
                proc.StandardInput.Close();

                var output = await stdOutTask.ConfigureAwait(false);
                await stdErrTask.ConfigureAwait(false);
                await proc.WaitForExitAsync().ConfigureAwait(false);

                var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                for (var i = 0; i < _revisions.Count; i++)
                {
                    string hash = null;
                    if (i < lines.Length)
                    {
                        // Success: "<sha> <type>". Failure: "<input> missing" (or "ambiguous").
                        var parts = lines[i].Trim().Split(' ');
                        if (parts.Length == 2 && parts[1] is "blob" or "commit")
                            hash = parts[0];
                    }

                    result.Add(hash);
                }
            }
            catch (Exception e)
            {
                Models.Notification.Send(_repo, "Failed to query file in branches: " + e.Message, true);
                for (var i = result.Count; i < _revisions.Count; i++)
                    result.Add(null);
            }

            return result;
        }

        private readonly string _repo;
        private readonly List<string> _revisions;
        private readonly string _path;
    }
}
