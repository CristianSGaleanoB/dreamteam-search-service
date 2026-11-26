using System.Text;
using System.Text.Json;
using SearchService.Api.Contracts;
using SearchService.Application.Search;

namespace SearchService.Api.Tests.Contracts;

public class CandidatePageTests
{
    [Theory]
    [InlineData(CountRelation.Exact, "EXACT")]
    [InlineData(CountRelation.AtLeast, "AT_LEAST")]
    public void PagePreservesLargeIntegersOrderAndOptionalFields(CountRelation relation, string wireRelation)
    {
        const long RootId = 9007199254740993;
        const long Rank = (long)int.MaxValue + 1;
        var page = new CandidatePage([new(long.MaxValue, Rank), new(RootId, long.MaxValue, -1.25)], "next",
            new CandidateCount(long.MaxValue, relation));
        byte[] json = CandidateJson.WritePage(page);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.True(ContractTestData.Evaluate(ContractTestData.ApiSchema("SearchCandidatesResponse"), root).IsValid);
        Assert.False(root.GetProperty("hits")[0].TryGetProperty("score", out _));
        Assert.Equal(wireRelation, root.GetProperty("candidateCount").GetProperty("relation").GetString());

        var output = CandidateJson.ReadPage(json);
        Assert.Collection(output.Hits,
            first => { Assert.Equal(long.MaxValue, first.RootDocumentId); Assert.Equal(Rank, first.CandidateRank); },
            second =>
            {
                Assert.Equal(RootId, second.RootDocumentId);
                Assert.Equal(long.MaxValue, second.CandidateRank);
                Assert.Equal(-1.25, second.Score);
            });
        Assert.Equal(long.MaxValue, output.CandidateCount!.Value);
        Assert.Equal("next", output.NextCursor);
        Assert.True(output.HasMore);
    }

    [Fact]
    public void FinalPageHasExplicitNullCursorAndCanOmitCount()
    {
        var page = new CandidatePage([], null);
        using var document = JsonDocument.Parse(CandidateJson.WritePage(page));
        var root = document.RootElement;
        Assert.Equal(JsonValueKind.Null, root.GetProperty("nextCursor").ValueKind);
        Assert.False(root.GetProperty("hasMore").GetBoolean());
        Assert.Equal(0, root.GetProperty("hits").GetArrayLength());
        Assert.False(root.TryGetProperty("candidateCount", out _));
    }

    [Theory]
    [InlineData("""{"hasMore":false,"nextCursor":null}""")]
    [InlineData("""{"hits":[],"nextCursor":null}""")]
    [InlineData("""{"hits":[],"hasMore":false}""")]
    [InlineData("""{"hits":null,"hasMore":false,"nextCursor":null}""")]
    [InlineData("""{"hits":[],"hasMore":true,"nextCursor":null}""")]
    [InlineData("""{"hits":[],"hasMore":true,"nextCursor":""}""")]
    [InlineData("""{"hits":[],"hasMore":false,"nextCursor":"next"}""")]
    [InlineData("""{"hits":[],"hasMore":"false","nextCursor":null}""")]
    [InlineData("""{"hits":[],"hasMore":false,"nextCursor":null,"expiresAt":null}""")]
    [InlineData("""{"hits":[],"hasMore":false,"nextCursor":null,"candidateCount":null}""")]
    [InlineData("""{"hits":[],"hasMore":false,"nextCursor":null,"candidateCount":{"value":1}}""")]
    [InlineData("""{"hits":[],"hasMore":false,"nextCursor":null,"candidateCount":{"relation":"EXACT"}}""")]
    [InlineData("""{"hits":[],"hasMore":false,"nextCursor":null,"candidateCount":{"value":-1,"relation":"EXACT"}}""")]
    [InlineData("""{"hits":[],"hasMore":false,"nextCursor":null,"candidateCount":{"value":9223372036854775808,"relation":"EXACT"}}""")]
    [InlineData("""{"hits":[],"hasMore":false,"nextCursor":null,"candidateCount":{"value":0,"relation":"exact"}}""")]
    public void InvalidPageIsRejected(string json) =>
        Assert.Throws<JsonException>(() => CandidateJson.ReadPage(Encoding.UTF8.GetBytes(json)));

    [Theory]
    [InlineData("""{"candidateRank":1}""")]
    [InlineData("""{"rootDocumentId":1}""")]
    [InlineData("""{"rootDocumentId":0,"candidateRank":1}""")]
    [InlineData("""{"rootDocumentId":1,"candidateRank":0}""")]
    [InlineData("""{"rootDocumentId":1,"candidateRank":9223372036854775808}""")]
    [InlineData("""{"rootDocumentId":1,"candidateRank":"2"}""")]
    [InlineData("""{"rootDocumentId":1,"candidateRank":1,"score":null}""")]
    [InlineData("""{"rootDocumentId":1,"candidateRank":1,"score":"1.25"}""")]
    [InlineData("""{"rootDocumentId":1,"candidateRank":1,"score":1e309}""")]
    [InlineData("""{"rootDocumentId":1,"candidateRank":1,"score":-1e-400}""")]
    [InlineData("""{"rootDocumentId":1,"candidateRank":1,"candidateRank":1}""")]
    [InlineData("""{"rootDocumentId":1,"candidateRank":1,"highlights":[]}""")]
    public void InvalidHitIsRejected(string hit) =>
        InvalidPageIsRejected($$"""{"hits":[{{hit}}],"hasMore":false,"nextCursor":null}""");

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void NonFiniteScoreCannotEnterPage(double score) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new CandidateHit(1, 1, score));

    [Fact]
    public void ExponentFormsPreserveExactIntegersAndRepresentableSmallScores()
    {
        var page = CandidateJson.ReadPage("""
            {"hits":[{"rootDocumentId":90071992547409930e-1,"candidateRank":2.0,"score":5e-324},
                     {"rootDocumentId":1,"candidateRank":3,"score":-0.00e-400}],
             "nextCursor":null,"hasMore":false,"candidateCount":{"value":0e999999999999999999999,"relation":"EXACT"}}
            """u8.ToArray());
        Assert.Equal(9007199254740993L, page.Hits[0].RootDocumentId);
        Assert.Equal(2L, page.Hits[0].CandidateRank);
        Assert.Equal(double.Epsilon, page.Hits[0].Score);
        Assert.Equal(0d, page.Hits[1].Score);
        Assert.Equal(0L, page.CandidateCount!.Value);
    }

    [Fact]
    public void OverlongResponseCursorIsRejected() =>
        InvalidPageIsRejected(JsonSerializer.Serialize(new { hits = Array.Empty<object>(), hasMore = true, nextCursor = new string('x', 4097) }));
}
