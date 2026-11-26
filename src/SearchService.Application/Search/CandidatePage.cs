namespace SearchService.Application.Search;

public sealed class CandidateHit
{
    public CandidateHit(long rootDocumentId, long candidateRank, double? score = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rootDocumentId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(candidateRank);
        if (score.HasValue && !double.IsFinite(score.Value))
        {
            throw new ArgumentOutOfRangeException(nameof(score));
        }
        RootDocumentId = rootDocumentId;
        CandidateRank = candidateRank;
        Score = score;
    }

    public long RootDocumentId { get; }
    public long CandidateRank { get; }
    public double? Score { get; }
}

public enum CountRelation { Exact, AtLeast }

/// <summary>Count of candidates before Paperless authorization.</summary>
public sealed class CandidateCount
{
    public CandidateCount(long value, CountRelation relation)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        if (!Enum.IsDefined(relation))
        {
            throw new ArgumentOutOfRangeException(nameof(relation));
        }
        Value = value;
        Relation = relation;
    }

    public long Value { get; }
    public CountRelation Relation { get; }
}

public sealed class CandidatePage
{
    public CandidatePage(IEnumerable<CandidateHit> hits, string? nextCursor, CandidateCount? candidateCount = null)
    {
        if (nextCursor is not null && !CandidateValidation.ValidText(nextCursor, allowEmpty: false))
        {
            throw new ArgumentException("Expected a valid continuation token.", nameof(nextCursor));
        }

        Hits = Array.AsReadOnly(hits.ToArray());
        if (Hits.Contains(null!))
        {
            throw new ArgumentException("Expected candidate hits.", nameof(hits));
        }
        NextCursor = nextCursor;
        CandidateCount = candidateCount;
    }

    public IReadOnlyList<CandidateHit> Hits { get; }
    public bool HasMore => NextCursor is not null;
    public string? NextCursor { get; }
    public CandidateCount? CandidateCount { get; }
}
