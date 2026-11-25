using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using SearchService.Api.Tests.Contracts;
using SearchService.Application.Indexing;
using SearchService.Infrastructure.SearchEngine;
using SearchService.Infrastructure.SearchIndex;

namespace SearchService.Api.Tests;

public class IndexingOperationTests
{
    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, IndexingOutcome.RetryableFailure)]
    [InlineData(HttpStatusCode.ServiceUnavailable, IndexingOutcome.RetryableFailure)]
    [InlineData(HttpStatusCode.Unauthorized, IndexingOutcome.TerminalFailure)]
    [InlineData(HttpStatusCode.BadRequest, IndexingOutcome.TerminalFailure)]
    public async Task Engine_failures_have_controlled_outcomes(HttpStatusCode status, IndexingOutcome expected)
    {
        var transport = new TestTransport((_, _) => Task.FromResult(new HttpResponseMessage(status)));
        var repository = new SearchIndexingRepository(transport, "write-alias");
        Assert.Equal(expected, await repository.ApplyAsync(ContractTestData.Example("index-upsert-valid"), CancellationToken.None));
    }

    [Fact]
    public async Task Failure_after_a_missing_document_is_classified_from_the_write_response()
    {
        var transport = new TestTransport((request, _) => Task.FromResult(new HttpResponseMessage(
            request.Method == HttpMethod.Get ? HttpStatusCode.NotFound : HttpStatusCode.ServiceUnavailable)));
        var repository = new SearchIndexingRepository(transport, "write-alias");
        Assert.Equal(IndexingOutcome.RetryableFailure, await repository.ApplyAsync(ContractTestData.Example("index-upsert-valid"), CancellationToken.None));
        Assert.Equal(2, transport.RequestCount);
    }

    [Fact]
    public async Task Invalid_events_never_reach_the_engine()
    {
        var transport = new TestTransport((_, _) => throw new InvalidOperationException("Unexpected engine access"));
        var repository = new SearchIndexingRepository(transport, "write-alias");
        Assert.Equal(IndexingOutcome.Invalid, await repository.ApplyAsync(JsonSerializer.SerializeToElement(new { invalid = true }), CancellationToken.None));
        Assert.Equal(0, transport.RequestCount);
    }

    [Fact]
    public async Task Network_timeout_is_retryable_and_cancellation_propagates()
    {
        var timeout = new SearchIndexingRepository(new TestTransport((_, _) => throw new TimeoutException()), "write-alias");
        Assert.Equal(IndexingOutcome.RetryableFailure, await timeout.ApplyAsync(ContractTestData.Example("index-delete-valid"), CancellationToken.None));
        var canceled = new SearchIndexingRepository(new TestTransport((_, token) => throw new OperationCanceledException(token)), "write-alias");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled.ApplyAsync(ContractTestData.Example("index-delete-valid"), cancellation.Token));
    }


    [Theory]
    [InlineData("missing")]
    [InlineData("old")]
    [InlineData("mapping")]
    [InlineData("role")]
    [InlineData("multiple")]
    [InlineData("changed")]
    public async Task Incompatible_destination_never_mutates_a_document(string scenario)
    {
        var transport = new DestinationTransport(scenario);
        var repository = new SearchIndexingRepository(transport, "write-alias");

        var result = await repository.ApplyAsync(ContractTestData.Example("index-upsert-valid"), CancellationToken.None);

        Assert.Equal(IndexingOutcome.IncompatibleDestination, result);
        Assert.DoesNotContain(transport.Requests, request => request.Method == HttpMethod.Put);
    }

    private sealed class DestinationTransport(string scenario) : ISearchEngineTransport
    {
        public List<(HttpMethod Method, string Path)> Requests { get; } = [];
        private int _aliasReads;

        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.ToString();
            Requests.Add((request.Method, path));
            if (path == "_alias/write-alias")
            {
                _aliasReads++;
                if (scenario == "missing")
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                }
                var index = scenario == "changed" && _aliasReads > 1 ? "index-v3" : "index-v2";
                var aliases = new JsonObject { ["write-alias"] = new JsonObject { ["is_write_index"] = scenario != "role" } };
                var result = new JsonObject { [index] = new JsonObject { ["aliases"] = aliases } };
                if (scenario == "multiple")
                {
                    result["other"] = new JsonObject { ["aliases"] = new JsonObject { ["write-alias"] = new JsonObject() } };
                }
                return Task.FromResult(Json(result));
            }
            if (path == "index-v2" || path == "index-v3")
            {
                var type = typeof(ElasticsearchIndexManager).Assembly.GetType("SearchService.Infrastructure.SearchIndex.SearchIndexDefinition")!;
                var create = type.GetMethod("Create", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
                var definition = (JsonObject)create.Invoke(null, [null])!;
                if (scenario == "old") { definition["mappings"]!["_meta"]!["paperless_schema_version"] = "1"; }
                if (scenario == "mapping") { definition["mappings"]!["properties"]!["search_deleted"]!["type"] = "keyword"; }
                return Task.FromResult(Json(new JsonObject
                {
                    [path] = new JsonObject
                    {
                        ["mappings"] = definition["mappings"]!.DeepClone(),
                        ["settings"] = new JsonObject { ["index"] = definition["settings"]!.DeepClone() },
                    },
                }));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static HttpResponseMessage Json(JsonObject body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString()) };
    }

    private sealed class TestTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : ISearchEngineTransport
    {
        public int RequestCount { get; private set; }
        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.ToString();
            if (path == "_alias/write-alias")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"index-v2":{"aliases":{"write-alias":{"is_write_index":true}}}}"""),
                });
            }
            if (path == "index-v2")
            {
                var type = typeof(ElasticsearchIndexManager).Assembly.GetType("SearchService.Infrastructure.SearchIndex.SearchIndexDefinition")!;
                var create = type.GetMethod("Create", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
                var definition = (JsonObject)create.Invoke(null, [null])!;
                var result = new JsonObject
                {
                    ["index-v2"] = new JsonObject
                    {
                        ["mappings"] = definition["mappings"]!.DeepClone(),
                        ["settings"] = new JsonObject { ["index"] = definition["settings"]!.DeepClone() },
                    }
                };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(result.ToJsonString()) });
            }
            RequestCount++;
            return send(request, cancellationToken);
        }
    }
}
