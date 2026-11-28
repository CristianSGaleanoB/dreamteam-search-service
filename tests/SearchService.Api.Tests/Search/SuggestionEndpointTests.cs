using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using static SearchService.Api.Tests.Search.SearchEnhancementTestHost;

namespace SearchService.Api.Tests.Search;

public class SuggestionEndpointTests
{
    [Theory]
    [InlineData("Elasticsearch")]
    [InlineData("OpenSearch")]
    public async Task ApproximateOrMultishardRankingFailsClosed(string provider)
    {
        foreach (var (shards, error) in new[] { (1, 1), (2, 0) })
        {
            var engine = new Engine
            {
                Search = _ =>
                {
                    var response = JsonNode.Parse(Engine.Counted(("invoice", 1)))!;
                    response["_shards"]!["total"] = shards;
                    response["_shards"]!["successful"] = shards;
                    response["aggregations"]!["terms"]!["doc_count_error_upper_bound"] = error;
                    return response.ToJsonString();
                },
            };
            using var host = Host(engine, Caller, provider);
            using var client = host.CreateClient();
            await ErrorAsync(client, Suggestions, Request("in", 2), 503, "SERVICE_UNAVAILABLE");
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("negative")]
    [InlineData("order")]
    [InlineData("duplicate")]
    [InlineData("type")]
    public async Task InvalidRankingEvidenceCannotProduceAPage(string defect)
    {
        var engine = new Engine
        {
            Search = _ =>
            {
                var response = JsonNode.Parse(Engine.Terms("invoice", "inward"))!;
                var terms = response["aggregations"]!["terms"]!.AsObject();
                switch (defect)
                {
                    case "missing": terms.Remove("doc_count_error_upper_bound"); break;
                    case "negative": terms["sum_other_doc_count"] = -1; break;
                    case "order": terms["buckets"]![1]!["doc_count"] = 2; break;
                    case "duplicate": terms["buckets"]![1]!["key"] = "invoice"; break;
                    case "type": terms["sum_other_doc_count"] = "zero"; break;
                }
                return response.ToJsonString();
            },
        };
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await PostAsync(client, Suggestions, Request("in", 2))).Status);
    }

    [Theory]
    [InlineData("rotation", 503)]
    [InlineData("partial", 500)]
    [InlineData("timeout", 504)]
    public async Task NeitherContinuationAcceptsIncompleteSnapshot(string defect, int status)
    {
        var engine = Paged();
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();
        var page = await SuggestAsync(client, Request("in", 2));
        engine.Search = body =>
        {
            var response = JsonNode.Parse(body["aggs"] is null ? Engine.Roots(1) : Engine.Terms("invoice"))!;
            switch (defect)
            {
                case "rotation": response["pit_id"] = "rotated"; break;
                case "partial": response["_shards"]!["successful"] = 0; response["_shards"]!["failed"] = 1; break;
                case "timeout": response["timed_out"] = true; break;
            }
            return response.ToJsonString();
        };
        var support = new { sessionToken = (string?)page["sessionToken"], termToken = TermToken(page), limit = 100 };
        Assert.Equal(status, (int)(await PostAsync(client, Support, support)).Status);
        Assert.Equal(status, (int)(await PostAsync(client, Suggestions, Continuation(page, "in"))).Status);
    }

    private static readonly object s_unrestricted = new { unrestricted = true };

    private static object Restricted(long userId, params long[] groupIds) => new { userId, groupIds };

    private static object Request(string prefix, int limit, object? viewer = null) =>
        new { prefix, limit, viewer = viewer ?? s_unrestricted };

    private static string[] Terms(JsonObject page) =>
        [.. page["suggestions"]!.AsArray().Select(item => item!["term"]!.GetValue<string>())];

    private static long[] Counts(JsonObject page) =>
        [.. page["suggestions"]!.AsArray().Select(item => item!["documentCount"]!.GetValue<long>())];

    private static string TermToken(JsonObject page, int index = 0) =>
        page["suggestions"]![index]!["termToken"]!.GetValue<string>();

    private static string[] Filters(JsonNode query) =>
        [.. query["bool"]!["filter"]!.AsArray().Select(filter => filter!.ToJsonString())];

    private static Task<JsonObject> SuggestAsync(HttpClient client, object request) =>
        OkAsync(client, Suggestions, request, "SuggestTermsResponse");

    private static object Continuation(JsonObject page, string prefix = "In", int limit = 2, object? viewer = null) => new
    {
        prefix,
        limit,
        viewer = viewer ?? s_unrestricted,
        sessionToken = (string?)page["sessionToken"],
        cursor = (string?)page["nextCursor"],
    };

    // The engine orders by document count descending, then term.
    private static Engine Paged() => new()
    {
        Search = body => Engine.Counted([.. new (string, long)[] { ("invoices", 5), ("invoice", 2), ("inward", 2) }
            .Take(body["aggs"]!["terms"]!["terms"]!["size"]!.GetValue<int>())]),
    };

    [Theory]
    [InlineData("Elasticsearch")]
    [InlineData("OpenSearch")]
    public async Task RanksPrefixTermsByDocumentCountWithStableContinuation(string provider)
    {
        var engine = Paged();
        var clock = new Clock();
        using var host = Host(engine, Caller, provider, clock: clock);
        using var client = host.CreateClient();

        var first = await SuggestAsync(client, Request(" In ", 2));

        Assert.Equal(["invoices", "invoice"], Terms(first));
        Assert.Equal([5L, 2L], Counts(first));
        Assert.True(first["hasMore"]!.GetValue<bool>());
        Assert.Equal(clock.Now.ToUnixTimeSeconds() + 30,
            DateTimeOffset.Parse(first["expiresAt"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeSeconds());
        var body = Assert.Single(engine.Searches);
        Assert.Equal("""{"prefix":{"autocomplete_word":"in"}}""", Assert.Single(Filters(body["query"]!)));
        Assert.NotNull(body["query"]!["bool"]!["must_not"]!["term"]!["search_deleted"]);
        Assert.Equal(0, body["size"]!.GetValue<int>());
        Assert.Equal("""{"id":"pit-1","keep_alive":"30s"}""", body["pit"]!.ToJsonString());
        Assert.Equal("""{"field":"autocomplete_word","include":"in.*","size":3,"order":[{"_count":"desc"},{"_key":"asc"}]}""",
            body["aggs"]!["terms"]!["terms"]!.ToJsonString());
        Assert.Contains(engine.Requests, request => request.Path.EndsWith("keep_alive=30s", StringComparison.Ordinal));
        Assert.Equal(0, engine.Closed);

        clock.Now = clock.Now.AddSeconds(10);
        var second = await SuggestAsync(client, Continuation(first, " In "));

        Assert.Equal(["inward"], Terms(second));
        Assert.Equal([2L], Counts(second));
        Assert.False(second["hasMore"]!.GetValue<bool>());
        Assert.Null(second["nextCursor"]);
        Assert.Equal((string?)first["expiresAt"], (string?)second["expiresAt"]);
        Assert.Equal(5, engine.Searches.Last()["aggs"]!["terms"]!["terms"]!["size"]!.GetValue<int>());
        Assert.Equal(1, engine.Opened);
        Assert.Equal(0, engine.Closed);
    }

    [Fact]
    public async Task RankingStopsAtTenThousandTerms()
    {
        var engine = new Engine
        {
            Search = body => Engine.Terms([.. Enumerable.Range(0, body["aggs"]!["terms"]!["terms"]!["size"]!.GetValue<int>())
                .Select(index => $"in{index:D5}")]),
        };
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();

        var page = await SuggestAsync(client, Request("in", 1000));
        int pages = 1;
        while (page["hasMore"]!.GetValue<bool>() && pages < 20)
        {
            page = await SuggestAsync(client, Continuation(page, "in", 1000));
            pages++;
        }

        Assert.Equal(10, pages);
        Assert.Equal("in09999", Terms(page)[^1]);
        Assert.Equal(10_000, engine.Searches.Last()["aggs"]!["terms"]!["terms"]!["size"]!.GetValue<int>());
    }

    [Fact]
    public async Task MoreThanTenThousandTermsFailsInsteadOfClaimingExhaustion()
    {
        var engine = new Engine
        {
            Search = body =>
            {
                int size = body["aggs"]!["terms"]!["terms"]!["size"]!.GetValue<int>();
                var response = JsonNode.Parse(Engine.Terms([.. Enumerable.Range(0, size).Select(index => $"in{index:D5}")]))!;
                response["aggregations"]!["terms"]!["sum_other_doc_count"] = 1;
                return response.ToJsonString();
            },
        };
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();
        var page = await SuggestAsync(client, Request("in", 1000));
        for (int i = 1; i < 9; i++) { page = await SuggestAsync(client, Continuation(page, "in", 1000)); }
        await ErrorAsync(client, Suggestions, Continuation(page, "in", 1000), 503, "SERVICE_UNAVAILABLE");
    }

    [Theory]
    [InlineData("Elasticsearch")]
    [InlineData("OpenSearch")]
    public async Task RestrictedViewerLimitsTermsAndSupportingDocuments(string provider)
    {
        const string VisibleToSeven = """{"terms":{"visibility_keys":["all","u:7","g:3","g:5"]}}""";
        var engine = Paged();
        using var host = Host(engine, Caller, provider);
        using var client = host.CreateClient();

        var page = await SuggestAsync(client, Request("in", 2, Restricted(7, 5, 3, 5)));

        Assert.Equal(["""{"prefix":{"autocomplete_word":"in"}}""", VisibleToSeven], Filters(engine.Searches.Single()["query"]!));

        engine.Search = _ => Engine.Roots(3);
        await OkAsync(client, Support, new { sessionToken = (string?)page["sessionToken"], termToken = TermToken(page), limit = 10 },
            "SuggestionSupportResponse");

        var support = engine.Searches.Last();
        Assert.Equal(["""{"term":{"autocomplete_word":"invoices"}}""", VisibleToSeven], Filters(support["query"]!["bool"]!["must"]!));
        Assert.Equal("""{"id":"pit-1","keep_alive":"30s"}""", support["pit"]!.ToJsonString());
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"unrestricted":false}""")]
    [InlineData("""{"unrestricted":"true"}""")]
    [InlineData("""{"unrestricted":true,"userId":1,"groupIds":[]}""")]
    [InlineData("""{"unrestricted":true,"unrestricted":true}""")]
    [InlineData("""{"userId":1}""")]
    [InlineData("""{"groupIds":[]}""")]
    [InlineData("""{"userId":0,"groupIds":[]}""")]
    [InlineData("""{"userId":null,"groupIds":[]}""")]
    [InlineData("""{"userId":"1","groupIds":[]}""")]
    [InlineData("""{"userId":1,"groupIds":null}""")]
    [InlineData("""{"userId":1,"groupIds":[0]}""")]
    [InlineData("""{"userId":1,"groupIds":[],"superuser":true}""")]
    public async Task RejectsInvalidViewersBeforeEngineIo(string viewer)
    {
        var engine = new Engine();
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();
        await ErrorAsync(client, Suggestions, $$"""{"prefix":"in","limit":1,"viewer":{{viewer}}}""", 400, "INVALID_QUERY");
        Assert.Empty(engine.Requests);
    }

    // Real identifiers reach about 300 characters, because they carry the filter of the read alias.
    private static Engine LongSnapshotId()
    {
        var engine = Paged();
        engine.Pit = new string('p', 300);
        return engine;
    }

    private static long[] Groups(int count, long step) => [.. Enumerable.Range(1, count).Select(index => index * step)];

    [Fact]
    public async Task RejectsMoreThanOneThousandGroups()
    {
        var engine = new Engine();
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();
        await ErrorAsync(client, Suggestions, Request("in", 1, Restricted(7, Groups(1001, 1))), 400, "INVALID_QUERY");
        Assert.Empty(engine.Requests);
    }

    [Theory]
    [InlineData(1000, 100)]
    // Identifiers far apart need two stored bytes per group.
    [InlineData(900, 999)]
    public async Task CarriesTheViewerGroupsToSupportingDocuments(int count, long step)
    {
        var engine = LongSnapshotId();
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();

        var page = await SuggestAsync(client, Request("in", 1, Restricted(long.MaxValue, Groups(count, step))));
        engine.Search = _ => Engine.Roots(3);
        await OkAsync(client, Support, new { sessionToken = (string?)page["sessionToken"], termToken = TermToken(page), limit = 10 },
            "SuggestionSupportResponse");

        var keys = engine.Searches.Last()["query"]!["bool"]!["must"]!["bool"]!["filter"]![1]!["terms"]!["visibility_keys"]!.AsArray();
        Assert.Equal(count + 2, keys.Count);
        Assert.Equal($"u:{long.MaxValue}", (string?)keys[1]);
        Assert.Equal($"g:{count * step}", (string?)keys[^1]);
    }

    [Fact]
    public async Task SparseViewerSurvivesEverySessionOperation()
    {
        var engine = LongSnapshotId();
        engine.Search = _ => Engine.Terms("invoice", "invoices");
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();
        var groups = Enumerable.Range(1, 1000).Select(i => (long)((ulong)long.MaxValue / 1000 * (ulong)i)).ToArray();
        var viewer = Restricted(7, groups);
        var first = await SuggestAsync(client, Request("in", 1, viewer));
        Assert.InRange(first["sessionToken"]!.GetValue<string>().Length, 4097, 32768);
        var second = await SuggestAsync(client, Continuation(first, "in", 1, viewer));
        Assert.Equal(["invoices"], Terms(second));
        engine.Search = body => body["search_after"] is null ? Engine.Roots(3, 7) : Engine.Roots(7);
        var support = await OkAsync(client, Support, new { sessionToken = (string?)first["sessionToken"], termToken = TermToken(first), limit = 1 }, "SuggestionSupportResponse");
        await OkAsync(client, Support, new { sessionToken = (string?)first["sessionToken"], termToken = TermToken(first), limit = 1, cursor = (string?)support["nextCursor"] }, "SuggestionSupportResponse");
        foreach (var query in engine.Searches)
        {
            var filters = query["query"]!["bool"]!["filter"] ?? query["query"]!["bool"]!["must"]!["bool"]!["filter"];
            var keys = filters![1]!["terms"]!["visibility_keys"]!.AsArray();
            Assert.Equal(groups.Select(id => $"g:{id}"), keys.Skip(2).Select(key => key!.GetValue<string>()));
        }
    }

    [Fact]
    public async Task SessionLargerThanBudgetReleasesSnapshot()
    {
        var engine = Paged();
        engine.Pit = new string('p', 25000);
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();
        await ErrorAsync(client, Suggestions, Request("in", 1, Restricted(7, Groups(1000, 1_000_000_000))), 503, "SERVICE_UNAVAILABLE");
        Assert.Equal(1, engine.Closed);
    }

    [Fact]
    public async Task OversizedSessionIsRejectedBeforeEngineIo()
    {
        var engine = Paged();
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();
        await ErrorAsync(client, Support, new { sessionToken = new string('x', 32769), termToken = "t", limit = 1 }, 400, "INVALID_CURSOR");
        Assert.Empty(engine.Requests);
    }

    [Fact]
    public async Task ContinuationIsBoundToTheViewer()
    {
        var engine = Paged();
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();
        var first = await SuggestAsync(client, Request("in", 2, Restricted(7, 3, 5)));
        var everything = await SuggestAsync(client, Request("in", 2));
        var searches = engine.Searches.Count();

        foreach (var other in new[] { Restricted(8, 3, 5), Restricted(7, 3), Restricted(7, 3, 5, 6), s_unrestricted })
        {
            await ErrorAsync(client, Suggestions, Continuation(first, "in", viewer: other), 400, "INVALID_CURSOR");
        }
        await ErrorAsync(client, Suggestions, Continuation(everything, "in", viewer: Restricted(7, 3, 5)), 400, "INVALID_CURSOR");
        Assert.Equal(searches, engine.Searches.Count());

        // The same viewer, listed in another order, continues.
        var second = await SuggestAsync(client, Continuation(first, "in", viewer: Restricted(7, 5, 3, 3)));
        Assert.Equal(["inward"], Terms(second));
    }

    [Fact]
    public async Task EmptyResultReleasesTheSnapshotAndStillReturnsASession()
    {
        var engine = new Engine { Search = _ => Engine.Terms() };
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();

        var page = await SuggestAsync(client, Request("zz", 5));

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

        var page = await SuggestAsync(client, Request(prefix, 5));

        Assert.Empty(Terms(page));
        Assert.Empty(engine.Searches);
        Assert.Equal(0, engine.Opened);
    }

    [Theory]
    [InlineData("Straß", "strass", "strass.*")]
    [InlineData("ÉLAN", "elan", "elan.*")]
    // Folding "⑴" yields parentheses, which the aggregation pattern must treat literally.
    [InlineData("⑴", "(1)", "\\(1\\).*")]
    public async Task PrefixIsFoldedLikeTheIndexedWords(string prefix, string folded, string pattern)
    {
        var engine = new Engine { Search = _ => Engine.Terms() };
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();
        await SuggestAsync(client, Request(prefix, 5));
        var body = Assert.Single(engine.Searches);
        Assert.Equal(folded, (string?)body["query"]!["bool"]!["filter"]![0]!["prefix"]!["autocomplete_word"]);
        Assert.Equal(pattern, (string?)body["aggs"]!["terms"]!["terms"]!["include"]);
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
        // Every case carries a valid viewer, so it fails for the reason it names.
        await ErrorAsync(client, Suggestions, body.Insert(body.Length - 1, ""","viewer":{"unrestricted":true}"""), 400, code);
        Assert.Empty(engine.Requests);
    }

    [Fact]
    public async Task ContinuationIsBoundToPrefixLimitSessionAndCaller()
    {
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        using var host = Host(Paged(), Caller, key: key);
        using var client = host.CreateClient();
        var first = await SuggestAsync(client, Request("In", 2));
        var other = await SuggestAsync(client, Request("In", 2));

        await ErrorAsync(client, Suggestions, Continuation(first, prefix: "inv"), 400, "INVALID_CURSOR");
        await ErrorAsync(client, Suggestions, Continuation(first, limit: 3), 400, "INVALID_CURSOR");
        await ErrorAsync(client, Suggestions, new
        {
            prefix = "In",
            limit = 2,
            viewer = s_unrestricted,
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
        var first = await SuggestAsync(client, Request("In", 2));
        var support = new { sessionToken = (string?)first["sessionToken"], termToken = TermToken(first), limit = 10 };

        engine.SearchStatus = HttpStatusCode.NotFound;
        await ErrorAsync(client, Suggestions, Continuation(first), 410, "CURSOR_EXPIRED");
        await ErrorAsync(client, Support, support, 410, "CURSOR_EXPIRED");

        engine.SearchStatus = HttpStatusCode.OK;
        clock.Now = clock.Now.AddSeconds(30);
        var searches = engine.Searches.Count();
        await ErrorAsync(client, Suggestions, Continuation(first), 410, "CURSOR_EXPIRED");
        await ErrorAsync(client, Support, support, 410, "CURSOR_EXPIRED");
        Assert.Equal(searches, engine.Searches.Count());
    }

    [Theory]
    [InlineData("""{"generation":{"mappings":{"_meta":{"paperless_schema_version":"3"},"properties":{}}}}""")]
    [InlineData("""{"generation":{"mappings":{"_meta":{"paperless_schema_version":"2"},"properties":{}}}}""")]
    // Words but no visibility keys: an earlier generation must never serve unfiltered terms.
    [InlineData("""{"generation":{"mappings":{"_meta":{"paperless_schema_version":"3","paperless_autocomplete_version":"1"},"properties":{"autocomplete_word":{"type":"keyword"}}}}}""")]
    public async Task GenerationWithoutSuggestionFieldsIsUnavailable(string mapping)
    {
        var engine = new Engine { Mapping = mapping };
        using var host = Host(engine, Caller);
        using var client = host.CreateClient();
        await ErrorAsync(client, Suggestions, Request("in", 1), 503, "SERVICE_UNAVAILABLE");
        await ErrorAsync(client, Suggestions, Request("in", 1, Restricted(7)), 503, "SERVICE_UNAVAILABLE");
        Assert.Equal(0, engine.Opened);
        Assert.Empty(engine.Searches);
    }

    [Fact]
    public async Task MissingTokenKeyIsUnavailableBeforeEngineIo()
    {
        var engine = new Engine();
        using var host = Host(engine, Caller, key: "");
        using var client = host.CreateClient();
        await ErrorAsync(client, Suggestions, Request("in", 1), 503, "SERVICE_UNAVAILABLE");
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
        await ErrorAsync(client, Suggestions, Request("in", 1), status, code, retryable);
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
        var terms = await SuggestAsync(client, Request("In", 2));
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
        // An unrestricted viewer adds no visibility filter.
        Assert.Equal("""{"term":{"autocomplete_word":"invoice"}}""", Assert.Single(Filters(body["query"]!["bool"]!["must"]!)));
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
        var one = await SuggestAsync(client, Request("In", 2));
        var two = await SuggestAsync(client, Request("In", 2, Restricted(7)));
        engine.Search = _ => Engine.Roots(3, 7);
        var session = (string?)one["sessionToken"];
        var page = await OkAsync(client, Support, new { sessionToken = session, termToken = TermToken(one), limit = 1 },
            "SuggestionSupportResponse");
        var cursor = (string?)page["nextCursor"];
        var searches = engine.Searches.Count();

        foreach (var invalid in new object[]
        {
            new { sessionToken = session, termToken = TermToken(two), limit = 1 },
            new { sessionToken = (string?)two["sessionToken"], termToken = TermToken(one), limit = 1 },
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
