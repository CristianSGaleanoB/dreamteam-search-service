using System.Text.Json;
using SearchService.Application.Indexing;

namespace SearchService.Infrastructure.SearchIndex;

/// <summary>
/// The legacy Paperless view rule as index keywords: a root is visible when it has no owner, or the user
/// owns it, or the user or one of the user's groups may view it. A root indexed without permission fields
/// has no key, so no restricted viewer matches it.
/// </summary>
internal static class VisibilityKeys
{
    /// <summary>Accepted in a document snapshot; replaced in the projection by its keys.</summary>
    internal static readonly string[] SourceFields = ["ownerId", "viewerUserIds", "viewerGroupIds"];

    private const string Everyone = "all";

    private static string User(long id) => $"u:{id}";

    private static string Group(long id) => $"g:{id}";

    internal static IEnumerable<string> ForViewer(long userId, IEnumerable<long> groupIds) =>
        [Everyone, User(userId), .. groupIds.Select(Group)];

    /// <summary>The keys of a validated snapshot, or null when it carries no permission fields.</summary>
    internal static IReadOnlyList<string>? ForDocument(JsonElement payload)
    {
        if (!payload.TryGetProperty("ownerId", out var owner)) { return null; }
        if (owner.ValueKind == JsonValueKind.Null) { return [Everyone]; }
        return [.. Ids(payload.GetProperty("viewerUserIds")).Prepend(Id(owner)).Select(User)
            .Concat(Ids(payload.GetProperty("viewerGroupIds")).Select(Group)).Distinct()];
    }

    private static IEnumerable<long> Ids(JsonElement array) => array.EnumerateArray().Select(Id);

    private static long Id(JsonElement value) => IndexingValidation.TryReadInt64(value, out long id)
        ? id : throw new InvalidOperationException("Validated permission identifier is missing.");
}
