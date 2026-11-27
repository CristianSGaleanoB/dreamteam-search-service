namespace SearchService.Application.Search;

public sealed record SuggestTermsRequest(string Prefix, int Limit, string? SessionToken = null, string? Cursor = null);

public sealed record SupportingDocumentsRequest(string SessionToken, string TermToken, int Limit, string? Cursor = null);

public sealed record TermSuggestion(string Term, string TermToken);

public sealed record SuggestionPage(string SessionToken, DateTimeOffset ExpiresAt, IReadOnlyList<TermSuggestion> Suggestions,
    string? NextCursor);

/// <summary>Roots that contained the term in the snapshot; not an authorization decision.</summary>
public sealed record SupportingDocumentsPage(IReadOnlyList<long> RootDocumentIds, string? NextCursor);
