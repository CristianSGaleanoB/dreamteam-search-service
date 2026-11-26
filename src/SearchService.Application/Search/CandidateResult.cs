using SearchService.Application.Search.Advanced;

namespace SearchService.Application.Search;

public enum CandidateFailure
{
    InvalidRequest,
    QueryValidation,
    InvalidContinuation,
    ExpiredContinuation,
    CapabilityUnavailable,
    DependencyUnavailable,
    Overload,
    DeadlineElapsed,
    InternalFailure,
}

public abstract record CandidateResult
{
    private CandidateResult() { }

    public sealed record Success(CandidatePage Page) : CandidateResult;
    public sealed record Failure(CandidateFailure Kind, IReadOnlyList<ValidationIssue>? Issues = null) : CandidateResult
    {
        internal IReadOnlyList<QueryIssue>? QueryIssues { get; init; }
    }
}

/// <summary>The caller must be established by a trusted service authentication boundary.</summary>
public sealed record CandidateExecutionContext(string TrustedCallerId, Guid CorrelationId, DateTimeOffset? Deadline)
{
    internal TemporalContext? Temporal { get; init; }
    internal CandidatePosition? Position { get; init; }
}

internal abstract record CandidatePosition;
