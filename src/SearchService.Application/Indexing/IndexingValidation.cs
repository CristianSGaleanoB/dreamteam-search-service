using System.Globalization;
using System.Text.Json;
using Json.Schema;

namespace SearchService.Application.Indexing;

public enum IndexingOperation { Upsert, Delete }

public sealed record ValidatedIndexingEvent(Guid EventId, IndexingOperation Operation, long RootDocumentId, long Revision,
    JsonElement Envelope, long? AddedEpochMicroseconds = null, long? ModifiedEpochMicroseconds = null);

public static class IndexingValidation
{
    private static readonly IReadOnlyDictionary<IndexingOperation, JsonSchema> s_schemas = LoadSchemas();
    private static readonly EvaluationOptions s_evaluation = new() { RequireFormatValidation = true };

    public static bool TryValidate(JsonElement envelope, out ValidatedIndexingEvent? value)
    {
        value = null;
        if (envelope.ValueKind != JsonValueKind.Object || !UniqueProperties(envelope) || !ValidNumbers(envelope)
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

        long? addedEpochMicroseconds = null;
        long? modifiedEpochMicroseconds = null;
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
            if (!SearchTimestamp.TryParseEpochMicroseconds(payload.GetProperty("added").GetString(), out var added)
                || !SearchTimestamp.TryParseEpochMicroseconds(payload.GetProperty("modified").GetString(), out var modified))
            {
                return false;
            }
            addedEpochMicroseconds = added;
            modifiedEpochMicroseconds = modified;
        }

        value = new ValidatedIndexingEvent(eventId, operation.Value, id, revision, envelope.Clone(),
            addedEpochMicroseconds, modifiedEpochMicroseconds);
        return true;
    }

    public static bool TryReadInt64(JsonElement element, out long value)
    {
        value = 0;
        if (element.ValueKind != JsonValueKind.Number) { return false; }
        if (element.TryGetInt64(out value)) { return true; }

        var raw = element.GetRawText();
        var negative = raw[0] == '-';
        var text = negative ? raw[1..] : raw;
        var exponentIndex = text.IndexOfAny(['e', 'E']);
        var mantissa = exponentIndex < 0 ? text : text[..exponentIndex];
        var decimalPoint = mantissa.IndexOf('.');
        var fractionalDigits = decimalPoint < 0 ? 0 : mantissa.Length - decimalPoint - 1;
        var digits = mantissa.Replace(".", "", StringComparison.Ordinal).TrimStart('0');
        if (digits.Length == 0) { return true; }
        var exponent = 0;
        if (exponentIndex >= 0 && !int.TryParse(text[(exponentIndex + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent))
        {
            return false;
        }
        var scale = (long)fractionalDigits - exponent;
        if (scale > 0)
        {
            if (scale >= digits.Length || digits.AsSpan(digits.Length - (int)scale).IndexOfAnyExcept('0') >= 0) { return false; }
            digits = digits[..(digits.Length - (int)scale)];
        }
        else if (scale < 0)
        {
            if (-scale > 19 || digits.Length - scale > 19) { return false; }
            digits += new string('0', (int)-scale);
        }
        return long.TryParse(negative ? "-" + digits : digits, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }

    private static bool ValidNumbers(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Number => TryReadInt64(element, out _),
        JsonValueKind.Object => element.EnumerateObject().All(property => ValidNumbers(property.Value)),
        JsonValueKind.Array => element.EnumerateArray().All(ValidNumbers),
        _ => true,
    };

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
