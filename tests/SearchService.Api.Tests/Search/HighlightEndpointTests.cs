using System.Net;
using System.Text.Json.Nodes;
using SearchService.Infrastructure.SearchEngine;
using static SearchService.Api.Tests.Search.SearchEnhancementTestHost;

namespace SearchService.Api.Tests.Search;

public class HighlightEndpointTests
{
    private static object Hit(long id, string? content = null, string? notes = null)
    {
        var highlight = new Dictionary<string, string[]>();
        if (content is not null) { highlight["effectiveContent"] = [content]; }
        if (notes is not null) { highlight["notes.text"] = [notes]; }
        return highlight.Count == 0 ? new { _id = id.ToString() } : new { _id = id.ToString(), highlight };
    }

    private static string[] Texts(JsonNode query) => [.. query["bool"]!["should"]!.AsArray()
        .Select(clause => clause!.AsObject().Single().Value!.AsObject().Single().Value!["query"]!.GetValue<string>())];

    [Theory]
    [InlineData("Elasticsearch", "max_analyzed_offset", "max_analyzer_offset")]
    [InlineData("OpenSearch", "max_analyzer_offset", "max_analyzed_offset")]
    public async Task TextHighlightsFollowRequestedOrderAndOmitMissingRoots(string provider, string offset, string foreign)
    {
        var engine = new Engine { Search = _ => Engine.Hits(Hit(73), Hit(42, "Example <em>invoice</em> text")) };
        using var host = Host(engine, Caller, provider);
        using var client = host.CreateClient();

        var response = await OkAsync(client, Highlights,
            new { mode = "TEXT", queryText = "invoice paid-late", rootDocumentIds = new[] { 42, 99, 73 } }, "GetHighlightsResponse");

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
            {"hits":[{"rootDocumentId":42,"highlights":{"content":"Example <em>invoice</em> text"}},{"rootDocumentId":73,"highlights":{}}]}
            """), response), response.ToJsonString());
        var body = Assert.Single(engine.Searches);
        Assert.False(body["_source"]!.GetValue<bool>());
        Assert.Equal(3, body["size"]!.GetValue<int>());
        Assert.Equal("""["42","99","73"]""", body["query"]!["bool"]!["filter"]!["ids"]!["values"]!.ToJsonString());
        var highlight = body["highlight"]!;
        Assert.Equal("html", (string?)highlight["encoder"]);
        Assert.Equal("""["<em>"]""", highlight["pre_tags"]!.ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        Assert.Equal(1_000_000, highlight[offset]!.GetValue<int>());
        Assert.Null(highlight[foreign]);
        var field = Assert.Single(highlight["fields"]!.AsObject());
        Assert.Equal("effectiveContent", field.Key);
        Assert.Equal(1, field.Value!["number_of_fragments"]!.GetValue<int>());
        Assert.Equal(["invoice", "paid", "late"], Texts(field.Value["highlight_query"]!));
        Assert.Equal(0, engine.Opened);
    }

    // Neither engine bounds a fragment next to an unbroken run. Paperless shows a fragment only when the
    // document contains its text, so what remains must be one contiguous piece without added characters.
    [Theory]
    [InlineData("<em>needle</em> opens. {x} next <em>needle</em>", "<em>needle</em> opens.")]
    [InlineData("{x} then <em>needle</em> closes.", "then <em>needle</em> closes.")]
    [InlineData("an <em>needle</em>{s}here", "an <em>needle</em> here")]
    public async Task UnbrokenRunsAreNotReturnedWithAFragment(string template, string expected)
    {
        var fragment = template.Replace("{x}", new string('x', 5000)).Replace("{s}", new string(' ', 5000));
        var engine = new Engine { Search = _ => Engine.Hits(Hit(42, fragment)) };
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();

        var response = await OkAsync(client, Highlights,
            new { mode = "TEXT", queryText = "needle", rootDocumentIds = new[] { 42 } }, "GetHighlightsResponse");

        Assert.Equal(expected, (string?)response["hits"]![0]!["highlights"]!["content"]);
    }

    [Fact]
    public async Task OnlyTheRootWhoseFragmentsExceedTheResponseLimitLosesThem()
    {
        var engine = new Engine
        {
            Search = body =>
            {
                long[] ids = [.. body["query"]!["bool"]!["filter"]!["ids"]!["values"]!.AsArray().Select(id => long.Parse((string)id!))];
                bool marked = body["highlight"] is not null;
                if (marked && ids.Contains(50)) { throw new SearchEngineResponseLimitException(); }
                return Engine.Hits([.. ids.Select(id => Hit(id, marked ? "<em>needle</em>" : null))]);
            },
        };
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();

        var response = await OkAsync(client, Highlights,
            new { mode = "TEXT", queryText = "needle", rootDocumentIds = new[] { 42, 43, 50, 73 } }, "GetHighlightsResponse");

        var hits = response["hits"]!.AsArray();
        Assert.Equal([42L, 43L, 50L, 73L], hits.Select(hit => hit!["rootDocumentId"]!.GetValue<long>()));
        Assert.Equal(["<em>needle</em>", "<em>needle</em>", null, "<em>needle</em>"],
            hits.Select(hit => (string?)hit!["highlights"]!["content"]));
    }

    [Fact]
    public async Task TitleModeReturnsMatchesWithoutContentFragments()
    {
        var engine = new Engine { Search = _ => Engine.Hits(Hit(42)) };
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();

        var response = await OkAsync(client, Highlights,
            new { mode = "TITLE", queryText = "invoice", rootDocumentIds = new[] { 42 } }, "GetHighlightsResponse");

        Assert.Equal("""{"hits":[{"rootDocumentId":42,"highlights":{}}]}""", response.ToJsonString());
        Assert.Null(Assert.Single(engine.Searches)["highlight"]);
    }

    [Fact]
    public async Task AdvancedModeHighlightsContentAndNotesFromPositiveTermsOnly()
    {
        var engine = new Engine { Search = _ => Engine.Hits(Hit(42, notes: "Review <em>invoice</em>")) };
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();

        var response = await OkAsync(client, Highlights,
            new { mode = "ADVANCED", queryText = "tag:finance AND invoice AND content:total NOT draft", rootDocumentIds = new[] { 42 } },
            "GetHighlightsResponse");

        Assert.Equal("Review <em>invoice</em>", (string?)response["hits"]![0]!["highlights"]!["notes"]);
        var fields = Assert.Single(engine.Searches)["highlight"]!["fields"]!;
        Assert.Equal(["invoice", "total"], Texts(fields["effectiveContent"]!["highlight_query"]!));
        Assert.Equal(["finance", "invoice", "total"], Texts(fields["notes.text"]!["highlight_query"]!));
    }

    [Theory]
    [InlineData("""{"mode":"MORE_LIKE","queryText":"x","rootDocumentIds":[1]}""", "INVALID_MODE")]
    [InlineData("""{"mode":"TEXT","queryText":"x","rootDocumentIds":[]}""", "INVALID_QUERY")]
    [InlineData("""{"mode":"TEXT","queryText":"x","rootDocumentIds":[1,1]}""", "INVALID_QUERY")]
    [InlineData("""{"mode":"TEXT","queryText":"x","rootDocumentIds":1}""", "INVALID_QUERY")]
    [InlineData("""{"mode":"TEXT","queryText":"x"}""", "INVALID_QUERY")]
    [InlineData("""{"mode":"TEXT","queryText":"x","rootDocumentIds":[1],"limit":1}""", "INVALID_QUERY")]
    [InlineData("""{"mode":"TEXT","queryText":"x","rootDocumentIds":[0]}""", "INVALID_NUMBER")]
    [InlineData("""{"mode":"ADVANCED","queryText":"asn:bad","rootDocumentIds":[1]}""", "INVALID_NUMBER")]
    [InlineData("""{"mode":"ADVANCED","queryText":"created:bad","rootDocumentIds":[1]}""", "INVALID_DATE")]
    public async Task RejectsInvalidRequestsBeforeEngineIo(string body, string code)
    {
        var engine = new Engine();
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();
        await ErrorAsync(client, Highlights, body, 400, code);
        Assert.Empty(engine.Requests);
    }

    [Fact]
    public async Task BoundsIdentifiersAndQueryLength()
    {
        var engine = new Engine();
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();
        await ErrorAsync(client, Highlights,
            new { mode = "TEXT", queryText = "x", rootDocumentIds = Enumerable.Range(1, 101) }, 400, "INVALID_QUERY");
        await ErrorAsync(client, Highlights,
            new { mode = "TEXT", queryText = new string('a', 4097), rootDocumentIds = new[] { 1 } }, 400, "QUERY_TOO_LONG");
        Assert.Empty(engine.Requests);
    }

    [Theory]
    [InlineData(503, "SERVICE_UNAVAILABLE", true)]
    [InlineData(429, "OVERLOADED", true)]
    [InlineData(504, "TIMEOUT", true)]
    [InlineData(404, "SERVICE_UNAVAILABLE", true)]
    public async Task DependencyFailuresAreSanitized(int status, string code, bool retryable)
    {
        var engine = new Engine { SearchStatus = (HttpStatusCode)status };
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();
        await ErrorAsync(client, Highlights, new { mode = "TEXT", queryText = "x", rootDocumentIds = new[] { 1 } },
            status == 404 ? 503 : status, code, retryable);
    }
}
