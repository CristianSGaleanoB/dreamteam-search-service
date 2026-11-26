using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using SearchService.Application.Abstractions;
using SearchService.Application.Indexing;
using SearchService.Application.Search;
using SearchService.Application.Search.Advanced;
using SearchService.Infrastructure.SearchIndex;

namespace SearchService.Infrastructure.SearchEngine.Queries;

internal sealed class CandidateQueryExecutor(ISearchEngineTransport transport, string? readAlias, string writeAlias,
    SearchProvider provider, CandidateCursor cursor, string? searchLanguage = null)
    : ICandidateQueryExecutor, ICandidateContinuation
{
    public CandidateFailure? ReadContinuation(CandidateRequest request, ref CandidateExecutionContext context)
    {
        if (request is not TextCandidateRequest text) { return CandidateFailure.InvalidContinuation; }
        var failure = cursor.Read(text, context.TrustedCallerId, out var position);
        if (failure.HasValue) { return failure; }
        try
        {
            context = context with
            {
                Position = position,
                Temporal = position!.Reference is { } instant && position.Zone is { } zone
                    ? new TemporalContext(instant, TimeZoneInfo.FindSystemTimeZoneById(zone)) : null,
            };
        }
        catch (Exception error) when (error is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return CandidateFailure.CapabilityUnavailable;
        }
        return null;
    }

    public Task<CandidateResult> ExecuteAsync(TextCandidateRequest request, SimpleQuery query,
        CandidateExecutionContext context, CancellationToken cancellationToken) =>
        ExecuteAsync(request, SimpleQueryTranslation.Translate(query), context, cancellationToken);

    public Task<CandidateResult> ExecuteAsync(TextCandidateRequest request, AdvancedQuery query,
        CandidateExecutionContext context, CancellationToken cancellationToken)
    {
        var translated = AdvancedQueryTranslation.Translate(query, cancellationToken, searchLanguage);
        return translated is AdvancedTranslation.Translated supported
            ? ExecuteAsync(request, supported.Query, context, cancellationToken, supported.RequiresEpochMicrosecondFields,
                supported.RequiresPatternStems ? query : null)
            : Task.FromResult<CandidateResult>(new CandidateResult.Failure(CandidateFailure.CapabilityUnavailable,
                [new("queryText", "This advanced expression is not supported.")]));
    }

    private async Task<CandidateResult> ExecuteAsync(TextCandidateRequest request, JsonObject query,
        CandidateExecutionContext context, CancellationToken cancellationToken, bool requiresEpochMicrosecondFields = false,
        AdvancedQuery? patternQuery = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!CandidateOrdering.IsSupported(request.EffectiveSort))
        {
            return new CandidateResult.Failure(CandidateFailure.CapabilityUnavailable,
                [new("sort.field", "This sort field is not supported by the current index.")]);
        }
        if (context.Deadline is { } deadline && deadline <= DateTimeOffset.UtcNow)
        {
            return new CandidateResult.Failure(CandidateFailure.DeadlineElapsed);
        }
        if (string.IsNullOrEmpty(readAlias) || readAlias == writeAlias || readAlias.Length > 255
            || readAlias[0] is '.' or '-' or '_'
            || readAlias.Any(c => !(char.IsLower(c) || char.IsAsciiDigit(c) || c is '-' or '_' or '.')))
        {
            return new CandidateResult.Failure(CandidateFailure.DependencyUnavailable);
        }

        using var deadlineSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (context.Deadline is { } limit)
        {
            var remaining = limit - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                return new CandidateResult.Failure(CandidateFailure.DeadlineElapsed);
            }
            if (remaining.TotalMilliseconds <= uint.MaxValue - 1)
            {
                deadlineSource.CancelAfter(remaining);
            }
        }
        var snapshots = new SearchSnapshot(transport, provider, context.CorrelationId);
        var position = context.Position as SnapshotPosition;
        string? pit = position?.Pit;
        try
        {
            if (pit is null)
            {
                if (!await IsFilteredReadAliasAsync(context.CorrelationId, deadlineSource.Token))
                {
                    return new CandidateResult.Failure(CandidateFailure.DependencyUnavailable);
                }
                if (requiresEpochMicrosecondFields || request.EffectiveSort.Field is SortField.Added or SortField.Modified)
                {
                    bool? compatible = await HasTimestampSortMappingAsync(context.CorrelationId, deadlineSource.Token);
                    if (compatible is false) { return new CandidateResult.Failure(CandidateFailure.CapabilityUnavailable); }
                    if (compatible is null) { return new CandidateResult.Failure(CandidateFailure.DependencyUnavailable); }
                }
            }
            if (patternQuery is not null)
            {
                var inputs = AdvancedQueryTranslation.PatternStemInputs(patternQuery, searchLanguage);
                if (inputs.Count > AdvancedQueryTranslation.MaximumPatternStemInputs)
                {
                    return new CandidateResult.Failure(CandidateFailure.CapabilityUnavailable);
                }
                var stems = await ReadPatternStemsAsync(inputs, context.CorrelationId, deadlineSource.Token);
                if (AdvancedQueryTranslation.Translate(patternQuery, cancellationToken, searchLanguage, stems)
                    is not AdvancedTranslation.Translated normalized)
                {
                    return new CandidateResult.Failure(CandidateFailure.CapabilityUnavailable);
                }
                query = normalized.Query;
            }
            if (pit is null) { pit = await snapshots.OpenAsync(readAlias, deadlineSource.Token); }
            var expiry = DateTimeOffset.UtcNow.AddSeconds(SearchSnapshot.LifetimeSeconds).ToUnixTimeSeconds();
            var result = await new SearchQueryAdapter(transport, context.CorrelationId).SearchSnapshotAsync(pit, query, request.EffectiveSort,
                request.Limit + 1, position, deadlineSource.Token);
            if (result is EngineQueryResult.Failure failure)
            {
                if (SearchSnapshot.IsLiteralId(failure.PitId)) { pit = failure.PitId; }
                return new CandidateResult.Failure(failure.Kind switch
                {
                    EngineQueryFailure.Timeout => CandidateFailure.DeadlineElapsed,
                    EngineQueryFailure.Overloaded => CandidateFailure.Overload,
                    EngineQueryFailure.TargetUnavailable when position is not null => CandidateFailure.ExpiredContinuation,
                    EngineQueryFailure.DependencyUnavailable or EngineQueryFailure.TargetUnavailable => CandidateFailure.DependencyUnavailable,
                    _ => CandidateFailure.InternalFailure,
                });
            }
            var window = (EngineQueryResult.Success)result;
            if (window.PitId is not null && !SearchSnapshot.IsLiteralId(window.PitId)) { return new CandidateResult.Failure(CandidateFailure.InternalFailure); }
            pit = window.PitId ?? pit;
            var page = BuildPage(window, position, pit, request, context, expiry);
            deadlineSource.Token.ThrowIfCancellationRequested();
            if (page is CandidateResult.Success { Page.HasMore: true }) { pit = null; }
            return page;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new CandidateResult.Failure(CandidateFailure.DeadlineElapsed);
        }
        catch (TimeoutException) { return new CandidateResult.Failure(CandidateFailure.DeadlineElapsed); }
        catch (HttpRequestException error) when ((int?)error.StatusCode == 429) { return new CandidateResult.Failure(CandidateFailure.Overload); }
        catch (Exception error) when (error is SearchEngineConnectionException or FormatException or KeyNotFoundException or HttpRequestException or IOException or JsonException or InvalidOperationException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new CandidateResult.Failure(CandidateFailure.DependencyUnavailable);
        }
        finally
        {
            if (pit is not null) { await snapshots.CloseAsync(pit); }
        }
    }

    private CandidateResult BuildPage(EngineQueryResult.Success window, SnapshotPosition? position, string pit,
        TextCandidateRequest request, CandidateExecutionContext context, long expiry)
    {
        var invalid = new CandidateResult.Failure(CandidateFailure.InternalFailure);
        long rank = position?.Rank ?? 0;
        int count = window.EngineIds.Count;
        bool more = count > request.Limit;
        if (string.IsNullOrWhiteSpace(pit) || rank > long.MaxValue - count || position is not null && count == 0) { return invalid; }
        long observed = rank + count;
        if (window.TotalIsExact && observed > window.Total || !more && observed < window.Total) { return invalid; }

        var hits = new List<CandidateHit>();
        var seen = new HashSet<long>();
        JsonElement? previous = position?.After;
        for (int i = 0; i < count; i++)
        {
            string id = window.EngineIds[i];
            var tuple = window.SortValues[i];
            if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out long rootId)
                || rootId <= 0 || id != rootId.ToString(CultureInfo.InvariantCulture) || !seen.Add(rootId)
                || !ValidTuple(tuple, request.EffectiveSort, rootId)) { return invalid; }
            if (previous is { } last && !Follows(tuple, last, request.EffectiveSort)) { return invalid; }
            previous = tuple;
            if (i < request.Limit) { hits.Add(new CandidateHit(rootId, rank + i + 1)); }
        }
        string? next = null;
        if (more)
        {
            var state = new SnapshotPosition(pit, window.SortValues[request.Limit - 1], rank + request.Limit,
                window.Total, window.TotalIsExact, expiry, context.Temporal?.ReferenceInstant, context.Temporal?.Zone.Id);
            next = cursor.Protect(state, request, context.TrustedCallerId);
            if (next is null) { return new CandidateResult.Failure(CandidateFailure.CapabilityUnavailable); }
        }
        return new CandidateResult.Success(new CandidatePage(hits, next,
            new CandidateCount(window.Total, window.TotalIsExact ? CountRelation.Exact : CountRelation.AtLeast)));
    }

    private bool ValidTuple(JsonElement tuple, CandidateSort sort, long root)
    {
        int rootIndex = CandidateOrdering.NeedsMaxValueDisambiguation(sort) ? 2 : 1;
        int length = rootIndex + (provider == SearchProvider.Elasticsearch ? 2 : 1);
        if (tuple.ValueKind != JsonValueKind.Array || tuple.GetArrayLength() != length
            || tuple[0].ValueKind != JsonValueKind.Number || !TryReadLong(tuple[rootIndex], out long id) || id != root
            || (provider == SearchProvider.Elasticsearch && !TryReadLong(tuple[length - 1], out _))) { return false; }
        if (sort.Field == SortField.Relevance) { return tuple[0].TryGetDouble(out double score) && double.IsFinite(score); }
        if (!tuple[0].TryGetInt64(out long value)) { return false; }
        long missing = CandidateOrdering.MissingValue(sort.Direction);
        return sort.Field switch
        {
            SortField.ArchiveSerialNumber => value is >= 0 and <= uint.MaxValue || value == missing,
            SortField.PageCount when rootIndex == 2 => value >= 0 && TryReadLong(tuple[1], out long secondary)
                && (secondary == value || value == missing && secondary == -1),
            SortField.PageCount => value >= 0 || value == missing,
            SortField.Added or SortField.Modified =>
                value is >= SearchTimestamp.MinimumEpochMicroseconds and <= SearchTimestamp.MaximumEpochMicroseconds,
            _ => true,
        };
    }

    private static bool TryReadLong(JsonElement element, out long value)
    {
        value = default;
        return element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out value);
    }

    private static bool Follows(JsonElement next, JsonElement last, CandidateSort sort)
    {
        int comparison = sort.Field == SortField.Relevance
            ? next[0].GetDouble().CompareTo(last[0].GetDouble())
            : next[0].GetInt64().CompareTo(last[0].GetInt64());
        if (comparison != 0) { return sort.Direction == SortDirection.Asc ? comparison > 0 : comparison < 0; }
        if (CandidateOrdering.NeedsMaxValueDisambiguation(sort))
        {
            comparison = next[1].GetInt64().CompareTo(last[1].GetInt64());
            if (comparison != 0) { return comparison < 0; }
            return next[2].GetInt64() > last[2].GetInt64();
        }
        return next[1].GetInt64() > last[1].GetInt64();
    }

    private async Task<bool> IsFilteredReadAliasAsync(Guid correlationId, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"_alias/{Uri.EscapeDataString(readAlias!)}");
        request.Headers.TryAddWithoutValidation("X-Correlation-Id", correlationId.ToString("D"));
        using var response = await transport.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode) { return false; }
        var root = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))?.AsObject();
        if (root is null || root.Count != 1) { return false; }
        var definition = root.First().Value?["aliases"]?[readAlias!];
        var expectedFilter = JsonNode.Parse("""{"bool":{"must_not":[{"term":{"search_deleted":true}}]}}""");
        return definition is JsonObject alias && alias["is_write_index"]?.GetValue<bool>() == false
            && JsonNode.DeepEquals(alias["filter"], expectedFilter)
            && alias["routing"] is null && alias["search_routing"] is null && alias["index_routing"] is null;
    }

    private async Task<bool?> HasTimestampSortMappingAsync(Guid correlationId, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Uri.EscapeDataString(readAlias!)}/_mapping");
        request.Headers.TryAddWithoutValidation("X-Correlation-Id", correlationId.ToString("D"));
        using var response = await transport.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) { return false; }
        if (!response.IsSuccessStatusCode) { return null; }

        try
        {
            var root = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))?.AsObject();
            if (root is null || root.Count != 1) { return false; }
            var mapping = root.First().Value?["mappings"];
            if (mapping?["_meta"]?["paperless_schema_version"]?.GetValue<string>() != "3") { return false; }
            return IsLongDocValue(mapping["properties"]?["added_epoch_micros"])
                && IsLongDocValue(mapping["properties"]?["modified_epoch_micros"]);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return false;
        }
    }

    private static bool IsLongDocValue(JsonNode? field) =>
        field?["type"]?.GetValue<string>() == "long" && field["doc_values"]?.GetValue<bool>() != false;

    private async Task<IReadOnlyDictionary<string, string>> ReadPatternStemsAsync(IReadOnlyList<string> inputs,
        Guid correlationId, CancellationToken cancellationToken)
    {
        if (inputs.Count == 0) { return new Dictionary<string, string>(StringComparer.Ordinal); }
        string stemmer = SearchIndexDefinition.ResolveLanguage(searchLanguage)
            ?? throw new InvalidOperationException("Configured search language has no compatible stemmer.");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Uri.EscapeDataString(readAlias!)}/_analyze")
        {
            Content = JsonContent.Create(new
            {
                tokenizer = "keyword",
                filter = new object[] { new { type = "snowball", language = stemmer } },
                text = inputs,
            }),
        };
        request.Headers.TryAddWithoutValidation("X-Correlation-Id", correlationId.ToString("D"));
        using var response = await transport.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        if (!document.RootElement.TryGetProperty("tokens", out var tokens) || tokens.ValueKind != JsonValueKind.Array
            || tokens.GetArrayLength() != inputs.Count)
        {
            throw new JsonException("Pattern stem analysis returned an unexpected token count.");
        }

        var stems = new Dictionary<string, string>(inputs.Count, StringComparer.Ordinal);
        for (int i = 0; i < inputs.Count; i++)
        {
            string? token = tokens[i].TryGetProperty("token", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
            if (string.IsNullOrEmpty(token)) { throw new JsonException("Pattern stem analysis returned an empty token."); }
            stems.Add(inputs[i], token);
        }
        return stems;
    }
}
