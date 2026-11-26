using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using SearchService.Api.Contracts;
using SearchService.Api.Tests.Contracts;
using SearchService.Application.Indexing;
using SearchService.Application.Search;
using SearchService.Application.Search.Advanced;
using SearchService.Infrastructure.SearchEngine;
using SearchService.Infrastructure.SearchEngine.Queries;
using SearchService.Infrastructure.SearchIndex;

namespace SearchService.Api.Tests.Search;

public class CandidateSearchLiveIntegrationTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly CandidateExecutionContext s_context = new("integration-test", Guid.Empty, null);

    [EngineFact("US035_TEST_ELASTICSEARCH")]
    public Task Elasticsearch_indexes_searches_deletes_and_restores() =>
        VerifyAsync("US035_TEST_ELASTICSEARCH", "Elasticsearch", "8.19.0");

    [EngineFact("US035_TEST_OPENSEARCH")]
    public Task OpenSearch_indexes_searches_deletes_and_restores() =>
        VerifyAsync("US035_TEST_OPENSEARCH", "OpenSearch", "2.19.7");

    private async Task VerifyAsync(string variable, string provider, string version)
    {
        Assert.Equal("true", Environment.GetEnvironmentVariable("US035_TEST_DISPOSABLE"));
        var endpoint = new Uri(Environment.GetEnvironmentVariable(variable)!, UriKind.Absolute);
        Assert.True(endpoint.IsLoopback && endpoint.Scheme == Uri.UriSchemeHttp && endpoint.AbsolutePath == "/"
            && string.IsNullOrEmpty(endpoint.UserInfo) && string.IsNullOrEmpty(endpoint.Query) && string.IsNullOrEmpty(endpoint.Fragment),
            "Use an explicitly disposable local HTTP engine at its root URL.");

        var suffix = Guid.NewGuid().ToString("N");
        string index = $"us035-test-{suffix}";
        string read = $"us035-read-{suffix}";
        string write = $"us035-write-{suffix}";
        long rootId = (long)int.MaxValue + RandomNumberGenerator.GetInt32(1, int.MaxValue);
        using var client = new HttpClient { BaseAddress = endpoint };
        using var engine = new SearchEngineTransport(new HttpClient { BaseAddress = endpoint },
            Options.Create(new SearchEngineOptions { Provider = provider }));
        var identity = await new SearchEngineHealthCheck(engine, Options.Create(new SearchEngineOptions { Provider = provider }))
            .CheckHealthAsync(new HealthCheckContext());
        Assert.Equal(HealthStatus.Healthy, identity.Status);
        using (var info = await client.GetAsync("/"))
        {
            info.EnsureSuccessStatusCode();
            Assert.Equal(version, JsonNode.Parse(await info.Content.ReadAsStringAsync())!["version"]!["number"]!.GetValue<string>());
        }
        foreach (string path in new[] { $"/{index}", $"/_alias/{read}", $"/_alias/{write}" })
        {
            using var existing = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, existing.StatusCode);
        }

        var transport = new RecordingTransport(engine);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SearchIndex:ReadAlias"] = read,
            ["SearchEngine:Provider"] = provider,
            ["CandidatePagination:Key"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["SearchIndex:WriteAlias"] = write,
            ["SearchIndex:Language"] = "English",
        }).Build();
        var registrations = new ServiceCollection();
        registrations.AddSearchEngine(configuration);
        registrations.AddSingleton<ISearchEngineTransport>(transport);
        using var services = registrations.BuildServiceProvider();
        bool initializationAttempted = false;
        try
        {
            initializationAttempted = true;
            await services.GetRequiredService<ElasticsearchIndexManager>().InitializeAsync(index, read, write, CancellationToken.None);
            using (var aliasResponse = await client.GetAsync($"/_alias/{read}"))
            {
                aliasResponse.EnsureSuccessStatusCode();
                var alias = JsonNode.Parse(await aliasResponse.Content.ReadAsStringAsync())![index]!["aliases"]![read]!;
                Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"bool":{"must_not":[{"term":{"search_deleted":true}}]}}"""), alias["filter"]));
            }
            var indexing = services.GetRequiredService<IIndexingOperation>();
            var search = services.GetRequiredService<CandidateSearch>();
            Assert.Equal(IndexingOutcome.Applied, await indexing.ApplyAsync(Event("index-upsert-valid", rootId, 4), default));
            await RefreshAsync(client, index);
            using (var host = CandidateEndpointTests.Host(transport, new CandidateServiceCaller("test-acl", true), read, provider))
            using (var http = host.CreateClient())
            using (var result = await CandidateEndpointTests.PostAsync(http, """{"mode":"TITLE","queryText":"orchid","limit":1}"""))
            {
                result.EnsureSuccessStatusCode();
                var httpPage = CandidateJson.ReadPage(await result.Content.ReadAsByteArrayAsync());
                Assert.Equal(rootId, Assert.Single(httpPage.Hits).RootDocumentId);
                Assert.False(httpPage.HasMore);
            }
            using (var host = CandidateEndpointTests.Host(transport, new CandidateServiceCaller("test-acl", true), read, provider))
            using (var http = host.CreateClient())
            using (var result = await CandidateEndpointTests.PostAsync(http,
                """{"mode":"ADVANCED","queryText":"title:orchid","limit":1}"""))
            {
                result.EnsureSuccessStatusCode();
                var httpPage = CandidateJson.ReadPage(await result.Content.ReadAsByteArrayAsync());
                Assert.Equal(rootId, Assert.Single(httpPage.Hits).RootDocumentId);
                Assert.False(httpPage.HasMore);
            }
            await VerifySearchesAsync(search, transport, rootId, true);

            Assert.Equal(IndexingOutcome.Applied, await indexing.ApplyAsync(Event("index-delete-valid", rootId, 5), default));
            await RefreshAsync(client, index);
            await VerifySearchesAsync(search, transport, rootId, false);

            Assert.Equal(IndexingOutcome.Stale, await indexing.ApplyAsync(Event("index-upsert-valid", rootId, 4), default));
            await RefreshAsync(client, index);
            await VerifySearchesAsync(search, transport, rootId, false);

            Assert.Equal(IndexingOutcome.Applied, await indexing.ApplyAsync(Event("index-upsert-valid", rootId, 6), default));
            await RefreshAsync(client, index);
            await VerifySearchesAsync(search, transport, rootId, true);
            const long Large = 9007199254740993;
            foreach (long id in new long[] { Large, 10, 2 })
            {
                Assert.Equal(IndexingOutcome.Applied, await indexing.ApplyAsync(Event("index-upsert-valid", id, 1), default));
            }
            Assert.Equal(IndexingOutcome.Applied, await indexing.ApplyAsync(Event("index-delete-valid", 8, 1), default));
            await RefreshAsync(client, index);
            var request = new TextCandidateRequest(SearchMode.Advanced, "*:*", 1,
                new CandidateSort(SortField.Created, SortDirection.Desc));
            async Task<CandidatePage> Page(TextCandidateRequest input) =>
                Assert.IsType<CandidateResult.Success>(await search.SearchAsync(input, s_context, default)).Page;
            var page = await Page(request);
            Assert.Equal(2, Assert.Single(page.Hits).RootDocumentId);
            Assert.Equal(1, page.Hits[0].CandidateRank);
            Assert.Equal(IndexingOutcome.Applied, await indexing.ApplyAsync(Event("index-delete-valid", Large, 2), default));
            Assert.Equal(IndexingOutcome.Applied, await indexing.ApplyAsync(Event("index-upsert-valid", 3, 1), default));
            Assert.Equal(IndexingOutcome.Applied, await indexing.ApplyAsync(Event("index-upsert-valid", 10, 2, "2020-01-01"), default));
            await RefreshAsync(client, index);
            long rank = 1;
            foreach (long expected in new[] { 10L, rootId, Large })
            {
                Assert.True(page.HasMore);
                page = await Page(request with { Cursor = page.NextCursor });
                var hit = Assert.Single(page.Hits);
                Assert.Equal(expected, hit.RootDocumentId);
                Assert.Equal(++rank, hit.CandidateRank);
                Assert.Equal(4, page.CandidateCount!.Value);
            }
            Assert.False(page.HasMore);
            foreach (var field in new[] { SortField.Relevance, SortField.Created, SortField.NumNotes })
            {
                foreach (var direction in new[] { SortDirection.Asc, SortDirection.Desc })
                {
                    var fresh = await Page(request with { Limit = 10, Sort = new(field, direction) });
                    var expected = field != SortField.Created ? new[] { 2L, 3, 10, rootId }
                        : direction == SortDirection.Asc ? new[] { 10L, 2, 3, rootId } : new[] { 2L, 3, rootId, 10 };
                    Assert.Equal(expected, fresh.Hits.Select(h => h.RootDocumentId));
                }
            }

            var unfinished = await Page(request);
            var expiredRequest = request with { Cursor = unfinished.NextCursor };
            var codec = services.GetRequiredService<CandidateCursor>();
            Assert.Null(codec.Read(expiredRequest, s_context.TrustedCallerId, out var position));
            using var probe = await client.PostAsJsonAsync("_search", new
            {
                pit = new { id = position!.Pit },
                query = new { term = new { search_deleted = true } },
                size = 0,
            });
            probe.EnsureSuccessStatusCode();
            var observed = JsonNode.Parse(await probe.Content.ReadAsStringAsync())!;
            long rawMarkers = (long)observed["hits"]!["total"]!["value"]!;
            Assert.Contains(rawMarkers, new long[] { 0, 2 });
            output.WriteLine($"{provider} returned {rawMarkers} of two markers for the native PIT without the service filter.");
            var latestPit = (string?)observed["pit_id"] ?? position.Pit;
            // Close only this test's PIT to simulate eviction without waiting for engine expiry.
            using var close = new HttpRequestMessage(HttpMethod.Delete, provider == "OpenSearch" ? "_search/point_in_time" : "_pit")
            {
                Content = provider == "OpenSearch" ? JsonContent.Create(new { pit_id = new[] { latestPit } })
                    : JsonContent.Create(new { id = latestPit }),
            };
            using var closed = await client.SendAsync(close);
            closed.EnsureSuccessStatusCode();
            var expired = Assert.IsType<CandidateResult.Failure>(await search.SearchAsync(expiredRequest, s_context, default));
            Assert.Equal(CandidateFailure.ExpiredContinuation, expired.Kind);
            Assert.Null(expired.Issues);
            await VerifyNullableSortsAsync(indexing, search, client, index, write);
            await VerifyTimestampSortsAsync(indexing, search, client, index);
            await VerifyAdvancedQueriesAsync(indexing, search, client, index);
        }
        finally
        {
            if (initializationAttempted)
            {
                using var deleted = await client.DeleteAsync($"/{index}");
                if (deleted.StatusCode != HttpStatusCode.NotFound) { deleted.EnsureSuccessStatusCode(); }
                foreach (string alias in new[] { read, write })
                {
                    string guard = "paperless-search-role-guard-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(alias)));
                    foreach (string role in new[] { "read", "write" })
                    {
                        using var removed = await client.DeleteAsync($"/.paperless-search-role-{role}/_alias/{guard}");
                        if (removed.StatusCode != HttpStatusCode.NotFound) { removed.EnsureSuccessStatusCode(); }
                    }
                }
            }
        }
    }

    private static async Task VerifyNullableSortsAsync(IIndexingOperation indexing, CandidateSearch search, HttpClient client,
        string index, string writeAlias)
    {
        const string Title = "nullablefixture";
        (long Id, long? Asn, long? Pages)[] fixtures =
        [
            (102, null, 0), (110, 0, null), (111, uint.MaxValue, long.MaxValue),
            (125, 7, 7), (1200, 7, 7),
        ];
        foreach (var (id, asn, pages) in fixtures)
        {
            var envelope = JsonNode.Parse(Event("index-upsert-valid", id, 1).GetRawText())!;
            var payload = envelope["payload"]!;
            payload["title"] = Title;
            payload["archiveSerialNumber"] = asn;
            payload["pageCount"] = pages;
            Assert.Equal(IndexingOutcome.Applied, await indexing.ApplyAsync(JsonSerializer.SerializeToElement(envelope), default));
        }
        // US-034 requires both JSON properties. Exercise a physically absent field only in this test-owned index.
        using var missing = await client.PutAsJsonAsync($"{writeAlias}/_create/12?require_alias=true", new { rootDocumentId = 12, title = Title });
        missing.EnsureSuccessStatusCode();
        await RefreshAsync(client, index);
        foreach (var field in new[] { SortField.ArchiveSerialNumber, SortField.PageCount })
        {
            foreach (var direction in new[] { SortDirection.Asc, SortDirection.Desc })
            {
                bool asc = direction == SortDirection.Asc;
                long[] expected = (field, asc) switch
                {
                    (SortField.ArchiveSerialNumber, true) => [110, 125, 1200, 111, 12, 102],
                    (SortField.ArchiveSerialNumber, false) => [111, 125, 1200, 110, 12, 102],
                    (SortField.PageCount, true) => [102, 125, 1200, 111, 12, 110],
                    _ => [111, 125, 1200, 102, 12, 110],
                };
                var request = new TextCandidateRequest(SearchMode.Title, Title, 1, new(field, direction));
                for (int i = 0; i < expected.Length; i++)
                {
                    var page = Assert.IsType<CandidateResult.Success>(await search.SearchAsync(request, s_context, default)).Page;
                    var hit = Assert.Single(page.Hits);
                    Assert.Equal(expected[i], hit.RootDocumentId);
                    Assert.Equal(i + 1, hit.CandidateRank);
                    Assert.Equal(expected.Length, page.CandidateCount!.Value);
                    Assert.Equal(i + 1 < expected.Length, page.HasMore);
                    if (field == SortField.PageCount && !asc && i == 0)
                    {
                        var update = JsonNode.Parse(Event("index-upsert-valid", 125, 2).GetRawText())!;
                        update["payload"]!["title"] = Title;
                        update["payload"]!["pageCount"] = null;
                        Assert.Equal(IndexingOutcome.Applied, await indexing.ApplyAsync(JsonSerializer.SerializeToElement(update), default));
                        await RefreshAsync(client, index);
                    }
                    request = request with { Cursor = page.NextCursor };
                }
            }
        }
    }

    private static async Task VerifyTimestampSortsAsync(IIndexingOperation indexing, CandidateSearch search,
        HttpClient client, string index)
    {
        const string Title = "timestampfixture";
        (long Id, string Added, string Modified)[] fixtures =
        [
            (5100, "2024-01-01T00:00:00.123001Z", "2024-01-01T00:00:00.123001Z"),
            (5200, "2024-01-01T00:00:00.123001Z", "2024-01-01T00:00:00.123001Z"),
            (5001, "2024-01-01T00:00:00.123002Z", "2024-01-01T00:00:00.123002Z"),
            (5002, "2024-01-01T02:00:00.123003+02:00", "2024-01-01T02:00:00.123003+02:00"),
            (5003, "1969-12-31T23:59:59.999999Z", "1969-12-31T23:59:59.999999Z"),
        ];
        foreach (var (id, added, modified) in fixtures)
        {
            Assert.Equal(IndexingOutcome.Applied, await indexing.ApplyAsync(
                Event("index-upsert-valid", id, 1, title: Title, added: added, modified: modified), default));
        }
        await RefreshAsync(client, index);

        foreach (var field in new[] { SortField.Added, SortField.Modified })
        {
            foreach (var (direction, expected) in new[]
            {
                (SortDirection.Asc, new long[] { 5003, 5100, 5200, 5001, 5002 }),
                (SortDirection.Desc, new long[] { 5002, 5001, 5100, 5200, 5003 }),
            })
            {
                var request = new TextCandidateRequest(SearchMode.Title, Title, 1, new(field, direction));
                for (int i = 0; i < expected.Length; i++)
                {
                    var page = Assert.IsType<CandidateResult.Success>(
                        await search.SearchAsync(request, s_context, default)).Page;
                    var hit = Assert.Single(page.Hits);
                    Assert.Equal(expected[i], hit.RootDocumentId);
                    Assert.Equal(i + 1, hit.CandidateRank);
                    Assert.Equal(expected.Length, page.CandidateCount!.Value);
                    Assert.Equal(i + 1 < expected.Length, page.HasMore);
                    request = request with { Cursor = page.NextCursor };
                }
            }
        }
    }

    private async Task VerifyAdvancedQueriesAsync(IIndexingOperation indexing, CandidateSearch search,
        HttpClient client, string index)
    {
        const string Title = "advancedfixture";
        var fixtures = new[]
        {
            (Id: 6101L, Title: "annual report", Checksum: "9f86d081", Notes: new[] { (Text: "secret phrase", User: (string?)"alice") },
                Custom: new[] { (Name: "Region", Value: "North") }, Tags: new[] { "Finance", "Legal" }),
            (Id: 6102L, Title: "annual records", Checksum: "4f86d081",
                Notes: new[] { (Text: "ordinary note", User: (string?)"alice"), (Text: "secret phrase", User: (string?)"bob") },
                Custom: new[] { (Name: "Region", Value: "South"), (Name: "Other", Value: "North") }, Tags: new[] { "Finance" }),
            (Id: 6103L, Title: "draft report 2045", Checksum: "5f86d081", Notes: Array.Empty<(string Text, string? User)>(),
                Custom: Array.Empty<(string Name, string Value)>(), Tags: new[] { "Legal" }),
            (Id: 6104L, Title: "東京大阪", Checksum: "6f86d081", Notes: Array.Empty<(string Text, string? User)>(),
                Custom: Array.Empty<(string Name, string Value)>(), Tags: Array.Empty<string>()),
            (Id: 6105L, Title: "copies copyright", Checksum: "7f86d081", Notes: Array.Empty<(string Text, string? User)>(),
                Custom: Array.Empty<(string Name, string Value)>(), Tags: Array.Empty<string>()),
        };
        foreach (var fixture in fixtures)
        {
            var envelope = JsonNode.Parse(Event("index-upsert-valid", fixture.Id, 1,
                created: fixture.Id == 6104 ? "2024-06-16" : "2024-06-15").GetRawText())!;
            var payload = envelope["payload"]!.AsObject();
            payload["title"] = fixture.Title;
            payload["effectiveContent"] = $"shared {Title}";
            payload["checksum"] = fixture.Checksum;
            payload["tags"] = JsonSerializer.SerializeToNode(fixture.Tags);
            payload["notes"] = JsonSerializer.SerializeToNode(fixture.Notes.Select(note => new { text = note.Text, user = note.User }));
            payload["numNotes"] = fixture.Notes.Length;
            payload["customFields"] = JsonSerializer.SerializeToNode(fixture.Custom
                .Select(field => new { name = field.Name, value = field.Value }));
            payload["added"] = fixture.Id <= 6102 ? "2024-06-15T12:00:00.123456Z" : "2024-06-16T12:00:00.123456Z";
            payload["modified"] = fixture.Id <= 6102 ? "2024-06-15T12:00:00.123456Z" : "2024-06-16T12:00:00.123456Z";
            var upsert = JsonSerializer.SerializeToElement(envelope);
            var validation = ContractTestData.Evaluate(ContractTestData.IndexSchema("search-upsert"), upsert);
            Assert.True(validation.IsValid, JsonSerializer.Serialize(validation));
            Assert.Equal(IndexingOutcome.Applied,
                await indexing.ApplyAsync(upsert, default));
        }
        await RefreshAsync(client, index);

        async Task<long[]> SearchIds(string query, SortField? sort = null)
        {
            var request = new TextCandidateRequest(SearchMode.Advanced, query, 10,
                new CandidateSort(sort ?? SortField.Created, SortDirection.Asc));
            var temporal = new TemporalContext(DateTimeOffset.Parse("2024-06-15T12:00:00Z"), TimeZoneInfo.Utc);
            var result = await search.SearchAsync(request, s_context, default, temporal);
            Assert.True(result is CandidateResult.Success, $"{query}: {result}");
            var page = ((CandidateResult.Success)result).Page;
            var ids = page.Hits.Select(hit => hit.RootDocumentId).ToArray();
            output.WriteLine($"{query} => {string.Join(",", ids)}");
            return ids;
        }

        Assert.Equal(new[] { 6101L }, await SearchIds("title:\"annual report\""));
        Assert.Equal(new[] { 6101L, 6102L }, await SearchIds("title:annual AND NOT title:draft"));
        Assert.Equal(new[] { 6101L, 6102L, 6103L }, await SearchIds("title:annual OR title:draft"));
        Assert.Equal(new[] { 6101L, 6103L }, await SearchIds("(title:annual OR title:draft) title:report"));
        Assert.Equal(new[] { 6101L }, await SearchIds("checksum:9F86*"));
        Assert.Equal(new[] { 6105L }, await SearchIds("title:copy*"));
        Assert.Equal(new[] { 6103L }, await SearchIds("title:20[!0-3]?"));
        Assert.Equal(new[] { 6104L }, await SearchIds("\"東京大阪\""));
        Assert.Equal(new[] { 6101L }, await SearchIds("tag:finance,legal"));
        Assert.Equal(new[] { 6101L }, await SearchIds("notes.user:alice AND notes.note:secret"));
        Assert.Equal(new[] { 6101L }, await SearchIds("custom_fields.name:region AND custom_fields.value:north"));
        Assert.Equal(new[] { 6101L, 6102L, 6103L, 6105L }, await SearchIds("created:2024-06-15", SortField.Created));
        Assert.Equal(new[] { 6101L, 6102L, 6103L, 6105L }, await SearchIds("created:today", SortField.Created));
        Assert.Equal(new[] { 6101L, 6102L }, await SearchIds("added:'2024-06-15T12:00:00.123456Z'", SortField.Added));
        Assert.Equal(new[] { 6101L, 6102L }, await SearchIds("added:'2024-06-15T12:00:00.123456Z'", SortField.Relevance));
        Assert.Equal(new[] { 6101L, 6102L }, await SearchIds("modified:'2024-06-15T12:00:00.123456Z'", SortField.Modified));
        Assert.Equal(new[] { 6101L, 6102L }, await SearchIds("modified:'2024-06-15T12:00:00.123456Z'", SortField.Created));
        Assert.Equal(new[] { 6104L }, await SearchIds("東京"));

        var continuation = new TextCandidateRequest(SearchMode.Advanced, "added:'2024-06-15T12:00:00.123456Z'", 1,
            new CandidateSort(SortField.Added, SortDirection.Asc));
        var first = Assert.IsType<CandidateResult.Success>(
            await search.SearchAsync(continuation, s_context, default,
                new TemporalContext(DateTimeOffset.Parse("2024-06-15T12:00:00Z"), TimeZoneInfo.Utc))).Page;
        Assert.Equal(6101, Assert.Single(first.Hits).RootDocumentId);
        Assert.True(first.HasMore);
        var second = Assert.IsType<CandidateResult.Success>(
            await search.SearchAsync(continuation with { Cursor = first.NextCursor }, s_context, default)).Page;
        Assert.Equal(6102, Assert.Single(second.Hits).RootDocumentId);
        Assert.Equal(2, second.Hits[0].CandidateRank);
    }

    private static async Task VerifySearchesAsync(CandidateSearch search, RecordingTransport transport, long rootId, bool visible)
    {
        foreach (var (mode, query, field, shouldMatch) in new[]
        {
            (SearchMode.Text, "nebula", "content_simple", visible),
            (SearchMode.Title, "orchid", "title_simple", visible),
            (SearchMode.Title, "nebula", "title_simple", false),
            (SearchMode.Advanced, "page_count:1 AND num_notes:2", "page_count", visible),
        })
        {
            transport.SearchRequests.Clear();
            var result = await search.SearchAsync(new TextCandidateRequest(mode, query, 10), s_context, default);
            var page = Assert.IsType<CandidateResult.Success>(result).Page;
            Assert.Equal(shouldMatch ? new[] { rootId } : Array.Empty<long>(), page.Hits.Select(hit => hit.RootDocumentId));
            Assert.Equal(shouldMatch ? 1 : 0, page.CandidateCount!.Value);
            Assert.Equal(CountRelation.Exact, page.CandidateCount.Relation);
            Assert.False(page.HasMore);
            Assert.Null(page.NextCursor);
            var sent = Assert.Single(transport.SearchRequests);
            Assert.Equal("_search?allow_partial_search_results=false", sent.Path);
            Assert.Contains(field, sent.Body, StringComparison.Ordinal);
            if (mode == SearchMode.Advanced) { Assert.Contains("num_notes", sent.Body, StringComparison.Ordinal); }
        }
    }

    private static JsonElement Event(string name, long rootId, int revision, string created = "2025-02-15",
        string? title = null, string? added = null, string? modified = null)
    {
        var value = JsonNode.Parse(ContractTestData.Example(name).GetRawText())!.AsObject();
        value["eventId"] = Guid.NewGuid().ToString();
        value["rootDocumentId"] = rootId;
        value["revision"] = revision;
        if (value["payload"] is JsonObject payload)
        {
            payload["rootDocumentId"] = rootId;
            payload["revision"] = revision;
            payload["created"] = created;
            payload["title"] = title ?? "Orchid invoice";
            payload["effectiveContent"] = "Nebula invoice";
            if (added is not null) { payload["added"] = added; }
            if (modified is not null) { payload["modified"] = modified; }
        }
        return JsonSerializer.SerializeToElement(value);
    }

    private static async Task RefreshAsync(HttpClient client, string index)
    {
        using var response = await client.PostAsync($"/{index}/_refresh", null);
        response.EnsureSuccessStatusCode();
    }

    private sealed class RecordingTransport(ISearchEngineTransport inner) : ISearchEngineTransport
    {
        public List<(string Path, string Body)> SearchRequests { get; } = [];

        public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.ToString().StartsWith("_search?", StringComparison.Ordinal))
            {
                SearchRequests.Add((request.RequestUri.ToString(), await request.Content!.ReadAsStringAsync(cancellationToken)));
            }
            return await inner.SendAsync(request, cancellationToken);
        }
    }
}
