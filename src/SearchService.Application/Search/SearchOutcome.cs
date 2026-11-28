namespace SearchService.Application.Search;

/// <summary>Either a value or the same typed failure used by candidate search.</summary>
internal sealed record SearchOutcome<T>(T? Value, CandidateResult.Failure? Failure) where T : class
{
    public static implicit operator SearchOutcome<T>(T value) => new(value, null);
    public static implicit operator SearchOutcome<T>(CandidateResult.Failure failure) => new(null, failure);
    public static implicit operator SearchOutcome<T>(CandidateFailure kind) => new(null, new CandidateResult.Failure(kind));
}
