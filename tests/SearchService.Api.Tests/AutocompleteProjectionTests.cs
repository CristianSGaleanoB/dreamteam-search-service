using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using SearchService.Api.Tests.Contracts;
using SearchService.Application.Indexing;
using SearchService.Infrastructure.SearchEngine;
using SearchService.Infrastructure.SearchIndex;

namespace SearchService.Api.Tests;

public class AutocompleteProjectionTests
{
    [Fact]
    public async Task Upsert_materializes_distinct_folded_words_from_the_legacy_autocomplete_sources()
    {
        var engine = new Engine(autocomplete: true);
        var upsert = JsonNode.Parse(ContractTestData.Example("index-upsert-valid").GetRawText())!.AsObject();
        var payload = upsert["payload"]!;
        payload["title"] = "Straße INVOICE_2024";
        payload["effectiveContent"] = "Invoice élan, invoice! " + new string('x', 129);
        payload["correspondent"] = "Acme";
        payload["documentType"] = "Receipt";
        payload["storagePath"] = "hiddenpath";
        payload["originalFilename"] = "hiddenfile.pdf";
        payload["tags"] = new JsonArray("Taxes");

        Assert.Equal(IndexingOutcome.Applied, await new SearchIndexingRepository(engine, "write-alias")
            .ApplyAsync(JsonSerializer.SerializeToElement(upsert), CancellationToken.None));

        Assert.Equal(new[] { "2024", "acme", "elan", "invoice", "receipt", "strasse", "taxes" },
            engine.Written!["autocomplete_word"]!.AsArray().Select(word => word!.GetValue<string>()));
    }

    [Fact]
    public async Task Earlier_generation_stays_writable_without_the_unmapped_words()
    {
        var engine = new Engine(autocomplete: false);

        Assert.Equal(IndexingOutcome.Applied, await new SearchIndexingRepository(engine, "write-alias")
            .ApplyAsync(ContractTestData.Example("index-upsert-valid"), CancellationToken.None));

        Assert.Null(engine.Written!["autocomplete_word"]);
        Assert.NotNull(engine.Written["added_epoch_micros"]);
    }

    [Theory]
    // No owner: visible to everyone, whatever else is granted.
    [InlineData("""{"ownerId":null,"viewerUserIds":[3],"viewerGroupIds":[4]}""", """["all"]""")]
    [InlineData("""{"ownerId":7,"viewerUserIds":[],"viewerGroupIds":[]}""", """["u:7"]""")]
    [InlineData("""{"ownerId":7,"viewerUserIds":[8,7],"viewerGroupIds":[2]}""", """["u:7","u:8","g:2"]""")]
    [InlineData("""{"ownerId":7.0,"viewerUserIds":[8.0],"viewerGroupIds":[2e0]}""", """["u:7","u:8","g:2"]""")]
    // Absent permissions are unknown: no key, so no restricted viewer ever matches.
    [InlineData("{}", null)]
    public async Task Upsert_materializes_the_legacy_visibility_rule_as_keys(string permissions, string? keys)
    {
        var engine = new Engine(autocomplete: true);

        Assert.Equal(IndexingOutcome.Applied, await ApplyAsync(engine, permissions));

        Assert.Equal(keys, engine.Written!["visibility_keys"]?.ToJsonString());
        AssertNoPermissionFields(engine.Written);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Earlier_generation_accepts_permission_fields_without_storing_them(bool autocomplete)
    {
        var engine = new Engine(autocomplete, visibility: false);

        Assert.Equal(IndexingOutcome.Applied,
            await ApplyAsync(engine, """{"ownerId":7,"viewerUserIds":[],"viewerGroupIds":[]}"""));

        Assert.Null(engine.Written!["visibility_keys"]);
        Assert.Equal(autocomplete, engine.Written["autocomplete_word"] is not null);
        // The mapping is strict: an unmapped property would make the engine reject the document.
        AssertNoPermissionFields(engine.Written);
    }

    private static Task<IndexingOutcome> ApplyAsync(Engine engine, string permissions)
    {
        var upsert = JsonNode.Parse(ContractTestData.Example("index-upsert-valid").GetRawText())!.AsObject();
        var payload = upsert["payload"]!.AsObject();
        foreach (var name in new[] { "ownerId", "viewerUserIds", "viewerGroupIds" }) { payload.Remove(name); }
        foreach (var (name, value) in JsonNode.Parse(permissions)!.AsObject()) { payload[name] = value?.DeepClone(); }
        return new SearchIndexingRepository(engine, "write-alias")
            .ApplyAsync(JsonSerializer.SerializeToElement(upsert), CancellationToken.None);
    }

    private static void AssertNoPermissionFields(JsonNode written)
    {
        foreach (var name in new[] { "ownerId", "viewerUserIds", "viewerGroupIds" })
        {
            Assert.False(written.AsObject().ContainsKey(name), name);
        }
    }

    private sealed class Engine(bool autocomplete, bool visibility = true) : ISearchEngineTransport
    {
        public JsonNode? Written { get; private set; }

        public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.ToString();
            if (path == "_alias/write-alias") { return Ok("""{"generation":{"aliases":{"write-alias":{"is_write_index":true}}}}"""); }
            if (path == "generation") { return Ok(Generation().ToJsonString()); }
            if (request.Method != HttpMethod.Put) { return new HttpResponseMessage(HttpStatusCode.NotFound); }
            Written = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            return Ok("{}");
        }

        private JsonObject Generation()
        {
            var type = typeof(ElasticsearchIndexManager).Assembly.GetType("SearchService.Infrastructure.SearchIndex.SearchIndexDefinition")!;
            var create = type.GetMethod("Create", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var definition = (JsonObject)create.Invoke(null, [null])!;
            var mappings = definition["mappings"]!.DeepClone().AsObject();
            if (!autocomplete)
            {
                mappings["properties"]!.AsObject().Remove("autocomplete_word");
                mappings["_meta"]!.AsObject().Remove("paperless_autocomplete_version");
            }
            if (!visibility)
            {
                mappings["properties"]!.AsObject().Remove("visibility_keys");
                mappings["_meta"]!.AsObject().Remove("paperless_visibility_version");
            }
            return new JsonObject
            {
                ["generation"] = new JsonObject
                {
                    ["mappings"] = mappings,
                    ["settings"] = new JsonObject { ["index"] = definition["settings"]!.DeepClone() },
                },
            };
        }

        private static HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };
    }
}
