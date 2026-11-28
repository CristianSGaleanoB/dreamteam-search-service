using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using SearchService.Application.Search;

namespace SearchService.Api.Contracts;

// Highlight and suggestion shapes. They share the strict readers used for candidates.
public static partial class CandidateJson
{
    internal static HighlightRequest ReadHighlightRequest(ReadOnlyMemory<byte> utf8)
    {
        using var document = Parse(utf8);
        var root = document.RootElement;
        var mode = Symbol<SearchMode>(Required(root, "mode"), "mode");
        if (mode == SearchMode.MoreLike) { throw FieldError("mode", "MORE_LIKE has no highlights."); }
        CheckObject(root, "mode", "queryText", "rootDocumentIds");
        var ids = Required(root, "rootDocumentIds");
        if (ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() > HighlightRequest.MaximumRoots)
        {
            throw FieldError("rootDocumentIds", "Expected at most 100 root identifiers.");
        }
        return new(mode, Text(Required(root, "queryText"), "queryText"),
            [.. ids.EnumerateArray().Select(id => Integer(id, "rootDocumentId", 1))]);
    }

    internal static SuggestTermsRequest ReadSuggestRequest(ReadOnlyMemory<byte> utf8)
    {
        using var document = Parse(utf8);
        var root = document.RootElement;
        CheckObject(root, "prefix", "limit", "viewer", "sessionToken", "cursor");
        return new(Text(Required(root, "prefix"), "prefix"), (int)Integer(Required(root, "limit"), "limit", 1, 1000),
            ReadViewer(Required(root, "viewer")), Optional(root, "sessionToken"), Optional(root, "cursor"));
    }

    // Exactly one of {"unrestricted": true} or {"userId", "groupIds"}.
    private static SuggestionViewer ReadViewer(JsonElement viewer)
    {
        if (viewer.ValueKind == JsonValueKind.Object && viewer.TryGetProperty("unrestricted", out var unrestricted))
        {
            CheckObject(viewer, "unrestricted");
            return unrestricted.ValueKind == JsonValueKind.True
                ? new SuggestionViewer.Unrestricted()
                : throw FieldError("viewer", "Expected unrestricted to be true.");
        }
        CheckObject(viewer, "userId", "groupIds");
        var groups = Required(viewer, "groupIds");
        if (groups.ValueKind != JsonValueKind.Array || groups.GetArrayLength() > SuggestionViewer.MaximumGroups)
        {
            throw FieldError("viewer.groupIds", "Expected at most 1000 group identifiers.");
        }
        return new SuggestionViewer.Restricted(Integer(Required(viewer, "userId"), "viewer.userId", 1),
            [.. groups.EnumerateArray().Select(id => Integer(id, "viewer.groupIds", 1))]);
    }

    internal static SupportingDocumentsRequest ReadSupportRequest(ReadOnlyMemory<byte> utf8)
    {
        using var document = Parse(utf8);
        var root = document.RootElement;
        CheckObject(root, "sessionToken", "termToken", "limit", "cursor");
        return new(Text(Required(root, "sessionToken"), "sessionToken"), Text(Required(root, "termToken"), "termToken"),
            (int)Integer(Required(root, "limit"), "limit", 1, 1000), Optional(root, "cursor"));
    }

    internal static byte[] WriteHighlights(IReadOnlyList<HighlightHit> hits)
    {
        var items = new JsonArray();
        foreach (var hit in hits)
        {
            var highlights = new JsonObject();
            if (hit.Content is not null) { highlights["content"] = hit.Content; }
            if (hit.Notes is not null) { highlights["notes"] = hit.Notes; }
            items.Add(new JsonObject { ["rootDocumentId"] = hit.RootDocumentId, ["highlights"] = highlights });
        }
        return JsonSerializer.SerializeToUtf8Bytes(new JsonObject { ["hits"] = items });
    }

    internal static byte[] WriteSuggestions(SuggestionPage page) => JsonSerializer.SerializeToUtf8Bytes(new JsonObject
    {
        ["sessionToken"] = page.SessionToken,
        ["expiresAt"] = page.ExpiresAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        ["suggestions"] = new JsonArray([.. page.Suggestions.Select(item =>
            (JsonNode?)new JsonObject
            {
                ["term"] = item.Term,
                ["termToken"] = item.TermToken,
                ["documentCount"] = item.DocumentCount,
            })]),
        ["hasMore"] = page.NextCursor is not null,
        ["nextCursor"] = page.NextCursor,
    });

    internal static byte[] WriteSupportingDocuments(SupportingDocumentsPage page) => JsonSerializer.SerializeToUtf8Bytes(new JsonObject
    {
        ["rootDocumentIds"] = new JsonArray([.. page.RootDocumentIds.Select(id => (JsonNode?)JsonValue.Create(id))]),
        ["hasMore"] = page.NextCursor is not null,
        ["nextCursor"] = page.NextCursor,
    });

    private static string? Optional(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) ? Text(value, name) : null;
}
