using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SearchService.Api.Tests.Contracts;
using SearchService.Application.Indexing;
using SearchService.Infrastructure.Messaging;
using SearchService.Infrastructure.SearchEngine;
using SearchService.Infrastructure.SearchIndex;
using StackExchange.Redis;

namespace SearchService.Api.Tests;

public sealed class ConsumerLiveFactAttribute : FactAttribute
{
    public ConsumerLiveFactAttribute() { if (Environment.GetEnvironmentVariable("US037_TEST_DISPOSABLE") != "true" || Environment.GetEnvironmentVariable("US037_TEST_VALKEY_PORT") is null) Skip = "Requires explicit disposable local Valkey."; }
}
public sealed class ConsumerEngineFactAttribute : FactAttribute
{
    public ConsumerEngineFactAttribute() { if (Environment.GetEnvironmentVariable("US037_TEST_DISPOSABLE") != "true" || Environment.GetEnvironmentVariable("US037_TEST_VALKEY_PORT") is null || Environment.GetEnvironmentVariable("US037_TEST_ELASTICSEARCH") is null) Skip = "Requires explicit disposable local Valkey and Elasticsearch."; }
}

public class IndexingConsumerLiveTests
{
    [ConsumerLiveFact]
    public async Task Group_preserves_history_and_reclaims_pending_without_reset()
    {
        var port = Port(); var name = "us037-" + Guid.NewGuid().ToString("N");
        using var broker = await ConnectionMultiplexer.ConnectAsync($"127.0.0.1:{port}"); var db = broker.GetDatabase();
        var options = OptionsFor(port, name, "first");
        try
        {
            var payload = ContractTestData.Example("index-upsert-valid").GetRawText();
            var before = await db.StreamAddAsync(name, "envelope", payload);
            await using var first = new ValkeyIndexingStream(Options.Create(options));
            await first.EnsureGroupAsync(default); await first.EnsureGroupAsync(default);
            var delivery = Assert.Single(await first.ReadAsync(default));
            Assert.Equal(before.ToString(), delivery.Id); Assert.Equal(payload, delivery.Payload);
            Assert.Equal(1, (await db.StreamPendingAsync(name, options.Group)).PendingMessageCount);
            await Task.Delay(options.ReclaimMilliseconds + 100);
            await using var second = new ValkeyIndexingStream(Options.Create(OptionsFor(port, name, "second")));
            await second.EnsureGroupAsync(default);
            var recovered = Assert.Single(await second.ReadAsync(default));
            Assert.True(recovered.Recovered); Assert.Equal(delivery.Id, recovered.Id); Assert.Equal(payload, recovered.Payload);
            await second.AcknowledgeAsync(recovered.Id, default);
            Assert.Equal(0, (await db.StreamPendingAsync(name, options.Group)).PendingMessageCount);
            await db.StreamAddAsync(name, "envelope", payload);
            var after = Assert.Single(await second.ReadAsync(default));
            Assert.False(after.Recovered); await second.AcknowledgeAsync(after.Id, default);
            Assert.Empty(await second.ReadAsync(default));
        }
        finally { await db.KeyDeleteAsync(name); }
    }

    [ConsumerEngineFact]
    public async Task Canonical_events_flow_through_valkey_and_real_engine()
    {
        var port = Port(); var endpoint = new Uri(Environment.GetEnvironmentVariable("US037_TEST_ELASTICSEARCH")!);
        Assert.True(endpoint.IsLoopback && endpoint.Scheme == "http" && endpoint.AbsolutePath == "/" && string.IsNullOrEmpty(endpoint.UserInfo) && string.IsNullOrEmpty(endpoint.Query) && string.IsNullOrEmpty(endpoint.Fragment));
        var suffix = Guid.NewGuid().ToString("N"); var name = "us037-" + suffix; var index = name + "-index"; var read = name + "-read"; var write = name + "-write";
        using var broker = await ConnectionMultiplexer.ConnectAsync($"127.0.0.1:{port}"); var db = broker.GetDatabase();
        using var client = new HttpClient { BaseAddress = endpoint };
        using var engine = new SearchEngineTransport(new HttpClient { BaseAddress = endpoint }, Options.Create(new SearchEngineOptions()));
        try
        {
            using var info = await client.GetAsync("/"); info.EnsureSuccessStatusCode();
            Assert.Equal("8.19.0", JsonNode.Parse(await info.Content.ReadAsStringAsync())!["version"]!["number"]!.GetValue<string>());
            await new ElasticsearchIndexManager(engine).InitializeAsync(index, read, write, default);
            var operation = new SearchIndexingRepository(engine, write);
            using var services = new ServiceCollection().AddSingleton<IIndexingOperation>(operation).BuildServiceProvider();
            var options = OptionsFor(port, name, "one");
            await using var stream = new ValkeyIndexingStream(Options.Create(options)); await stream.EnsureGroupAsync(default);
            var worker = new IndexingConsumer(stream, services.GetRequiredService<IServiceScopeFactory>(), Options.Create(options), NullLogger<IndexingConsumer>.Instance);
            string Event(string example, int revision)
            {
                var node = JsonNode.Parse(ContractTestData.Example(example).GetRawText())!;
                node["eventId"] = Guid.NewGuid().ToString(); node["revision"] = revision;
                if (node["payload"] is JsonObject payload) payload["revision"] = revision;
                return node.ToJsonString();
            }
            async Task<IndexingDelivery> Publish(string body)
            {
                await db.StreamAddAsync(name, "envelope", body);
                return Assert.Single(await stream.ReadAsync(default));
            }
            var first = Event("index-upsert-valid", 1);
            await worker.ProcessAsync(await Publish(first), default);
            await worker.ProcessAsync(await Publish(Event("index-upsert-valid", 2)), default);
            await worker.ProcessAsync(await Publish(first), default);
            var deletion = Event("index-delete-valid", 3);
            await worker.ProcessAsync(await Publish(deletion), default);
            await worker.ProcessAsync(await Publish(first), default);
            using (var refresh = await client.PostAsync($"/{index}/_refresh", null)) refresh.EnsureSuccessStatusCode();
            var count = await client.GetFromJsonAsync<JsonObject>($"/{read}/_count"); Assert.Equal(0, count!["count"]!.GetValue<int>());
            var stored = await client.GetFromJsonAsync<JsonObject>($"/{write}/_doc/42");
            Assert.True(stored!["_source"]!["search_deleted"]!.GetValue<bool>()); Assert.Equal(3, stored["_source"]!["revision"]!.GetValue<int>());
            var restore = Event("index-upsert-valid", 4); var pending = await Publish(restore);
            using var eventJson = System.Text.Json.JsonDocument.Parse(restore);
            Assert.Equal(IndexingOutcome.Applied, await operation.ApplyAsync(eventJson.RootElement, default));
            await Task.Delay(options.ReclaimMilliseconds + 100);
            await using var replacement = new ValkeyIndexingStream(Options.Create(OptionsFor(port, name, "replacement")));
            await replacement.EnsureGroupAsync(default); var reclaimed = Assert.Single(await replacement.ReadAsync(default));
            Assert.Equal(pending.Id, reclaimed.Id);
            var replacementWorker = new IndexingConsumer(replacement, services.GetRequiredService<IServiceScopeFactory>(), Options.Create(options), NullLogger<IndexingConsumer>.Instance);
            await replacementWorker.ProcessAsync(reclaimed, default);
            Assert.Equal(0, (await db.StreamPendingAsync(name, options.Group)).PendingMessageCount);
            using (var refresh = await client.PostAsync($"/{index}/_refresh", null)) refresh.EnsureSuccessStatusCode();
            count = await client.GetFromJsonAsync<JsonObject>($"/{read}/_count"); Assert.Equal(1, count!["count"]!.GetValue<int>());
        }
        finally
        {
            await db.KeyDeleteAsync(name);
            await client.DeleteAsync($"/{index}");
            foreach (var alias in new[] { read, write })
            {
                var guard = "paperless-search-role-guard-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(alias)));
                await client.DeleteAsync($"/.paperless-search-role-{(alias == read ? "read" : "write")}/_alias/{guard}");
            }
        }
    }
    private static int Port() { var port = int.Parse(Environment.GetEnvironmentVariable("US037_TEST_VALKEY_PORT")!); Assert.InRange(port, 1024, 65535); return port; }
    private static IndexingConsumerOptions OptionsFor(int port, string stream, string consumer) => new() { Enabled = true, Host = "127.0.0.1", Port = port, Stream = stream, Group = "indexers", Consumer = consumer, Tls = false, AllowInsecureLocal = true, ReclaimMilliseconds = 1000 };
}
