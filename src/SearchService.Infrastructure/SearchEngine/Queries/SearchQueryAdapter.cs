using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SearchService.Application.Search;

[assembly: InternalsVisibleTo("SearchService.Api.Tests")]

namespace SearchService.Infrastructure.SearchEngine.Queries;

internal enum EngineQueryFailure
{
    InvalidTarget, RejectedQuery, UnsupportedTranslation, AccessDenied, TargetUnavailable,
    Overloaded, DependencyUnavailable, Timeout, IncompleteSearch, InvalidResponse, TransportFailure, ResponseTooLarge,
}

internal abstract record EngineQueryResult
{
    internal sealed record Success(IReadOnlyList<string> EngineIds, long Total, bool TotalIsExact,
        List<JsonElement> SortValues, string? PitId) : EngineQueryResult;
    /// <summary>A complete response whose shape the caller reads.</summary>
    internal sealed record Document(JsonElement Root, string? PitId) : EngineQueryResult;
    internal sealed record Failure(EngineQueryFailure Kind, string? PitId = null) : EngineQueryResult;
}

/// <param name="keepAliveSeconds">How long each read keeps its point in time open.</param>
internal sealed class SearchQueryAdapter(ISearchEngineTransport transport, Guid? correlationId = null,
    int keepAliveSeconds = SearchSnapshot.LifetimeSeconds)
{
    internal Task<EngineQueryResult> SearchAsync(string target, AdvancedTranslation translation, int size, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return translation is AdvancedTranslation.Translated translated
            ? SearchAsync(target, translated.Query, size, cancellation)
            : Task.FromResult<EngineQueryResult>(new EngineQueryResult.Failure(EngineQueryFailure.UnsupportedTranslation));
    }

    internal async Task<EngineQueryResult> SearchAsync(string target, JsonObject query, int size, CancellationToken cancellation, CandidateSort? sort = null)
    {
        cancellation.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(target) || target.Length > 255 || Encoding.UTF8.GetByteCount(target) > 255
            || target[0] is '.' or '-' or '_' || target.Any(c => !(char.IsLower(c) || char.IsAsciiDigit(c) || c is '-' or '_' or '.')))
        {
            return new EngineQueryResult.Failure(EngineQueryFailure.InvalidTarget);
        }
        if (size is < 1 or > 1000 || query.Count != 1)
        {
            return new EngineQueryResult.Failure(EngineQueryFailure.RejectedQuery);
        }

        if (sort is not null && !CandidateOrdering.IsSupported(sort))
        {
            return new EngineQueryResult.Failure(EngineQueryFailure.UnsupportedTranslation);
        }
        var body = new JsonObject { ["query"] = query.DeepClone(), ["size"] = size, ["_source"] = false };
        if (sort is not null) { body["sort"] = CandidateOrdering.Build(sort); }
        return await SendAsync($"{Uri.EscapeDataString(target)}/_search", body, root => ReadHits(root, size, false, null),
            false, cancellation);
    }

    internal static JsonObject Deleted() => new() { ["term"] = new JsonObject { ["search_deleted"] = true } };

    /// <param name="known">A total already established, so the engine need not count again.</param>
    internal Task<EngineQueryResult> SearchSnapshotAsync(string pit, JsonObject query, JsonArray sort, int size,
        JsonElement? after, (long Total, bool Exact)? known, CancellationToken cancellation)
    {
        var body = new JsonObject
        {
            ["query"] = new JsonObject { ["bool"] = new JsonObject { ["must"] = query, ["must_not"] = Deleted() } },
            ["size"] = size,
            ["_source"] = false,
            ["sort"] = sort,
            ["pit"] = Pit(pit),
        };
        if (after is { } last) { body["search_after"] = JsonNode.Parse(last.GetRawText()); }
        if (known is not null) { body["track_total_hits"] = false; }
        return SendAsync(SnapshotPath, body, root => ReadHits(root, size, true, known), true, cancellation);
    }

    internal Task<EngineQueryResult> AggregateSnapshotAsync(string pit, JsonObject query, JsonObject aggregations,
        CancellationToken cancellation)
    {
        var body = new JsonObject
        {
            ["query"] = query,
            ["size"] = 0,
            ["track_total_hits"] = false,
            ["aggs"] = aggregations,
            ["pit"] = Pit(pit),
        };
        return SendAsync(SnapshotPath, body, Raw, true, cancellation);
    }

    internal Task<EngineQueryResult> SearchDocumentsAsync(string alias, JsonObject body, CancellationToken cancellation) =>
        SendAsync($"{Uri.EscapeDataString(alias)}/_search?allow_partial_search_results=false", body, Raw, false, cancellation);

    private const string SnapshotPath = "_search?allow_partial_search_results=false";

    private JsonObject Pit(string id) => new() { ["id"] = id, ["keep_alive"] = SearchSnapshot.KeepAlive(keepAliveSeconds) };

    private static EngineQueryResult Raw(JsonElement root) => new EngineQueryResult.Document(root.Clone(),
        root.TryGetProperty("pit_id", out var pit) ? pit.GetString() : null);

    private async Task<EngineQueryResult> SendAsync(string path, JsonObject body, Func<JsonElement, EngineQueryResult> read,
        bool snapshot, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        if (correlationId is { } id)
        {
            request.Headers.TryAddWithoutValidation("X-Correlation-Id", id.ToString("D"));
        }
        HttpResponseMessage response;
        try
        {
            response = await transport.SendAsync(request, cancellation);
        }
        catch (Exception error) when (error is TimeoutException or SearchEngineConnectionException or InvalidOperationException)
        {
            cancellation.ThrowIfCancellationRequested();
            return new EngineQueryResult.Failure(error switch
            {
                TimeoutException => EngineQueryFailure.Timeout,
                SearchEngineConnectionException => EngineQueryFailure.DependencyUnavailable,
                SearchEngineResponseLimitException => EngineQueryFailure.ResponseTooLarge,
                _ => EngineQueryFailure.TransportFailure,
            });
        }
        catch (OperationCanceledException error) when (!cancellation.IsCancellationRequested)
        {
            return new EngineQueryResult.Failure(error.InnerException is TimeoutException
                ? EngineQueryFailure.Timeout : EngineQueryFailure.TransportFailure);
        }

        using (response)
        {
            cancellation.ThrowIfCancellationRequested();
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return new EngineQueryResult.Failure(response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => EngineQueryFailure.AccessDenied,
                    HttpStatusCode.NotFound => EngineQueryFailure.TargetUnavailable,
                    HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => EngineQueryFailure.Timeout,
                    HttpStatusCode.TooManyRequests => EngineQueryFailure.Overloaded,
                    HttpStatusCode.PartialContent => EngineQueryFailure.IncompleteSearch,
                    HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity => EngineQueryFailure.RejectedQuery,
                    >= HttpStatusCode.InternalServerError => EngineQueryFailure.DependencyUnavailable,
                    _ => EngineQueryFailure.InvalidResponse,
                });
            }
            try
            {
                var stream = await response.Content.ReadAsStreamAsync(cancellation);
                using var document = await JsonDocument.ParseAsync(stream,
                    new JsonDocumentOptions { AllowDuplicateProperties = false }, cancellation);
                var result = Incomplete(document.RootElement) ?? read(document.RootElement);
                if (snapshot && result is EngineQueryResult.Failure failure
                    && document.RootElement.TryGetProperty("pit_id", out var rotated) && rotated.ValueKind == JsonValueKind.String)
                {
                    result = failure with { PitId = rotated.GetString() };
                }
                cancellation.ThrowIfCancellationRequested();
                return result;
            }
            catch (Exception error) when (error is IOException or HttpRequestException or TimeoutException or OperationCanceledException)
            {
                cancellation.ThrowIfCancellationRequested();
                return new EngineQueryResult.Failure(error switch
                {
                    TimeoutException or OperationCanceledException { InnerException: TimeoutException } => EngineQueryFailure.Timeout,
                    OperationCanceledException => EngineQueryFailure.TransportFailure,
                    _ => EngineQueryFailure.DependencyUnavailable,
                });
            }
            catch (Exception error) when (error is JsonException or (InvalidOperationException and not ObjectDisposedException) or KeyNotFoundException or FormatException)
            {
                cancellation.ThrowIfCancellationRequested();
                return new EngineQueryResult.Failure(EngineQueryFailure.InvalidResponse);
            }
        }
    }

    private static EngineQueryResult.Failure? Incomplete(JsonElement root)
    {
        if (root.TryGetProperty("error", out _))
        {
            return new EngineQueryResult.Failure(EngineQueryFailure.InvalidResponse);
        }
        if (root.GetProperty("timed_out").GetBoolean())
        {
            return new EngineQueryResult.Failure(EngineQueryFailure.Timeout);
        }
        var shards = root.GetProperty("_shards");
        int total = shards.GetProperty("total").GetInt32();
        int successful = shards.GetProperty("successful").GetInt32();
        int failed = shards.GetProperty("failed").GetInt32();
        int skipped = shards.TryGetProperty("skipped", out var count) ? count.GetInt32() : 0;
        if (total < 0 || successful < 0 || failed < 0 || successful > total || skipped < 0 || skipped > successful)
        {
            return new EngineQueryResult.Failure(EngineQueryFailure.InvalidResponse);
        }
        if (total == 0 || successful != total || failed != 0
            || shards.TryGetProperty("failures", out var failures) && failures.GetArrayLength() > 0
            || root.TryGetProperty("terminated_early", out var early) && early.GetBoolean())
        {
            return new EngineQueryResult.Failure(EngineQueryFailure.IncompleteSearch);
        }
        return null;
    }

    private static EngineQueryResult ReadHits(JsonElement root, int size, bool snapshot, (long Total, bool Exact)? known)
    {
        var hitContainer = root.GetProperty("hits");
        long totalHitsValue = known?.Total ?? hitContainer.GetProperty("total").GetProperty("value").GetInt64();
        string? relation = known is null ? hitContainer.GetProperty("total").GetProperty("relation").GetString()
            : known.Value.Exact ? "eq" : "gte";
        if (totalHitsValue < 0 || relation is not ("eq" or "gte"))
        {
            return new EngineQueryResult.Failure(EngineQueryFailure.InvalidResponse);
        }
        var hits = hitContainer.GetProperty("hits");
        if (hits.GetArrayLength() > size)
        {
            return new EngineQueryResult.Failure(EngineQueryFailure.InvalidResponse);
        }
        var ids = new List<string>(hits.GetArrayLength());
        var tuples = new List<JsonElement>();
        foreach (var hit in hits.EnumerateArray())
        {
            string? id = hit.GetProperty("_id").GetString();
            if (string.IsNullOrEmpty(id))
            {
                return new EngineQueryResult.Failure(EngineQueryFailure.InvalidResponse);
            }
            ids.Add(id);
            if (snapshot) { tuples.Add(hit.GetProperty("sort").Clone()); }
        }
        if (relation == "eq" && totalHitsValue < ids.Count)
        {
            return new EngineQueryResult.Failure(EngineQueryFailure.InvalidResponse);
        }
        return new EngineQueryResult.Success(ids.AsReadOnly(), totalHitsValue, relation == "eq", tuples,
            root.TryGetProperty("pit_id", out var pit) ? pit.GetString() : null);
    }
}
