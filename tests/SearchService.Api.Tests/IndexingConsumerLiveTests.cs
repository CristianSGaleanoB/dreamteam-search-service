using System.Net.Http.Json;
using System.Runtime.ExceptionServices;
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
    public ConsumerLiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("US037_TEST_DISPOSABLE") != "true" || Environment.GetEnvironmentVariable("US037_TEST_VALKEY_PORT") is null)
        {
            Skip = "Requires explicit disposable local Valkey.";
        }
    }
}
public sealed class ConsumerEngineFactAttribute : FactAttribute
{
    public ConsumerEngineFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("US037_TEST_DISPOSABLE") != "true" || Environment.GetEnvironmentVariable("US037_TEST_VALKEY_PORT") is null || Environment.GetEnvironmentVariable("US037_TEST_ELASTICSEARCH") is null)
        {
            Skip = "Requires explicit disposable local Valkey and Elasticsearch.";
        }
    }
}

public sealed class OpenSearchConsumerFactAttribute : FactAttribute
{
    public OpenSearchConsumerFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("US037_TEST_DISPOSABLE") != "true" ||
            Environment.GetEnvironmentVariable("US037_TEST_VALKEY_PORT") is null ||
            Environment.GetEnvironmentVariable("US037_TEST_OPENSEARCH") is null)
        {
            Skip = "Requires disposable Valkey and OpenSearch.";
        }
    }
}

public class IndexingConsumerLiveTests
{
    [ConsumerLiveFact]
    public async Task Group_preserves_history_and_reclaims_pending_without_reset()
    {
        var port = Port(); var name = "us037-" + Guid.NewGuid().ToString("N");
        using var broker = await ConnectionMultiplexer.ConnectAsync($"127.0.0.1:{port}"); var db = broker.GetDatabase();
        var options = OptionsFor(port, name, "first");
        Exception? executionError = null;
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
        catch (Exception error) { executionError = error; }
        await FinishAsync(executionError, () => CleanupAsync(db, name));
    }

    [ConsumerLiveFact]
    public async Task New_work_progresses_while_recovered_entries_remain_pending()
    {
        var port = Port(); var name = "us037-" + Guid.NewGuid().ToString("N");
        using var broker = await ConnectionMultiplexer.ConnectAsync($"127.0.0.1:{port}");
        var db = broker.GetDatabase(); var options = OptionsFor(port, name, "single");
        Exception? executionError = null;
        try
        {
            await using var stream = new ValkeyIndexingStream(Options.Create(options));
            await stream.EnsureGroupAsync(default);
            var oldId = await db.StreamAddAsync(name, "envelope", "old");
            Assert.Equal(oldId.ToString(), Assert.Single(await stream.ReadAsync(default)).Id);
            await Task.Delay(options.ReclaimMilliseconds + 100);
            Assert.True(Assert.Single(await stream.ReadAsync(default)).Recovered);
            var newId = await db.StreamAddAsync(name, "envelope", "new");
            await Task.Delay(options.ReclaimMilliseconds + 100);
            var next = Assert.Single(await stream.ReadAsync(default));
            Assert.Equal(newId.ToString(), next.Id);
            Assert.False(next.Recovered);
        }
        catch (Exception error) { executionError = error; }
        await FinishAsync(executionError, () => CleanupAsync(db, name));
    }

    [ConsumerLiveFact]
    public async Task Invalid_utf8_is_rejected_without_replacing_bytes()
    {
        var port = Port(); var name = "us037-" + Guid.NewGuid().ToString("N");
        using var broker = await ConnectionMultiplexer.ConnectAsync($"127.0.0.1:{port}");
        var db = broker.GetDatabase(); var options = OptionsFor(port, name, "single");
        Exception? executionError = null;
        try
        {
            await using var stream = new ValkeyIndexingStream(Options.Create(options));
            await stream.EnsureGroupAsync(default);
            byte[] invalid = [0xc3, 0x28];
            await db.StreamAddAsync(name, "envelope", invalid);
            var delivery = Assert.Single(await stream.ReadAsync(default));
            Assert.Null(delivery.Payload);
            Assert.Equal(1, (await db.StreamPendingAsync(name, options.Group)).PendingMessageCount);
            var entries = await db.StreamRangeAsync(name);
            Assert.Equal(invalid, (byte[]?)Assert.Single(entries).Values[0].Value);
            using var services = new ServiceCollection().BuildServiceProvider();
            using var worker = new IndexingConsumer(stream, services.GetRequiredService<IServiceScopeFactory>(),
                Options.Create(options), NullLogger<IndexingConsumer>.Instance);
            await worker.ProcessAsync(delivery, default);
            options.MaxPayloadBytes = 2;
            var oversized = await db.StreamAddAsync(name, "envelope", "123");
            var largeDelivery = Assert.Single(await stream.ReadAsync(default));
            Assert.Null(largeDelivery.Payload);
            await worker.ProcessAsync(largeDelivery, default);
            Assert.True(await stream.IsTerminalAsync(oversized.ToString(), default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => stream.ReplayAsync(oversized.ToString(), default));
            Assert.Equal("123", Assert.Single(await db.StreamRangeAsync(name, oversized, oversized)).Values[0].Value.ToString());
        }
        catch (Exception error) { executionError = error; }
        await FinishAsync(executionError, () => CleanupAsync(db, name));
    }

    [ConsumerLiveFact]
    public async Task Retry_state_quarantine_replay_and_missing_entries_survive_worker_replacement()
    {
        var port = Port();
        var name = "us037-" + Guid.NewGuid().ToString("N");
        var options = OptionsFor(port, name, "first");
        using var broker = await ConnectionMultiplexer.ConnectAsync($"127.0.0.1:{port}");
        var db = broker.GetDatabase();
        Exception? executionError = null;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ct = deadline.Token;
            var body = ContractTestData.Example("index-upsert-valid").GetRawText();
            var id = (await db.StreamAddAsync(name, "envelope", body)).ToString();
            await using (var first = new ValkeyIndexingStream(Options.Create(options)))
            {
                await first.EnsureGroupAsync(ct);
                Assert.Equal(id, Assert.Single(await first.ReadAsync(ct)).Id);
                await first.SaveAttemptAsync(id, new(2, 12345, "RetryableFailure"), ct);
                var record = new DeadLetter(name, id, "RetryExhausted", 2, 12345, null, 1);
                await first.RecordTerminalAsync(record, ct);
                await first.RecordTerminalAsync(record with { Reason = "Replacement" }, ct);
                Assert.Equal(1, (await db.StreamPendingAsync(name, options.Group)).PendingMessageCount);
            }
            await using var replacement = new ValkeyIndexingStream(Options.Create(OptionsFor(port, name, "second")));
            Assert.Equal(new AttemptState(2, 12345, "RetryableFailure"), await replacement.ReadAttemptAsync(id, ct));
            var worker = new IndexingConsumer(replacement, new ServiceCollection().BuildServiceProvider()
                .GetRequiredService<IServiceScopeFactory>(), Options.Create(options), NullLogger<IndexingConsumer>.Instance);
            await worker.ProcessAsync(new(id, body, true), ct);
            Assert.Null(await replacement.ReadAttemptAsync(id, ct));
            Assert.Equal(0, (await db.StreamPendingAsync(name, options.Group)).PendingMessageCount);
            var replay = await replacement.ReplayAsync(id, ct);
            Assert.Equal(replay, await replacement.ReplayAsync(id, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => replacement.ReplayAsync(replay, ct));
            var entry = Assert.Single(await replacement.ReadAsync(ct));
            Assert.Equal(replay, entry.Id);
            Assert.Equal(body, entry.Payload);
            Assert.Null(await replacement.ReadAttemptAsync(replay, ct));
            await db.StreamDeleteAsync(name, [replay]);
            await Task.Delay(options.ReclaimMilliseconds + 100, ct);
            Assert.Empty(await replacement.ReadAsync(ct));
            Assert.Contains("missing=1", await replacement.StatusAsync(ct));
        }
        catch (Exception error) { executionError = error; }
        await FinishAsync(executionError, () => CleanupAsync(db, name));
    }

    private sealed class FaultInjection(IIndexingOperation inner) : IIndexingOperation
    {
        public int Failures { get; set; }
        public Task<IndexingOutcome> ApplyAsync(System.Text.Json.JsonElement envelope, CancellationToken cancellation)
        {
            if (Failures > 0)
            {
                Failures--;
                return Task.FromResult(IndexingOutcome.RetryableFailure);
            }
            return inner.ApplyAsync(envelope, cancellation);
        }
    }

    [ConsumerEngineFact]
    public Task Canonical_events_flow_through_valkey_and_real_engine() => VerifyEngineAsync(false);

    [OpenSearchConsumerFact]
    public Task Canonical_events_flow_through_valkey_and_opensearch() => VerifyEngineAsync(true);

    private static async Task VerifyEngineAsync(bool openSearch)
    {
        var port = Port(); var endpoint = new Uri(Environment.GetEnvironmentVariable(openSearch ? "US037_TEST_OPENSEARCH" : "US037_TEST_ELASTICSEARCH")!);
        Assert.True(endpoint.IsLoopback && endpoint.Scheme == "http" && endpoint.AbsolutePath == "/" && string.IsNullOrEmpty(endpoint.UserInfo) && string.IsNullOrEmpty(endpoint.Query) && string.IsNullOrEmpty(endpoint.Fragment));
        var suffix = Guid.NewGuid().ToString("N"); var name = "us037-" + suffix; var index = name + "-index"; var read = name + "-read"; var write = name + "-write";
        using var broker = await ConnectionMultiplexer.ConnectAsync($"127.0.0.1:{port}"); var db = broker.GetDatabase();
        using var client = new HttpClient { BaseAddress = endpoint };
        using var engine = new SearchEngineTransport(new HttpClient { BaseAddress = endpoint }, Options.Create(new SearchEngineOptions { Provider = openSearch ? "OpenSearch" : "Elasticsearch" }));
        Exception? executionError = null;
        try
        {
            using var info = await client.GetAsync("/"); info.EnsureSuccessStatusCode();
            Assert.Equal(openSearch ? "2.19.7" : "8.19.0", JsonNode.Parse(await info.Content.ReadAsStringAsync())!["version"]!["number"]!.GetValue<string>());
            await new ElasticsearchIndexManager(engine).InitializeAsync(index, read, write, default);
            var operation = new SearchIndexingRepository(engine, write);
            var faults = new FaultInjection(operation);
            using var services = new ServiceCollection().AddSingleton<IIndexingOperation>(faults).BuildServiceProvider();
            var options = OptionsFor(port, name, "one");
            await using var stream = new ValkeyIndexingStream(Options.Create(options)); await stream.EnsureGroupAsync(default);
            var worker = new IndexingConsumer(stream, services.GetRequiredService<IServiceScopeFactory>(), Options.Create(options), NullLogger<IndexingConsumer>.Instance);
            string Event(string example, int revision)
            {
                var node = JsonNode.Parse(ContractTestData.Example(example).GetRawText())!;
                node["eventId"] = Guid.NewGuid().ToString(); node["revision"] = revision;
                if (node["payload"] is JsonObject payload)
                {
                    payload["revision"] = revision;
                }
                return node.ToJsonString();
            }
            async Task<IndexingDelivery> Publish(string body)
            {
                await db.StreamAddAsync(name, "envelope", body);
                return Assert.Single(await stream.ReadAsync(default));
            }
            var first = Event("index-upsert-valid", 1);
            await worker.ProcessAsync(await Publish(first), default);
            using (var visible = await client.PostAsync($"/{index}/_refresh", null))
            {
                visible.EnsureSuccessStatusCode();
            }
            Assert.Equal(1, (await client.GetFromJsonAsync<JsonObject>($"/{read}/_count"))!["count"]!.GetValue<int>());
            await worker.ProcessAsync(await Publish(Event("index-upsert-valid", 2)), default);
            await worker.ProcessAsync(await Publish(first), default);
            using (var visible = await client.PostAsync($"/{index}/_refresh", null))
            {
                visible.EnsureSuccessStatusCode();
            }
            using (var modified = await client.PostAsJsonAsync($"/{read}/_count", new { query = new { term = new { revision = 2 } } }))
            {
                modified.EnsureSuccessStatusCode();
                Assert.Equal(1, JsonNode.Parse(await modified.Content.ReadAsStringAsync())!["count"]!.GetValue<int>());
            }
            var deletion = Event("index-delete-valid", 3);
            await worker.ProcessAsync(await Publish(deletion), default);
            await worker.ProcessAsync(await Publish(first), default);
            using (var refresh = await client.PostAsync($"/{index}/_refresh", null))
            {
                refresh.EnsureSuccessStatusCode();
            }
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
            using (var refresh = await client.PostAsync($"/{index}/_refresh", null))
            {
                refresh.EnsureSuccessStatusCode();
            }
            count = await client.GetFromJsonAsync<JsonObject>($"/{read}/_count"); Assert.Equal(1, count!["count"]!.GetValue<int>());

            // Exercise the hosted polling loop against a real broker and engine.
            // Only the transient indexing outcomes are injected.
            options.MaximumAttempts = 2;
            options.InitialDelayMilliseconds = 100;
            options.PollMilliseconds = 100;
            faults.Failures = 2;
            var faulty = (await db.StreamAddAsync(name, "envelope", Event("index-upsert-valid", 5))).ToString();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            await worker.StartAsync(timeout.Token);
            Exception? workerError = null;
            try
            {
                while (!await stream.IsTerminalAsync(faulty, timeout.Token))
                {
                    await Task.Delay(100, timeout.Token);
                }
                faults.Failures = 1;
                var replayed = await stream.ReplayAsync(faulty, timeout.Token);
                Assert.NotEqual(faulty, replayed);
                while (true)
                {
                    var current = await client.GetFromJsonAsync<JsonObject>($"/{write}/_doc/42", timeout.Token);
                    if (current!["_source"]!["revision"]!.GetValue<int>() == 5 &&
                        (await db.StreamPendingAsync(name, options.Group)).PendingMessageCount == 0)
                    {
                        break;
                    }
                    await Task.Delay(100, timeout.Token);
                }
            }
            catch (Exception error) { workerError = error; }
            try { await worker.StopAsync(default); }
            catch (Exception stopError)
            {
                if (workerError is not null)
                {
                    throw new AggregateException("The worker scenario and worker shutdown both failed.", workerError, stopError);
                }
                throw;
            }
            if (workerError is not null) { ExceptionDispatchInfo.Capture(workerError).Throw(); }
        }
        catch (Exception error) { executionError = error; }

        var cleanupErrors = new List<Exception>();
        await TryCleanupAsync(async () => await CleanupAsync(db, name), cleanupErrors);
        await TryCleanupAsync(async () =>
        {
            using var response = await client.DeleteAsync($"/{index}");
            if (response.StatusCode != System.Net.HttpStatusCode.NotFound) { response.EnsureSuccessStatusCode(); }
        }, cleanupErrors);
        foreach (var alias in new[] { read, write })
        {
            var guard = "paperless-search-role-guard-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(alias)));
            await TryCleanupAsync(async () =>
            {
                using var response = await client.DeleteAsync($"/.paperless-search-role-{(alias == read ? "read" : "write")}/_alias/{guard}");
                if (response.StatusCode != System.Net.HttpStatusCode.NotFound) { response.EnsureSuccessStatusCode(); }
            }, cleanupErrors);
        }
        await FinishAsync(executionError, () => cleanupErrors.Count == 0
            ? Task.CompletedTask
            : Task.FromException(new AggregateException("Search consumer resource cleanup failed.", cleanupErrors)));
    }
    private static Task<long> CleanupAsync(IDatabase db, string name) =>
        db.KeyDeleteAsync([name, $"{name}:indexers:attempts", $"{name}:indexers:dead",
            $"{name}:indexers:lost", $"{name}:indexers:replays"]);

    private static async Task TryCleanupAsync(Func<Task> cleanup, List<Exception> errors)
    {
        try { await cleanup(); }
        catch (Exception error) { errors.Add(error); }
    }

    private static async Task FinishAsync(Exception? executionError, Func<Task> cleanup)
    {
        try { await cleanup(); }
        catch (Exception cleanupError)
        {
            if (executionError is not null)
            {
                throw new AggregateException("The live scenario and its cleanup both failed.", executionError, cleanupError);
            }
            throw;
        }

        if (executionError is not null) { ExceptionDispatchInfo.Capture(executionError).Throw(); }
    }

    private static int Port() { var port = int.Parse(Environment.GetEnvironmentVariable("US037_TEST_VALKEY_PORT")!); Assert.InRange(port, 1024, 65535); return port; }
    private static IndexingConsumerOptions OptionsFor(int port, string stream, string consumer) => new() { Enabled = true, Host = "127.0.0.1", Port = port, Stream = stream, Group = "indexers", Consumer = consumer, Tls = false, AllowInsecureLocal = true, ReclaimMilliseconds = 1000 };
}
