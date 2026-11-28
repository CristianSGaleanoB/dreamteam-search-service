using System.Security.Cryptography;
using System.Text.Json;
using SearchService.Application.Search;
using SearchService.Infrastructure.SearchEngine.Queries;

namespace SearchService.Api.Tests.Search;

public class ProtectedTokensTests
{
    public sealed record State(string Text, long Expires) : IExpiringState;

    [Theory]
    [InlineData(4096, 3040)]
    [InlineData(32768, 24546)]
    public void SerializedBoundariesPreserveEncryptionAndValidation(int capacity, int budget)
    {
        var tokens = new ProtectedTokens(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        var now = DateTimeOffset.FromUnixTimeSeconds(100);
        // Include escaped Unicode so the assertion measures serialized UTF-8 bytes.
        var initial = new State("é", 130);
        var overhead = JsonSerializer.SerializeToUtf8Bytes(initial).Length;
        var state = initial with { Text = initial.Text + new string('a', budget - overhead) };
        Assert.Equal(budget, JsonSerializer.SerializeToUtf8Bytes(state).Length);
        var token = tokens.Seal(state, "binding", capacity);
        Assert.NotNull(token);
        Assert.True(token.Length <= capacity);
        Assert.Null(tokens.Open<State>(token, "binding", now, out var restored, capacity));
        Assert.Equal(state, restored);
        var oversized = state with { Text = state.Text + "a" };
        Assert.Equal(budget + 1, JsonSerializer.SerializeToUtf8Bytes(oversized).Length);
        Assert.Null(tokens.Seal(oversized, "binding", capacity));
        Assert.Equal(CandidateFailure.InvalidContinuation, tokens.Open<State>(token, "other", now, out _, capacity));
        Assert.Equal(CandidateFailure.ExpiredContinuation, tokens.Open<State>(token, "binding", now.AddSeconds(30), out _, capacity));
        var changed = token.ToCharArray();
        changed[20] = changed[20] == 'A' ? 'B' : 'A';
        Assert.Equal(CandidateFailure.InvalidContinuation, tokens.Open<State>(new string(changed), "binding", now, out _, capacity));
        if (capacity > 4096)
        {
            Assert.True(token.Length > 4096);
            Assert.Equal(CandidateFailure.InvalidContinuation, tokens.Open<State>(token, "binding", now, out _));
        }
    }
}
