using System.Text.Json;
using SearchService.Application.Search;

namespace SearchService.Infrastructure.SearchEngine.Queries;

internal sealed record SnapshotPosition(string Pit, JsonElement After, long Rank, long Total, bool Exact,
    long Expires, DateTimeOffset? Reference, string? Zone, string? SeedVersion = null) : CandidatePosition, IExpiringState;

internal sealed class CandidateCursor(string? configuredKey, SearchProvider provider, string? alias, string? endpoint)
{
    private const string Purpose = "candidate-cursor-v1";
    private readonly ProtectedTokens _tokens = new(configuredKey);

    private object Binding(CandidateRequest request, string caller) => request switch
    {
        TextCandidateRequest text => new
        {
            purpose = Purpose,
            provider,
            alias,
            endpoint,
            caller,
            text.Mode,
            text.QueryText,
            text.Limit,
            text.EffectiveSort,
        },
        MoreLikeCandidateRequest similar => new
        {
            purpose = Purpose,
            provider,
            alias,
            endpoint,
            caller,
            similar.Mode,
            similar.SeedRootDocumentId,
            similar.Limit,
        },
        _ => throw new ArgumentOutOfRangeException(nameof(request)),
    };

    internal string? Protect(SnapshotPosition state, CandidateRequest request, string caller) =>
        string.IsNullOrWhiteSpace(caller) ? null : _tokens.Seal(state, Binding(request, caller));

    internal CandidateFailure? Read(CandidateRequest request, string caller, out SnapshotPosition? state)
    {
        state = null;
        if (_tokens.Available && string.IsNullOrWhiteSpace(caller)) { return CandidateFailure.InvalidContinuation; }
        return _tokens.Open(request.Cursor, Binding(request, caller), DateTimeOffset.UtcNow, out state);
    }
}
