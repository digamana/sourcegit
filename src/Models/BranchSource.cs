namespace SourceGit.Models
{
    /// <summary>
    ///     How the source branch was determined. Git itself never records where a branch was created from,
    ///     so every value except `Recorded` is a best-effort guess.
    /// </summary>
    public enum BranchSourceKind
    {
        Unknown = 0,
        Recorded,
        Reflog,
        Inferred,
    }

    public class BranchSource
    {
        public static readonly BranchSource Unknown = new(null, BranchSourceKind.Unknown);

        public string Name { get; }
        public BranchSourceKind Kind { get; }
        public bool IsDeleted { get; }

        /// <summary>
        ///     The tag the branch was created from (from the app's record or the reflog), or null.
        ///     Independent of `Name`: the source branch itself may still be inferred or unknown.
        /// </summary>
        public string Tag { get; }

        public bool IsUnknown => Kind == BranchSourceKind.Unknown || string.IsNullOrEmpty(Name);

        public BranchSource(string name, BranchSourceKind kind, bool isDeleted = false, string tag = null)
        {
            Name = name;
            Kind = string.IsNullOrEmpty(name) ? BranchSourceKind.Unknown : kind;
            IsDeleted = isDeleted;
            Tag = string.IsNullOrEmpty(tag) ? null : tag;
        }

        public BranchSource WithTag(string tag)
        {
            return string.Equals(tag, Tag, System.StringComparison.Ordinal) ? this : new BranchSource(Name, Kind, IsDeleted, tag);
        }
    }

    /// <summary>
    ///     A row in the "search by source branch name" result list.
    /// </summary>
    public class BranchSourceSearchResult
    {
        public Branch Branch { get; }
        public BranchSource Source { get; }

        public BranchSourceSearchResult(Branch branch, BranchSource source)
        {
            Branch = branch;
            Source = source;
        }
    }
}
