using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using SearchService.Application.Search;

namespace SearchService.Infrastructure.SearchEngine.Queries;

internal sealed record SnapshotPosition(string Pit, JsonElement After, long Rank, long Total, bool Exact,
    long Expires, DateTimeOffset? Reference, string? Zone) : CandidatePosition;

internal sealed class CandidateCursor(string? configuredKey, SearchProvider provider, string? alias, string? endpoint)
{
    private const int MaximumLength = 4096;
    private readonly byte[]? _key = DecodeKey(configuredKey);

    private static byte[]? DecodeKey(string? value)
    {
        var key = new byte[32];
        return value is { Length: 44 } && Convert.TryFromBase64String(value, key, out int size) && size == key.Length ? key : null;
    }

    private byte[] Binding(TextCandidateRequest request, string caller) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            purpose = "candidate-cursor-v1",
            provider,
            alias,
            endpoint,
            caller,
            request.Mode,
            request.QueryText,
            request.Limit,
            request.EffectiveSort,
        });

    internal string? Protect(SnapshotPosition state, TextCandidateRequest request, string caller)
    {
        if (_key is null || string.IsNullOrWhiteSpace(caller)) { return null; }
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(state);
        if (plaintext.Length > 3040) { return null; }
        var bytes = new byte[28 + plaintext.Length];
        RandomNumberGenerator.Fill(bytes.AsSpan(0, 12));
        using var aes = new AesGcm(_key, 16);
        aes.Encrypt(bytes.AsSpan(0, 12), plaintext, bytes.AsSpan(28), bytes.AsSpan(12, 16), Binding(request, caller));
        return "1." + WebEncoders.Base64UrlEncode(bytes);
    }

    internal CandidateFailure? Read(TextCandidateRequest request, string caller, out SnapshotPosition? state)
    {
        state = null;
        if (_key is null) { return CandidateFailure.CapabilityUnavailable; }
        var token = request.Cursor;
        if (string.IsNullOrWhiteSpace(caller) || token is null || token.Length is < 42 or > MaximumLength
            || !token.StartsWith("1.", StringComparison.Ordinal)) { return CandidateFailure.InvalidContinuation; }
        try
        {
            var bytes = WebEncoders.Base64UrlDecode(token[2..]);
            if (WebEncoders.Base64UrlEncode(bytes) != token[2..]) { return CandidateFailure.InvalidContinuation; }
            var plaintext = new byte[bytes.Length - 28];
            using var aes = new AesGcm(_key, 16);
            aes.Decrypt(bytes.AsSpan(0, 12), bytes.AsSpan(28), bytes.AsSpan(12, 16), plaintext, Binding(request, caller));
            state = JsonSerializer.Deserialize<SnapshotPosition>(plaintext);
            if (state is null) { return CandidateFailure.InvalidContinuation; }
            return state.Expires <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() ? CandidateFailure.ExpiredContinuation : null;
        }
        catch (Exception error) when (error is CryptographicException or FormatException or JsonException or ArgumentException)
        {
            return CandidateFailure.InvalidContinuation;
        }
    }
}
