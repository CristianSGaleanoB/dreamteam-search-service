namespace SearchService.Application.Search;

public enum SearchMode { Text, Title, Advanced, MoreLike }
public enum SortField { Relevance, Created, Added, Modified, ArchiveSerialNumber, PageCount, NumNotes }
public enum SortDirection { Asc, Desc }

public sealed record CandidateSort(SortField Field, SortDirection Direction)
{
    public static CandidateSort BestRelevanceFirst { get; } = new(SortField.Relevance, SortDirection.Desc);
}

public abstract record CandidateRequest(SearchMode Mode, int Limit, string? Cursor)
{
    public virtual CandidateSort EffectiveSort => CandidateSort.BestRelevanceFirst;
}

public sealed record TextCandidateRequest(SearchMode Mode, string QueryText, int Limit,
    CandidateSort? Sort = null, string? Cursor = null) : CandidateRequest(Mode, Limit, Cursor)
{
    public override CandidateSort EffectiveSort => Sort ?? CandidateSort.BestRelevanceFirst;
}

public sealed record MoreLikeCandidateRequest(long SeedRootDocumentId, int Limit, string? Cursor = null)
    : CandidateRequest(SearchMode.MoreLike, Limit, Cursor);
