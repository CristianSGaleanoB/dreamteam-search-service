using System.Diagnostics;
using System.Net.Http.Json;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using SearchService.Api.Tests.Contracts;
using SearchService.Application.Indexing;
using SearchService.Infrastructure.Messaging;
using SearchService.Infrastructure.Reconstruction;
using SearchService.Infrastructure.SearchEngine;
using SearchService.Infrastructure.SearchIndex;
using StackExchange.Redis;

namespace SearchService.Api.Tests;

public sealed class ReconstructionEngineFactAttribute : FactAttribute
{
    public ReconstructionEngineFactAttribute(string endpointVariable)
    {
        if (Environment.GetEnvironmentVariable("US037_TEST_DISPOSABLE") != "true"
            || Environment.GetEnvironmentVariable("US037_TEST_VALKEY_PORT") is null
            || Environment.GetEnvironmentVariable(endpointVariable) is null)
        {
            Skip = $"Requires explicit disposable Valkey and {endpointVariable}.";
        }
    }
}

public sealed class ReconstructionLiveTests
{
    [ReconstructionEngineFact("US037_TEST_ELASTICSEARCH")]
    public Task Elasticsearch_reconstruction_preserves_the_active_generation_and_recovers_interruption() =>
        VerifyAsync("US037_TEST_ELASTICSEARCH", "Elasticsearch", "8.19.0");

    [ReconstructionEngineFact("US037_TEST_OPENSEARCH")]
    public Task OpenSearch_reconstruction_preserves_the_active_generation_and_recovers_interruption() =>
        VerifyAsync("US037_TEST_OPENSEARCH", "OpenSearch", "2.19.7");

    private static async Task VerifyAsync(string endpointVariable, string provider, string expectedVersion)
    {
        var endpoint = new Uri(Environment.GetEnvironmentVariable(endpointVariable)!);
        Assert.True(endpoint.IsLoopback && endpoint.Scheme == "http" && endpoint.AbsolutePath == "/"
            && string.IsNullOrEmpty(endpoint.UserInfo) && string.IsNullOrEmpty(endpoint.Query) && string.IsNullOrEmpty(endpoint.Fragment));
        var port = int.Parse(Environment.GetEnvironmentVariable("US037_TEST_VALKEY_PORT")!, System.Globalization.CultureInfo.InvariantCulture);
        var suffix = Guid.NewGuid().ToString("N");
        var streamName = $"us037-rebuild-{suffix}";
        var group = $"rebuild-{suffix}";
        var activeIndex = $"us037-active-{suffix}";
        var read = $"us037-read-{suffix}";
        var write = $"us037-write-{suffix}";
        var runId = Guid.NewGuid();
        var target = $"paperless-rebuild-{runId:N}";
        var interruptedId = Guid.NewGuid();
        var interruptedTarget = $"paperless-rebuild-{interruptedId:N}";
        var resumedId = Guid.NewGuid();
        var resumedTarget = $"paperless-rebuild-{resumedId:N}";
        var cliId = Guid.NewGuid();
        var cliTarget = $"paperless-rebuild-{cliId:N}";
        var existingId = Guid.NewGuid();
        var existingTarget = $"paperless-rebuild-{existingId:N}";
        var aliases = new[] { read, write, target + "-read", target + "-write", interruptedTarget + "-read", interruptedTarget + "-write", resumedTarget + "-read", resumedTarget + "-write", existingTarget + "-read", existingTarget + "-write", cliTarget + "-read", cliTarget + "-write" };
        var indices = new[] { activeIndex, target, interruptedTarget, resumedTarget, existingTarget, cliTarget };
        using var broker = await ConnectionMultiplexer.ConnectAsync($"127.0.0.1:{port}");
        var database = broker.GetDatabase();
        using var client = new HttpClient { BaseAddress = endpoint };
        using var transport = new SearchEngineTransport(new HttpClient { BaseAddress = endpoint }, Options.Create(new SearchEngineOptions { Provider = provider }));
        var brokerOptions = new IndexingConsumerOptions
        {
            Enabled = true,
            Host = "127.0.0.1",
            Port = port,
            Tls = false,
            AllowInsecureLocal = true,
            Stream = streamName,
            Group = group,
            Consumer = "reconstruction-test",
        };
        var state = new ValkeyIndexingStream(Options.Create(brokerOptions));
        Exception? executionError = null;

        try
        {
            using (var info = await client.GetAsync("/"))
            {
                info.EnsureSuccessStatusCode();
                Assert.Equal(expectedVersion, JsonNode.Parse(await info.Content.ReadAsStringAsync())!["version"]!["number"]!.GetValue<string>());
            }

            var manager = new ElasticsearchIndexManager(transport);
            await manager.InitializeAsync(activeIndex, read, write, CancellationToken.None);
            await manager.PrepareGenerationAsync(existingTarget, CancellationToken.None);
            var activeOperation = new SearchIndexingRepository(transport, write);
            Assert.Equal(IndexingOutcome.Applied, await activeOperation.ApplyAsync(ActiveEvent(), CancellationToken.None));
            using (var refresh = await client.PostAsync($"/{activeIndex}/_refresh", null)) { refresh.EnsureSuccessStatusCode(); }
            var activeAliases = JsonNode.Parse(await (await client.GetAsync($"/_alias/{read},{write}")).Content.ReadAsStringAsync());
            Assert.Equal(1, await CountAsync(client, read));
            Assert.Equal(1, await SearchCountAsync(client, read, "searchable"));

            var bootstrap = new SearchIndexBootstrap(new SearchEngineHealthCheck(transport, Options.Create(new SearchEngineOptions { Provider = provider, Endpoint = endpoint.ToString() })), manager);
            var coordinator = new Reconstruction(transport, manager, bootstrap, state, provider, endpoint.ToString(), read, write, null);
            var fixturePath = FixturePath();
            using (var collisionFeed = new FileReconstructionFeed(fixturePath, Digest(fixturePath)))
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.RunAsync(existingId, existingTarget, collisionFeed, CancellationToken.None));
            }
            Assert.Equal("present", await coordinator.InspectTargetAsync(existingTarget, CancellationToken.None));
            Assert.Equal("Failed", (await ReadRunAsync(database, streamName, group, existingId)).Phase);

            using (var feed = new FileReconstructionFeed(fixturePath, Digest(fixturePath)))
            {
                await coordinator.RunAsync(runId, target, feed, CancellationToken.None);
                Assert.True(feed.IsComplete);
                Assert.Equal(2, feed.Manifest.Count);
            }

            var run = await ReadRunAsync(database, streamName, group, runId);
            Assert.Equal("Validated", run.Phase);
            Assert.Equal("Passed", run.ValidationResult);
            Assert.Equal(Digest(fixturePath), run.Digest);
            Assert.Equal(2, run.Expected);
            Assert.Equal(2, run.Processed);
            Assert.Equal(target, run.Target);

            var live = await ReadDocumentAsync(client, target, 42);
            Assert.Equal(4, live["_source"]!["revision"]!.GetValue<long>());
            Assert.False(live["_source"]!["search_deleted"]!.GetValue<bool>());
            var tombstone = await ReadDocumentAsync(client, target, 43);
            Assert.Equal(5, tombstone["_source"]!["revision"]!.GetValue<long>());
            Assert.True(tombstone["_source"]!["search_deleted"]!.GetValue<bool>());
            Assert.Equal(1, await CountAsync(client, target + "-read"));
            Assert.Equal(1, await SearchCountAsync(client, target + "-read", "invoice"));
            Assert.Equal(0, await CountIdAsync(client, target + "-read", 43));

            var replacementOperation = new SearchIndexingRepository(transport, target + "-write");
            Assert.Equal(IndexingOutcome.Stale, await replacementOperation.ApplyAsync(RevisionEvent("index-upsert-valid", 42, 3), CancellationToken.None));
            Assert.Equal(IndexingOutcome.Stale, await replacementOperation
                .ApplyAsync(RevisionEvent("index-upsert-valid", 43, 4), CancellationToken.None));
            using (var refresh = await client.PostAsync($"/{target}/_refresh", null)) { refresh.EnsureSuccessStatusCode(); }
            Assert.Equal(4, (await ReadDocumentAsync(client, target, 42))["_source"]!["revision"]!.GetValue<long>());
            Assert.Equal(5, (await ReadDocumentAsync(client, target, 43))["_source"]!["revision"]!.GetValue<long>());
            Assert.Equal(1, await CountAsync(client, read));
            Assert.Equal(0, await CountIdAsync(client, read, 42));
            Assert.Equal(1, await CountIdAsync(client, read, 99));
            var currentAliases = JsonNode.Parse(await (await client.GetAsync($"/_alias/{read},{write}")).Content.ReadAsStringAsync());
            Assert.True(JsonNode.DeepEquals(activeAliases, currentAliases));
            Assert.Equal(activeIndex, currentAliases!.AsObject().Single().Key);

            var digest = Digest(fixturePath);
            var boundary = "defe0027-dd96-44d6-a8c8-3ab0ff9c702c";
            var environmentId = Reconstruction.CreateEnvironmentId(endpoint.ToString());
            var abandoned = new RebuildRun(
                interruptedId.ToString("N"), boundary, digest, provider, environmentId, interruptedTarget, read, write,
                interruptedTarget + "-read", interruptedTarget + "-write", 2, 1, "Loading", "NotValidated");
            await database.HashSetAsync($"{streamName}:{group}:rebuilds", interruptedId.ToString("N"), JsonSerializer.Serialize(abandoned));
            await database.StringSetAsync($"{streamName}:{group}:rebuild-owner", interruptedId.ToString("N"));
            var conflictId = Guid.NewGuid();
            using (var conflictFeed = new FileReconstructionFeed(fixturePath, digest))
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.RunAsync(
                    conflictId, $"paperless-rebuild-{conflictId:N}", conflictFeed, CancellationToken.None));
            }

            await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.AbandonAsync(interruptedId, false, CancellationToken.None));
            var abandonOutput = await RunAdminCommandAsync(endpoint, provider, port, streamName, group, read, write,
                "--abandon-reconstruction", interruptedId.ToString("N"), "--confirm-process-stopped");
            Assert.Contains("without deleting engine resources", abandonOutput, StringComparison.Ordinal);
            var abandonedState = await ReadRunAsync(database, streamName, group, interruptedId);
            Assert.Equal("Abandoned", abandonedState.Phase);
            Assert.Equal("absent", await coordinator.InspectTargetAsync(interruptedTarget, CancellationToken.None));

            using (var resumeFeed = new FileReconstructionFeed(fixturePath, digest))
            {
                await coordinator.RunAsync(resumedId, resumedTarget, resumeFeed, CancellationToken.None);
            }

            Assert.Equal("Validated", (await ReadRunAsync(database, streamName, group, resumedId)).Phase);
            Assert.Equal(1, await CountAsync(client, read));
            Assert.Equal(0, await CountIdAsync(client, read, 42));

            var cliOutput = await RunAdminCommandAsync(endpoint, provider, port, streamName, group, read, write,
                "--reconstruct", cliId.ToString("N"), cliTarget, fixturePath, digest);
            Assert.Contains($"Validated replacement for run {cliId:N}.", cliOutput, StringComparison.Ordinal);
            var statusOutput = await RunAdminCommandAsync(endpoint, provider, port, streamName, group, read, write,
                "--reconstruction-status", cliId.ToString("N"));
            Assert.Contains("ownerActive=False", statusOutput, StringComparison.Ordinal);
            Assert.Contains("\"Phase\":\"Validated\"", statusOutput, StringComparison.Ordinal);
            Assert.Contains("\"ValidationResult\":\"Passed\"", statusOutput, StringComparison.Ordinal);
        }
        catch (Exception error)
        {
            executionError = error;
        }

        var cleanupErrors = await CleanupAsync(client, database, streamName, group, indices, aliases);
        await state.DisposeAsync();
        if (executionError is not null && cleanupErrors.Count > 0)
        {
            throw new AggregateException("Reconstruction scenario and its resource cleanup both failed.", [executionError, .. cleanupErrors]);
        }
        if (executionError is not null) { ExceptionDispatchInfo.Capture(executionError).Throw(); }
        if (cleanupErrors.Count > 0) { throw new AggregateException("Reconstruction test cleanup failed.", cleanupErrors); }
    }

    private static JsonElement ActiveEvent()
    {
        var value = JsonNode.Parse(ContractTestData.Example("index-upsert-valid").GetRawText())!.AsObject();
        value["eventId"] = "94d87205-9506-45f2-9b93-f6a8e74bb089";
        value["rootDocumentId"] = 99;
        value["revision"] = 1;
        value["payload"]!["rootDocumentId"] = 99;
        value["payload"]!["revision"] = 1;
        value["payload"]!["title"] = "Active source document";
        value["payload"]!["effectiveContent"] = "Active generation remains searchable.";
        return JsonSerializer.SerializeToElement(value);
    }

    private static JsonElement RevisionEvent(string example, long id, long revision)
    {
        var value = JsonNode.Parse(ContractTestData.Example(example).GetRawText())!.AsObject();
        value["eventId"] = Guid.NewGuid().ToString("D");
        value["rootDocumentId"] = id;
        value["revision"] = revision;
        if (value["payload"] is JsonObject payload)
        {
            payload["rootDocumentId"] = id;
            payload["revision"] = revision;
        }
        return JsonSerializer.SerializeToElement(value);
    }

    private static async Task<int> CountAsync(HttpClient client, string alias)
    {
        using var response = await client.GetAsync($"/{alias}/_count");
        response.EnsureSuccessStatusCode();
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!["count"]!.GetValue<int>();
    }

    private static async Task<int> CountIdAsync(HttpClient client, string alias, long id)
    {
        using var response = await client.PostAsJsonAsync($"/{alias}/_count", new { query = new { ids = new { values = new[] { id.ToString(System.Globalization.CultureInfo.InvariantCulture) } } } });
        response.EnsureSuccessStatusCode();
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!["count"]!.GetValue<int>();
    }

    private static async Task<int> SearchCountAsync(HttpClient client, string alias, string term)
    {
        using var response = await client.PostAsJsonAsync($"/{alias}/_search", new { query = new { match = new { effectiveContent = term } } });
        response.EnsureSuccessStatusCode();
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!["hits"]!["hits"]!.AsArray().Count;
    }

    private static async Task<JsonNode> ReadDocumentAsync(HttpClient client, string index, long id)
    {
        using var response = await client.GetAsync($"/{index}/_doc/{id}");
        response.EnsureSuccessStatusCode();
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }

    private static async Task<RebuildRun> ReadRunAsync(IDatabase database, string stream, string group, Guid id)
    {
        var json = (string?)await database.HashGetAsync($"{stream}:{group}:rebuilds", id.ToString("N"));
        return JsonSerializer.Deserialize<RebuildRun>(json!)!;
    }

    private static string FixturePath()
    {
        var repository = Directory.GetParent(ContractTestData.Root)!.Parent!.Parent!.FullName;
        return Path.Combine(repository, "docs", "reconstruction", "synthetic.ndjson");
    }

    private static string Digest(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static async Task<string> RunAdminCommandAsync(
        Uri endpoint, string provider, int port, string stream, string group, string read, string write, params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(typeof(Program).Assembly.Location);
        foreach (var argument in arguments) { start.ArgumentList.Add(argument); }
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        start.Environment["SearchEngine__Provider"] = provider;
        start.Environment["SearchEngine__Endpoint"] = endpoint.ToString();
        start.Environment["SearchIndex__ReadAlias"] = read;
        start.Environment["SearchIndex__WriteAlias"] = write;
        start.Environment["IndexingConsumer__Enabled"] = "true";
        start.Environment["IndexingConsumer__Host"] = "127.0.0.1";
        start.Environment["IndexingConsumer__Port"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        start.Environment["IndexingConsumer__Tls"] = "false";
        start.Environment["IndexingConsumer__AllowInsecureLocal"] = "true";
        start.Environment["IndexingConsumer__Stream"] = stream;
        start.Environment["IndexingConsumer__Group"] = group;
        start.Environment["IndexingConsumer__Consumer"] = "admin-command-test";
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Unable to start Search administrative command test.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        var output = await outputTask + await errorTask;
        Assert.True(process.ExitCode == 0, output);
        return output;
    }

    private static async Task<List<Exception>> CleanupAsync(HttpClient client, IDatabase database, string stream, string group, string[] indices, string[] aliases)
    {
        var failures = new List<Exception>();
        async Task Run(Func<Task> action)
        {
            try { await action(); }
            catch (Exception error) { failures.Add(error); }
        }

        foreach (var index in indices)
        {
            await Run(async () =>
            {
                using var response = await client.DeleteAsync($"/{index}");
                if (response.StatusCode != System.Net.HttpStatusCode.NotFound) { response.EnsureSuccessStatusCode(); }
            });
        }
        foreach (var alias in aliases)
        {
            var guard = "paperless-search-role-guard-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(alias)));
            foreach (var role in new[] { "read", "write" })
            {
                await Run(async () =>
                {
                    using var response = await client.DeleteAsync($"/.paperless-search-role-{role}/_alias/{guard}");
                    if (response.StatusCode != System.Net.HttpStatusCode.NotFound) { response.EnsureSuccessStatusCode(); }
                });
            }
        }

        foreach (var key in new[] { stream, $"{stream}:{group}:attempts", $"{stream}:{group}:dead", $"{stream}:{group}:lost",
            $"{stream}:{group}:replays", $"{stream}:{group}:rebuild-owner", $"{stream}:{group}:rebuilds" })
        {
            await Run(async () => await database.KeyDeleteAsync(key));
        }

        return failures;
    }
}
