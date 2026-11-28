using System.Runtime.CompilerServices;
using SearchService.Application.Search;
using SearchService.Application.Search.Advanced;

[assembly: InternalsVisibleTo("SearchService.Api")]
[assembly: InternalsVisibleTo("SearchService.Api.Tests")]
[assembly: InternalsVisibleTo("SearchService.Infrastructure")]

namespace SearchService.Application.Abstractions;

internal interface ICandidateQueryExecutor
{
    Task<CandidateResult> ExecuteAsync(TextCandidateRequest request, SimpleQuery query, CandidateExecutionContext context,
        CancellationToken cancellationToken);
    Task<CandidateResult> ExecuteAsync(TextCandidateRequest request, AdvancedQuery query, CandidateExecutionContext context,
        CancellationToken cancellationToken);
    Task<CandidateResult> ExecuteAsync(MoreLikeCandidateRequest request, CandidateExecutionContext context,
        CancellationToken cancellationToken);
}

internal interface ICandidateContinuation
{
    CandidateFailure? ReadContinuation(CandidateRequest request, ref CandidateExecutionContext context);
}
