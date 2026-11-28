using System.Buffers;
using System.Text;

namespace SearchService.Application.Search;

public sealed record ValidationIssue(string Field, string Message);

public static class CandidateValidation
{
    public static IReadOnlyList<ValidationIssue> Validate(CandidateRequest request)
    {
        var issues = new List<ValidationIssue>();
        if (request.Limit is < 1 or > 1000)
        {
            issues.Add(new("limit", "Expected an integer between 1 and 1000."));
        }
        if (request.Cursor is not null && !ValidText(request.Cursor, allowEmpty: false))
        {
            issues.Add(new("cursor", "Expected 1 to 4096 Unicode code points."));
        }

        switch (request)
        {
            case TextCandidateRequest text:
                if (text.Mode is not (SearchMode.Text or SearchMode.Title or SearchMode.Advanced))
                {
                    issues.Add(new("mode", "Expected a textual search mode."));
                }
                if (!ValidText(text.QueryText, allowEmpty: true))
                {
                    issues.Add(new("queryText", "Expected text of at most 4096 Unicode code points."));
                }
                if (text.Sort is { } sort)
                {
                    if (!Enum.IsDefined(sort.Field))
                    {
                        issues.Add(new("sort.field", "Unknown sort field."));
                    }
                    if (!Enum.IsDefined(sort.Direction))
                    {
                        issues.Add(new("sort.direction", "Unknown sort direction."));
                    }
                }
                break;
            case MoreLikeCandidateRequest seed when seed.Mode == SearchMode.MoreLike:
                if (seed.SeedRootDocumentId < 1)
                {
                    issues.Add(new("seedRootDocumentId", "Expected a positive root identifier."));
                }
                break;
            default:
                issues.Add(new("mode", "Invalid candidate request variant."));
                break;
        }
        return issues.AsReadOnly();
    }

    internal static bool ValidText(string? value, bool allowEmpty, int maximumLength = 4096)
    {
        if (value is null || (!allowEmpty && value.Length == 0))
        {
            return false;
        }

        var remaining = value.AsSpan();
        int count = 0;
        while (!remaining.IsEmpty)
        {
            if (++count > maximumLength || Rune.DecodeFromUtf16(remaining, out _, out int consumed) != OperationStatus.Done)
            {
                return false;
            }
            remaining = remaining[consumed..];
        }
        return true;
    }
}
