using System.Text.Json;
using System.Text.Json.Nodes;
using SearchService.Application.Search;

namespace SearchService.Api.Contracts;

public static partial class CandidateJson
{
    // Duplicate rejection is a defensive interoperability policy shared with the ACL reader.
    private static readonly JsonDocumentOptions s_options = new() { AllowDuplicateProperties = false };

    public static CandidateRequest ReadRequest(ReadOnlyMemory<byte> utf8)
    {
        var request = ReadRequestShape(utf8);
        CheckRequest(request);
        return request;
    }

    internal static CandidateRequest ReadRequestShape(ReadOnlyMemory<byte> utf8)
    {
        using var document = Parse(utf8);
        var root = document.RootElement;
        var mode = Symbol<SearchMode>(Required(root, "mode"), "mode");
        bool moreLike = mode == SearchMode.MoreLike;
        if (moreLike)
        {
            CheckObject(root, "mode", "seedRootDocumentId", "limit", "cursor");
        }
        else
        {
            CheckObject(root, "mode", "queryText", "limit", "cursor", "sort");
        }

        int limit = (int)Integer(Required(root, "limit"), "limit", 1, 1000);
        string? cursor = root.TryGetProperty("cursor", out var token) ? Text(token, "cursor") : null;
        return moreLike
            ? new MoreLikeCandidateRequest(Integer(Required(root, "seedRootDocumentId"), "seedRootDocumentId", 1), limit, cursor)
            : new TextCandidateRequest(mode, Text(Required(root, "queryText"), "queryText"), limit,
                root.TryGetProperty("sort", out var sort) ? ReadSort(sort) : null, cursor);
    }

    private static CandidateSort ReadSort(JsonElement sort)
    {
        CheckObject(sort, "field", "direction");
        return new(Symbol<SortField>(Required(sort, "field"), "sort.field"),
            Symbol<SortDirection>(Required(sort, "direction"), "sort.direction"));
    }

    public static byte[] WriteRequest(CandidateRequest request)
    {
        CheckRequest(request);
        var root = new JsonObject { ["mode"] = Name(request.Mode), ["limit"] = request.Limit };
        if (request is TextCandidateRequest text)
        {
            root["queryText"] = text.QueryText;
            if (text.Sort is { } sort)
            {
                root["sort"] = new JsonObject { ["field"] = Name(sort.Field), ["direction"] = Name(sort.Direction) };
            }
        }
        else if (request is MoreLikeCandidateRequest seed)
        {
            root["seedRootDocumentId"] = seed.SeedRootDocumentId;
        }
        if (request.Cursor is not null)
        {
            root["cursor"] = request.Cursor;
        }
        return JsonSerializer.SerializeToUtf8Bytes(root);
    }

    private static void CheckRequest(CandidateRequest request)
    {
        if (CandidateValidation.Validate(request) is [var first, ..])
        {
            throw FieldError(first.Field, first.Message);
        }
    }

    private static JsonDocument Parse(ReadOnlyMemory<byte> utf8)
    {
        try
        {
            return JsonDocument.Parse(utf8, s_options);
        }
        catch (InvalidOperationException)
        {
            // Duplicate detection decodes escaped names before the shape reader runs.
            throw new JsonException("Invalid Unicode in JSON property name.");
        }
    }

    private static void CheckObject(JsonElement value, params ReadOnlySpan<string> allowed)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Expected an object.");
        }
        foreach (var property in value.EnumerateObject())
        {
            if (!HasAllowedName(property, allowed))
            {
                throw new JsonException("Unexpected candidate contract property.");
            }
        }
    }

    private static bool HasAllowedName(JsonProperty property, ReadOnlySpan<string> allowed)
    {
        foreach (string name in allowed)
        {
            if (property.NameEquals(name))
            {
                return true;
            }
        }
        return false;
    }

    private static JsonElement Required(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var value))
        {
            throw FieldError(name, $"Missing required property {name}.");
        }
        return value;
    }

    private static string Text(JsonElement value, string field)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            throw FieldError(field, $"Expected a string for {field}.");
        }
        try
        {
            return value.GetString()!;
        }
        catch (InvalidOperationException)
        {
            throw FieldError(field, $"Invalid Unicode in {field}.");
        }
    }

    private static JsonException FieldError(string field, string message) => new(message, field, null, null);

    private static string Name<T>(T value) where T : struct, Enum =>
        JsonNamingPolicy.SnakeCaseUpper.ConvertName(value.ToString());

    private static class Symbols<T> where T : struct, Enum
    {
        internal static readonly Dictionary<string, T> Values = Enum.GetValues<T>().ToDictionary(Name);
    }

    private static T Symbol<T>(JsonElement value, string field) where T : struct, Enum =>
        Symbols<T>.Values.TryGetValue(Text(value, field), out var result)
            ? result : throw FieldError(field, $"Unsupported value for {field}.");
}
