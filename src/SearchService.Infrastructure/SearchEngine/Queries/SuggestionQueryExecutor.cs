using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SearchService.Application.Abstractions;
using SearchService.Application.Search;
using SearchService.Infrastructure.SearchIndex;

namespace SearchService.Infrastructure.SearchEngine.Queries;

/// <summary>
/// Autocomplete over one point-in-time snapshot. A session lives for a fixed time from its first page;
/// term tokens and cursors belong to that session and expire with it.
/// </summary>
internal sealed class SuggestionQueryExecutor(SearchReadSession session, ProtectedTokens tokens, string? endpoint,
    TimeProvider clock) : ISuggestionQueryExecutor
{
    private sealed record Session(string Id, string? Pit, long Expires) : IExpiringState;
    private sealed record Term(string Value, long Expires) : IExpiringState;
    private sealed record TermCursor(string After, long Expires) : IExpiringState;
    private sealed record SupportCursor(JsonElement After, long Expires) : IExpiringState;

    private const string SessionPurpose = "suggestion-session-v1";
    private const string TermPurpose = "suggestion-term-v1";
    private const string TermCursorPurpose = "suggestion-cursor-v1";
    private const string SupportCursorPurpose = "suggestion-support-cursor-v1";

    private object Binding(string purpose, CandidateExecutionContext context, params object[] scope) =>
        new object?[] { purpose, session.Provider, session.Alias, endpoint, context.TrustedCallerId, scope };

    private CandidateFailure? Open<T>(string? token, object binding, out T? state) where T : class, IExpiringState =>
        tokens.Open(token, binding, clock.GetUtcNow(), out state);

    public async Task<SearchOutcome<SuggestionPage>> SuggestAsync(SuggestTermsRequest request, string? word,
        CandidateExecutionContext context, CancellationToken cancellationToken)
    {
        if (!tokens.Available) { return CandidateFailure.CapabilityUnavailable; }
        Session? current = null;
        TermCursor? position = null;
        if (request.SessionToken is not null)
        {
            if (Open(request.SessionToken, Binding(SessionPurpose, context), out current) is { } invalidSession)
            {
                return invalidSession;
            }
            if (Open(request.Cursor, Binding(TermCursorPurpose, context, current!.Id, request.Prefix, request.Limit), out position)
                is { } invalidCursor)
            {
                return invalidCursor;
            }
            if (current.Pit is null || word is null) { return CandidateFailure.InvalidContinuation; }
        }

        return await session.RunAsync<SearchOutcome<SuggestionPage>>(context, async token =>
        {
            if (current is not null)
            {
                return await PageAsync(current, request, word!, position!.After, context, token);
            }
            if (!await session.IsFilteredReadAliasAsync(context.CorrelationId, token))
            {
                return CandidateFailure.DependencyUnavailable;
            }
            if (await session.RequireAutocompleteFieldAsync(context.CorrelationId, token) is { } incompatible)
            {
                return incompatible;
            }
            var started = new Session(Guid.NewGuid().ToString("N"), null,
                clock.GetUtcNow().AddSeconds(SearchSnapshot.LifetimeSeconds).ToUnixTimeSeconds());
            if (word is null) { return Page(started, request, [], false, context); }

            var snapshots = session.Snapshots(context.CorrelationId);
            string? pit = await snapshots.OpenAsync(session.Alias!, token);
            try
            {
                var outcome = await PageAsync(started with { Pit = pit }, request, word, null, context, token);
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
        string? after, CandidateExecutionContext context, CancellationToken cancellationToken)
    {
        var query = new JsonObject
        {
            ["bool"] = new JsonObject
            {
                ["filter"] = new JsonObject { ["prefix"] = new JsonObject { [SearchIndexDefinition.AutocompleteField] = word } },
                ["must_not"] = SearchQueryAdapter.Deleted(),
            },
        };
        var composite = new JsonObject
        {
            ["size"] = request.Limit + 1,
            ["sources"] = new JsonArray(new JsonObject
            {
                ["term"] = new JsonObject
                {
                    ["terms"] = new JsonObject { ["field"] = SearchIndexDefinition.AutocompleteField, ["order"] = "asc" },
                },
            }),
            ["after"] = new JsonObject { ["term"] = after ?? Before(word) },
        };
        var result = await session.Queries(context.CorrelationId).AggregateSnapshotAsync(current.Pit!, query,
            new JsonObject { ["terms"] = new JsonObject { ["composite"] = composite } }, cancellationToken);
        if (result is not EngineQueryResult.Document document)
        {
            return result is EngineQueryResult.Failure failure
                ? SearchReadSession.Classify(failure.Kind, request.SessionToken is not null)
                : CandidateFailure.InternalFailure;
        }
        // The aggregation lists every word of the matching documents, in order. Prefix words are contiguous.
        string[] terms = [.. document.Root.GetProperty("aggregations").GetProperty("terms").GetProperty("buckets").EnumerateArray()
            .Select(bucket => bucket.GetProperty("key").GetProperty("term").GetString()!)
            .TakeWhile(term => term.StartsWith(word, StringComparison.Ordinal))];
        return Page(current with { Pit = document.PitId ?? current.Pit }, request, [.. terms.Take(request.Limit)],
            terms.Length > request.Limit, context);
    }

    // Composite pagination is exclusive, so start just before the first word that could carry the prefix.
    private static string Before(string word)
    {
        Rune.DecodeLastFromUtf16(word, out var last, out int length);
        int previous = last.Value == 0xE000 ? 0xD7FF : last.Value - 1;
        return word[..^length] + new Rune(previous) + "\U0010FFFF";
    }

    private SearchOutcome<SuggestionPage> Page(Session current, SuggestTermsRequest request, IReadOnlyList<string> terms,
        bool more, CandidateExecutionContext context)
    {
        if (terms.Count == 0) { current = current with { Pit = null }; }
        var sessionToken = tokens.Seal(current, Binding(SessionPurpose, context));
        var suggestions = terms.Select(term => new TermSuggestion(term,
            tokens.Seal(new Term(term, current.Expires), Binding(TermPurpose, context, current.Id))!)).ToArray();
        var next = more ? tokens.Seal(new TermCursor(terms[^1], current.Expires),
            Binding(TermCursorPurpose, context, current.Id, request.Prefix, request.Limit)) : null;
        if (sessionToken is null || more && next is null || suggestions.Any(item => item.TermToken is null))
        {
            return CandidateFailure.CapabilityUnavailable;
        }
        return new SuggestionPage(sessionToken, DateTimeOffset.FromUnixTimeSeconds(current.Expires), suggestions, next);
    }

    public async Task<SearchOutcome<SupportingDocumentsPage>> SupportingDocumentsAsync(SupportingDocumentsRequest request,
        CandidateExecutionContext context, CancellationToken cancellationToken)
    {
        if (!tokens.Available) { return CandidateFailure.CapabilityUnavailable; }
        if (Open<Session>(request.SessionToken, Binding(SessionPurpose, context), out var current) is { } invalidSession)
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
            var query = new JsonObject
            {
                ["term"] = new JsonObject { [SearchIndexDefinition.AutocompleteField] = term.Value },
            };
            var sort = new JsonArray(new JsonObject { ["root_id"] = new JsonObject { ["order"] = "asc" } });
            var result = await session.Queries(context.CorrelationId).SearchSnapshotAsync(current.Pit, query, sort,
                request.Limit + 1, position?.After, (0, false), token);
            if (result is not EngineQueryResult.Success window)
            {
                return result is EngineQueryResult.Failure failure
                    ? SearchReadSession.Classify(failure.Kind, true)
                    : CandidateFailure.InternalFailure;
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
