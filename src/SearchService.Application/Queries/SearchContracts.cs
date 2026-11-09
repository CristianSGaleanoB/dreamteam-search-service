namespace SearchService.Application.Queries;

public interface ISearchQueryApplication
{
    Task<SearchPage> SearchAsync(SearchQuery query, CancellationToken cancellationToken);

    Task<IReadOnlyList<string>> SuggestAsync(SearchSuggestionQuery query, CancellationToken cancellationToken);
}

public interface ITextEmbeddingProvider
{
    Task<IReadOnlyList<IReadOnlyList<float>>> EmbedAsync(
        IReadOnlyList<string> inputs,
        CancellationToken cancellationToken);
}

/// <summary>
/// Raised when the search engine is unreachable, times out or answers with an error status.
/// </summary>
public sealed class SearchEngineUnavailableException(string message, Exception innerException)
    : Exception(message, innerException);

public sealed record SearchQuery(
    string Query,
    SearchMode Mode,
    int Page,
    int PageSize,
    SearchOrdering Ordering,
    SearchFilters Filters,
    bool IncludeHighlights);

public sealed record SearchFilters(
    IReadOnlyList<string> Tags,
    string? Correspondent,
    string? DocumentType,
    DateTimeOffset? CreatedAfter,
    DateTimeOffset? CreatedBefore)
{
    public static SearchFilters Empty { get; } = new([], null, null, null, null);
}

public sealed record SearchSuggestionQuery(string Query, SearchSuggestionField Field, int Limit);

public sealed record SearchPage(
    Guid QueryId,
    int Page,
    int PageSize,
    int TotalHits,
    SearchOrdering Ordering,
    IReadOnlyList<SearchHit> Hits);

public sealed record SearchHit(
    string DocumentId,
    double Score,
    int Rank,
    IReadOnlyList<string> TitleHighlights,
    IReadOnlyList<string> ContentHighlights);

public enum SearchMode
{
    FullText,
    Phrase,
    Semantic,
    Hybrid,
}

public enum SearchOrdering
{
    Relevance,
    CreatedDescending,
}

public enum SearchSuggestionField
{
    Title,
    Tag,
    Correspondent,
}
