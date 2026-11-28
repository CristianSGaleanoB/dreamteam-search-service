using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using SearchService.Application.Search;

namespace SearchService.Infrastructure.SearchEngine.Queries;

internal interface IExpiringState
{
    long Expires { get; }
}

/// <summary>
/// Encrypted, authenticated opaque tokens. The binding is not carried in the token: a token opens
/// only against the same context that sealed it.
/// </summary>
internal sealed class ProtectedTokens(string? configuredKey)
{
    private const int MaximumLength = 4096;
    private readonly byte[]? _key = DecodeKey(configuredKey);

    internal const int SuggestionSessionMaximumLength = 32768;

    internal bool Available => _key is not null;

    private static byte[]? DecodeKey(string? value)
    {
        var key = new byte[32];
        return value is { Length: 44 } && Convert.TryFromBase64String(value, key, out int size) && size == key.Length ? key : null;
    }

    internal string? Seal<T>(T state, object binding, int maximumLength = MaximumLength) where T : IExpiringState
    {
        if (_key is null) { return null; }
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(state);
        // Preserve the existing default budget while deriving the extended budget
        // from the prefix, unpadded Base64Url, nonce and authentication tag.
        int budget = maximumLength == MaximumLength ? 3040 : ((maximumLength - 2) * 3 / 4) - 28;
        if (plaintext.Length > budget) { return null; }
        var bytes = new byte[28 + plaintext.Length];
        RandomNumberGenerator.Fill(bytes.AsSpan(0, 12));
        using var aes = new AesGcm(_key, 16);
        aes.Encrypt(bytes.AsSpan(0, 12), plaintext, bytes.AsSpan(28), bytes.AsSpan(12, 16), JsonSerializer.SerializeToUtf8Bytes(binding));
        return "1." + WebEncoders.Base64UrlEncode(bytes);
    }

    internal CandidateFailure? Open<T>(string? token, object binding, DateTimeOffset now, out T? state, int maximumLength = MaximumLength) where T : class, IExpiringState
    {
        state = null;
        if (_key is null) { return CandidateFailure.CapabilityUnavailable; }
        if (token is null || token.Length < 42 || token.Length > maximumLength || !token.StartsWith("1.", StringComparison.Ordinal))
        {
            return CandidateFailure.InvalidContinuation;
        }
        try
        {
            var bytes = WebEncoders.Base64UrlDecode(token[2..]);
            if (WebEncoders.Base64UrlEncode(bytes) != token[2..]) { return CandidateFailure.InvalidContinuation; }
            var plaintext = new byte[bytes.Length - 28];
            using var aes = new AesGcm(_key, 16);
            aes.Decrypt(bytes.AsSpan(0, 12), bytes.AsSpan(28), bytes.AsSpan(12, 16), plaintext, JsonSerializer.SerializeToUtf8Bytes(binding));
            state = JsonSerializer.Deserialize<T>(plaintext);
            if (state is null) { return CandidateFailure.InvalidContinuation; }
            return state.Expires <= now.ToUnixTimeSeconds() ? CandidateFailure.ExpiredContinuation : null;
        }
        catch (Exception error) when (error is CryptographicException or FormatException or JsonException or ArgumentException)
        {
            return CandidateFailure.InvalidContinuation;
        }
    }
}
