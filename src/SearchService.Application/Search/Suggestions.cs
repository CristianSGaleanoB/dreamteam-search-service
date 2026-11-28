namespace SearchService.Application.Search;

/// <summary>Whose visibility narrows suggestions. Not an authorization decision: Paperless still checks.</summary>
public abstract record SuggestionViewer
{
    public const int MaximumGroups = 1000;

    private SuggestionViewer() { }

    public sealed record Unrestricted : SuggestionViewer;

    public sealed record Restricted(long UserId, IReadOnlyList<long> GroupIds) : SuggestionViewer;
}

public sealed record SuggestTermsRequest(string Prefix, int Limit, SuggestionViewer Viewer, string? SessionToken = null,
    string? Cursor = null);

public sealed record SupportingDocumentsRequest(string SessionToken, string TermToken, int Limit, string? Cursor = null);

/// <param name="DocumentCount">Roots visible to the viewer that contain the term.</param>
public sealed record TermSuggestion(string Term, string TermToken, long DocumentCount);

public sealed record SuggestionPage(string SessionToken, DateTimeOffset ExpiresAt, IReadOnlyList<TermSuggestion> Suggestions,
    string? NextCursor);

/// <summary>Roots that contained the term in the snapshot; not an authorization decision.</summary>
public sealed record SupportingDocumentsPage(IReadOnlyList<long> RootDocumentIds, string? NextCursor);
