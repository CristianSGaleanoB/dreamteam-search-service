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
        if (request is TextCandidateRequest { Mode: SearchMode.Advanced } advanced)
        {
            var parsed = AdvancedParser.Parse(advanced.QueryText, context.Temporal, cancellationToken);
            if (parsed is ParseResult.Invalid invalid)
            {
                return new CandidateResult.Failure(CandidateFailure.QueryValidation) { QueryIssues = invalid.Issues };
            }
            if (parsed is not ParseResult.Valid valid)
            {
                return new CandidateResult.Failure(CandidateFailure.CapabilityUnavailable);
            }
            var advancedResult = await executor.ExecuteAsync(advanced, valid.Query, context, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return advancedResult;
        }
        if (request is not TextCandidateRequest { Mode: SearchMode.Text or SearchMode.Title } text)
        {
            return new CandidateResult.Failure(CandidateFailure.CapabilityUnavailable);
        }

        var result = await executor.ExecuteAsync(text, SimpleQueryCompiler.Compile(text), context, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }
}
