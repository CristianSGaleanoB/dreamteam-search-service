using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SearchService.Application.Indexing;
using SearchService.Application.Search;
using SearchService.Infrastructure.SearchEngine;

namespace SearchService.Infrastructure.SearchIndex;

public sealed partial class SearchIndexingRepository : IIndexingOperation
{
    private const int MaxAttempts = 32;
    private readonly ISearchEngineTransport _transport;
    private readonly string _writeAlias;
    private readonly ElasticsearchIndexManager _indexManager;

    public SearchIndexingRepository(ISearchEngineTransport transport, string writeAlias, string? searchLanguage = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        if (string.IsNullOrWhiteSpace(writeAlias) || writeAlias.Length > 255 || !IndexName().IsMatch(writeAlias))
        {
            throw new ArgumentException("Invalid search write alias.", nameof(writeAlias));
        }
        _transport = transport;
        _writeAlias = writeAlias;
        _indexManager = new ElasticsearchIndexManager(transport, searchLanguage);
    }

    public async Task<IndexingOutcome> ApplyAsync(JsonElement envelope, CancellationToken cancellationToken)
    {
        if (!IndexingValidation.TryValidate(envelope, out var operation)) { return IndexingOutcome.Invalid; }
        var item = operation!;
        var id = item.RootDocumentId.ToString(CultureInfo.InvariantCulture);
        var hash = EventHash(item.Envelope);
        try
        {
            for (var attempt = 0; attempt < MaxAttempts; attempt++)
            {
                var generation = await _indexManager.ValidateWriteTargetAsync(_writeAlias, cancellationToken);
                using var readRequest = new HttpRequestMessage(HttpMethod.Get, $"{_writeAlias}/_doc/{id}?_source_includes=revision,search_event_hash");
                using var current = await _transport.SendAsync(readRequest, cancellationToken);
                if (await _indexManager.ValidateWriteTargetAsync(_writeAlias, cancellationToken) != generation)
                {
                    return IndexingOutcome.IncompatibleDestination;
                }
                string condition;
                if (current.StatusCode == HttpStatusCode.NotFound)
                {
                    condition = "op_type=create";
                }
                else if (current.IsSuccessStatusCode)
                {
                    using var document = JsonDocument.Parse(await current.Content.ReadAsStreamAsync(cancellationToken));
                    var root = document.RootElement;
                    var source = root.GetProperty("_source");
                    if (!IndexingValidation.TryReadInt64(source.GetProperty("revision"), out var previous)) { return IndexingOutcome.TerminalFailure; }
                    if (item.Revision < previous) { return IndexingOutcome.Stale; }
                    if (item.Revision == previous)
                    {
                        return source.TryGetProperty("search_event_hash", out var saved) && saved.GetString() == hash
                            ? IndexingOutcome.Duplicate : IndexingOutcome.Conflict;
                    }
                    var sequence = root.GetProperty("_seq_no").GetInt64();
                    var primary = root.GetProperty("_primary_term").GetInt64();
                    condition = $"if_seq_no={sequence.ToString(CultureInfo.InvariantCulture)}&if_primary_term={primary.ToString(CultureInfo.InvariantCulture)}";
                }
                else { return Classify(current.StatusCode); }

                var body = BuildProjection(item, generation);
                if (await _indexManager.ValidateWriteTargetAsync(_writeAlias, cancellationToken) != generation)
                {
                    return IndexingOutcome.IncompatibleDestination;
                }
                using var write = new HttpRequestMessage(HttpMethod.Put, $"{_writeAlias}/_doc/{id}?{condition}&require_alias=true")
                {
                    Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
                };
                using var response = await _transport.SendAsync(write, cancellationToken);
                if (response.IsSuccessStatusCode) { return IndexingOutcome.Applied; }
                if (response.StatusCode != HttpStatusCode.Conflict) { return Classify(response.StatusCode); }
            }
            return IndexingOutcome.RetryableFailure;
        }
        catch (SearchIndexInspectionException error)
        {
            return error.Status == HttpStatusCode.NotFound ? IndexingOutcome.IncompatibleDestination : Classify(error.Status);
        }
        catch (SearchIndexException)
        {
            return IndexingOutcome.IncompatibleDestination;
        }
        catch (Exception error) when (error is SearchEngineConnectionException or TimeoutException)
        {
            return IndexingOutcome.RetryableFailure;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return IndexingOutcome.TerminalFailure;
        }
    }

    /// <summary>The stored form of one operation for a generation; reconstruction compares against it.</summary>
    internal static JsonObject BuildProjection(ValidatedIndexingEvent item, SearchWriteTarget generation)
    {
        var body = item.Operation == IndexingOperation.Upsert
            ? JsonNode.Parse(item.Envelope.GetProperty("payload").GetRawText())!.AsObject()
            : new JsonObject { ["rootDocumentId"] = item.RootDocumentId, ["revision"] = item.Revision };
        body["rootDocumentId"] = item.RootDocumentId;
        body["revision"] = item.Revision;
        body["search_deleted"] = item.Operation == IndexingOperation.Delete;
        body["search_event_id"] = item.EventId.ToString();
        body["search_event_hash"] = EventHash(item.Envelope);
        // Permission fields are never stored as sent: earlier generations do not map them.
        foreach (var name in VisibilityKeys.SourceFields) { body.Remove(name); }
        if (item.Operation == IndexingOperation.Upsert && generation.SupportsTimestampSort)
        {
            body["added_epoch_micros"] = item.AddedEpochMicroseconds
                ?? throw new InvalidOperationException("Validated added timestamp is missing.");
            body["modified_epoch_micros"] = item.ModifiedEpochMicroseconds
                ?? throw new InvalidOperationException("Validated modified timestamp is missing.");
        }
        if (item.Operation == IndexingOperation.Upsert && generation.SupportsAutocomplete)
        {
            var words = AutocompleteWords.Extract(AutocompleteSources(item.Envelope.GetProperty("payload")));
            body[SearchIndexDefinition.AutocompleteField] = Keywords(words);
        }
        if (item.Operation == IndexingOperation.Upsert && generation.SupportsVisibility
            && VisibilityKeys.ForDocument(item.Envelope.GetProperty("payload")) is { } keys)
        {
            body[SearchIndexDefinition.VisibilityField] = Keywords(keys);
        }
        return body;
    }

    private static JsonArray Keywords(IEnumerable<string> values) =>
        new([.. values.Select(value => (JsonNode?)JsonValue.Create(value))]);

    // The text legacy autocomplete read: not notes, custom fields, storage path or filename.
    private static IEnumerable<string?> AutocompleteSources(JsonElement payload) =>
        new[] { "title", "effectiveContent", "correspondent", "documentType" }
            .Select(name => payload.GetProperty(name).GetString())
            .Concat(payload.GetProperty("tags").EnumerateArray().Select(tag => tag.GetString()));

    private static IndexingOutcome Classify(HttpStatusCode status) => (int)status is 408 or 429 or >= 500
        ? IndexingOutcome.RetryableFailure : IndexingOutcome.TerminalFailure;

    internal static string EventHash(JsonElement envelope)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer)) { WriteCanonical(writer, envelope); }
        return Convert.ToHexStringLower(SHA256.HashData(buffer.ToArray()));
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray()) { WriteCanonical(writer, item); }
                writer.WriteEndArray();
                break;
            case JsonValueKind.Number when IndexingValidation.TryReadInt64(value, out var number):
                writer.WriteNumberValue(number);
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex IndexName();
}
