using SearchService.Application.Abstractions;

namespace SearchService.Application.Search;

internal sealed class SuggestionSearch(ISuggestionQueryExecutor executor)
{
    public async Task<SearchOutcome<SuggestionPage>> SuggestAsync(SuggestTermsRequest request, CandidateExecutionContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!CandidateValidation.ValidText(request.Prefix, allowEmpty: true) || request.Limit is < 1 or > 1000)
        {
            return CandidateFailure.InvalidRequest;
        }
        // A continuation carries both tokens; a first request carries neither.
        if ((request.SessionToken is null) != (request.Cursor is null)
            || request.SessionToken is not null && !(ValidSessionToken(request.SessionToken) && ValidToken(request.Cursor!)))
        {
            return CandidateFailure.InvalidContinuation;
        }
        return await executor.SuggestAsync(request, AutocompleteWords.Prefix(request.Prefix), context, cancellationToken);
    }

    public async Task<SearchOutcome<SupportingDocumentsPage>> SupportingDocumentsAsync(SupportingDocumentsRequest request,
        CandidateExecutionContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Limit is < 1 or > 1000) { return CandidateFailure.InvalidRequest; }
        if (!ValidSessionToken(request.SessionToken) || !ValidToken(request.TermToken)
            || request.Cursor is not null && !ValidToken(request.Cursor))
        {
            return CandidateFailure.InvalidContinuation;
        }
        return await executor.SupportingDocumentsAsync(request, context, cancellationToken);
    }

    private static bool ValidSessionToken(string token) => CandidateValidation.ValidText(token, allowEmpty: false, maximumLength: 32768);

    private static bool ValidToken(string token) => CandidateValidation.ValidText(token, allowEmpty: false);
}
