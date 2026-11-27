using SearchService.Application.Search;
using SearchService.Application.Search.Advanced;

namespace SearchService.Application.Abstractions;

internal interface IHighlightQueryExecutor
{
    Task<SearchOutcome<IReadOnlyList<HighlightHit>>> HighlightAsync(HighlightRequest request, SimpleQuery query,
        HighlightTerms terms, CandidateExecutionContext context, CancellationToken cancellationToken);
    Task<SearchOutcome<IReadOnlyList<HighlightHit>>> HighlightAsync(HighlightRequest request, AdvancedQuery query,
        HighlightTerms terms, CandidateExecutionContext context, CancellationToken cancellationToken);
}
