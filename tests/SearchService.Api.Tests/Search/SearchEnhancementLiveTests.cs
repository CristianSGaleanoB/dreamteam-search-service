using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SearchService.Api.Tests.Contracts;
using SearchService.Application.Indexing;
using SearchService.Infrastructure.SearchEngine;
using SearchService.Infrastructure.SearchIndex;
using static SearchService.Api.Tests.Search.SearchEnhancementTestHost;

namespace SearchService.Api.Tests.Search;

public class SearchEnhancementLiveTests
{
    [EngineFact("US035_TEST_ELASTICSEARCH")]
    public Task Elasticsearch_highlights_suggests_and_finds_similar_documents() =>
        VerifyAsync("US035_TEST_ELASTICSEARCH", "Elasticsearch");

    [EngineFact("US035_TEST_OPENSEARCH")]
    public Task OpenSearch_highlights_suggests_and_finds_similar_documents() =>
        VerifyAsync("US035_TEST_OPENSEARCH", "OpenSearch");

    [EngineFact("US035_TEST_ELASTICSEARCH")]
    public Task Elasticsearch_never_suggests_counts_or_supports_hidden_words() =>
        VerifyViewersAsync("US035_TEST_ELASTICSEARCH", "Elasticsearch");

    [EngineFact("US035_TEST_OPENSEARCH")]
    public Task OpenSearch_never_suggests_counts_or_supports_hidden_words() =>
        VerifyViewersAsync("US035_TEST_OPENSEARCH", "OpenSearch");

    [EngineFact("US035_TEST_ELASTICSEARCH")]
    public Task Elasticsearch_keeps_a_generation_without_autocomplete_words_usable() =>
        VerifyEarlierGenerationAsync("US035_TEST_ELASTICSEARCH", "Elasticsearch", SearchIndexDefinition.RemoveAutocomplete);

    [EngineFact("US035_TEST_OPENSEARCH")]
    public Task OpenSearch_keeps_a_generation_without_autocomplete_words_usable() =>
        VerifyEarlierGenerationAsync("US035_TEST_OPENSEARCH", "OpenSearch", SearchIndexDefinition.RemoveAutocomplete);

    [EngineFact("US035_TEST_ELASTICSEARCH")]
    public Task Elasticsearch_never_suggests_from_a_generation_without_visibility_keys() =>
        VerifyEarlierGenerationAsync("US035_TEST_ELASTICSEARCH", "Elasticsearch", SearchIndexDefinition.RemoveVisibility);

    [EngineFact("US035_TEST_OPENSEARCH")]
    public Task OpenSearch_never_suggests_from_a_generation_without_visibility_keys() =>
        VerifyEarlierGenerationAsync("US035_TEST_OPENSEARCH", "OpenSearch", SearchIndexDefinition.RemoveVisibility);

    [EngineFact("US035_TEST_ELASTICSEARCH")]
    public Task Elasticsearch_certifies_ranking_boundaries() =>
        VerifyRankingAsync("US035_TEST_ELASTICSEARCH", "Elasticsearch");

    [EngineFact("US035_TEST_OPENSEARCH")]
    public Task OpenSearch_certifies_ranking_boundaries() =>
        VerifyRankingAsync("US035_TEST_OPENSEARCH", "OpenSearch");

    private static async Task VerifyRankingAsync(string variable, string provider)
    {
        foreach (int shards in new[] { 1, 2 })
        {
            await using var engine = await Fixture.CreateAsync(variable, provider);
            var definition = SearchIndexDefinition.Create("English");
            definition["settings"]!["number_of_shards"] = shards;
            using var created = await engine.Client.PutAsync($"/{engine.Index}",
                new StringContent(definition.ToJsonString(), Encoding.UTF8, "application/json"));
            created.EnsureSuccessStatusCode();
            await engine.Manager.InitializeAsync(engine.Index, engine.Read, engine.Write, CancellationToken.None);
            using var host = LiveHost(engine, provider);
            using var client = host.CreateClient();
            var request = new JsonObject { ["prefix"] = "zz", ["limit"] = 1000, ["viewer"] = new JsonObject { ["unrestricted"] = true } };
            if (shards == 2)
            {
                await ErrorAsync(client, Suggestions, request, 503, "SERVICE_UNAVAILABLE");
                continue;
            }
            string words = string.Join(" ", Enumerable.Range(0, 10000).Select(i => $"zz{i:D5}"));
            await engine.UpsertAsync(41, "Document", words);
            await engine.UpsertAsync(42, "Document", "zz00000");
            await engine.RefreshAsync();
            for (int extra = 0; extra <= 1; extra++)
            {
                if (extra != 0)
                {
                    await engine.UpsertAsync(43, "Document", "zz10000");
                    await engine.RefreshAsync();
                }
                var query = request.DeepClone().AsObject();
                for (int page = 0; page < 10; page++)
                {
                    if (extra == 1 && page == 9)
                    {
                        await ErrorAsync(client, Suggestions, query, 503, "SERVICE_UNAVAILABLE");
                        break;
                    }
                    var (status, result) = await PostAsync(client, Suggestions, query);
                    Assert.Equal(HttpStatusCode.OK, status);
                    var items = result["suggestions"]!.AsArray();
                    Assert.Equal(1000, items.Count);
                    for (int i = 0; i < items.Count; i++)
                    {
                        int ordinal = page * 1000 + i;
                        Assert.Equal($"zz{ordinal:D5}", (string?)items[i]!["term"]);
                        Assert.Equal(ordinal == 0 ? 2L : 1L, (long?)items[i]!["documentCount"]);
                    }
                    Assert.Equal(page < 9, (bool?)result["hasMore"]);
                    query["cursor"] = (string?)result["nextCursor"];
                    query["sessionToken"] = (string?)result["sessionToken"];
                }
            }
        }
    }

    private static object Unrestricted => new { unrestricted = true };

    private static object Viewer(long userId, params long[] groupIds) => new { userId, groupIds };

    // The test host reads alias "test-read"; point it at this run's aliases.
    private static WebApplicationFactory<Program> LiveHost(Fixture engine, string provider)
    {
        var host = Host(engine.Transport, Caller, provider);
        return host.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("SearchIndex:ReadAlias", engine.Read);
            builder.UseSetting("SearchIndex:WriteAlias", engine.Write);
        });
    }

    // One word of its own per way a root can be visible or hidden, and "zzcommon" in every root.
    private static async Task VerifyViewersAsync(string variable, string provider)
    {
        await using var engine = await Fixture.CreateAsync(variable, provider);
        await engine.Manager.InitializeAsync(engine.Index, engine.Read, engine.Write, CancellationToken.None);
        Task IndexAsync(long id, string word, long? owner, long[]? users = null, long[]? groups = null, int revision = 1) =>
            engine.UpsertAsync(id, "Note", $"zzcommon {word}", revision: revision,
                permissions: new { ownerId = owner, viewerUserIds = users ?? [], viewerGroupIds = groups ?? [] });

        await IndexAsync(60, "zzowned", 7);
        await IndexAsync(61, "zzpublic", null);
        await IndexAsync(62, "zzviewer", 99, users: [8]);
        await IndexAsync(63, "zzgroup", 99, groups: [5]);
        // A producer that sends no permission fields: the root's visibility is unknown.
        await engine.UpsertAsync(64, "Note", "zzcommon zzunknown");
        await IndexAsync(65, "zzsecret", 99);
        await IndexAsync(66, "zzdeleted", null);
        await engine.DeleteAsync(66);
        await engine.RefreshAsync();

        using var host = LiveHost(engine, provider);
        using var client = host.CreateClient();

        async Task<JsonObject> SuggestAsync(string prefix, object viewer) =>
            await OkAsync(client, Suggestions, new { prefix, limit = 20, viewer }, "SuggestTermsResponse");

        async Task<long[]> SupportAsync(JsonObject page, JsonNode suggestion) =>
            [.. (await OkAsync(client, Support, new
            {
                sessionToken = (string?)page["sessionToken"],
                termToken = (string?)suggestion["termToken"],
                limit = 100,
            }, "SuggestionSupportResponse"))["rootDocumentIds"]!.AsArray().Select(id => id!.GetValue<long>())];

        // Every term, its count and its supporting roots, in the returned order.
        async Task AssertSeesAsync(object viewer, params (string Term, long[] Roots)[] expected)
        {
            var page = await SuggestAsync("zz", viewer);
            var actual = new List<string>();
            foreach (var suggestion in page["suggestions"]!.AsArray())
            {
                var roots = await SupportAsync(page, suggestion!);
                actual.Add($"{suggestion!["term"]} {suggestion["documentCount"]} [{string.Join(',', roots)}]");
            }
            Assert.Equal(expected.Select(item => $"{item.Term} {item.Roots.Length} [{string.Join(',', item.Roots)}]"), actual);
        }

        // No owner: the only root a stranger sees.
        await AssertSeesAsync(Viewer(9), ("zzcommon", [61]), ("zzpublic", [61]));
        // Owner.
        await AssertSeesAsync(Viewer(7), ("zzcommon", [60, 61]), ("zzowned", [60]), ("zzpublic", [61]));
        // Viewer user.
        await AssertSeesAsync(Viewer(8), ("zzcommon", [61, 62]), ("zzpublic", [61]), ("zzviewer", [62]));
        // Viewer group.
        await AssertSeesAsync(Viewer(9, 5), ("zzcommon", [61, 63]), ("zzgroup", [63]), ("zzpublic", [61]));
        // User and group identifiers are separate namespaces.
        await AssertSeesAsync(Viewer(5, 7, 8), ("zzcommon", [61]), ("zzpublic", [61]));
        await AssertSeesAsync(Viewer(7, 5), ("zzcommon", [60, 61, 63]), ("zzgroup", [63]), ("zzowned", [60]), ("zzpublic", [61]));
        // Only an unrestricted viewer reaches the root with unknown permissions and the one nobody was granted.
        await AssertSeesAsync(Unrestricted, ("zzcommon", [60, 61, 62, 63, 64, 65]), ("zzgroup", [63]), ("zzowned", [60]),
            ("zzpublic", [61]), ("zzsecret", [65]), ("zzunknown", [64]), ("zzviewer", [62]));

        // A hidden word is not confirmed even when the caller types all of it.
        foreach (var hidden in new[] { "zzsecret", "zzunknown", "zzowned", "zzdeleted" })
        {
            Assert.Empty((await SuggestAsync(hidden, Viewer(9, 5)))["suggestions"]!.AsArray());
        }

        // As many groups as a request may carry, through a real point-in-time identifier.
        long[] many = [5, .. Enumerable.Range(1, 999).Select(index => index * 100L)];
        await AssertSeesAsync(Viewer(9, many), ("zzcommon", [61, 63]), ("zzgroup", [63]), ("zzpublic", [61]));

        // Pages follow the same order, and a root granted after the first page stays out of the session.
        var first = await OkAsync(client, Suggestions, new { prefix = "zz", limit = 2, viewer = Viewer(7, 5) }, "SuggestTermsResponse");
        await IndexAsync(65, "zzsecret", 7, revision: 2);
        await engine.RefreshAsync();
        var second = await OkAsync(client, Suggestions, new
        {
            prefix = "zz",
            limit = 2,
            viewer = Viewer(7, 5),
            sessionToken = (string?)first["sessionToken"],
            cursor = (string?)first["nextCursor"],
        }, "SuggestTermsResponse");
        Assert.Equal(["zzcommon 3", "zzgroup 1", "zzowned 1", "zzpublic 1"],
            first["suggestions"]!.AsArray().Concat(second["suggestions"]!.AsArray())
                .Select(item => $"{item!["term"]} {item["documentCount"]}"));
        Assert.False(second["hasMore"]!.GetValue<bool>());

        // A permission change reaches new sessions with the next revision.
        await IndexAsync(62, "zzviewer", 99, revision: 2);
        await engine.RefreshAsync();
        await AssertSeesAsync(Viewer(8), ("zzcommon", [61]), ("zzpublic", [61]));
    }

    private static async Task VerifyAsync(string variable, string provider)
    {
        await using var engine = await Fixture.CreateAsync(variable, provider);
        await engine.Manager.InitializeAsync(engine.Index, engine.Read, engine.Write, CancellationToken.None);

        // Larger than both the default response limit and the highlight analysis limit.
        string large = "needleword opens this ledger. " + new string('x', 200_000) + " "
            + string.Concat(Enumerable.Repeat("ordinary filler sentence. ", 40_000)) + "tailword";
        await engine.UpsertAsync(42, "Orchid invoice", "Nebula invoice total <due> & paid. Quarterly budget review.",
            note: "Review the invoice figures", tags: ["Finance"]);
        await engine.UpsertAsync(43, "Quarterly invoice", "The nebula budget was invoiced after the quarterly review.", tags: ["Finance"]);
        await engine.UpsertAsync(44, "Gardening", "Roses and tulips along the Straße.");
        await engine.UpsertAsync(45, "Large ledger", large);
        await engine.UpsertAsync(46, "Removed", "invisible nebula invoice");
        await engine.DeleteAsync(46);
        await engine.UpsertAsync(48, "Planning", "Budget planning notes for the orchid nursery.");
        // The engine's fragment for this match carries the whole run, which exceeds the response limit.
        await engine.UpsertAsync(50, "Blob", "glasswort " + new string('é', 700_000));
        await engine.RefreshAsync();

        using var host = LiveHost(engine, provider);
        using var client = host.CreateClient();

        await VerifyHighlightsAsync(client);
        await VerifySuggestionsAsync(client, engine);
        await VerifyMoreLikeAsync(client, engine);
    }

    private static async Task VerifyHighlightsAsync(HttpClient client)
    {
        async Task<JsonArray> HighlightAsync(string mode, string queryText, params long[] ids) =>
            (await OkAsync(client, Highlights, new { mode, queryText, rootDocumentIds = ids }, "GetHighlightsResponse"))["hits"]!.AsArray();
        static long[] Ids(JsonArray hits) => [.. hits.Select(hit => hit!["rootDocumentId"]!.GetValue<long>())];
        static string? Content(JsonNode hit) => (string?)hit["highlights"]!["content"];

        var text = await HighlightAsync("TEXT", "invoice nebula", 43, 999, 42, 44, 46);
        Assert.Equal([43L, 42L], Ids(text));
        Assert.Contains("<em>Nebula</em> <em>invoice</em>", Content(text[1]!));
        Assert.Contains("&lt;due&gt; &amp;", Content(text[1]!));
        Assert.Null(text[1]!["highlights"]!["notes"]);

        var advanced = Assert.Single(await HighlightAsync("ADVANCED", "invoice AND \"quarterly budget\"", 42))!;
        Assert.Contains("<em>invoice</em>", Content(advanced));
        // Elasticsearch marks a phrase as one span; OpenSearch marks each word.
        Assert.Contains("<em>Quarterly budget</em>", Content(advanced)!.Replace("</em> <em>", " "));
        Assert.Equal("Review the <em>invoice</em> figures", (string?)advanced["highlights"]!["notes"]);

        Assert.Equal("{}", Assert.Single(await HighlightAsync("TITLE", "orchid", 42))!["highlights"]!.ToJsonString());
        Assert.Equal("{}", Assert.Single(await HighlightAsync("ADVANCED", "title:orch*", 42))!["highlights"]!.ToJsonString());

        var big = Assert.Single(await HighlightAsync("TEXT", "needleword", 45))!;
        Assert.StartsWith("<em>needleword</em> opens this ledger.", Content(big));
        Assert.DoesNotContain(new string('x', 500), Content(big));
        Assert.True(Content(big)!.Length < 1_000, Content(big)!.Length.ToString());
        // Matching still works past the analysis limit; only the fragment is absent.
        Assert.Equal("{}", Assert.Single(await HighlightAsync("TEXT", "tailword", 45))!["highlights"]!.ToJsonString());
        Assert.Empty(await HighlightAsync("TEXT", "", 42));
        // Only the root whose fragment cannot be read within the limit loses it.
        var mixed = await HighlightAsync("ADVANCED", "glasswort OR nebula", 50, 42, 43);
        Assert.Equal([50L, 42L, 43L], Ids(mixed));
        Assert.Equal("{}", mixed[0]!["highlights"]!.ToJsonString());
        Assert.Contains("<em>Nebula</em>", Content(mixed[1]!));
        Assert.Contains("<em>nebula</em>", Content(mixed[2]!));
    }

    private static async Task VerifySuggestionsAsync(HttpClient client, Fixture engine)
    {
        static string[] Terms(JsonObject page) => [.. page["suggestions"]!.AsArray().Select(item => item!["term"]!.GetValue<string>())];
        Task<JsonObject> SuggestAsync(object request) => OkAsync(client, Suggestions, request, "SuggestTermsResponse");
        static object Everything(string prefix, int limit) => new { prefix, limit, viewer = Unrestricted };
        static long[] Counts(JsonObject page) => [.. page["suggestions"]!.AsArray().Select(item => item!["documentCount"]!.GetValue<long>())];

        var first = await SuggestAsync(Everything("Inv", 1));
        Assert.Equal(["invoice"], Terms(first));
        Assert.Equal([2L], Counts(first));
        Assert.True(first["hasMore"]!.GetValue<bool>());

        await engine.UpsertAsync(47, "Later", "invoice invoicez");
        await engine.RefreshAsync();

        var second = await SuggestAsync(new
        {
            prefix = "Inv",
            limit = 1,
            viewer = Unrestricted,
            sessionToken = (string?)first["sessionToken"],
            cursor = (string?)first["nextCursor"],
        });
        // Neither the deleted root's word nor a root indexed after the first page appears.
        Assert.Equal(["invoiced"], Terms(second));
        Assert.Equal([1L], Counts(second));
        Assert.False(second["hasMore"]!.GetValue<bool>());

        var request = new JsonObject
        {
            ["sessionToken"] = (string?)second["sessionToken"],
            ["termToken"] = first["suggestions"]![0]!["termToken"]!.GetValue<string>(),
            ["limit"] = 1,
        };
        var page = await OkAsync(client, Support, request.ToJsonString(), "SuggestionSupportResponse");
        Assert.Equal("[42]", page["rootDocumentIds"]!.ToJsonString());
        request["cursor"] = (string?)page["nextCursor"];
        page = await OkAsync(client, Support, request.ToJsonString(), "SuggestionSupportResponse");
        Assert.Equal("""{"rootDocumentIds":[43],"hasMore":false,"nextCursor":null}""", page.ToJsonString());

        var ranked = await SuggestAsync(Everything("inv", 10));
        Assert.Equal(["invoice", "invoiced", "invoicez"], Terms(ranked));
        Assert.Equal([3L, 1L, 1L], Counts(ranked));
        Assert.Equal(["strasse"], Terms(await SuggestAsync(Everything("Straß", 10))));
        Assert.Equal(["tailword"], Terms(await SuggestAsync(Everything("tail", 10))));
        // A folded prefix with regular-expression characters is matched literally.
        Assert.Empty(Terms(await SuggestAsync(Everything("\u2474", 10))));
        // Note text is not an autocomplete source.
        Assert.Empty(Terms(await SuggestAsync(Everything("figure", 10))));
        Assert.Empty(Terms(await SuggestAsync(Everything("zzz", 10))));

        await engine.DeleteAsync(47);
        await engine.RefreshAsync();
    }

    private static async Task VerifyMoreLikeAsync(HttpClient client, Fixture engine)
    {
        Task<JsonObject> SimilarAsync(JsonObject request) => OkAsync(client, Candidates, request.ToJsonString(), "SearchCandidatesResponse");
        static JsonObject Request(long seed) => new() { ["mode"] = "MORE_LIKE", ["seedRootDocumentId"] = seed, ["limit"] = 1 };

        async Task<List<long>> TraverseAsync(JsonObject request, JsonObject page)
        {
            var ids = new List<long>();
            while (true)
            {
                var hit = Assert.Single(page["hits"]!.AsArray())!;
                ids.Add(hit["rootDocumentId"]!.GetValue<long>());
                Assert.Equal(ids.Count, hit["candidateRank"]!.GetValue<int>());
                if (!page["hasMore"]!.GetValue<bool>()) { return ids; }
                request["cursor"] = (string?)page["nextCursor"];
                page = await SimilarAsync(request);
            }
        }

        var request = Request(42);
        var first = await SimilarAsync(request);
        await engine.UpsertAsync(49, "Orchid invoice", "Nebula invoice total due and paid. Quarterly budget review.");
        await engine.RefreshAsync();
        // Best match first, the seed excluded, and the root added mid-traversal stays out.
        Assert.Equal([43L, 48L], await TraverseAsync(request, first));

        request = Request(42);
        first = await SimilarAsync(request);
        Assert.Equal(49, first["hits"]![0]!["rootDocumentId"]!.GetValue<long>());
        await engine.UpsertAsync(42, "Orchid invoice", "Roses and tulips.", revision: 2);
        await engine.RefreshAsync();
        request["cursor"] = (string?)first["nextCursor"];
        await ErrorAsync(client, Candidates, request.ToJsonString(), 410, "CURSOR_EXPIRED");

        foreach (long absent in new long[] { 46, 999 })
        {
            Assert.Empty((await SimilarAsync(Request(absent)))["hits"]!.AsArray());
        }
        // A seed far larger than the response limit: only its stored revision is read.
        Assert.NotNull((await SimilarAsync(Request(45)))["hits"]);
    }

    private static async Task VerifyEarlierGenerationAsync(string variable, string provider, Action<JsonObject> remove)
    {
        await using var engine = await Fixture.CreateAsync(variable, provider);
        var definition = SearchIndexDefinition.Create("English");
        remove(definition);
        using (var created = await engine.Client.PutAsync($"/{engine.Index}",
            new StringContent(definition.ToJsonString(), Encoding.UTF8, "application/json")))
        {
            created.EnsureSuccessStatusCode();
        }
        await engine.Manager.InitializeAsync(engine.Index, engine.Read, engine.Write, CancellationToken.None);
        // Permission fields are accepted even though this generation cannot store their keys.
        await engine.UpsertAsync(42, "Orchid invoice", "Nebula invoice total.",
            permissions: new { ownerId = 7, viewerUserIds = Array.Empty<long>(), viewerGroupIds = Array.Empty<long>() });
        await engine.RefreshAsync();

        using var host = LiveHost(engine, provider);
        using var client = host.CreateClient();

        foreach (var viewer in new[] { Unrestricted, Viewer(7) })
        {
            await ErrorAsync(client, Suggestions, new { prefix = "inv", limit = 1, viewer }, 503, "SERVICE_UNAVAILABLE");
        }
        var highlights = await OkAsync(client, Highlights,
            new { mode = "TEXT", queryText = "nebula", rootDocumentIds = new[] { 42 } }, "GetHighlightsResponse");
        Assert.Equal("<em>Nebula</em> invoice total.", (string?)highlights["hits"]![0]!["highlights"]!["content"]);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SearchEngineTransport _transport;
        private readonly ServiceProvider _services;
        private readonly string _suffix = Guid.NewGuid().ToString("N");

        public HttpClient Client { get; }
        public ISearchEngineTransport Transport => _transport;
        public ElasticsearchIndexManager Manager => _services.GetRequiredService<ElasticsearchIndexManager>();
        public string Index => $"us036-test-{_suffix}";
        public string Read => $"us036-read-{_suffix}";
        public string Write => $"us036-write-{_suffix}";

        private Fixture(Uri endpoint, string provider)
        {
            Client = new HttpClient { BaseAddress = endpoint };
            // Default options: the 1 MiB response limit applies to every engine read below.
            _transport = new SearchEngineTransport(new HttpClient { BaseAddress = endpoint },
                Options.Create(new SearchEngineOptions { Provider = provider }));
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SearchEngine:Provider"] = provider,
                ["SearchIndex:WriteAlias"] = Write,
                ["SearchIndex:Language"] = "English",
            }).Build();
            var registrations = new ServiceCollection();
            registrations.AddSearchEngine(configuration);
            registrations.AddSingleton<ISearchEngineTransport>(_transport);
            _services = registrations.BuildServiceProvider();
        }

        public static Task<Fixture> CreateAsync(string variable, string provider)
        {
            Assert.Equal("true", Environment.GetEnvironmentVariable("US035_TEST_DISPOSABLE"));
            var endpoint = new Uri(Environment.GetEnvironmentVariable(variable)!, UriKind.Absolute);
            Assert.True(endpoint.IsLoopback && endpoint.Scheme == Uri.UriSchemeHttp && endpoint.AbsolutePath == "/"
                && string.IsNullOrEmpty(endpoint.UserInfo), "Use an explicitly disposable local HTTP engine at its root URL.");
            return Task.FromResult(new Fixture(endpoint, provider));
        }

        public Task UpsertAsync(long id, string title, string content, string? note = null, string[]? tags = null, int revision = 1,
            object? permissions = null)
        {
            var envelope = Envelope("index-upsert-valid", id, revision);
            var payload = envelope["payload"]!;
            payload["rootDocumentId"] = id;
            payload["revision"] = revision;
            payload["title"] = title;
            payload["effectiveContent"] = content;
            foreach (var name in new[] { "correspondent", "documentType", "storagePath", "originalFilename" }) { payload[name] = null; }
            payload["tags"] = JsonSerializer.SerializeToNode(tags ?? []);
            payload["notes"] = note is null ? new JsonArray() : new JsonArray(new JsonObject { ["text"] = note, ["user"] = "alex" });
            payload["numNotes"] = note is null ? 0 : 1;
            payload["customFields"] = new JsonArray();
            foreach (var name in new[] { "ownerId", "viewerUserIds", "viewerGroupIds" }) { payload.AsObject().Remove(name); }
            if (permissions is not null)
            {
                foreach (var (name, value) in JsonSerializer.SerializeToNode(permissions)!.AsObject())
                {
                    payload[name] = value?.DeepClone();
                }
            }
            return ApplyAsync(envelope);
        }

        public Task DeleteAsync(long id) => ApplyAsync(Envelope("index-delete-valid", id, 100));

        public async Task RefreshAsync()
        {
            using var response = await Client.PostAsync($"/{Index}/_refresh", null);
            response.EnsureSuccessStatusCode();
        }

        private static JsonObject Envelope(string example, long id, int revision)
        {
            var envelope = JsonNode.Parse(ContractTestData.Example(example).GetRawText())!.AsObject();
            envelope["eventId"] = Guid.NewGuid().ToString();
            envelope["rootDocumentId"] = id;
            envelope["revision"] = revision;
            return envelope;
        }

        private async Task ApplyAsync(JsonObject envelope) => Assert.Equal(IndexingOutcome.Applied,
            await _services.GetRequiredService<IIndexingOperation>()
                .ApplyAsync(JsonSerializer.SerializeToElement(envelope), CancellationToken.None));

        public async ValueTask DisposeAsync()
        {
            using (var deleted = await Client.DeleteAsync($"/{Index}"))
            {
                if (deleted.StatusCode != HttpStatusCode.NotFound) { deleted.EnsureSuccessStatusCode(); }
            }
            foreach (string alias in new[] { Read, Write })
            {
                string guard = "paperless-search-role-guard-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(alias)));
                foreach (string role in new[] { "read", "write" })
                {
                    using var removed = await Client.DeleteAsync($"/.paperless-search-role-{role}/_alias/{guard}");
                    if (removed.StatusCode != HttpStatusCode.NotFound) { removed.EnsureSuccessStatusCode(); }
                }
            }
            await _services.DisposeAsync();
            _transport.Dispose();
            Client.Dispose();
        }
    }
}
