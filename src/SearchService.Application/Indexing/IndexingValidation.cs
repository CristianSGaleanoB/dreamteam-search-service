using System.Text.Json;
using Json.Schema;

namespace SearchService.Application.Indexing;

public enum IndexingOperation { Upsert, Delete }

public sealed record ValidatedIndexingEvent(Guid EventId, IndexingOperation Operation, long RootDocumentId, long Revision, JsonElement Envelope);

public static class IndexingValidation
{
    private static readonly IReadOnlyDictionary<IndexingOperation, JsonSchema> s_schemas = LoadSchemas();
    private static readonly EvaluationOptions s_evaluation = new() { RequireFormatValidation = true };

    public static bool TryValidate(JsonElement envelope, out ValidatedIndexingEvent? value)
    {
        value = null;
        if (envelope.ValueKind != JsonValueKind.Object || !UniqueProperties(envelope)
            || !envelope.TryGetProperty("eventType", out var eventType) || eventType.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var operation = eventType.GetString() switch
        {
            "search.document-upsert.v1" => IndexingOperation.Upsert,
            "search.document-delete.v1" => IndexingOperation.Delete,
            _ => (IndexingOperation?)null,
        };
        if (operation is null || !s_schemas[operation.Value].Evaluate(envelope, s_evaluation).IsValid)
        {
            return false;
        }

        if (!TryReadInt64(envelope.GetProperty("rootDocumentId"), out var id)
            || !TryReadInt64(envelope.GetProperty("revision"), out var revision)
            || !Guid.TryParse(envelope.GetProperty("eventId").GetString(), out var eventId))
        {
            return false;
        }

        if (operation == IndexingOperation.Upsert)
        {
            var payload = envelope.GetProperty("payload");
            if (!TryReadInt64(payload.GetProperty("rootDocumentId"), out var payloadId) || payloadId != id
                || !TryReadInt64(payload.GetProperty("revision"), out var payloadRevision) || payloadRevision != revision
                || !TryReadInt64(payload.GetProperty("numNotes"), out var count) || count != payload.GetProperty("notes").GetArrayLength())
            {
                return false;
            }
            var version = payload.GetProperty("effectiveContentVersionId");
            if (version.ValueKind != JsonValueKind.Null && (!TryReadInt64(version, out var versionId) || versionId == id))
            {
                return false;
            }
        }

        value = new ValidatedIndexingEvent(eventId, operation.Value, id, revision, envelope.Clone());
        return true;
    }

    public static bool TryReadInt64(JsonElement element, out long value)
    {
        value = 0;
        if (element.ValueKind != JsonValueKind.Number) { return false; }
        if (element.TryGetInt64(out value)) { return true; }
        if (!element.TryGetDecimal(out var number) || number != decimal.Truncate(number) || number < long.MinValue || number > long.MaxValue)
        {
            value = 0;
            return false;
        }
        value = decimal.ToInt64(number);
        return true;
    }

    private static bool UniqueProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            return element.EnumerateObject().All(property => names.Add(property.Name) && UniqueProperties(property.Value));
        }
        return element.ValueKind != JsonValueKind.Array || element.EnumerateArray().All(UniqueProperties);
    }

    private static IReadOnlyDictionary<IndexingOperation, JsonSchema> LoadSchemas()
    {
        var options = new BuildOptions
        {
            Dialect = Dialect.Draft202012,
            SchemaRegistry = new SchemaRegistry { Fetch = (uri, _) => throw new InvalidOperationException($"Unregistered schema URI: {uri}") },
        };
        JsonSchema Load(string name)
        {
            using var stream = typeof(IndexingValidation).Assembly.GetManifestResourceStream($"SearchContracts.{name}.v1.schema.json")
                ?? throw new InvalidOperationException("Embedded Search contract is missing.");
            using var document = JsonDocument.Parse(stream);
            return JsonSchema.Build(document.RootElement.Clone(), options);
        }

        _ = Load("search-document");
        return new Dictionary<IndexingOperation, JsonSchema>
        {
            [IndexingOperation.Upsert] = Load("search-upsert"),
            [IndexingOperation.Delete] = Load("search-delete"),
        };
    }
}
