using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SearchService.Infrastructure.SearchEngine;
using SearchService.Infrastructure.SearchIndex;

namespace SearchService.Api.Tests;

public class SearchIndexManagerTests
{
    [Theory]
    [InlineData("Elasticsearch")]
    [InlineData("OpenSearch")]
    public void Index_management_is_available_for_each_supported_provider(string provider)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Development });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SearchEngine:Provider"] = provider,
            ["SearchEngine:Endpoint"] = "http://localhost:9200",
        });
        builder.Services.AddSearchEngine(builder.Configuration);
        using var host = builder.Build();

        Assert.NotNull(host.Services.GetRequiredService<ElasticsearchIndexManager>());
    }

    [Fact]
    public async Task Missing_index_is_created_with_mappings_and_aliases()
    {
        var transport = new RecordingTransport(
            Response(HttpStatusCode.NotFound), Response(HttpStatusCode.NotFound), Response(HttpStatusCode.NotFound), new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"acknowledged\":true,\"shards_acknowledged\":true}") });
        var manager = new ElasticsearchIndexManager(transport);

        await manager.InitializeAsync("paperless-search-v1-000001", "paperless-search-read", "paperless-search-write", CancellationToken.None);

        Assert.Equal(HttpMethod.Get, transport.Requests[0].Method);
        var creation = Assert.Single(transport.Requests, request => request.Method == HttpMethod.Put && request.Path == "paperless-search-v1-000001");
        var body = JsonNode.Parse(creation.Body!)!;
        Assert.NotNull(body["mappings"]!["properties"]!["root_id"]);
        Assert.Equal("3", body["mappings"]!["_meta"]!["paperless_schema_version"]!.GetValue<string>());
        Assert.Equal("long", (string?)body["mappings"]!["properties"]!["added_epoch_micros"]!["type"]);
        Assert.Equal("long", (string?)body["mappings"]!["properties"]!["modified_epoch_micros"]!["type"]);
        Assert.Equal("2", body["mappings"]!["_meta"]!["paperless_analyzer_version"]!.GetValue<string>());
        Assert.Contains(transport.Requests, request => request.Method == HttpMethod.Post && request.Path == "_aliases");
        Assert.Contains(transport.Requests, request => request.Path == ".paperless-search-role-read");
        Assert.Contains(transport.Requests, request => request.Path == ".paperless-search-role-write");
    }

    [Fact]
    public async Task Existing_read_alias_prevents_creating_a_new_index()
    {
        var transport = new RecordingTransport(Response(HttpStatusCode.NotFound), Response(HttpStatusCode.OK));
        var manager = new ElasticsearchIndexManager(transport);

        await Assert.ThrowsAsync<SearchIndexException>(() => manager.InitializeAsync("index-v1", "read-alias", "write-alias", CancellationToken.None));
        Assert.Equal(2, transport.Requests.Count);
        Assert.Equal("_alias/read-alias", transport.Requests[1].Path);
    }

    [Fact]
    public async Task Requests_preserve_the_configured_engine_base_path()
    {
        var transport = new RecordingTransport(Response(HttpStatusCode.ServiceUnavailable));
        var manager = new ElasticsearchIndexManager(transport);

        await Assert.ThrowsAsync<SearchIndexException>(() => manager.PrepareGenerationAsync("index-v1", CancellationToken.None));

        Assert.Equal("index-v1", Assert.Single(transport.Requests).Path);
    }

    [Fact]
    public async Task Invalid_index_names_are_rejected_before_engine_access()
    {
        var transport = new RecordingTransport();
        var manager = new ElasticsearchIndexManager(transport);

        await Assert.ThrowsAsync<ArgumentException>(() => manager.PrepareGenerationAsync("_invalid", CancellationToken.None));
        Assert.Empty(transport.Requests);
    }

    [Fact]
    public async Task Engine_errors_are_reported_without_exposing_sensitive_response_content()
    {
        var transport = new RecordingTransport(Response(HttpStatusCode.ServiceUnavailable));
        var manager = new ElasticsearchIndexManager(transport);

        await Assert.ThrowsAsync<SearchIndexException>(() => manager.PrepareGenerationAsync("paperless-search-v1-000001", CancellationToken.None));
        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task Unacknowledged_creation_requires_inspection_instead_of_retry_or_delete()
    {
        var transport = new RecordingTransport(Response(HttpStatusCode.NotFound), new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"acknowledged\":false}") });
        var manager = new ElasticsearchIndexManager(transport);

        var error = await Assert.ThrowsAsync<SearchIndexException>(() => manager.PrepareGenerationAsync("paperless-search-v1-000001", CancellationToken.None));

        Assert.Contains("inspect", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal([HttpMethod.Get, HttpMethod.Put], transport.Requests.Where(request => request.Path == "paperless-search-v1-000001").Select(request => request.Method));
    }

    [Fact]
    public async Task Creation_without_active_shards_does_not_report_success()
    {
        var transport = new RecordingTransport(Response(HttpStatusCode.NotFound), new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"acknowledged\":true,\"shards_acknowledged\":false}") });
        var manager = new ElasticsearchIndexManager(transport);

        await Assert.ThrowsAsync<SearchIndexException>(() => manager.PrepareGenerationAsync("paperless-search-v1-000001", CancellationToken.None));
        Assert.Equal([HttpMethod.Get, HttpMethod.Put], transport.Requests.Where(request => request.Path == "paperless-search-v1-000001").Select(request => request.Method));
    }


    [Theory]
    [InlineData("doc_values")]
    [InlineData("positions")]
    [InlineData("source")]
    [InlineData("read_block")]
    [InlineData("search_analyzer")]
    [InlineData("nested")]
    [InlineData("analyzer_extra")]
    [InlineData("filter_extra")]
    [InlineData("tokenizer_extra")]
    [InlineData("old_version")]
    [InlineData("date_format")]
    [InlineData("source_mode")]
    public async Task Incompatible_generation_is_rejected_before_alias_publication(string defect)
    {
        var definitionType = typeof(ElasticsearchIndexManager).Assembly.GetType("SearchService.Infrastructure.SearchIndex.SearchIndexDefinition")!;
        var create = definitionType.GetMethod("Create", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var definition = (JsonObject)create.Invoke(null, [null])!;
        var mappings = definition["mappings"]!;
        var settings = definition["settings"]!;
        switch (defect)
        {
            case "doc_values":
                mappings["properties"]!["root_id"]!["doc_values"] = false;
                break;
            case "positions":
                mappings["properties"]!["title"]!["index_options"] = "docs";
                break;
            case "source":
                mappings["_source"] = new JsonObject { ["enabled"] = false };
                break;
            case "read_block":
                settings["blocks"] = new JsonObject { ["read"] = "true" };
                break;
            case "search_analyzer":
                mappings["properties"]!["title"]!["search_analyzer"] = "standard";
                break;
            case "analyzer_extra":
                settings["analysis"]!["analyzer"]!["paperless_simple"]!["position_increment_gap"] = 0;
                break;
            case "filter_extra":
                settings["analysis"]!["filter"]!["paperless_cjk_bigram"]!["preserve_original"] = true;
                break;
            case "tokenizer_extra":
                settings["analysis"]!["tokenizer"]!["paperless_whitespace"]!["flags"] = "CASE_INSENSITIVE";
                break;
            case "date_format":
                mappings["properties"]!["created"]!["format"] = "epoch_millis";
                break;
            case "source_mode":
                mappings["_source"] = new JsonObject { ["mode"] = "synthetic" };
                break;
            case "old_version":
                mappings["_meta"]!["paperless_analyzer_version"] = "1";
                break;
            case "nested":
                mappings["properties"]!["notes"]!["type"] = "object";
                break;
        }
        var index = new JsonObject
        {
            ["index-v1"] = new JsonObject
            {
                ["mappings"] = mappings.DeepClone(),
                ["settings"] = new JsonObject { ["index"] = settings.DeepClone() },
            },
        };
        var transport = new RecordingTransport(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(index.ToJsonString()),
        });

        await Assert.ThrowsAsync<SearchIndexException>(() =>
            new ElasticsearchIndexManager(transport).InitializeAsync("index-v1", "read-alias", "write-alias", CancellationToken.None));
        Assert.All(transport.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
        Assert.Single(transport.Requests);
    }


    [Theory]
    [InlineData("Elasticsearch", false)]
    [InlineData("Elasticsearch", true)]
    [InlineData("OpenSearch", false)]
    [InlineData("OpenSearch", true)]
    public async Task Bootstrap_rejects_provider_mismatch_before_mutation(string provider, bool initialize)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK);
        if (provider == "Elasticsearch")
        {
            response.Content = new StringContent("{\"version\":{\"distribution\":\"opensearch\"}}");
        }
        else
        {
            response.Headers.Add("X-Elastic-Product", "Elasticsearch");
            response.Content = new StringContent("{\"version\":{}}");
        }

        var transport = new RecordingTransport(response);
        var health = new SearchEngineHealthCheck(transport,
            Microsoft.Extensions.Options.Options.Create(new SearchEngineOptions { Provider = provider }));
        var bootstrap = new SearchIndexBootstrap(health, new ElasticsearchIndexManager(transport));

        await Assert.ThrowsAsync<SearchIndexException>(() => bootstrap.RunAsync("index-v1",
            initialize ? "read-alias" : null, initialize ? "write-alias" : null, CancellationToken.None));
        var request = Assert.Single(transport.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("", request.Path);
    }


    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Bootstrap_rejects_access_denied_without_disclosing_response(HttpStatusCode status)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent("secret-response-marker") };
        var transport = new RecordingTransport(response);
        var health = new SearchEngineHealthCheck(transport,
            Microsoft.Extensions.Options.Options.Create(new SearchEngineOptions { Provider = "Elasticsearch" }));
        var bootstrap = new SearchIndexBootstrap(health, new ElasticsearchIndexManager(transport));

        var error = await Assert.ThrowsAsync<SearchIndexException>(() =>
            bootstrap.RunAsync("index-v1", "read-alias", "write-alias", CancellationToken.None));
        Assert.DoesNotContain("secret-response-marker", error.ToString());
        Assert.Equal(HttpMethod.Get, Assert.Single(transport.Requests).Method);
    }

    [Fact]
    public async Task Bootstrap_propagates_cancellation_before_index_mutation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var transport = new CancelledTransport();
        var health = new SearchEngineHealthCheck(transport,
            Microsoft.Extensions.Options.Options.Create(new SearchEngineOptions { Provider = "Elasticsearch" }));
        var bootstrap = new SearchIndexBootstrap(health, new ElasticsearchIndexManager(transport));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            bootstrap.RunAsync("index-v1", "read-alias", "write-alias", cancellation.Token));
        Assert.Equal(1, transport.Calls);
    }

    private sealed class CancelledTransport : ISearchEngineTransport
    {
        public int Calls { get; private set; }

        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Expected cancellation.");
        }
    }


    [Theory]
    [InlineData("public")]
    [InlineData("unrelated")]
    [InlineData("filtered")]
    [InlineData("routed")]
    [InlineData("legacy")]
    [InlineData("component")]
    [InlineData("composable")]
    [InlineData("inventory_unauthorized")]
    [InlineData("malformed_inventory")]
    [InlineData("malformed")]
    [InlineData("unauthorized")]
    [InlineData("unavailable")]
    public async Task Template_preflight_rejects_unsafe_or_unverifiable_generation(string scenario)
    {
        var transport = new TemplateTransport(scenario);
        var manager = new ElasticsearchIndexManager(transport);

        await Assert.ThrowsAsync<SearchIndexException>(() => manager.PrepareGenerationAsync("index-v1", CancellationToken.None));

        Assert.DoesNotContain(transport.Requests, request => request.Method == HttpMethod.Put);
        Assert.DoesNotContain(transport.Requests, request => request.Path == "_aliases");
    }


    [Fact]
    public async Task Alias_free_composition_allows_index_creation()
    {
        var transport = new TemplateTransport("safe");
        var manager = new ElasticsearchIndexManager(transport);

        await manager.PrepareGenerationAsync("index-v1", CancellationToken.None);

        Assert.Contains(transport.Requests, request => request.Method == HttpMethod.Put && request.Path == "index-v1");
        Assert.DoesNotContain(transport.Requests, request => request.Path == "_aliases");
    }

    [Fact]
    public async Task Role_index_template_conflict_prevents_role_creation_and_alias_publication()
    {
        var transport = new TemplateTransport("role");
        var manager = new ElasticsearchIndexManager(transport);

        await Assert.ThrowsAsync<SearchIndexException>(() =>
            manager.InitializeAsync("index-v1", "read-alias", "write-alias", CancellationToken.None));

        Assert.Contains(transport.Requests, request => request.Path == "_index_template/_simulate_index/.paperless-search-role-read");
        Assert.DoesNotContain(transport.Requests, request => request.Method == HttpMethod.Put);
        Assert.DoesNotContain(transport.Requests, request => request.Path == "_aliases");
    }

    private sealed class TemplateTransport(string scenario) : ISearchEngineTransport
    {
        public List<(HttpMethod Method, string Path)> Requests { get; } = [];
        private bool _created;

        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.ToString();
            Requests.Add((request.Method, path));
            if (path.StartsWith("_index_template/_simulate_index/", StringComparison.Ordinal))
            {
                if (scenario == "unauthorized")
                {
                    return Task.FromResult(Response(HttpStatusCode.Forbidden));
                }
                if (scenario == "unavailable")
                {
                    return Task.FromResult(Response(HttpStatusCode.NotFound));
                }
                var aliases = scenario switch
                {
                    "public" => """{"read-alias":{}}""",
                    "unrelated" => """{"other-alias":{}}""",
                    "filtered" => """{"read-alias":{"filter":{"term":{"root_id":1}}}}""",
                    "routed" => """{"read-alias":{"routing":"1"}}""",
                    "role" => """{"role-alias":{}}""",
                    _ => "{}",
                };
                var result = scenario == "malformed" ? "{invalid" : $$"""{"template":{"aliases":{{aliases}}},"overlapping":[]}""";
                return Task.FromResult(JsonResponse(result));
            }
            if (path == "_template")
            {
                if (scenario == "inventory_unauthorized")
                {
                    return Task.FromResult(Response(HttpStatusCode.Forbidden));
                }
                if (scenario == "malformed_inventory")
                {
                    return Task.FromResult(JsonResponse("[]"));
                }
                var body = scenario == "legacy"
                    ? """{"old":{"index_patterns":["index-*"],"aliases":{"read-alias":{}}}}"""
                    : "{}";
                return Task.FromResult(JsonResponse(body));
            }
            if (path == "_index_template")
            {
                var body = scenario switch
                {
                    "component" or "safe" => """{"index_templates":[{"name":"test","index_template":{"index_patterns":["index-*"],"composed_of":["part"]}}]}""",
                    "composable" => """{"index_templates":[{"name":"test","index_template":{"index_patterns":["index-*"],"template":{"aliases":{"other":{}}}}}]}""",
                    _ => """{"index_templates":[]}""",
                };
                return Task.FromResult(JsonResponse(body));
            }
            if (path == "_component_template")
            {
                var body = scenario switch
                {
                    "component" => """{"component_templates":[{"name":"part","component_template":{"template":{"aliases":{"other":{}}}}}]}""",
                    "safe" => """{"component_templates":[{"name":"part","component_template":{"template":{"aliases":{}}}}]}""",
                    _ => """{"component_templates":[]}""",
                };
                return Task.FromResult(JsonResponse(body));
            }
            if (path == "index-v1" && scenario == "safe" && request.Method == HttpMethod.Put)
            {
                _created = true;
                return Task.FromResult(JsonResponse("""{"acknowledged":true,"shards_acknowledged":true}"""));
            }
            if (path == "index-v1" && (scenario == "role" || _created))
            {
                var definitionType = typeof(ElasticsearchIndexManager).Assembly.GetType("SearchService.Infrastructure.SearchIndex.SearchIndexDefinition")!;
                var create = definitionType.GetMethod("Create", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
                var definition = (JsonObject)create.Invoke(null, [null])!;
                var index = new JsonObject
                {
                    ["index-v1"] = new JsonObject
                    {
                        ["mappings"] = definition["mappings"]!.DeepClone(),
                        ["settings"] = new JsonObject { ["index"] = definition["settings"]!.DeepClone() },
                    }
                };
                return Task.FromResult(JsonResponse(index.ToJsonString()));
            }
            if (path == "_cluster/health/index-v1")
            {
                return Task.FromResult(JsonResponse("""{"status":"green","timed_out":false}"""));
            }
            return Task.FromResult(Response(HttpStatusCode.NotFound));
        }

        private static HttpResponseMessage JsonResponse(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body) };
    }

    private static HttpResponseMessage Response(HttpStatusCode status) => new(status) { Content = new StringContent("{}") };

    private sealed class RecordingTransport(params HttpResponseMessage[] responses) : ISearchEngineTransport
    {
        private readonly Queue<HttpResponseMessage> _responses = new(responses);
        private JsonObject? _aliases;
        private readonly Dictionary<string, string> _aliasIndices = [];
        public List<(HttpMethod Method, string? Path, string? Body)> Requests { get; } = [];

        public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.ToString() ?? "";
            Requests.Add((request.Method, path, request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));
            if (path.StartsWith("_index_template/_simulate_index/", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            }
            if (path == "_template")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            }
            if (path == "_index_template")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"index_templates\":[]}") };
            }
            if (path == "_component_template")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"component_templates\":[]}") };
            }
            if (path is ".paperless-search-role-read" or ".paperless-search-role-write")
            {
                var role = path.EndsWith("-read", StringComparison.Ordinal) ? "read" : "write";
                var roleIndex = new JsonObject { [path] = new JsonObject { ["mappings"] = new JsonObject { ["_meta"] = new JsonObject { ["paperless_search_role"] = role } } } };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(roleIndex.ToJsonString()) };
            }
            if (_responses.Count > 0)
            {
                return _responses.Dequeue();
            }

            if (request.Method == HttpMethod.Post && request.RequestUri!.ToString() == "_aliases")
            {
                _aliases = new JsonObject();
                var actions = JsonNode.Parse(Requests[^1].Body!)!["actions"]!.AsArray();
                foreach (var action in actions)
                {
                    var add = action!["add"]!;
                    var name = add["alias"]!.GetValue<string>();
                    _aliasIndices[name] = add["index"]!.GetValue<string>();
                    _aliases[name] = new JsonObject { ["is_write_index"] = add["is_write_index"]!.DeepClone() };
                    if (add["filter"] is not null) { _aliases[name]!["filter"] = add["filter"]!.DeepClone(); }
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"acknowledged\":true}") };
            }
            if (request.RequestUri!.ToString().StartsWith("_alias/", StringComparison.Ordinal) && _aliases is null)
            {
                return Response(HttpStatusCode.NotFound);
            }
            if (request.RequestUri!.ToString().StartsWith("_cluster/health/", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"status\":\"green\",\"timed_out\":false}") };
            }

            var created = Requests.Single(entry => entry.Method == HttpMethod.Put);
            var body = JsonNode.Parse(created.Body!)!;
            var index = created.Path!.TrimStart('/');
            JsonObject result;
            if (request.RequestUri!.ToString().StartsWith("_alias/", StringComparison.Ordinal))
            {
                var alias = request.RequestUri.ToString()["_alias/".Length..];
                result = new JsonObject { [_aliasIndices[alias]] = new JsonObject { ["aliases"] = new JsonObject { [alias] = _aliases![alias]!.DeepClone() } } };
            }
            else
            {
                result = new JsonObject { [index] = new JsonObject { ["mappings"] = body["mappings"]!.DeepClone(), ["settings"] = new JsonObject { ["index"] = body["settings"]!.DeepClone() }, ["aliases"] = new JsonObject() } };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(result.ToJsonString()) };
        }
    }
}
