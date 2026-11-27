using System.Text.Json.Nodes;
using static SearchService.Api.Tests.Search.SearchEnhancementTestHost;

namespace SearchService.Api.Tests.Search;

public class MoreLikeEndpointTests
{
    private static string Ranked(string provider, params (long Id, double Score)[] hits) => Engine.Hits(
        [.. hits.Select(hit => new
        {
            _id = hit.Id.ToString(),
            sort = provider == "Elasticsearch" ? new object[] { hit.Score, hit.Id, 0 } : [hit.Score, hit.Id],
        })]);

    private static Engine Similar(string provider) => new()
    {
        Search = body => body["search_after"] is null
            ? Ranked(provider, (9, 3.5), (2, 1.5))
            : """{"timed_out":false,"_shards":{"total":1,"successful":1,"failed":0},"hits":{"hits":[{"_id":"2","sort":""" +
              (provider == "Elasticsearch" ? "[1.5,2,0]" : "[1.5,2]") + "}]}}",
    };

    private static JsonObject Request(long seed = 42, int limit = 1) =>
        new() { ["mode"] = "MORE_LIKE", ["seedRootDocumentId"] = seed, ["limit"] = limit };

    private static Task<JsonObject> SearchAsync(HttpClient client, JsonObject request) =>
        OkAsync(client, Candidates, request.ToJsonString(), "SearchCandidatesResponse");

    [Theory]
    [InlineData("Elasticsearch")]
    [InlineData("OpenSearch")]
    public async Task ReturnsLexicallySimilarRootsInRelevanceOrderExcludingTheSeed(string provider)
    {
        var engine = Similar(provider);
        using var host = Host(engine, Caller, provider);
        using var client = host.CreateClient();
        var request = Request();

        var first = await SearchAsync(client, request);

        Assert.Equal(9, first["hits"]![0]!["rootDocumentId"]!.GetValue<long>());
        Assert.Equal(1, first["hits"]![0]!["candidateRank"]!.GetValue<int>());
        var body = Assert.Single(engine.Searches);
        var query = body["query"]!["bool"]!["must"]!["bool"]!;
        var similar = query["must"]!["more_like_this"]!;
        Assert.Equal("""[{"_index":"test-read","_id":"42"}]""", similar["like"]!.ToJsonString());
        Assert.Equal(1, similar["min_term_freq"]!.GetValue<int>());
        Assert.Equal(1, similar["min_doc_freq"]!.GetValue<int>());
        Assert.Equal(12, similar["max_query_terms"]!.GetValue<int>());
        Assert.Equal(1, similar["minimum_should_match"]!.GetValue<int>());
        Assert.Contains("effectiveContent", similar["fields"]!.AsArray().Select(field => field!.GetValue<string>()));
        Assert.Equal("""["42"]""", query["must_not"]!["ids"]!["values"]!.ToJsonString());
        Assert.Equal("desc", (string?)body["sort"]![0]!["_score"]!["order"]);
        Assert.Equal("asc", (string?)body["sort"]![1]!["root_id"]!["order"]);
        Assert.Contains(engine.Requests, r => r.Method == "GET"
            && r.Path == "test-read/_doc/42?_source_includes=search_deleted");

        request["cursor"] = first["nextCursor"]!.GetValue<string>();
        var last = await SearchAsync(client, request);

        Assert.Equal(2, last["hits"]![0]!["rootDocumentId"]!.GetValue<long>());
        Assert.Equal(2, last["hits"]![0]!["candidateRank"]!.GetValue<int>());
        Assert.False(last["hasMore"]!.GetValue<bool>());
        Assert.Equal(1, engine.Opened);
        Assert.Equal(1, engine.Closed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"found":true,"_seq_no":4,"_primary_term":1,"_source":{"search_deleted":true}}""")]
    public async Task UnknownOrDeletedSeedHasNoSimilarRoots(string? seed)
    {
        var engine = new Engine { Seed = seed };
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();

        var page = await SearchAsync(client, Request());

        Assert.Equal("""{"hits":[],"hasMore":false,"nextCursor":null,"candidateCount":{"value":0,"relation":"EXACT"}}""", page.ToJsonString());
        Assert.Empty(engine.Searches);
        Assert.Equal(0, engine.Opened);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"found":true,"_seq_no":4,"_primary_term":1,"_source":{}}""")]
    public async Task ChangedSeedEndsTheTraversal(string? changed)
    {
        var engine = Similar("Elasticsearch");
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();
        var request = Request();
        var first = await SearchAsync(client, request);
        request["cursor"] = first["nextCursor"]!.GetValue<string>();
        engine.Seed = changed;

        await ErrorAsync(client, Candidates, request.ToJsonString(), 410, "CURSOR_EXPIRED");

        Assert.Single(engine.Searches);
        Assert.Equal(1, engine.Closed);
    }

    [Fact]
    public async Task CursorIsBoundToModeSeedAndLimit()
    {
        var engine = Similar("Elasticsearch");
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();
        var cursor = (await SearchAsync(client, Request()))["nextCursor"]!.GetValue<string>();
        var requests = engine.Requests.Count;

        foreach (var request in new[] { Request(seed: 43), Request(limit: 2) })
        {
            request["cursor"] = cursor;
            await ErrorAsync(client, Candidates, request.ToJsonString(), 400, "INVALID_CURSOR");
        }
        await ErrorAsync(client, Candidates, new { mode = "TEXT", queryText = "42", limit = 1, cursor }, 400, "INVALID_CURSOR");
        Assert.Equal(requests, engine.Requests.Count);
    }

    // The shared pipeline keeps the candidate operation's published messages.
    [Fact]
    public async Task CandidateErrorMessagesAreUnchanged()
    {
        using var forbidden = Host(new Engine(), Caller with { MaySearch = false });
        using var forbiddenClient = forbidden.CreateClient();
        var (_, body) = await PostAsync(forbiddenClient, Candidates, Request().ToJsonString());
        Assert.Equal("The service cannot search candidates.", (string?)body["message"]);

        using var failing = Host(new Engine { Search = _ => "{}" }, Caller);
        using var failingClient = failing.CreateClient();
        (_, body) = await PostAsync(failingClient, Candidates, new { mode = "TITLE", queryText = "x", limit = 1 });
        Assert.Equal("Candidate search failed.", (string?)body["message"]);
    }

    [Theory]
    [InlineData("""{"mode":"MORE_LIKE","limit":1}""")]
    [InlineData("""{"mode":"MORE_LIKE","seedRootDocumentId":1,"limit":1,"queryText":"x"}""")]
    [InlineData("""{"mode":"MORE_LIKE","seedRootDocumentId":1,"limit":1,"sort":{"field":"CREATED","direction":"ASC"}}""")]
    public async Task RejectsQueryTextAndSort(string body)
    {
        using var host = Host(new Engine(), Caller);
        using var client = host.CreateClient();
        var (status, _) = await PostAsync(client, Candidates, body);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, status);
    }
}
