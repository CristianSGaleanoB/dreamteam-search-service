using System.Text.Json;
using System.Text.Json.Nodes;
using SearchService.Application.Search;

namespace SearchService.Api.Contracts;

public static partial class CandidateJson
{
    public static CandidatePage ReadPage(ReadOnlyMemory<byte> utf8)
    {
        using var document = Parse(utf8);
        var root = document.RootElement;
        CheckObject(root, "hits", "hasMore", "nextCursor", "candidateCount");
        var hits = Required(root, "hits");
        if (hits.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("Expected a hits array.");
        }

        var cursor = Required(root, "nextCursor");
        string? nextCursor = cursor.ValueKind == JsonValueKind.Null ? null : Text(cursor, "nextCursor");
        var expected = nextCursor is null ? JsonValueKind.False : JsonValueKind.True;
        if (Required(root, "hasMore").ValueKind != expected)
        {
            throw new JsonException("Invalid hasMore for nextCursor.");
        }
        CandidateCount? count = null;
        if (root.TryGetProperty("candidateCount", out var element))
        {
            CheckObject(element, "value", "relation");
            count = new(Integer(Required(element, "value"), "candidateCount.value", 0),
                Symbol<CountRelation>(Required(element, "relation"), "candidateCount.relation"));
        }
        try
        {
            return new CandidatePage(hits.EnumerateArray().Select(ReadHit), nextCursor, count);
        }
        catch (ArgumentException ex) when (ex.ParamName == "nextCursor")
        {
            throw new JsonException("Invalid nextCursor.");
        }
    }

    private static CandidateHit ReadHit(JsonElement hit)
    {
        CheckObject(hit, "rootDocumentId", "candidateRank", "score");
        return new(Integer(Required(hit, "rootDocumentId"), "rootDocumentId", 1),
            Integer(Required(hit, "candidateRank"), "candidateRank", 1),
            hit.TryGetProperty("score", out var value) ? Score(value) : null);
    }

    public static byte[] WritePage(CandidatePage page)
    {
        var hits = new JsonArray();
        foreach (var hit in page.Hits)
        {
            var item = new JsonObject { ["rootDocumentId"] = hit.RootDocumentId, ["candidateRank"] = hit.CandidateRank };
            if (hit.Score is { } score)
            {
                item["score"] = score;
            }
            hits.Add(item);
        }
        var root = new JsonObject { ["hits"] = hits, ["hasMore"] = page.HasMore, ["nextCursor"] = page.NextCursor };
        if (page.CandidateCount is { } count)
        {
            root["candidateCount"] = new JsonObject { ["value"] = count.Value, ["relation"] = Name(count.Relation) };
        }
        return JsonSerializer.SerializeToUtf8Bytes(root);
    }
}
