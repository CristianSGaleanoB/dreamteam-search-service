using System.Text.Json.Nodes;
using SearchService.Application.Search;

namespace SearchService.Infrastructure.SearchEngine.Queries;

internal static class CandidateOrdering
{
    // The v2 timestamp fields lose sub-millisecond precision.
    internal static bool IsSupported(CandidateSort sort) =>
        Enum.IsDefined(sort.Direction) && sort.Field is SortField.Relevance or SortField.Created or SortField.NumNotes
            or SortField.ArchiveSerialNumber or SortField.PageCount or SortField.Added or SortField.Modified;

    internal static bool NeedsMaxValueDisambiguation(CandidateSort sort) =>
        sort is { Field: SortField.PageCount, Direction: SortDirection.Asc };

    internal static long MissingValue(SortDirection direction) =>
        direction == SortDirection.Asc ? long.MaxValue : -1;

    internal static JsonArray Build(CandidateSort sort)
    {
        string field = sort.Field switch
        {
            SortField.Relevance => "_score",
            SortField.Created => "created",
            SortField.ArchiveSerialNumber => "asn",
            SortField.PageCount => "page_count",
            SortField.Added => "added_epoch_micros",
            SortField.Modified => "modified_epoch_micros",
            SortField.NumNotes => "num_notes",
            _ => throw new ArgumentOutOfRangeException(nameof(sort)),
        };
        var primary = new JsonObject { ["order"] = sort.Direction == SortDirection.Asc ? "asc" : "desc" };
        if (sort.Field is SortField.ArchiveSerialNumber or SortField.PageCount)
        {
            primary["missing"] = MissingValue(sort.Direction);
        }
        var clauses = new JsonArray(new JsonObject { [field] = primary });
        if (NeedsMaxValueDisambiguation(sort))
        {
            // Page counts span the entire nonnegative long range. At MaxValue the second
            // doc-value comparison puts a real maximum before a missing value (-1).
            clauses.Add(new JsonObject { [field] = new JsonObject { ["order"] = "desc", ["missing"] = -1 } });
        }
        clauses.Add(new JsonObject { ["root_id"] = new JsonObject { ["order"] = "asc" } });
        return clauses;
    }
}
