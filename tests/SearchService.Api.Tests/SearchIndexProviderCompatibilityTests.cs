using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using SearchService.Infrastructure.SearchEngine;
using SearchService.Infrastructure.SearchIndex;

namespace SearchService.Api.Tests;

public class SearchIndexProviderCompatibilityTests
{
    [EngineFact("US033_TEST_ELASTICSEARCH")]
    public Task Elasticsearch_preserves_and_searches_the_canonical_projection()
        => CheckCanonicalProjectionAsync("US033_TEST_ELASTICSEARCH");

    [EngineFact("US033_TEST_OPENSEARCH")]
    public Task OpenSearch_preserves_and_searches_the_canonical_projection()
        => CheckCanonicalProjectionAsync("US033_TEST_OPENSEARCH");


    [EngineFact("US033_TEST_ELASTICSEARCH")]
    public Task Elasticsearch_simple_and_cjk_analyzers_preserve_membership()
        => CheckAnalyzersAsync("US033_TEST_ELASTICSEARCH");

    [EngineFact("US033_TEST_OPENSEARCH")]
    public Task OpenSearch_simple_and_cjk_analyzers_preserve_membership()
        => CheckAnalyzersAsync("US033_TEST_OPENSEARCH");

    private static async Task CheckAnalyzersAsync(string variable)
    {
        var endpoint = new Uri(Environment.GetEnvironmentVariable(variable)!);
        var index = $"us033-analyzers-{Guid.NewGuid():N}";
        using var client = new HttpClient { BaseAddress = endpoint };
        using var transport = new SearchEngineTransport(new HttpClient { BaseAddress = endpoint }, Options.Create(new SearchEngineOptions()));
        try
        {
            await new ElasticsearchIndexManager(transport).PrepareGenerationAsync(index, CancellationToken.None);
            async Task<string[]> AnalyzeAsync(string analyzer, string value)
            {
                using var response = await client.PostAsJsonAsync($"/{index}/_analyze", new { analyzer, text = value });
                response.EnsureSuccessStatusCode();
                var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
                return json["tokens"]!.AsArray().Select(token => token!["token"]!.GetValue<string>()).ToArray();
            }

            Assert.Equal(new[] { "i\u0307", "cafe", "ss" }, await AnalyzeAsync("paperless_simple", "İ café ß"));
            Assert.Contains("東京", await AnalyzeAsync("paperless_cjk", new string('山', 254) + "東京"));
            Assert.DoesNotContain("東京", await AnalyzeAsync("paperless_cjk", "東 x 京"));
            Assert.Contains("東京", await AnalyzeAsync("paperless_cjk", "東京都"));

            using var stored = await client.PutAsJsonAsync($"/{index}/_doc/opaque?refresh=true",
                new { title = "İ " + new string('山', 254) + "東京", effectiveContent = new string('山', 254) + "東京" });
            stored.EnsureSuccessStatusCode();
            foreach (var field in new[] { "title_cjk", "content_cjk" })
            {
                using var search = await client.PostAsJsonAsync($"/{index}/_search",
                    new { query = new { term = new Dictionary<string, string> { [field] = "東京" } } });
                search.EnsureSuccessStatusCode();
                Assert.Single(JsonNode.Parse(await search.Content.ReadAsStringAsync())!["hits"]!["hits"]!.AsArray());
            }

            using var simple = await client.PostAsJsonAsync($"/{index}/_search",
                new { query = new { regexp = new Dictionary<string, string> { ["title_simple"] = ".*i\u0307.*" } } });
            simple.EnsureSuccessStatusCode();
            Assert.Single(JsonNode.Parse(await simple.Content.ReadAsStringAsync())!["hits"]!["hits"]!.AsArray());
        }
        finally
        {
            await client.DeleteAsync($"/{index}");
        }
    }


    [EngineFact("US033_TEST_ELASTICSEARCH")]
    public Task Elasticsearch_rejects_alias_bearing_templates()
        => CheckTemplateAliasesAsync("US033_TEST_ELASTICSEARCH", "Elasticsearch");

    [EngineFact("US033_TEST_OPENSEARCH")]
    public Task OpenSearch_rejects_alias_bearing_templates()
        => CheckTemplateAliasesAsync("US033_TEST_OPENSEARCH", "OpenSearch");

    private static async Task CheckTemplateAliasesAsync(string variable, string provider)
    {
        var endpoint = new Uri(Environment.GetEnvironmentVariable(variable)!);
        var suffix = Guid.NewGuid().ToString("N");
        var index = $"us033-template-index-{suffix}";
        var alias = $"us033-template-alias-{suffix}";
        var template = $"us033-template-{suffix}";
        using var client = new HttpClient { BaseAddress = endpoint };
        using var transport = new SearchEngineTransport(new HttpClient { BaseAddress = endpoint },
            Options.Create(new SearchEngineOptions { Provider = provider }));
        var health = new SearchEngineHealthCheck(transport, Options.Create(new SearchEngineOptions { Provider = provider }));
        var identity = await health.CheckHealthAsync(new Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckContext());
        Assert.Equal(Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Healthy, identity.Status);

        foreach (var kind in new[] { "_index_template", "_template" })
        {
            var templatePath = $"/{kind}/{template}";
            bool created = false;
            bool attemptedPreparation = false;
            try
            {
                using var before = await client.GetAsync($"/{index}");
                Assert.Equal(System.Net.HttpStatusCode.NotFound, before.StatusCode);
                var aliases = new Dictionary<string, object> { [alias] = new { } };
                object body = kind == "_index_template"
                    ? new { index_patterns = new[] { index }, template = new { aliases } }
                    : new { index_patterns = new[] { index }, aliases };
                using var put = await client.PutAsJsonAsync(templatePath, body);
                put.EnsureSuccessStatusCode();
                created = true;

                attemptedPreparation = true;
                await Assert.ThrowsAsync<SearchIndexException>(() =>
                    new ElasticsearchIndexManager(transport).PrepareGenerationAsync(index, CancellationToken.None));
                using var indexResponse = await client.GetAsync($"/{index}");
                using var aliasResponse = await client.GetAsync($"/_alias/{alias}");
                Assert.Equal(System.Net.HttpStatusCode.NotFound, indexResponse.StatusCode);
                Assert.Equal(System.Net.HttpStatusCode.NotFound, aliasResponse.StatusCode);
            }
            finally
            {
                if (attemptedPreparation)
                {
                    using var removedIndex = await client.DeleteAsync($"/{index}");
                    Assert.True(removedIndex.IsSuccessStatusCode || removedIndex.StatusCode == System.Net.HttpStatusCode.NotFound);
                }
                if (created)
                {
                    using var deleted = await client.DeleteAsync(templatePath);
                    deleted.EnsureSuccessStatusCode();
                }
            }
        }
    }

    private static async Task CheckCanonicalProjectionAsync(string variable)
    {
        var endpoint = new Uri(Environment.GetEnvironmentVariable(variable)!);
        var index = $"us033-canonical-{Guid.NewGuid():N}";
        using var client = new HttpClient { BaseAddress = endpoint };
        using var transport = new SearchEngineTransport(new HttpClient { BaseAddress = endpoint }, Options.Create(new SearchEngineOptions()));
        var manager = new ElasticsearchIndexManager(transport, "es");
        var document = JsonNode.Parse("""
            {"rootDocumentId":123,"revision":4,"effectiveContentVersionId":null,"effectiveContentVersionIndex":null,
             "title":"Factura", "effectiveContent":"documentos pendientes", "originalFilename":"",
             "checksum":"abc", "correspondent":null, "documentType":"", "storagePath":null,
             "tags":["compras"], "notes":[{"text":"pagada","user":"ana"}],
             "customFields":[{"name":"cliente","value":"ejemplo"}], "archiveSerialNumber":0,
             "pageCount":null,"numNotes":1,"created":"2024-01-01", "modified":"2024-01-02T00:00:00Z",
             "added":"2024-01-03T00:00:00Z"}
            """)!;

        try
        {
            await manager.PrepareGenerationAsync(index, CancellationToken.None);
            using var put = await client.PutAsJsonAsync($"/{index}/_doc/123?refresh=true", document);
            Assert.True(put.IsSuccessStatusCode, await put.Content.ReadAsStringAsync());
            await manager.PrepareGenerationAsync(index, CancellationToken.None);
            using var get = await client.GetAsync($"/{index}/_doc/123");
            get.EnsureSuccessStatusCode();
            var stored = JsonNode.Parse(await get.Content.ReadAsStringAsync())!["_source"];
            Assert.True(JsonNode.DeepEquals(document, stored));

            using var search = await client.PostAsJsonAsync($"/{index}/_search", new { query = new { match = new { effectiveContent = "documento" } } });
            search.EnsureSuccessStatusCode();
            var result = JsonNode.Parse(await search.Content.ReadAsStringAsync());
            Assert.Single(result!["hits"]!["hits"]!.AsArray());

            using var nestedSearch = await client.PostAsJsonAsync($"/{index}/_search", new
            {
                query = new { nested = new { path = "customFields", query = new { match = new Dictionary<string, string> { ["customFields.value"] = "ejemplo" } } } },
            });
            nestedSearch.EnsureSuccessStatusCode();
            Assert.Single(JsonNode.Parse(await nestedSearch.Content.ReadAsStringAsync())!["hits"]!["hits"]!.AsArray());

            foreach (var (field, text) in new[] { ("note_text", "pagada"), ("note_user", "ana"), ("custom_name", "cliente"), ("custom_value", "ejemplo") })
            {
                using var lookup = await client.PostAsJsonAsync($"/{index}/_search", new { query = new { match = new Dictionary<string, string> { [field] = text } } });
                lookup.EnsureSuccessStatusCode();
                Assert.Single(JsonNode.Parse(await lookup.Content.ReadAsStringAsync())!["hits"]!["hits"]!.AsArray());
            }

            using var legacySearch = await client.PostAsJsonAsync($"/{index}/_search", new { query = new { match = new { content_simple = "pendientes" } } });
            legacySearch.EnsureSuccessStatusCode();
            Assert.Single(JsonNode.Parse(await legacySearch.Content.ReadAsStringAsync())!["hits"]!["hits"]!.AsArray());

            var empty = document.DeepClone();
            empty["rootDocumentId"] = 2;
            empty["tags"] = new JsonArray();
            empty["originalFilename"] = null;
            using var putEmpty = await client.PutAsJsonAsync($"/{index}/_doc/2?refresh=true", empty);
            Assert.True(putEmpty.IsSuccessStatusCode, await putEmpty.Content.ReadAsStringAsync());
            using var getEmpty = await client.GetAsync($"/{index}/_doc/2");
            Assert.True(JsonNode.DeepEquals(empty, JsonNode.Parse(await getEmpty.Content.ReadAsStringAsync())!["_source"]));

            var missing = document.DeepClone();
            missing["rootDocumentId"] = 3;
            missing.AsObject().Remove("originalFilename");
            using var putMissing = await client.PutAsJsonAsync($"/{index}/_doc/3?refresh=true", missing);
            Assert.True(putMissing.IsSuccessStatusCode, await putMissing.Content.ReadAsStringAsync());
            using var getMissing = await client.GetAsync($"/{index}/_doc/3");
            Assert.True(JsonNode.DeepEquals(missing, JsonNode.Parse(await getMissing.Content.ReadAsStringAsync())!["_source"]));

            using var sorted = await client.PostAsJsonAsync($"/{index}/_search", new { sort = new[] { new Dictionary<string, string> { ["root_id"] = "asc" } } });
            sorted.EnsureSuccessStatusCode();
            var ids = JsonNode.Parse(await sorted.Content.ReadAsStringAsync())!["hits"]!["hits"]!.AsArray();
            Assert.Equal(new[] { "2", "3", "123" }, ids.Select(hit => hit!["_id"]!.GetValue<string>()));
        }
        finally
        {
            await client.DeleteAsync($"/{index}");
        }
    }
}
