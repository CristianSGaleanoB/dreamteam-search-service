using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using SearchService.Application.Search;
using SearchService.Application.Search.Advanced;
using SearchService.Infrastructure.SearchIndex;

namespace SearchService.Infrastructure.SearchEngine.Queries;

/// <summary>What every query operation shares: deadline, failure mapping and read-generation checks.</summary>
internal sealed class SearchReadSession(ISearchEngineTransport transport, string? readAlias, string writeAlias,
    SearchProvider provider, string? searchLanguage = null)
{
    internal SearchProvider Provider => provider;
    internal string? Alias => readAlias;
    private string EscapedAlias => Uri.EscapeDataString(readAlias!);

    internal SearchQueryAdapter Queries(Guid correlationId, int keepAliveSeconds = SearchSnapshot.LifetimeSeconds) =>
        new(transport, correlationId, keepAliveSeconds);

    internal SearchSnapshot Snapshots(Guid correlationId, int lifetimeSeconds = SearchSnapshot.LifetimeSeconds) =>
        new(transport, provider, correlationId, lifetimeSeconds);

    internal async Task<T> RunAsync<T>(CandidateExecutionContext context, Func<CancellationToken, Task<T>> operation,
        Func<CandidateFailure, T> fail, CancellationToken cancellationToken)
    {
        if (context.Deadline is { } deadline && deadline <= DateTimeOffset.UtcNow)
        {
            return fail(CandidateFailure.DeadlineElapsed);
        }
        if (string.IsNullOrEmpty(readAlias) || readAlias == writeAlias || readAlias.Length > 255
            || readAlias[0] is '.' or '-' or '_'
            || readAlias.Any(c => !(char.IsLower(c) || char.IsAsciiDigit(c) || c is '-' or '_' or '.')))
        {
            return fail(CandidateFailure.DependencyUnavailable);
        }

        using var deadlineSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (context.Deadline is { } limit)
        {
            var remaining = limit - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                return fail(CandidateFailure.DeadlineElapsed);
            }
            if (remaining.TotalMilliseconds <= uint.MaxValue - 1)
            {
                deadlineSource.CancelAfter(remaining);
            }
        }
        try
        {
            return await operation(deadlineSource.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return fail(CandidateFailure.DeadlineElapsed);
        }
        catch (TimeoutException) { return fail(CandidateFailure.DeadlineElapsed); }
        catch (HttpRequestException error) when ((int?)error.StatusCode == 429) { return fail(CandidateFailure.Overload); }
        catch (Exception error) when (error is SearchEngineConnectionException or FormatException or KeyNotFoundException or HttpRequestException or IOException or JsonException or InvalidOperationException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return fail(CandidateFailure.DependencyUnavailable);
        }
    }

    /// <summary>A target that disappears during a continuation means its snapshot expired.</summary>
    internal static CandidateFailure Classify(EngineQueryFailure kind, bool continuation) => kind switch
    {
        EngineQueryFailure.Timeout => CandidateFailure.DeadlineElapsed,
        EngineQueryFailure.Overloaded => CandidateFailure.Overload,
        EngineQueryFailure.TargetUnavailable when continuation => CandidateFailure.ExpiredContinuation,
        EngineQueryFailure.DependencyUnavailable or EngineQueryFailure.TargetUnavailable => CandidateFailure.DependencyUnavailable,
        _ => CandidateFailure.InternalFailure,
    };

    internal async Task<HttpResponseMessage> SendAsync(HttpMethod method, string aliasPath, Guid correlationId,
        CancellationToken cancellationToken, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, $"{EscapedAlias}/{aliasPath}") { Content = content };
        request.Headers.TryAddWithoutValidation("X-Correlation-Id", correlationId.ToString("D"));
        return await transport.SendAsync(request, cancellationToken);
    }

    internal async Task<bool> IsFilteredReadAliasAsync(Guid correlationId, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"_alias/{EscapedAlias}");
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

    internal Task<CandidateFailure?> RequireTimestampFieldsAsync(Guid correlationId, CancellationToken cancellationToken) =>
        RequireMappingAsync(mapping => mapping?["_meta"]?["paperless_schema_version"]?.GetValue<string>() == "3"
            && HasDocValues(mapping["properties"]?["added_epoch_micros"], "long")
            && HasDocValues(mapping["properties"]?["modified_epoch_micros"], "long"), correlationId, cancellationToken);

    /// <summary>Suggestions need both the words and the visibility keys; without keys terms cannot be narrowed.</summary>
    internal Task<CandidateFailure?> RequireSuggestionFieldsAsync(Guid correlationId, CancellationToken cancellationToken) =>
        RequireMappingAsync(mapping =>
            mapping?["_meta"]?[SearchIndexDefinition.AutocompleteMeta]?.GetValue<string>() == SearchIndexDefinition.AutocompleteVersion
            && mapping["_meta"]?[SearchIndexDefinition.VisibilityMeta]?.GetValue<string>() == SearchIndexDefinition.VisibilityVersion
            && HasDocValues(mapping["properties"]?[SearchIndexDefinition.AutocompleteField], "keyword")
            && HasDocValues(mapping["properties"]?[SearchIndexDefinition.VisibilityField], "keyword"), correlationId, cancellationToken);

    private static bool HasDocValues(JsonNode? field, string type) =>
        field?["type"]?.GetValue<string>() == type && field["doc_values"]?.GetValue<bool>() != false;

    private async Task<CandidateFailure?> RequireMappingAsync(Func<JsonNode?, bool> compatible, Guid correlationId,
        CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, "_mapping", correlationId, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) { return CandidateFailure.CapabilityUnavailable; }
        if (!response.IsSuccessStatusCode) { return CandidateFailure.DependencyUnavailable; }

        try
        {
            var root = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))?.AsObject();
            return root is { Count: 1 } && compatible(root.First().Value?["mappings"]) ? null : CandidateFailure.CapabilityUnavailable;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return CandidateFailure.CapabilityUnavailable;
        }
    }

    internal (AdvancedTranslation.Translated? Query, CandidateResult.Failure? Failure) Translate(AdvancedQuery query,
        CancellationToken cancellationToken) =>
        AdvancedQueryTranslation.Translate(query, cancellationToken, searchLanguage) is AdvancedTranslation.Translated supported
            ? (supported, null)
            : (null, new(CandidateFailure.CapabilityUnavailable, [new("queryText", "This advanced expression is not supported.")]));

    /// <summary>Translates again with engine stems for wildcard literals; null when that is not supported.</summary>
    internal async Task<JsonObject?> NormalizePatternsAsync(AdvancedQuery query, Guid correlationId, CancellationToken cancellationToken)
    {
        var inputs = AdvancedQueryTranslation.PatternStemInputs(query, searchLanguage);
        if (inputs.Count > AdvancedQueryTranslation.MaximumPatternStemInputs) { return null; }
        var stems = await ReadPatternStemsAsync(inputs, correlationId, cancellationToken);
        return AdvancedQueryTranslation.Translate(query, cancellationToken, searchLanguage, stems)
            is AdvancedTranslation.Translated normalized ? normalized.Query : null;
    }

    private async Task<IReadOnlyDictionary<string, string>> ReadPatternStemsAsync(IReadOnlyList<string> inputs,
        Guid correlationId, CancellationToken cancellationToken)
    {
        if (inputs.Count == 0) { return new Dictionary<string, string>(StringComparer.Ordinal); }
        string stemmer = SearchIndexDefinition.ResolveLanguage(searchLanguage)
            ?? throw new InvalidOperationException("Configured search language has no compatible stemmer.");
        using var response = await SendAsync(HttpMethod.Post, "_analyze", correlationId, cancellationToken, JsonContent.Create(new
        {
            tokenizer = "keyword",
            filter = new object[] { new { type = "snowball", language = stemmer } },
            text = inputs,
        }));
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
