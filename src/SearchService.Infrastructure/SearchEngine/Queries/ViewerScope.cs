using System.Text.Json.Nodes;
using SearchService.Application.Search;
using SearchService.Infrastructure.SearchIndex;

namespace SearchService.Infrastructure.SearchEngine.Queries;

/// <summary>
/// A restricted viewer in the compact, canonical form that travels inside session tokens and binds cursors.
/// Null stands for an unrestricted viewer.
/// </summary>
internal sealed record ViewerScope(long UserId, byte[] GroupDeltas)
{
    internal static ViewerScope? From(SuggestionViewer viewer) => viewer switch
    {
        SuggestionViewer.Unrestricted => null,
        SuggestionViewer.Restricted restricted => new(restricted.UserId, Pack(restricted.GroupIds)),
        _ => throw new ArgumentOutOfRangeException(nameof(viewer)),
    };

    /// <summary>The filter that keeps only the roots this viewer may see.</summary>
    internal JsonObject Filter() => new()
    {
        ["terms"] = new JsonObject
        {
            [SearchIndexDefinition.VisibilityField] =
                new JsonArray([.. VisibilityKeys.ForViewer(UserId, Unpack()).Select(key => (JsonNode?)JsonValue.Create(key))]),
        },
    };

    // Sorted distinct identifiers stored as variable-length differences, so 1,000 groups fit in a token.
    private static byte[] Pack(IEnumerable<long> ids)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        long previous = 0;
        foreach (var id in ids.Distinct().Order())
        {
            writer.Write7BitEncodedInt64(id - previous);
            previous = id;
        }
        writer.Flush();
        return buffer.ToArray();
    }

    private IEnumerable<long> Unpack()
    {
        using var reader = new BinaryReader(new MemoryStream(GroupDeltas));
        long id = 0;
        while (reader.BaseStream.Position < reader.BaseStream.Length) { yield return id += reader.Read7BitEncodedInt64(); }
    }
}
