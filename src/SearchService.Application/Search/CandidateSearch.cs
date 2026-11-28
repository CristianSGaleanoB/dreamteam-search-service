using SearchService.Application.Abstractions;
using SearchService.Application.Search.Advanced;

namespace SearchService.Application.Search;

internal sealed class CandidateSearch(ICandidateQueryExecutor executor)
{
    public async Task<CandidateResult> SearchAsync(CandidateRequest request, CandidateExecutionContext context,
        CancellationToken cancellationToken, TemporalContext? temporal = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var issues = CandidateValidation.Validate(request);
        if (issues.Count > 0)
        {
            return new CandidateResult.Failure(CandidateFailure.InvalidRequest, issues);
        }
        context = context with { Temporal = temporal };
        if (request.Cursor is not null && executor is ICandidateContinuation reader
            && reader.ReadContinuation(request, ref context) is { } failure)
        {
            return new CandidateResult.Failure(failure);
        }
        CandidateResult result;
        switch (request)
        {
            case MoreLikeCandidateRequest similar:
                result = await executor.ExecuteAsync(similar, context, cancellationToken);
                break;
            case TextCandidateRequest { Mode: SearchMode.Advanced } advanced:
                var (query, invalid) = ParseAdvanced(advanced.QueryText, context.Temporal, cancellationToken);
                if (invalid is not null) { return invalid; }
                result = await executor.ExecuteAsync(advanced, query!, context, cancellationToken);
                break;
            case TextCandidateRequest text:
                result = await executor.ExecuteAsync(text, SimpleQueryCompiler.Compile(text), context, cancellationToken);
                break;
            default:
                return new CandidateResult.Failure(CandidateFailure.CapabilityUnavailable);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    internal static (AdvancedQuery? Query, CandidateResult.Failure? Failure) ParseAdvanced(string queryText,
        TemporalContext? temporal, CancellationToken cancellationToken) =>
        AdvancedParser.Parse(queryText, temporal, cancellationToken) switch
        {
            ParseResult.Valid valid => (valid.Query, null),
            ParseResult.Invalid invalid => (null, new(CandidateFailure.QueryValidation) { QueryIssues = invalid.Issues }),
            _ => (null, new(CandidateFailure.CapabilityUnavailable)),
        };
}
