namespace SearchService.Behavior.Guide;

public sealed class SearchBehaviorGuideTests
{
    [Fact]
    public async Task Full_text_query_returns_ranked_candidates_with_highlights()
    {
        var search = SearchTestHarness.Create();

        var response = await search.QueryAsync(new SearchQuery("expense report", SearchMode.FullText, Page: 1, PageSize: 25, SearchOrdering.Relevance));

        Assert.Equal(["42", "84"], response.Hits.Select(hit => hit.DocumentId));
        Assert.Equal([1, 2], response.Hits.Select(hit => hit.Rank));
        Assert.True(response.Hits[0].Score > response.Hits[1].Score);
        Assert.All(response.Hits, hit => Assert.NotEmpty(hit.ContentHighlights));
    }

    [Fact]
    public async Task Phrase_query_can_return_an_empty_candidate_page()
    {
        var search = SearchTestHarness.Create();

        var response = await search.QueryAsync(new SearchQuery("missing phrase", SearchMode.Phrase, Page: 1, PageSize: 25, SearchOrdering.Relevance));

        Assert.Equal(0, response.TotalHits);
        Assert.Empty(response.Hits);
    }
}

internal static class SearchTestHarness
{
    public static ISearchQueryApplication Create() => throw new NotImplementedException(
        "Intentional RED guide: wire this harness to the Search application boundary when query execution exists.");
}

internal interface ISearchQueryApplication
{
    Task<SearchPage> QueryAsync(SearchQuery query);
}

internal sealed record SearchQuery(string Query, SearchMode Mode, int Page, int PageSize, SearchOrdering Ordering);

internal sealed record SearchPage(int TotalHits, IReadOnlyList<SearchHit> Hits);

internal sealed record SearchHit(string DocumentId, double Score, int Rank, IReadOnlyList<string> TitleHighlights, IReadOnlyList<string> ContentHighlights);

internal enum SearchMode
{
    FullText,
    Phrase,
}

internal enum SearchOrdering
{
    Relevance,
    CreatedDescending,
}
