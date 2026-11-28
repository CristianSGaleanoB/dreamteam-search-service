using System.Text.Json;
using SearchService.Api.Contracts;
using SearchService.Application.Search;
using SearchService.Application.Search.Advanced;

namespace SearchService.Api;

// Only trusted server middleware may install this feature after service authentication.
public sealed record CandidateServiceCaller(string ServiceId, bool MaySearch, DateTimeOffset? Deadline = null, TimeZoneInfo? QueryZone = null);

/// <summary>The four query operations behind one authentication, deadline and error pipeline.</summary>
internal static class SearchEndpoints
{
    private const string CorrelationHeader = "X-Correlation-Id";
    private const int MaximumBodyBytes = 128 * 1024;

    private sealed record Wording(string Forbidden, string InvalidRequest, string Failed);

    // Candidate messages predate the other operations and stay as published.
    private static readonly Wording s_candidates = new("The service cannot search candidates.", "Invalid candidate request.",
        "Candidate search failed.");
    private static readonly Wording s_search = new("The service is not allowed to search.", "Invalid search request.", "Search failed.");

    internal static void MapSearchEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/v1/search/candidates", (Delegate)CandidatesAsync);
        routes.MapPost("/api/v1/search/highlights", (Delegate)HighlightsAsync);
        routes.MapPost("/api/v1/search/suggestions", (Delegate)SuggestionsAsync);
        routes.MapPost("/api/v1/search/suggestions/supporting-documents", (Delegate)SupportingDocumentsAsync);
    }

    private static Task<IResult> CandidatesAsync(HttpContext http) => HandleAsync(http, s_candidates, CandidateJson.ReadRequestShape,
        field => field switch
        {
            "mode" => ("INVALID_MODE", "Expected a canonical candidate mode."),
            "cursor" => ("INVALID_CURSOR", "Expected a nonempty cursor of at most 4096 characters."),
            "limit" => ("INVALID_NUMBER", "Expected an integer limit between 1 and 1000."),
            "seedRootDocumentId" => ("INVALID_NUMBER", "Expected a positive 64-bit seed identifier."),
            "queryText" => ("INVALID_QUERY", "Expected a queryText string."),
            _ => ("INVALID_QUERY", "Invalid candidate request. Check the JSON fields and types."),
        },
        async (request, context, temporal, cancellation) =>
        {
            var search = http.RequestServices.GetRequiredService<CandidateSearch>();
            return await search.SearchAsync(request, context, cancellation, temporal) switch
            {
                CandidateResult.Success success => CandidateJson.WritePage(success.Page),
                var failure => (CandidateResult.Failure)failure,
            };
        });

    private static Task<IResult> HighlightsAsync(HttpContext http) => HandleAsync(http, s_search, CandidateJson.ReadHighlightRequest,
        field => field switch
        {
            "mode" => ("INVALID_MODE", "Expected a textual highlight mode."),
            "rootDocumentId" => ("INVALID_NUMBER", "Expected positive 64-bit root identifiers."),
            _ => ("INVALID_QUERY", "Invalid highlight request. Check the JSON fields and types."),
        },
        async (request, context, temporal, cancellation) =>
        {
            var search = http.RequestServices.GetRequiredService<HighlightSearch>();
            var outcome = await search.HighlightAsync(request, context, cancellation, temporal);
            return outcome.Value is { } hits ? CandidateJson.WriteHighlights(hits) : outcome.Failure!;
        });

    private static Task<IResult> SuggestionsAsync(HttpContext http) => HandleAsync(http, s_search, CandidateJson.ReadSuggestRequest,
        SuggestionShapeError,
        async (request, context, _, cancellation) =>
        {
            var search = http.RequestServices.GetRequiredService<SuggestionSearch>();
            var outcome = await search.SuggestAsync(request, context, cancellation);
            return outcome.Value is { } page ? CandidateJson.WriteSuggestions(page) : outcome.Failure!;
        });

    private static Task<IResult> SupportingDocumentsAsync(HttpContext http) => HandleAsync(http, s_search, CandidateJson.ReadSupportRequest,
        SuggestionShapeError,
        async (request, context, _, cancellation) =>
        {
            var search = http.RequestServices.GetRequiredService<SuggestionSearch>();
            var outcome = await search.SupportingDocumentsAsync(request, context, cancellation);
            return outcome.Value is { } page ? CandidateJson.WriteSupportingDocuments(page) : outcome.Failure!;
        });

    // The suggestion operations declare only INVALID_QUERY and INVALID_CURSOR for bad requests.
    private static (string, string) SuggestionShapeError(string? field) => field is "sessionToken" or "termToken" or "cursor"
        ? ("INVALID_CURSOR", "Invalid suggestion token.")
        : ("INVALID_QUERY", "Invalid suggestion request. Check the JSON fields and types.");

    private static async Task<IResult> HandleAsync<TRequest>(HttpContext http, Wording wording, Func<ReadOnlyMemory<byte>, TRequest> read,
        Func<string?, (string Code, string Message)> shapeError,
        Func<TRequest, CandidateExecutionContext, TemporalContext?, CancellationToken, Task<SearchOutcome<byte[]>>> execute)
    {
        var header = http.Request.Headers[CorrelationHeader];
        Guid correlation = default;
        bool validCorrelation = header.Count == 1 && Guid.TryParseExact(header[0], "D", out correlation);
        if (!validCorrelation) { correlation = Guid.NewGuid(); }
        http.Response.Headers[CorrelationHeader] = correlation.ToString("D");
        http.Response.Headers.CacheControl = "no-store";

        var caller = http.Features.Get<CandidateServiceCaller>();
        if (string.IsNullOrWhiteSpace(caller?.ServiceId))
        {
            return Error(correlation, 401, "UNAUTHENTICATED_SERVICE", "Service authentication is required.");
        }
        if (!caller.MaySearch) { return Error(correlation, 403, "FORBIDDEN_SERVICE", wording.Forbidden); }
        if (!validCorrelation) { return Error(correlation, 400, "INVALID_QUERY", "Expected one UUID in X-Correlation-Id."); }
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        if (caller.Deadline is { } deadline)
        {
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) { return Error(correlation, 504, "TIMEOUT", "Search exceeded its deadline.", true); }
            if (remaining.TotalMilliseconds <= uint.MaxValue - 1) { budget.CancelAfter(remaining); }
        }
        var cancellation = budget.Token;
        try
        {
            TRequest request;
            try
            {
                if (!http.Request.HasJsonContentType())
                {
                    return Error(correlation, 400, "INVALID_QUERY", "Expected an application/json request.");
                }
                request = read(await ReadBodyAsync(http.Request, cancellation));
            }
            catch (JsonException error)
            {
                var (code, message) = shapeError(error.Path);
                return Error(correlation, 400, code, message);
            }
            var context = new CandidateExecutionContext(caller.ServiceId, correlation, caller.Deadline);
            var temporal = caller.QueryZone is null ? null : new TemporalContext(DateTimeOffset.UtcNow, caller.QueryZone);
            var outcome = await execute(request, context, temporal, cancellation);
            return outcome.Value is { } body ? Results.Bytes(body, "application/json") : FailureResult(outcome.Failure!, wording, correlation);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !http.RequestAborted.IsCancellationRequested)
        {
            return Error(correlation, 504, "TIMEOUT", "Search exceeded its deadline.", true);
        }
        catch (BadHttpRequestException)
        {
            http.RequestAborted.ThrowIfCancellationRequested();
            return Error(correlation, 400, "INVALID_QUERY", "Invalid request body.");
        }
        catch (Exception) when (!http.RequestAborted.IsCancellationRequested)
        {
            return Error(correlation, 500, "INTERNAL_ERROR", wording.Failed);
        }
    }

    private static IResult Error(Guid correlationId, int status, string code, string message, bool retryable = false) =>
        Results.Json(new { code, message, retryable, correlationId }, statusCode: status);

    private static IResult FailureResult(CandidateResult.Failure failure, Wording wording, Guid correlation) => failure.Kind switch
    {
        CandidateFailure.QueryValidation => ValidationError(failure.QueryIssues, correlation),
        CandidateFailure.InvalidRequest when failure.Issues is [{ Field: "queryText" }, ..] =>
            Error(correlation, 400, "QUERY_TOO_LONG", "Query text exceeds 4096 characters."),
        CandidateFailure.InvalidRequest when failure.Issues is [{ Field: "cursor" }, ..] =>
            Error(correlation, 400, "INVALID_CURSOR", "Invalid search cursor."),
        CandidateFailure.InvalidRequest => Error(correlation, 400, "INVALID_QUERY", wording.InvalidRequest),
        CandidateFailure.InvalidContinuation => Error(correlation, 400, "INVALID_CURSOR", "Invalid search cursor."),
        CandidateFailure.ExpiredContinuation => Error(correlation, 410, "CURSOR_EXPIRED", "The search cursor has expired."),
        CandidateFailure.CapabilityUnavailable when failure.Issues is [var issue, ..] =>
            Error(correlation, 400, "INVALID_QUERY", issue.Field == "sort.field" ? "Unsupported candidate sort." : "Unsupported advanced expression."),
        CandidateFailure.CapabilityUnavailable => Error(correlation, 503, "SERVICE_UNAVAILABLE", "The requested search capability is unavailable."),
        CandidateFailure.DependencyUnavailable => Error(correlation, 503, "SERVICE_UNAVAILABLE", "Search is unavailable.", true),
        CandidateFailure.Overload => Error(correlation, 429, "OVERLOADED", "Search is overloaded.", true),
        CandidateFailure.DeadlineElapsed => Error(correlation, 504, "TIMEOUT", "Search exceeded its deadline.", true),
        _ => Error(correlation, 500, "INTERNAL_ERROR", wording.Failed),
    };

    private static async Task<ReadOnlyMemory<byte>> ReadBodyAsync(HttpRequest request, CancellationToken cancellation)
    {
        using var body = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await request.Body.ReadAsync(buffer, cancellation)) > 0)
        {
            if (body.Length + read > MaximumBodyBytes) { throw new JsonException(); }
            body.Write(buffer, 0, read);
        }
        return body.GetBuffer().AsMemory(0, (int)body.Length);
    }

    private static IResult ValidationError(IReadOnlyList<QueryIssue>? issues, Guid correlationId)
    {
        var details = (issues ?? []).Select(issue => new
        {
            field = issue.LogicalField ?? "queryText",
            message = issue.Kind switch
            {
                QueryIssueKind.InvalidNumber => "Invalid numeric expression.",
                QueryIssueKind.InvalidDate => "Invalid date expression.",
                QueryIssueKind.InvalidPattern => "Unsupported pattern for this field.",
                QueryIssueKind.InvalidRange => "Unsupported range for this field.",
                _ => "Query nesting exceeds the supported depth.",
            },
        }).ToArray();
        string code = issues?.FirstOrDefault()?.Kind switch
        {
            QueryIssueKind.InvalidNumber => "INVALID_NUMBER",
            QueryIssueKind.InvalidDate => "INVALID_DATE",
            _ => "INVALID_QUERY",
        };
        return Results.Json(new { code, message = "Invalid advanced query.", retryable = false, correlationId, details }, statusCode: 400);
    }
}
