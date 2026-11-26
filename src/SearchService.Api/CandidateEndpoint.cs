using System.Text.Json;
using SearchService.Api.Contracts;
using SearchService.Application.Search;
using SearchService.Application.Search.Advanced;

namespace SearchService.Api;

// Only trusted server middleware may install this feature after service authentication.
public sealed record CandidateServiceCaller(string ServiceId, bool MaySearch, DateTimeOffset? Deadline = null, TimeZoneInfo? QueryZone = null);

internal static class CandidateEndpoint
{
    private const string CorrelationHeader = "X-Correlation-Id";
    private const int MaximumBodyBytes = 128 * 1024;

    internal static async Task<IResult> HandleAsync(HttpContext http)
    {
        var header = http.Request.Headers[CorrelationHeader];
        Guid correlation = default;
        bool validCorrelation = header.Count == 1 && Guid.TryParseExact(header[0], "D", out correlation);
        if (!validCorrelation) { correlation = Guid.NewGuid(); }
        http.Response.Headers[CorrelationHeader] = correlation.ToString("D");
        http.Response.Headers.CacheControl = "no-store";

        IResult Error(int status, string code, string message, bool retryable = false) =>
            Results.Json(new { code, message, retryable, correlationId = correlation }, statusCode: status);

        var caller = http.Features.Get<CandidateServiceCaller>();
        if (string.IsNullOrWhiteSpace(caller?.ServiceId))
        {
            return Error(401, "UNAUTHENTICATED_SERVICE", "Service authentication is required.");
        }
        if (!caller.MaySearch) { return Error(403, "FORBIDDEN_SERVICE", "The service cannot search candidates."); }
        if (!validCorrelation) { return Error(400, "INVALID_QUERY", "Expected one UUID in X-Correlation-Id."); }
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        if (caller.Deadline is { } deadline)
        {
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) { return Error(504, "TIMEOUT", "Search exceeded its deadline.", true); }
            if (remaining.TotalMilliseconds <= uint.MaxValue - 1) { budget.CancelAfter(remaining); }
        }
        var cancellation = budget.Token;
        try
        {
            CandidateRequest request;
            try
            {
                if (!http.Request.HasJsonContentType())
                {
                    return Error(400, "INVALID_QUERY", "Expected an application/json request.");
                }
                request = CandidateJson.ReadRequestShape(await ReadBodyAsync(http.Request, cancellation));
            }
            catch (JsonException error)
            {
                var (code, message) = error.Path switch
                {
                    "mode" => ("INVALID_MODE", "Expected a canonical candidate mode."),
                    "cursor" => ("INVALID_CURSOR", "Expected a nonempty cursor of at most 4096 characters."),
                    "limit" => ("INVALID_NUMBER", "Expected an integer limit between 1 and 1000."),
                    "seedRootDocumentId" => ("INVALID_NUMBER", "Expected a positive 64-bit seed identifier."),
                    "queryText" => ("INVALID_QUERY", "Expected a queryText string."),
                    _ => ("INVALID_QUERY", "Invalid candidate request. Check the JSON fields and types."),
                };
                return Error(400, code, message);
            }
            var context = new CandidateExecutionContext(caller.ServiceId, correlation, caller.Deadline);
            var temporal = caller.QueryZone is null ? null : new TemporalContext(DateTimeOffset.UtcNow, caller.QueryZone);
            var search = http.RequestServices.GetRequiredService<CandidateSearch>();
            var result = await search.SearchAsync(request, context, cancellation, temporal);
            if (result is CandidateResult.Success success)
            {
                return Results.Bytes(CandidateJson.WritePage(success.Page), "application/json");
            }
            var failure = (CandidateResult.Failure)result;
            return failure.Kind switch
            {
                CandidateFailure.QueryValidation => ValidationError(failure.QueryIssues, correlation),
                CandidateFailure.InvalidRequest when failure.Issues is [{ Field: "queryText" }, ..] =>
                    Error(400, "QUERY_TOO_LONG", "Query text exceeds 4096 characters."),
                CandidateFailure.InvalidRequest when failure.Issues is [{ Field: "cursor" }, ..] =>
                    Error(400, "INVALID_CURSOR", "Invalid search cursor."),
                CandidateFailure.InvalidRequest => Error(400, "INVALID_QUERY", "Invalid candidate request."),
                CandidateFailure.InvalidContinuation => Error(400, "INVALID_CURSOR", "Invalid search cursor."),
                CandidateFailure.ExpiredContinuation => Error(410, "CURSOR_EXPIRED", "The search cursor has expired."),
                CandidateFailure.CapabilityUnavailable when failure.Issues is [var issue, ..] =>
                    Error(400, "INVALID_QUERY", issue.Field == "sort.field" ? "Unsupported candidate sort." : "Unsupported advanced expression."),
                CandidateFailure.CapabilityUnavailable => Error(503, "SERVICE_UNAVAILABLE", "The requested search capability is unavailable."),
                CandidateFailure.DependencyUnavailable => Error(503, "SERVICE_UNAVAILABLE", "Search is unavailable.", true),
                CandidateFailure.Overload => Error(429, "OVERLOADED", "Search is overloaded.", true),
                CandidateFailure.DeadlineElapsed => Error(504, "TIMEOUT", "Search exceeded its deadline.", true),
                _ => Error(500, "INTERNAL_ERROR", "Candidate search failed."),
            };
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !http.RequestAborted.IsCancellationRequested)
        {
            return Error(504, "TIMEOUT", "Search exceeded its deadline.", true);
        }
        catch (BadHttpRequestException)
        {
            http.RequestAborted.ThrowIfCancellationRequested();
            return Error(400, "INVALID_QUERY", "Invalid request body.");
        }
        catch (Exception) when (!http.RequestAborted.IsCancellationRequested)
        {
            return Error(500, "INTERNAL_ERROR", "Candidate search failed.");
        }
    }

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
