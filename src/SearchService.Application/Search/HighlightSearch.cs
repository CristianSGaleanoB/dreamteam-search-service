using SearchService.Application.Abstractions;
using SearchService.Application.Search.Advanced;

namespace SearchService.Application.Search;

internal sealed class HighlightSearch(IHighlightQueryExecutor executor)
{
    public async Task<SearchOutcome<IReadOnlyList<HighlightHit>>> HighlightAsync(HighlightRequest request,
        CandidateExecutionContext context, CancellationToken cancellationToken, TemporalContext? temporal = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Validate(request) is { } issue)
        {
            return new CandidateResult.Failure(CandidateFailure.InvalidRequest, [issue]);
        }
        if (request.Mode != SearchMode.Advanced)
        {
            var terms = request.Mode == SearchMode.Text ? HighlightTerms.ForText(request.QueryText) : HighlightTerms.ForTitle();
            return await executor.HighlightAsync(request, SimpleQueryCompiler.Compile(request.Mode, request.QueryText), terms,
                context, cancellationToken);
        }
        var (query, failure) = CandidateSearch.ParseAdvanced(request.QueryText, temporal, cancellationToken);
        return failure is not null ? failure
            : await executor.HighlightAsync(request, query!, HighlightTerms.ForAdvanced(query!), context, cancellationToken);
    }

    private static ValidationIssue? Validate(HighlightRequest request)
    {
        if (request.Mode is not (SearchMode.Text or SearchMode.Title or SearchMode.Advanced))
        {
            return new("mode", "Expected a textual search mode.");
        }
        if (!CandidateValidation.ValidText(request.QueryText, allowEmpty: true))
        {
            return new("queryText", "Expected text of at most 4096 Unicode code points.");
        }
        var roots = request.RootDocumentIds;
        return roots.Count is < 1 or > HighlightRequest.MaximumRoots || roots.Any(id => id < 1) || roots.Distinct().Count() != roots.Count
            ? new("rootDocumentIds", "Expected 1 to 100 unique positive root identifiers.")
            : null;
    }
}
