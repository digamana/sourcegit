using System.Collections.Generic;

namespace SourceGit.Models
{
    /// <summary>
    ///     A commit brought in by a merge, with the files it changed (merge commits carry no file list).
    /// </summary>
    public class LineageCommit
    {
        public string SHA { get; set; } = string.Empty;
        public List<string> Parents { get; set; } = [];
        public string Author { get; set; } = string.Empty;
        public ulong Time { get; set; } = 0;
        public string Subject { get; set; } = string.Empty;
        public List<Change> Changes { get; set; } = [];

        public bool IsMerge => Parents.Count > 1;
        public string ShortSHA => SHA.Length > 10 ? SHA.Substring(0, 10) : SHA;
        public string TimeStr => DateTimeFormat.Format(Time);
    }
}
