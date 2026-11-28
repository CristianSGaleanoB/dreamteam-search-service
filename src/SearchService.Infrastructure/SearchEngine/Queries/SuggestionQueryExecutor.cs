using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SearchService.Application.Abstractions;
using SearchService.Application.Search;
using SearchService.Infrastructure.SearchIndex;

namespace SearchService.Infrastructure.SearchEngine.Queries;

/// <summary>
/// Autocomplete over one point-in-time snapshot of the roots one viewer may see. A session lives for a fixed
/// time from its first page; term tokens and cursors belong to that session and expire with it.
/// </summary>
internal sealed class SuggestionQueryExecutor(SearchReadSession session, ProtectedTokens tokens, string? endpoint,
    TimeProvider clock) : ISuggestionQueryExecutor
{
    private sealed record Session(string Id, string? Pit, long Expires, ViewerScope? Viewer) : IExpiringState;
    private sealed record Term(string Value, long Expires) : IExpiringState;
    private sealed record TermCursor(int Offset, long Expires) : IExpiringState;
    private sealed record SupportCursor(JsonElement After, long Expires) : IExpiringState;
    private sealed record RankedTerm(string Value, long Documents);

    private const string SessionPurpose = "suggestion-session-v2";
    private const string TermPurpose = "suggestion-term-v1";
    private const string TermCursorPurpose = "suggestion-cursor-v2";
    private const string SupportCursorPurpose = "suggestion-support-cursor-v1";

    // Every keystroke with results holds a snapshot and engines cap open snapshots (OpenSearch: 300), so
    // these live far shorter than candidate snapshots; a caller's whole traversal takes under 30 seconds.
    private const int LifetimeSeconds = 30;
    // A ranking by count cannot resume after a term, so each page ranks again from the top, up to this many.
    private const int MaximumRankedTerms = 10_000;

    private object Binding(string purpose, CandidateExecutionContext context, params object?[] scope) =>
        new object?[] { purpose, session.Provider, session.Alias, endpoint, context.TrustedCallerId, scope };

    private CandidateFailure? Open<T>(string? token, object binding, out T? state) where T : class, IExpiringState =>
        tokens.Open(token, binding, clock.GetUtcNow(), out state);

    public async Task<SearchOutcome<SuggestionPage>> SuggestAsync(SuggestTermsRequest request, string? word,
        CandidateExecutionContext context, CancellationToken cancellationToken)
    {
        if (!tokens.Available) { return CandidateFailure.CapabilityUnavailable; }
        var viewer = ViewerScope.From(request.Viewer);
        Session? current = null;
        TermCursor? position = null;
        if (request.SessionToken is not null)
        {
            if (tokens.Open(request.SessionToken, Binding(SessionPurpose, context), clock.GetUtcNow(), out current, ProtectedTokens.SuggestionSessionMaximumLength) is { } invalidSession)
            {
                return invalidSession;
            }
            // The cursor is bound to the viewer, so another viewer cannot continue this traversal.
            if (Open(request.Cursor, Binding(TermCursorPurpose, context, current!.Id, request.Prefix, request.Limit, viewer),
                out position) is { } invalidCursor)
            {
                return invalidCursor;
            }
            if (current.Pit is null || word is null) { return CandidateFailure.InvalidContinuation; }
        }

        return await session.RunAsync<SearchOutcome<SuggestionPage>>(context, async token =>
        {
            if (current is not null)
            {
                return await PageAsync(current, request, word!, position!.Offset, context, token);
            }
            if (!await session.IsFilteredReadAliasAsync(context.CorrelationId, token))
            {
                return CandidateFailure.DependencyUnavailable;
            }
            if (await session.RequireSuggestionFieldsAsync(context.CorrelationId, token) is { } incompatible)
            {
                return incompatible;
            }
            var started = new Session(Guid.NewGuid().ToString("N"), null,
                clock.GetUtcNow().AddSeconds(LifetimeSeconds).ToUnixTimeSeconds(), viewer);
            if (word is null) { return Page(started, request, [], null, context); }

            var snapshots = session.Snapshots(context.CorrelationId, LifetimeSeconds);
            string? pit = await snapshots.OpenAsync(session.Alias!, token);
            try
            {
                var outcome = await PageAsync(started with { Pit = pit }, request, word, 0, context, token);
                // Only a page with terms leaves anything for the session to be used for.
                if (outcome.Value is { Suggestions.Count: > 0 }) { pit = null; }
                return outcome;
            }
            finally
            {
                if (pit is not null) { await snapshots.CloseAsync(pit); }
            }
        }, kind => kind, cancellationToken);
    }

    private async Task<SearchOutcome<SuggestionPage>> PageAsync(Session current, SuggestTermsRequest request, string word,
        int offset, CandidateExecutionContext context, CancellationToken cancellationToken)
    {
        var query = Visible(new JsonObject { ["prefix"] = new JsonObject { [SearchIndexDefinition.AutocompleteField] = word } },
            current.Viewer);
        query["bool"]!["must_not"] = SearchQueryAdapter.Deleted();
        int end = Math.Min(offset + request.Limit, MaximumRankedTerms);
        // Buckets are built from the matching documents only: a hidden document adds neither a term nor a count.
        var ranking = new JsonObject
        {
            ["field"] = SearchIndexDefinition.AutocompleteField,
            ["include"] = Literal(word) + ".*",
            ["size"] = Math.Min(end + 1, MaximumRankedTerms),
            ["order"] = new JsonArray(new JsonObject { ["_count"] = "desc" }, new JsonObject { ["_key"] = "asc" }),
        };
        var result = await session.Queries(context.CorrelationId, LifetimeSeconds).AggregateSnapshotAsync(current.Pit!, query,
            new JsonObject { ["terms"] = new JsonObject { ["terms"] = ranking } }, cancellationToken);
        if (result is not EngineQueryResult.Document document)
        {
            return result is EngineQueryResult.Failure failure
                ? SearchReadSession.Classify(failure.Kind, request.SessionToken is not null)
                : CandidateFailure.InternalFailure;
        }
        // A single participating primary shard gives exact terms buckets. Other searches remain unrestricted.
        // Reject missing or approximate metadata rather than using an unsafe ranking as an upper bound.
        if (document.Root.GetProperty("_shards").GetProperty("total").GetInt32() != 1
            || document.PitId is not null && document.PitId != current.Pit)
        {
            return CandidateFailure.CapabilityUnavailable;
        }
        var aggregation = document.Root.GetProperty("aggregations").GetProperty("terms");
        if (!aggregation.TryGetProperty("doc_count_error_upper_bound", out var error)
            || !error.TryGetInt64(out long errorBound) || errorBound != 0
            || !aggregation.TryGetProperty("sum_other_doc_count", out var other)
            || !other.TryGetInt64(out long omitted) || omitted < 0)
        {
            return CandidateFailure.CapabilityUnavailable;
        }
        RankedTerm[] ranked = [.. aggregation.GetProperty("buckets")
            .EnumerateArray()
            .Select(bucket => new RankedTerm(bucket.GetProperty("key").GetString()!, bucket.GetProperty("doc_count").GetInt64()))];
        if (ranked.Length > Math.Min(end + 1, MaximumRankedTerms) || offset > 0 && ranked.Length <= offset
            || ranked.Any(item => string.IsNullOrEmpty(item.Value) || !item.Value.StartsWith(word, StringComparison.Ordinal) || item.Documents <= 0)
            || ranked.Select(item => item.Value).Distinct(StringComparer.Ordinal).Count() != ranked.Length
            || ranked.Zip(ranked.Skip(1)).Any(pair => pair.First.Documents < pair.Second.Documents
                || pair.First.Documents == pair.Second.Documents
                    && Encoding.UTF8.GetBytes(pair.First.Value).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(pair.Second.Value)) >= 0)
            || ranked.Length <= end && omitted > 0)
        {
            return CandidateFailure.CapabilityUnavailable;
        }
        return Page(current with { Pit = document.PitId ?? current.Pit }, request, [.. ranked.Skip(offset).Take(request.Limit)],
            ranked.Length > end ? end : null, context);
    }

    // Every read of a session goes through this, so none can ignore its viewer.
    private static JsonObject Visible(JsonObject match, ViewerScope? viewer)
    {
        JsonNode[] filters = viewer is null ? [match] : [match, viewer.Filter()];
        return new JsonObject { ["bool"] = new JsonObject { ["filter"] = new JsonArray(filters) } };
    }

    // The aggregation include is a Lucene regular expression: everything but letters and digits is escaped.
    private static string Literal(string word) =>
        string.Concat(word.EnumerateRunes().Select(rune => Rune.IsLetterOrDigit(rune) ? rune.ToString() : $"\\{rune}"));

    private SearchOutcome<SuggestionPage> Page(Session current, SuggestTermsRequest request, IReadOnlyList<RankedTerm> terms,
        int? nextOffset, CandidateExecutionContext context)
    {
        if (terms.Count == 0) { current = current with { Pit = null }; }
        var sessionToken = tokens.Seal(current, Binding(SessionPurpose, context), ProtectedTokens.SuggestionSessionMaximumLength);
        var suggestions = terms.Select(term => new TermSuggestion(term.Value,
            tokens.Seal(new Term(term.Value, current.Expires), Binding(TermPurpose, context, current.Id))!,
            term.Documents)).ToArray();
        var next = nextOffset is { } offset ? tokens.Seal(new TermCursor(offset, current.Expires),
            Binding(TermCursorPurpose, context, current.Id, request.Prefix, request.Limit, current.Viewer)) : null;
        if (sessionToken is null || nextOffset is not null && next is null || suggestions.Any(item => item.TermToken is null))
        {
            return CandidateFailure.CapabilityUnavailable;
        }
        return new SuggestionPage(sessionToken, DateTimeOffset.FromUnixTimeSeconds(current.Expires), suggestions, next);
    }

    public async Task<SearchOutcome<SupportingDocumentsPage>> SupportingDocumentsAsync(SupportingDocumentsRequest request,
        CandidateExecutionContext context, CancellationToken cancellationToken)
    {
        if (!tokens.Available) { return CandidateFailure.CapabilityUnavailable; }
        if (tokens.Open<Session>(request.SessionToken, Binding(SessionPurpose, context), clock.GetUtcNow(), out var current, ProtectedTokens.SuggestionSessionMaximumLength) is { } invalidSession)
        {
            return invalidSession;
        }
        if (Open<Term>(request.TermToken, Binding(TermPurpose, context, current!.Id), out var term) is { } invalidTerm)
        {
            return invalidTerm;
        }
        var cursorBinding = Binding(SupportCursorPurpose, context, current.Id, term!.Value, request.Limit);
        SupportCursor? position = null;
        if (request.Cursor is not null && Open(request.Cursor, cursorBinding, out position) is { } invalidCursor)
        {
            return invalidCursor;
        }
        if (current.Pit is null) { return CandidateFailure.InvalidContinuation; }

        return await session.RunAsync<SearchOutcome<SupportingDocumentsPage>>(context, async token =>
        {
            var query = Visible(new JsonObject { ["term"] = new JsonObject { [SearchIndexDefinition.AutocompleteField] = term.Value } },
                current.Viewer);
            var sort = new JsonArray(new JsonObject { ["root_id"] = new JsonObject { ["order"] = "asc" } });
            var result = await session.Queries(context.CorrelationId, LifetimeSeconds).SearchSnapshotAsync(current.Pit, query, sort,
                request.Limit + 1, position?.After, (0, false), token);
            if (result is not EngineQueryResult.Success window)
            {
                return result is EngineQueryResult.Failure failure
                    ? SearchReadSession.Classify(failure.Kind, true)
                    : CandidateFailure.InternalFailure;
            }
            if (window.PitId is not null && window.PitId != current.Pit)
            {
                return CandidateFailure.CapabilityUnavailable;
            }
            var roots = new List<long>();
            long previous = position?.After[0].GetInt64() ?? 0;
            foreach (var id in window.EngineIds)
            {
                if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out long root) || root <= previous)
                {
                    return CandidateFailure.InternalFailure;
                }
                roots.Add(previous = root);
            }
            string? next = null;
            if (roots.Count > request.Limit)
            {
                next = tokens.Seal(new SupportCursor(window.SortValues[request.Limit - 1], current.Expires), cursorBinding);
                if (next is null) { return CandidateFailure.CapabilityUnavailable; }
                roots.RemoveAt(request.Limit);
            }
            return new SupportingDocumentsPage(roots, next);
        }, kind => kind, cancellationToken);
    }
}
