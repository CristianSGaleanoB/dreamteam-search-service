using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using SearchService.Infrastructure.SearchEngine;
using SearchService.Infrastructure.SearchIndex;

namespace SearchService.Api.Tests;

public class IndexingVisibilityTests
{
    [EngineFact("US034_TEST_ELASTICSEARCH")]
    public Task Elasticsearch_read_alias_excludes_deleted_records() => VerifyAsync("US034_TEST_ELASTICSEARCH");

    [EngineFact("US034_TEST_OPENSEARCH")]
    public Task OpenSearch_read_alias_excludes_deleted_records() => VerifyAsync("US034_TEST_OPENSEARCH");

    private static async Task VerifyAsync(string variable)
    {
        var endpoint = new Uri(Environment.GetEnvironmentVariable(variable)!);
        var suffix = Guid.NewGuid().ToString("N");
        var index = $"us034-visibility-{suffix}";
        var read = $"us034-read-{suffix}";
        var write = $"us034-write-{suffix}";
        using var client = new HttpClient { BaseAddress = endpoint };
        using var transport = new SearchEngineTransport(new HttpClient { BaseAddress = endpoint }, Options.Create(new SearchEngineOptions()));
        try
        {
            await new ElasticsearchIndexManager(transport).InitializeAsync(index, read, write, CancellationToken.None);
            using var active = await client.PutAsJsonAsync($"/{write}/_doc/1?refresh=true", new { rootDocumentId = 1, revision = 1, title = "visible", search_deleted = false });
            Assert.True(active.IsSuccessStatusCode, await active.Content.ReadAsStringAsync());
            using var deleted = await client.PutAsJsonAsync($"/{write}/_doc/2?refresh=true", new { rootDocumentId = 2, revision = 2, search_deleted = true });
            Assert.True(deleted.IsSuccessStatusCode, await deleted.Content.ReadAsStringAsync());
            using var response = await client.GetAsync($"/{read}/_search");
            response.EnsureSuccessStatusCode();
            var hits = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["hits"]!["hits"]!.AsArray();
            Assert.Equal("1", Assert.Single(hits)!["_id"]!.GetValue<string>());
        }
        finally
        {
            await client.DeleteAsync($"/{index}");
            foreach (var alias in new[] { read, write })
            {
                var guard = "paperless-search-role-guard-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(alias)));
                foreach (var role in new[] { "read", "write" })
                {
                    using var response = await client.DeleteAsync($"/.paperless-search-role-{role}/_alias/{guard}");
                    if (response.StatusCode != HttpStatusCode.NotFound) { response.EnsureSuccessStatusCode(); }
                }
            }
        }
    }
}
