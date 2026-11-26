using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SearchService.Api.Contracts;
using SearchService.Application.Search;

namespace SearchService.Api.Tests.Contracts;

public class CandidateJsonTests
{
    [Theory]
    [InlineData("text-request")]
    [InlineData("title-request")]
    [InlineData("advanced-request")]
    [InlineData("more-like-request")]
    public void RequestExampleRoundTripsThroughApplicationModel(string example)
    {
        byte[] input = File.ReadAllBytes(Path.Combine(ContractTestData.Examples, example + ".json"));
        AssertContractRoundTrip(input, CandidateJson.WriteRequest(CandidateJson.ReadRequest(input)), "SearchCandidatesRequest");
    }

    [Theory]
    [InlineData("empty-response")]
    [InlineData("page-response")]
    public void ResponseExampleRoundTripsThroughApplicationModel(string example)
    {
        byte[] input = File.ReadAllBytes(Path.Combine(ContractTestData.Examples, example + ".json"));
        AssertContractRoundTrip(input, CandidateJson.WritePage(CandidateJson.ReadPage(input)), "SearchCandidatesResponse");
    }

    private static void AssertContractRoundTrip(byte[] input, byte[] output, string schema)
    {
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(input), JsonNode.Parse(output)));
        using var result = JsonDocument.Parse(output);
        Assert.True(ContractTestData.Evaluate(ContractTestData.ApiSchema(schema), result.RootElement).IsValid);
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"queryText":"x","limit":1}""")]
    [InlineData("""{"mode":"TEXT","limit":1}""")]
    [InlineData("""{"mode":"TITLE","queryText":"x"}""")]
    [InlineData("""{"mode":"MORE_LIKE","limit":1}""")]
    [InlineData("""{"mode":null,"queryText":"","limit":1}""")]
    [InlineData("""{"mode":"TEXT","queryText":null,"limit":1}""")]
    [InlineData("""{"mode":"TEXT","queryText":"","limit":null}""")]
    [InlineData("""{"mode":"TEXT","queryText":42,"limit":1}""")]
    [InlineData("""{"mode":"OTHER","queryText":"","limit":1}""")]
    [InlineData("""{"mode":"text","queryText":"","limit":1}""")]
    [InlineData("""{"mode":"1","queryText":"","limit":1}""")]
    [InlineData("""{"mode":1,"queryText":"","limit":1}""")]
    [InlineData("""{"Mode":"TEXT","queryText":"","limit":1}""")]
    [InlineData("""{"mode":"TEXT","queryText":"","limit":"1"}""")]
    [InlineData("""{"mode":"TEXT","queryText":"","limit":1.00000000000000000000001}""")]
    [InlineData("""{"mode":"TEXT","queryText":"","limit":0}""")]
    [InlineData("""{"mode":"TEXT","queryText":"","limit":1001}""")]
    [InlineData("""{"mode":"TEXT","queryText":"","limit":1,"provider":"local"}""")]
    [InlineData("""{"mode":"TEXT","queryText":"","limit":1,"trustedCallerId":"spoofed"}""")]
    [InlineData("""{"mode":"TEXT","queryText":"","limit":1,"\uD800":0}""")]
    [InlineData("""{"mode":"TEXT","queryText":"","limit":1,"limit":2}""")]
    [InlineData("""{"mode":"TEXT","queryText":"","limit":1,"\u006cimit":1}""")]
    [InlineData("""{"mode":"TEXT","queryText":"","limit":1,"seedRootDocumentId":1}""")]
    [InlineData("""{"mode":"TEXT","queryText":"","limit":1,"cursor":null}""")]
    [InlineData("""{"mode":"TEXT","queryText":"","limit":1,"cursor":false}""")]
    [InlineData("""{"mode":"TEXT","queryText":"","limit":1,"cursor":""}""")]
    [InlineData("""{"mode":"TEXT","queryText":"\uD800","limit":1}""")]
    [InlineData("""{"mode":"MORE_LIKE","seedRootDocumentId":1,"queryText":null,"limit":1}""")]
    [InlineData("""{"mode":"MORE_LIKE","seedRootDocumentId":1,"sort":null,"limit":1}""")]
    [InlineData("""{"mode":"MORE_LIKE","seedRootDocumentId":null,"limit":1}""")]
    public void InvalidRequestIsRejected(string json) =>
        Assert.Throws<JsonException>(() => CandidateJson.ReadRequest(Encoding.UTF8.GetBytes(json)));

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"direction":"ASC"}""")]
    [InlineData("""{"field":"CREATED"}""")]
    [InlineData("""{"field":"created","direction":"ASC"}""")]
    [InlineData("""{"field":"SCORE","direction":"ASC"}""")]
    [InlineData("""{"field":1,"direction":"ASC"}""")]
    [InlineData("""{"field":"CREATED","direction":null}""")]
    [InlineData("""{"field":"CREATED","direction":"desc"}""")]
    [InlineData("""{"field":"CREATED","direction":"UP"}""")]
    [InlineData("""{"field":"CREATED","direction":"ASC","direction":"DESC"}""")]
    [InlineData("""{"field":"CREATED","direction":"ASC","other":true}""")]
    public void SortIsAClosedObjectWithExactSymbols(string sort)
    {
        InvalidRequestIsRejected($$"""{"mode":"TITLE","queryText":"x","limit":5,"sort":{{sort}}}""");
    }

    [Theory]
    [InlineData("RELEVANCE", "DESC")]
    [InlineData("CREATED", "ASC")]
    [InlineData("ADDED", "DESC")]
    [InlineData("MODIFIED", "ASC")]
    [InlineData("ARCHIVE_SERIAL_NUMBER", "DESC")]
    [InlineData("PAGE_COUNT", "ASC")]
    [InlineData("NUM_NOTES", "DESC")]
    public void ExplicitSortAndOpaqueCursorRoundTrip(string field, string direction)
    {
        byte[] input = Encoding.UTF8.GetBytes($$"""
            {"mode":"ADVANCED","queryText":"","limit":1000,"cursor":" x ","sort":{"field":"{{field}}","direction":"{{direction}}"} }
            """);
        AssertContractRoundTrip(input, CandidateJson.WriteRequest(CandidateJson.ReadRequest(input)), "SearchCandidatesRequest");
    }

    [Theory]
    [InlineData("9007199254740993.00", 9007199254740993L)]
    [InlineData("0.9223372036854775807e19", long.MaxValue)]
    [InlineData("9223372036854775807000e-3", long.MaxValue)]
    [InlineData("10e-1", 1L)]
    public void IntegralJsonNumbersAreExact(string seed, long expected)
    {
        byte[] input = Encoding.UTF8.GetBytes($$"""{"mode":"MORE_LIKE","limit":1.00e0,"seedRootDocumentId":{{seed}}}""");
        var request = Assert.IsType<MoreLikeCandidateRequest>(CandidateJson.ReadRequest(input));
        Assert.Equal(expected, request.SeedRootDocumentId);
        Assert.Equal(1, request.Limit);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("9223372036854775808")]
    [InlineData("9223372036854775808.0")]
    [InlineData("1e99999999999999999999")]
    [InlineData("1e-9223372036854775808")]
    [InlineData("9007199254740993.00000000000000001")]
    [InlineData("\"42\"")]
    public void InvalidSeedIsRejected(string seed) =>
        InvalidRequestIsRejected($$"""{"mode":"MORE_LIKE","limit":1,"seedRootDocumentId":{{seed}}}""");

    [Fact]
    public void MissingAndNullQueryTextHaveDistinctDiagnostics()
    {
        var missing = Assert.Throws<JsonException>(() => CandidateJson.ReadRequest("""{"mode":"TEXT","limit":1}"""u8.ToArray()));
        var present = Assert.Throws<JsonException>(() => CandidateJson.ReadRequest("""{"mode":"TEXT","queryText":null,"limit":1}"""u8.ToArray()));
        Assert.Contains("Missing required property queryText", missing.Message);
        Assert.Contains("Expected a string for queryText", present.Message);
    }

    [Theory]
    [InlineData("""{"mode":"TEXT","queryText":"x","limit":1}""", "x")]
    [InlineData("""{"mode":"TEXT","queryText":"","limit":1,"z":1}""", "z")]
    public void InvalidUtf8IsRejected(string json, string marker)
    {
        byte[] input = Encoding.UTF8.GetBytes(json);
        input[Array.LastIndexOf(input, (byte)marker[0])] = 0xff;
        Assert.Throws<JsonException>(() => CandidateJson.ReadRequest(input));
    }
}
