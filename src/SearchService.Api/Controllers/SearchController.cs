using Microsoft.AspNetCore.Mvc;
using SearchService.Application.Queries;

namespace SearchService.Api.Controllers;

[ApiController]
public sealed class SearchController(ISearchQueryApplication searchApplication) : ControllerBase
{
    private const int MaxQueryLength = 500;
    private const int MaxSuggestionPrefixLength = 100;
    private const int MaxFilterLength = 100;

    // Default Elasticsearch index.max_result_window: from + size may not exceed it.
    private const int MaxResultWindow = 10_000;

    [HttpGet("/search")]
    public async Task<ActionResult<SearchHttpResponse>> SearchAsync([FromQuery] SearchHttpRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Query) || request.Query.Length > MaxQueryLength)
        {
            return InvalidRequest($"Parameter q is required and must not exceed {MaxQueryLength} characters.");
        }

        if (!SearchModeParser.TryParse(request.Mode, out var mode))
        {
            return InvalidRequest("Parameter mode must be one of: fulltext, phrase, semantic, hybrid.");
        }

        if (!SearchOrderingParser.TryParse(request.Ordering, out var ordering))
        {
            return InvalidRequest("Parameter ordering must be one of: relevance, createdDescending.");
        }

        if (request.Page < 1 || request.PageSize is < 1 or > 100)
        {
            return InvalidRequest("Parameter page must be at least 1 and pageSize must be between 1 and 100.");
        }

        if ((long)request.Page * request.PageSize > MaxResultWindow)
        {
            return InvalidRequest($"Parameters page and pageSize must not address results beyond position {MaxResultWindow}.");
        }

        if (request.Tags.Any(tag => tag.Length > MaxFilterLength)
            || request.Correspondent?.Length > MaxFilterLength
            || request.DocumentType?.Length > MaxFilterLength)
        {
            return InvalidRequest($"Filters tag, correspondent and documentType must not exceed {MaxFilterLength} characters.");
        }

        if (request.CreatedAfter > request.CreatedBefore)
        {
            return InvalidRequest("Parameter createdAfter must not be later than createdBefore.");
        }

        var query = new SearchQuery(
            request.Query,
            mode,
            request.Page,
            request.PageSize,
            ordering,
            new SearchFilters(request.Tags, request.Correspondent, request.DocumentType, request.CreatedAfter, request.CreatedBefore),
            request.IncludeHighlights);

        try
        {
            var result = await searchApplication.SearchAsync(query, cancellationToken);
            return Ok(SearchHttpResponse.From(result));
        }
        catch (NotSupportedException exception)
        {
            return StatusCode(StatusCodes.Status501NotImplemented, new ProblemBody("not_implemented", exception.Message));
        }
        catch (EmbeddingProviderUnavailableException exception)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new ProblemBody("embedding_provider_unavailable", exception.Message));
        }
        catch (SearchEngineUnavailableException exception)
        {
            return SearchEngineUnavailable(exception);
        }
    }

    [HttpGet("/suggest")]
    public async Task<ActionResult<SuggestionResponse>> SuggestAsync([FromQuery] SuggestHttpRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Query) || request.Query.Length > MaxSuggestionPrefixLength)
        {
            return InvalidRequest($"Parameter q is required and must not exceed {MaxSuggestionPrefixLength} characters.");
        }

        if (!SearchSuggestionFieldParser.TryParse(request.Field, out var field))
        {
            return InvalidRequest("Parameter field must be one of: title, tag, correspondent.");
        }

        if (request.Limit is < 1 or > 20)
        {
            return InvalidRequest("Parameter limit must be between 1 and 20.");
        }

        try
        {
            var suggestions = await searchApplication.SuggestAsync(new SearchSuggestionQuery(request.Query, field, request.Limit), cancellationToken);
            return Ok(new SuggestionResponse(suggestions));
        }
        catch (SearchEngineUnavailableException exception)
        {
            return SearchEngineUnavailable(exception);
        }
    }

    public sealed class SearchHttpRequest
    {
        [FromQuery(Name = "q")]
        public string? Query { get; init; }

        public string? Mode { get; init; } = "fulltext";

        public int Page { get; init; } = 1;

        public int PageSize { get; init; } = 20;

        public string? Ordering { get; init; }

        [FromQuery(Name = "tag")]
        public string[] Tags { get; init; } = [];

        public string? Correspondent { get; init; }

        public string? DocumentType { get; init; }

        public DateTimeOffset? CreatedAfter { get; init; }

        public DateTimeOffset? CreatedBefore { get; init; }

        [FromQuery(Name = "highlight")]
        public bool IncludeHighlights { get; init; }
    }

    public sealed class SuggestHttpRequest
    {
        [FromQuery(Name = "q")]
        public string? Query { get; init; }

        public string? Field { get; init; }

        public int Limit { get; init; } = 10;
    }

    public sealed record ProblemBody(string Code, string Message);

    public sealed record SuggestionResponse(IReadOnlyList<string> Items);

    public sealed record SearchHttpResponse(
        Guid QueryId,
        int Page,
        int PageSize,
        int TotalHits,
        string Ordering,
        IReadOnlyList<SearchHttpHit> Hits)
    {
        public static SearchHttpResponse From(SearchPage page) => new(
            page.QueryId,
            page.Page,
            page.PageSize,
            page.TotalHits,
            FormatOrdering(page.Ordering),
            page.Hits.Select(SearchHttpHit.From).ToArray());

        private static string FormatOrdering(SearchOrdering ordering) => ordering switch
        {
            SearchOrdering.Relevance => "relevance",
            SearchOrdering.CreatedDescending => "createdDescending",
            _ => throw new ArgumentOutOfRangeException(nameof(ordering)),
        };
    }

    public sealed record SearchHttpHit(
        string DocumentId,
        double Score,
        int Rank,
        SearchHttpHighlights Highlights)
    {
        public static SearchHttpHit From(SearchHit hit) => new(
            hit.DocumentId,
            hit.Score,
            hit.Rank,
            new SearchHttpHighlights(hit.TitleHighlights, hit.ContentHighlights));
    }

    public sealed record SearchHttpHighlights(
        IReadOnlyList<string> Title,
        IReadOnlyList<string> Content);

    private static class SearchModeParser
    {
        public static bool TryParse(string? value, out SearchMode mode) => value?.ToLowerInvariant() switch
        {
            "fulltext" => Assign(SearchMode.FullText, out mode),
            "phrase" => Assign(SearchMode.Phrase, out mode),
            "semantic" => Assign(SearchMode.Semantic, out mode),
            "hybrid" => Assign(SearchMode.Hybrid, out mode),
            _ => Assign(default, out mode, false),
        };
    }

    private static class SearchSuggestionFieldParser
    {
        public static bool TryParse(string? value, out SearchSuggestionField field) => value?.ToLowerInvariant() switch
        {
            "title" => Assign(SearchSuggestionField.Title, out field),
            "tag" => Assign(SearchSuggestionField.Tag, out field),
            "correspondent" => Assign(SearchSuggestionField.Correspondent, out field),
            _ => Assign(default, out field, false),
        };
    }

    private static class SearchOrderingParser
    {
        public static bool TryParse(string? value, out SearchOrdering ordering) => value?.ToLowerInvariant() switch
        {
            null or "" or "relevance" => Assign(SearchOrdering.Relevance, out ordering),
            "createddescending" => Assign(SearchOrdering.CreatedDescending, out ordering),
            _ => Assign(default, out ordering, false),
        };
    }

    private ObjectResult SearchEngineUnavailable(SearchEngineUnavailableException exception) =>
        StatusCode(StatusCodes.Status503ServiceUnavailable, new ProblemBody("search_engine_unavailable", exception.Message));

    private BadRequestObjectResult InvalidRequest(string message) => BadRequest(new ProblemBody("invalid_request", message));

    private static bool Assign<T>(T value, out T destination, bool success = true)
        where T : struct
    {
        destination = value;
        return success;
    }
}
