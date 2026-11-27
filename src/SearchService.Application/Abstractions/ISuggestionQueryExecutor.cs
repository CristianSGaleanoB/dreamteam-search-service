using SearchService.Application.Search;

namespace SearchService.Application.Abstractions;

internal interface ISuggestionQueryExecutor
{
    /// <param name="word">The folded prefix, or null when no indexed word can start with the request prefix.</param>
    Task<SearchOutcome<SuggestionPage>> SuggestAsync(SuggestTermsRequest request, string? word, CandidateExecutionContext context,
        CancellationToken cancellationToken);
    Task<SearchOutcome<SupportingDocumentsPage>> SupportingDocumentsAsync(SupportingDocumentsRequest request,
        CandidateExecutionContext context, CancellationToken cancellationToken);
}
