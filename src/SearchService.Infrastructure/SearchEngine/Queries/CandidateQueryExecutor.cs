using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using SearchService.Application.Abstractions;
using SearchService.Application.Indexing;
using SearchService.Application.Search;
using SearchService.Application.Search.Advanced;

namespace SearchService.Infrastructure.SearchEngine.Queries;

internal sealed class CandidateQueryExecutor(SearchReadSession session, CandidateCursor cursor)
    : ICandidateQueryExecutor, ICandidateContinuation
{
    // Legacy more_like_this_ids: twelve terms, any term or document frequency.
    private const int MoreLikeQueryTerms = 12;

    // The stored text legacy compared. Source names, because both engines analyze them from the stored source.
    private static readonly string[] s_moreLikeFields =
        ["title", "effectiveContent", "correspondent", "documentType", "storagePath", "originalFilename", "tags"];

    private sealed record Plan(JsonObject? Query, CandidateResult? Result = null, string? SeedVersion = null)
    {
        internal static Plan Stop(CandidateFailure kind) => new(null, new CandidateResult.Failure(kind));
    }

    public CandidateFailure? ReadContinuation(CandidateRequest request, ref CandidateExecutionContext context)
    {
        var failure = cursor.Read(request, context.TrustedCallerId, out var position);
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
        ExecuteTextAsync(request, SimpleQueryTranslation.Translate(query), context, cancellationToken);

    public Task<CandidateResult> ExecuteAsync(TextCandidateRequest request, AdvancedQuery query,
        CandidateExecutionContext context, CancellationToken cancellationToken)
    {
        var (supported, failure) = session.Translate(query, cancellationToken);
        return supported is null ? Task.FromResult<CandidateResult>(failure!)
            : ExecuteTextAsync(request, supported.Query, context, cancellationToken, supported.RequiresEpochMicrosecondFields,
                supported.RequiresPatternStems ? query : null);
    }

    public Task<CandidateResult> ExecuteAsync(MoreLikeCandidateRequest request, CandidateExecutionContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return TraverseAsync(request, context, async (position, token) =>
        {
            if (position is null && !await session.IsFilteredReadAliasAsync(context.CorrelationId, token))
            {
                return Plan.Stop(CandidateFailure.DependencyUnavailable);
            }
            // The engine reads the seed's terms live, so a traversal is only stable while the seed is unchanged.
            string? version = await ReadSeedVersionAsync(request.SeedRootDocumentId, context.CorrelationId, token);
            if (position is not null)
            {
                if (version != position.SeedVersion) { return Plan.Stop(CandidateFailure.ExpiredContinuation); }
            }
            else if (version is null)
            {
                return new Plan(null, new CandidateResult.Success(
                    new CandidatePage([], null, new CandidateCount(0, CountRelation.Exact))));
            }
            return new Plan(MoreLikeQuery(request.SeedRootDocumentId), SeedVersion: version);
        }, cancellationToken);
    }

    private Task<CandidateResult> ExecuteTextAsync(TextCandidateRequest request, JsonObject query,
        CandidateExecutionContext context, CancellationToken cancellationToken, bool requiresEpochMicrosecondFields = false,
        AdvancedQuery? patternQuery = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!CandidateOrdering.IsSupported(request.EffectiveSort))
        {
            return Task.FromResult<CandidateResult>(new CandidateResult.Failure(CandidateFailure.CapabilityUnavailable,
                [new("sort.field", "This sort field is not supported by the current index.")]));
        }
        return TraverseAsync(request, context, async (position, token) =>
        {
            if (position is null)
            {
                if (!await session.IsFilteredReadAliasAsync(context.CorrelationId, token))
                {
                    return Plan.Stop(CandidateFailure.DependencyUnavailable);
                }
                if ((requiresEpochMicrosecondFields || request.EffectiveSort.Field is SortField.Added or SortField.Modified)
                    && await session.RequireTimestampFieldsAsync(context.CorrelationId, token) is { } incompatible)
                {
                    return Plan.Stop(incompatible);
                }
            }
            if (patternQuery is null) { return new Plan(query); }
            var normalized = await session.NormalizePatternsAsync(patternQuery, context.CorrelationId, token);
            return normalized is null ? Plan.Stop(CandidateFailure.CapabilityUnavailable) : new Plan(normalized);
        }, cancellationToken);
    }

    private Task<CandidateResult> TraverseAsync(CandidateRequest request, CandidateExecutionContext context,
        Func<SnapshotPosition?, CancellationToken, Task<Plan>> prepare, CancellationToken cancellationToken) =>
        session.RunAsync<CandidateResult>(context, async token =>
        {
            var snapshots = session.Snapshots(context.CorrelationId);
            var position = context.Position as SnapshotPosition;
            string? pit = position?.Pit;
            try
            {
                var plan = await prepare(position, token);
                if (plan.Result is not null) { return plan.Result; }
                if (pit is null) { pit = await snapshots.OpenAsync(session.Alias!, token); }
                var expiry = DateTimeOffset.UtcNow.AddSeconds(SearchSnapshot.LifetimeSeconds).ToUnixTimeSeconds();
                var result = await session.Queries(context.CorrelationId).SearchSnapshotAsync(pit, plan.Query!,
                    CandidateOrdering.Build(request.EffectiveSort), request.Limit + 1, position?.After,
                    position is null ? null : (position.Total, position.Exact), token);
                if (result is EngineQueryResult.Failure failure)
                {
                    if (SearchSnapshot.IsLiteralId(failure.PitId)) { pit = failure.PitId; }
                    return new CandidateResult.Failure(SearchReadSession.Classify(failure.Kind, position is not null));
                }
                var window = (EngineQueryResult.Success)result;
                if (window.PitId is not null && !SearchSnapshot.IsLiteralId(window.PitId)) { return new CandidateResult.Failure(CandidateFailure.InternalFailure); }
                pit = window.PitId ?? pit;
                var page = BuildPage(window, position, pit, request, context, expiry, plan.SeedVersion);
                token.ThrowIfCancellationRequested();
                if (page is CandidateResult.Success { Page.HasMore: true }) { pit = null; }
                return page;
            }
            finally
            {
                if (pit is not null) { await snapshots.CloseAsync(pit); }
            }
        }, kind => new CandidateResult.Failure(kind), cancellationToken);

    private JsonObject MoreLikeQuery(long seed)
    {
        string id = seed.ToString(CultureInfo.InvariantCulture);
        var similar = new JsonObject
        {
            ["fields"] = new JsonArray([.. s_moreLikeFields.Select(field => (JsonNode?)JsonValue.Create(field))]),
            ["like"] = new JsonArray(new JsonObject { ["_index"] = session.Alias, ["_id"] = id }),
            ["min_term_freq"] = 1,
            ["min_doc_freq"] = 1,
            ["max_query_terms"] = MoreLikeQueryTerms,
            ["minimum_should_match"] = 1,
        };
        return new JsonObject
        {
            ["bool"] = new JsonObject
            {
                ["must"] = new JsonObject { ["more_like_this"] = similar },
                ["must_not"] = new JsonObject { ["ids"] = new JsonObject { ["values"] = new JsonArray(id) } },
            },
        };
    }

    /// <summary>Identifies the stored revision of a searchable seed; null when there is none.</summary>
    private async Task<string?> ReadSeedVersionAsync(long seed, Guid correlationId, CancellationToken cancellationToken)
    {
        using var response = await session.SendAsync(HttpMethod.Get,
            $"_doc/{seed.ToString(CultureInfo.InvariantCulture)}?_source_includes=search_deleted", correlationId, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) { return null; }
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
        var root = document.RootElement;
        if (!root.GetProperty("found").GetBoolean()
            || root.GetProperty("_source").TryGetProperty("search_deleted", out var deleted) && deleted.GetBoolean())
        {
            return null;
        }
        return string.Create(CultureInfo.InvariantCulture,
            $"{root.GetProperty("_seq_no").GetInt64()}:{root.GetProperty("_primary_term").GetInt64()}");
    }

    private CandidateResult BuildPage(EngineQueryResult.Success window, SnapshotPosition? position, string pit,
        CandidateRequest request, CandidateExecutionContext context, long expiry, string? seedVersion)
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
                window.Total, window.TotalIsExact, expiry, context.Temporal?.ReferenceInstant, context.Temporal?.Zone.Id, seedVersion);
            next = cursor.Protect(state, request, context.TrustedCallerId);
            if (next is null) { return new CandidateResult.Failure(CandidateFailure.CapabilityUnavailable); }
        }
        return new CandidateResult.Success(new CandidatePage(hits, next,
            new CandidateCount(window.Total, window.TotalIsExact ? CountRelation.Exact : CountRelation.AtLeast)));
    }

    private bool ValidTuple(JsonElement tuple, CandidateSort sort, long root)
    {
        int rootIndex = CandidateOrdering.NeedsMaxValueDisambiguation(sort) ? 2 : 1;
        int length = rootIndex + (session.Provider == SearchProvider.Elasticsearch ? 2 : 1);
        if (tuple.ValueKind != JsonValueKind.Array || tuple.GetArrayLength() != length
            || tuple[0].ValueKind != JsonValueKind.Number || !TryReadLong(tuple[rootIndex], out long id) || id != root
            || (session.Provider == SearchProvider.Elasticsearch && !TryReadLong(tuple[length - 1], out _))) { return false; }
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
}
