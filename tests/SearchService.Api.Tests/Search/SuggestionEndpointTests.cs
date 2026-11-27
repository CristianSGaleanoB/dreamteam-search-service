using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using static SearchService.Api.Tests.Search.SearchEnhancementTestHost;

namespace SearchService.Api.Tests.Search;

public class SuggestionEndpointTests
{
    private static string[] Terms(JsonObject page) =>
        [.. page["suggestions"]!.AsArray().Select(item => item!["term"]!.GetValue<string>())];

    private static string TermToken(JsonObject page, int index = 0) =>
        page["suggestions"]![index]!["termToken"]!.GetValue<string>();

    private static Task<JsonObject> SuggestAsync(HttpClient client, object request) =>
        OkAsync(client, Suggestions, request, "SuggestTermsResponse");

    private static object Continuation(JsonObject page, string prefix = "In", int limit = 2) => new
    {
        prefix,
        limit,
        sessionToken = (string?)page["sessionToken"],
        cursor = (string?)page["nextCursor"],
    };

    private static Engine Paged() => new()
    {
        Search = body => (string?)body["aggs"]!["terms"]!["composite"]!["after"]!["term"] == "invoices"
            ? Engine.Terms("inward", "jam")
            : Engine.Terms("invoice", "invoices", "inward"),
    };

    [Theory]
    [InlineData("Elasticsearch")]
    [InlineData("OpenSearch")]
    public async Task EnumeratesPrefixTermsInLexicalOrderWithStableContinuation(string provider)
    {
        var engine = Paged();
        var clock = new Clock();
        using var host = Host(engine, Caller, provider, clock: clock);
        using var client = host.CreateClient();

        var first = await SuggestAsync(client, new { prefix = " In ", limit = 2 });

        Assert.Equal(["invoice", "invoices"], Terms(first));
        Assert.True(first["hasMore"]!.GetValue<bool>());
        Assert.Equal(clock.Now.ToUnixTimeSeconds() + 120,
            DateTimeOffset.Parse(first["expiresAt"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeSeconds());
        var body = Assert.Single(engine.Searches);
        Assert.Equal("in", (string?)body["query"]!["bool"]!["filter"]!["prefix"]!["autocomplete_word"]);
        Assert.NotNull(body["query"]!["bool"]!["must_not"]!["term"]!["search_deleted"]);
        Assert.Equal(0, body["size"]!.GetValue<int>());
        Assert.Equal("pit-1", (string?)body["pit"]!["id"]);
        var composite = body["aggs"]!["terms"]!["composite"]!;
        Assert.Equal(3, composite["size"]!.GetValue<int>());
        Assert.Equal("autocomplete_word", (string?)composite["sources"]![0]!["term"]!["terms"]!["field"]);
        Assert.Equal("im\U0010FFFF", (string?)composite["after"]!["term"]);
        Assert.Equal(0, engine.Closed);

        clock.Now = clock.Now.AddSeconds(30);
        var second = await SuggestAsync(client, Continuation(first, " In "));

        Assert.Equal(["inward"], Terms(second));
        Assert.False(second["hasMore"]!.GetValue<bool>());
        Assert.Null(second["nextCursor"]);
        Assert.Equal((string?)first["expiresAt"], (string?)second["expiresAt"]);
        Assert.Equal(1, engine.Opened);
        Assert.Equal(0, engine.Closed);
    }

    [Fact]
    public async Task EmptyResultReleasesTheSnapshotAndStillReturnsASession()
    {
        var engine = new Engine { Search = _ => Engine.Terms("jam") };
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();

        var page = await SuggestAsync(client, new { prefix = "zz", limit = 5 });

        Assert.Empty(Terms(page));
        Assert.False(page["hasMore"]!.GetValue<bool>());
        Assert.Equal(1, engine.Closed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("two words")]
    [InlineData("a-b")]
    public async Task PrefixThatNoWordCanStartWithReturnsNothingWithoutSearching(string prefix)
    {
        var engine = new Engine();
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();

        var page = await SuggestAsync(client, new { prefix, limit = 5 });

        Assert.Empty(Terms(page));
        Assert.Empty(engine.Searches);
        Assert.Equal(0, engine.Opened);
    }

    [Theory]
    [InlineData("Straß", "strass")]
    [InlineData("ÉLAN", "elan")]
    public async Task PrefixIsFoldedLikeTheIndexedWords(string prefix, string folded)
    {
        var engine = new Engine { Search = _ => Engine.Terms() };
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();
        await SuggestAsync(client, new { prefix, limit = 5 });
        Assert.Equal(folded, (string?)Assert.Single(engine.Searches)["query"]!["bool"]!["filter"]!["prefix"]!["autocomplete_word"]);
    }

    [Theory]
    [InlineData("""{"prefix":"in"}""", "INVALID_QUERY")]
    [InlineData("""{"prefix":"in","limit":0}""", "INVALID_QUERY")]
    [InlineData("""{"prefix":"in","limit":1001}""", "INVALID_QUERY")]
    [InlineData("""{"prefix":"in","limit":1,"mode":"TEXT"}""", "INVALID_QUERY")]
    [InlineData("""{"prefix":"in","limit":1,"cursor":"x"}""", "INVALID_CURSOR")]
    [InlineData("""{"prefix":"in","limit":1,"sessionToken":"x"}""", "INVALID_CURSOR")]
    [InlineData("""{"prefix":"in","limit":1,"sessionToken":"","cursor":"x"}""", "INVALID_CURSOR")]
    [InlineData("""{"prefix":"in","limit":1,"sessionToken":"broken","cursor":"broken"}""", "INVALID_CURSOR")]
    public async Task RejectsInvalidRequestsBeforeEngineIo(string body, string code)
    {
        var engine = new Engine();
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();
        await ErrorAsync(client, Suggestions, body, 400, code);
        Assert.Empty(engine.Requests);
    }

    [Fact]
    public async Task ContinuationIsBoundToPrefixLimitSessionAndCaller()
    {
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        using var host = Host(Paged(), Caller, key: key);
        using var client = host.CreateClient();
        var first = await SuggestAsync(client, new { prefix = "In", limit = 2 });
        var other = await SuggestAsync(client, new { prefix = "In", limit = 2 });

        await ErrorAsync(client, Suggestions, Continuation(first, prefix: "inv"), 400, "INVALID_CURSOR");
        await ErrorAsync(client, Suggestions, Continuation(first, limit: 3), 400, "INVALID_CURSOR");
        await ErrorAsync(client, Suggestions, new
        {
            prefix = "In",
            limit = 2,
            sessionToken = (string?)other["sessionToken"],
            cursor = (string?)first["nextCursor"],
        }, 400, "INVALID_CURSOR");
        var engine = new Engine();
        using var foreign = Host(engine, Caller with { ServiceId = "other-acl" }, key: key);
        using var foreignClient = foreign.CreateClient();
        await ErrorAsync(foreignClient, Suggestions, Continuation(first), 400, "INVALID_CURSOR");
        Assert.Empty(engine.Requests);
    }

    [Fact]
    public async Task ExpiredSessionsAndLostSnapshotsAreGone()
    {
        var engine = Paged();
        var clock = new Clock();
        using var host = Host(engine, Caller, clock: clock);
        using var client = host.CreateClient();
        var first = await SuggestAsync(client, new { prefix = "In", limit = 2 });
        var support = new { sessionToken = (string?)first["sessionToken"], termToken = TermToken(first), limit = 10 };

        engine.SearchStatus = HttpStatusCode.NotFound;
        await ErrorAsync(client, Suggestions, Continuation(first), 410, "CURSOR_EXPIRED");
        await ErrorAsync(client, Support, support, 410, "CURSOR_EXPIRED");

        engine.SearchStatus = HttpStatusCode.OK;
        clock.Now = clock.Now.AddSeconds(120);
        var searches = engine.Searches.Count();
        await ErrorAsync(client, Suggestions, Continuation(first), 410, "CURSOR_EXPIRED");
        await ErrorAsync(client, Support, support, 410, "CURSOR_EXPIRED");
        Assert.Equal(searches, engine.Searches.Count());
    }

    [Theory]
    [InlineData("""{"generation":{"mappings":{"_meta":{"paperless_schema_version":"3"},"properties":{}}}}""")]
    [InlineData("""{"generation":{"mappings":{"_meta":{"paperless_schema_version":"2"},"properties":{}}}}""")]
    public async Task GenerationWithoutAutocompleteWordsIsUnavailable(string mapping)
    {
        var engine = new Engine { Mapping = mapping };
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();
        await ErrorAsync(client, Suggestions, new { prefix = "in", limit = 1 }, 503, "SERVICE_UNAVAILABLE");
        Assert.Equal(0, engine.Opened);
    }

    [Fact]
    public async Task MissingTokenKeyIsUnavailableBeforeEngineIo()
    {
        var engine = new Engine();
        using var host = Host(engine, Caller, key: "");
        using var client = host.CreateClient();
        await ErrorAsync(client, Suggestions, new { prefix = "in", limit = 1 }, 503, "SERVICE_UNAVAILABLE");
        Assert.Empty(engine.Requests);
    }

    [Theory]
    [InlineData(503, "SERVICE_UNAVAILABLE", true)]
    [InlineData(429, "OVERLOADED", true)]
    public async Task FailedFirstPageReleasesTheSnapshot(int status, string code, bool retryable)
    {
        var engine = new Engine { SearchStatus = (HttpStatusCode)status };
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();
        await ErrorAsync(client, Suggestions, new { prefix = "in", limit = 1 }, status, code, retryable);
        Assert.Equal(1, engine.Closed);
    }

    [Theory]
    [InlineData("Elasticsearch")]
    [InlineData("OpenSearch")]
    public async Task SupportingDocumentsAreEnumeratedInRootOrderFromTheSameSnapshot(string provider)
    {
        var engine = Paged();
        using var host = Host(engine, Caller, provider);
        using var client = host.CreateClient();
        var terms = await SuggestAsync(client, new { prefix = "In", limit = 2 });
        engine.Search = body => body["search_after"] is null ? Engine.Roots(3, 7, 9) : Engine.Roots(9);
        var request = new JsonObject
        {
            ["sessionToken"] = (string?)terms["sessionToken"],
            ["termToken"] = TermToken(terms, 1),
            ["limit"] = 2,
        };

        var first = await OkAsync(client, Support, request.ToJsonString(), "SuggestionSupportResponse");

        Assert.Equal("[3,7]", first["rootDocumentIds"]!.ToJsonString());
        var body = engine.Searches.Last();
        Assert.Equal("invoices", (string?)body["query"]!["bool"]!["must"]!["term"]!["autocomplete_word"]);
        Assert.Equal("""[{"root_id":{"order":"asc"}}]""", body["sort"]!.ToJsonString());
        Assert.Equal("pit-1", (string?)body["pit"]!["id"]);
        Assert.False(body["_source"]!.GetValue<bool>());

        request["cursor"] = (string?)first["nextCursor"];
        var last = await OkAsync(client, Support, request.ToJsonString(), "SuggestionSupportResponse");

        Assert.Equal("""{"rootDocumentIds":[9],"hasMore":false,"nextCursor":null}""", last.ToJsonString());
        Assert.Equal("[7,0]", engine.Searches.Last()["search_after"]!.ToJsonString());
        Assert.Equal(1, engine.Opened);
        Assert.Equal(0, engine.Closed);
    }

    [Fact]
    public async Task SupportRejectsMismatchedContext()
    {
        var engine = Paged();
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();
        var one = await SuggestAsync(client, new { prefix = "In", limit = 2 });
        var two = await SuggestAsync(client, new { prefix = "In", limit = 2 });
        engine.Search = _ => Engine.Roots(3, 7);
        var session = (string?)one["sessionToken"];
        var page = await OkAsync(client, Support, new { sessionToken = session, termToken = TermToken(one), limit = 1 },
            "SuggestionSupportResponse");
        var cursor = (string?)page["nextCursor"];
        var searches = engine.Searches.Count();

        foreach (var invalid in new object[]
        {
            new { sessionToken = session, termToken = TermToken(two), limit = 1 },
            new { sessionToken = session, termToken = "broken", limit = 1 },
            new { sessionToken = "broken", termToken = TermToken(one), limit = 1 },
            new { sessionToken = session, termToken = TermToken(one, 1), limit = 1, cursor },
            new { sessionToken = session, termToken = TermToken(one), limit = 2, cursor },
            new { sessionToken = session, termToken = TermToken(one), limit = 1, cursor = (string?)one["nextCursor"] },
        })
        {
            await ErrorAsync(client, Support, invalid, 400, "INVALID_CURSOR");
        }
        await ErrorAsync(client, Support, new { sessionToken = session, termToken = TermToken(one), limit = 0 }, 400, "INVALID_QUERY");
        await ErrorAsync(client, Support, new { sessionToken = session, limit = 1 }, 400, "INVALID_CURSOR");
        Assert.Equal(searches, engine.Searches.Count());
    }
}
