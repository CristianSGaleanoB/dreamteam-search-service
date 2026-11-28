using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SearchService.Application.Abstractions;
using SearchService.Application.Search;
using SearchService.Application.Search.Advanced;

namespace SearchService.Infrastructure.SearchEngine.Queries;

/// <summary>
/// A search restricted to the requested roots. Only fragments come back: the engine reads the stored
/// text itself, so large documents do not normally enlarge the response.
/// </summary>
internal sealed partial class HighlightQueryExecutor(SearchReadSession session) : IHighlightQueryExecutor
{
    // Neither engine's highlighter bounds a fragment that borders an unbroken run (an unindexed
    // blob or padding). Tags stay whole because the blob stops at '<' and '>'.
    [GeneratedRegex(@"\s{500,}")]
    private static partial Regex Padding();

    [GeneratedRegex(@"[^\s<>]{500,}")]
    private static partial Regex Blob();

    // Source fields: OpenSearch cannot highlight the copy_to targets queries use.
    private const string ContentField = "effectiveContent";
    private const string NotesField = "notes.text";
    private const int FragmentCharacters = 150;
    // The engines' default index limit. Text after it is not highlighted instead of failing the request.
    private const int MaximumAnalyzedCharacters = 1_000_000;

    public Task<SearchOutcome<IReadOnlyList<HighlightHit>>> HighlightAsync(HighlightRequest request, SimpleQuery query,
        HighlightTerms terms, CandidateExecutionContext context, CancellationToken cancellationToken) =>
        ExecuteAsync(request, SimpleQueryTranslation.Translate(query), terms, context, cancellationToken);

    public Task<SearchOutcome<IReadOnlyList<HighlightHit>>> HighlightAsync(HighlightRequest request, AdvancedQuery query,
        HighlightTerms terms, CandidateExecutionContext context, CancellationToken cancellationToken)
    {
        var (supported, failure) = session.Translate(query, cancellationToken);
        return supported is null ? Task.FromResult<SearchOutcome<IReadOnlyList<HighlightHit>>>(failure!)
            : ExecuteAsync(request, supported.Query, terms, context, cancellationToken, supported.RequiresEpochMicrosecondFields,
                supported.RequiresPatternStems ? query : null);
    }

    private Task<SearchOutcome<IReadOnlyList<HighlightHit>>> ExecuteAsync(HighlightRequest request, JsonObject query,
        HighlightTerms terms, CandidateExecutionContext context, CancellationToken cancellationToken,
        bool requiresEpochMicrosecondFields = false, AdvancedQuery? patternQuery = null) =>
        session.RunAsync<SearchOutcome<IReadOnlyList<HighlightHit>>>(context, async token =>
        {
            if (!await session.IsFilteredReadAliasAsync(context.CorrelationId, token))
            {
                return CandidateFailure.DependencyUnavailable;
            }
            if (requiresEpochMicrosecondFields
                && await session.RequireTimestampFieldsAsync(context.CorrelationId, token) is { } incompatible)
            {
                return incompatible;
            }
            if (patternQuery is not null)
            {
                var normalized = await session.NormalizePatternsAsync(patternQuery, context.CorrelationId, token);
                if (normalized is null) { return CandidateFailure.CapabilityUnavailable; }
                query = normalized;
            }
            return await SearchAsync(request.RootDocumentIds, query, terms, context.CorrelationId, token);
        }, kind => kind, cancellationToken);

    // Such a run can push the fragments past the engine response limit. Halving the roots isolates the
    // document responsible, which is then matched without fragments; the others keep theirs.
    private async Task<SearchOutcome<IReadOnlyList<HighlightHit>>> SearchAsync(IReadOnlyList<long> roots, JsonObject query,
        HighlightTerms terms, Guid correlationId, CancellationToken cancellationToken)
    {
        var result = await session.Queries(correlationId)
            .SearchDocumentsAsync(session.Alias!, Body(roots, query, terms), cancellationToken);
        if (result is EngineQueryResult.Document document) { return Read(document.Root, roots); }
        if (result is not EngineQueryResult.Failure failure) { return CandidateFailure.InternalFailure; }
        if (failure.Kind != EngineQueryFailure.ResponseTooLarge) { return SearchReadSession.Classify(failure.Kind, false); }
        if (roots.Count == 1)
        {
            return terms.Content.Count + terms.Notes.Count == 0
                ? CandidateFailure.InternalFailure
                : await SearchAsync(roots, query, new([], []), correlationId, cancellationToken);
        }

        var hits = new List<HighlightHit>();
        foreach (var half in roots.Chunk((roots.Count + 1) / 2))
        {
            var outcome = await SearchAsync(half, query, terms, correlationId, cancellationToken);
            if (outcome.Value is null) { return outcome; }
            hits.AddRange(outcome.Value);
        }
        return hits.AsReadOnly();
    }

    private JsonObject Body(IReadOnlyList<long> roots, JsonObject query, HighlightTerms terms)
    {
        var ids = new JsonArray([.. roots.Select(id => (JsonNode?)JsonValue.Create(id.ToString(CultureInfo.InvariantCulture)))]);
        var body = new JsonObject
        {
            ["query"] = new JsonObject
            {
                ["bool"] = new JsonObject
                {
                    ["must"] = query.DeepClone(),
                    ["filter"] = new JsonObject { ["ids"] = new JsonObject { ["values"] = ids } },
                    ["must_not"] = SearchQueryAdapter.Deleted(),
                },
            },
            ["size"] = roots.Count,
            ["_source"] = false,
        };
        var fields = new JsonObject();
        AddField(fields, ContentField, terms.Content);
        AddField(fields, NotesField, terms.Notes);
        if (fields.Count > 0)
        {
            body["highlight"] = new JsonObject
            {
                ["encoder"] = "html",
                ["pre_tags"] = new JsonArray("<em>"),
                ["post_tags"] = new JsonArray("</em>"),
                [session.Provider == SearchProvider.OpenSearch ? "max_analyzer_offset" : "max_analyzed_offset"] = MaximumAnalyzedCharacters,
                ["fields"] = fields,
            };
        }
        return body;
    }

    private static void AddField(JsonObject fields, string field, IReadOnlyList<HighlightTerm> terms)
    {
        if (terms.Count == 0) { return; }
        var clauses = terms.Distinct().Select(term => (JsonNode?)new JsonObject
        {
            [term.Phrase ? "match_phrase" : "match"] = new JsonObject { [field] = new JsonObject { ["query"] = term.Text } },
        });
        fields[field] = new JsonObject
        {
            ["fragment_size"] = FragmentCharacters,
            ["number_of_fragments"] = 1,
            ["highlight_query"] = new JsonObject { ["bool"] = new JsonObject { ["should"] = new JsonArray([.. clauses]) } },
        };
    }

    // Requested order. Roots the engine did not match are omitted.
    private static SearchOutcome<IReadOnlyList<HighlightHit>> Read(JsonElement root, IReadOnlyList<long> requested)
    {
        var found = new Dictionary<long, HighlightHit>();
        foreach (var hit in root.GetProperty("hits").GetProperty("hits").EnumerateArray())
        {
            if (!long.TryParse(hit.GetProperty("_id").GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out long id)
                || !requested.Contains(id) || !found.TryAdd(id, new(id, Fragment(hit, ContentField), Fragment(hit, NotesField))))
            {
                return CandidateFailure.InternalFailure;
            }
        }
        return new((IReadOnlyList<HighlightHit>)[.. requested.Where(found.ContainsKey).Select(id => found[id])], null);
    }

    // Paperless shows a fragment only if the document contains its text, so an unbroken run is cut
    // away, keeping the first marked piece, instead of being replaced by other characters.
    private static string? Fragment(JsonElement hit, string field) =>
        hit.TryGetProperty("highlight", out var highlight) && highlight.TryGetProperty(field, out var fragments)
            && fragments.GetArrayLength() > 0
            ? Blob().Split(Padding().Replace(fragments[0].GetString()!, " "))
                .FirstOrDefault(piece => piece.Contains("<em>", StringComparison.Ordinal))?.Trim()
            : null;
}
