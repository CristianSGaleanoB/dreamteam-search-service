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

    [ReconstructionEngineFact("US037_TEST_ELASTICSEARCH")]
    public Task Elasticsearch_activates_a_replacement_prepared_before_the_suggestion_fields() =>
        VerifyEarlierReplacementsAsync("US037_TEST_ELASTICSEARCH", "Elasticsearch");

    [ReconstructionEngineFact("US037_TEST_OPENSEARCH")]
    public Task OpenSearch_activates_a_replacement_prepared_before_the_suggestion_fields() =>
        VerifyEarlierReplacementsAsync("US037_TEST_OPENSEARCH", "OpenSearch");

    [ReconstructionEngineFact("US037_TEST_ELASTICSEARCH")]
    public Task Elasticsearch_activates_a_signed_Paperless_snapshot_authoritatively() =>
        VerifyAuthoritativeAsync("US037_TEST_ELASTICSEARCH", "Elasticsearch");

    [ReconstructionEngineFact("US037_TEST_OPENSEARCH")]
    public Task OpenSearch_activates_a_signed_Paperless_snapshot_authoritatively() =>
        VerifyAuthoritativeAsync("US037_TEST_OPENSEARCH", "OpenSearch");

    private static async Task VerifyAuthoritativeAsync(string endpointVariable, string provider)
    {
        var endpoint = new Uri(Environment.GetEnvironmentVariable(endpointVariable)!);
        Assert.True(endpoint.IsLoopback);
        var port = int.Parse(Environment.GetEnvironmentVariable("US037_TEST_VALKEY_PORT")!, System.Globalization.CultureInfo.InvariantCulture);
        var suffix = Guid.NewGuid().ToString("N");
        var (stream, group) = ($"us047-authoritative-{suffix}", $"authoritative-{suffix}");
        var (active, read, write) = ($"us047-active-{suffix}", $"us047-read-{suffix}", $"us047-write-{suffix}");
        var runId = Guid.NewGuid();
        var id = runId.ToString("N");
        var target = $"paperless-rebuild-{id}";
        var keyFile = SnapshotKeyFile(stream);
        using var broker = await ConnectionMultiplexer.ConnectAsync($"127.0.0.1:{port}");
        var database = broker.GetDatabase();
        using var client = new HttpClient { BaseAddress = endpoint };
        using var transport = new SearchEngineTransport(new HttpClient { BaseAddress = endpoint }, Options.Create(new SearchEngineOptions { Provider = provider }));
        try
        {
            await new ElasticsearchIndexManager(transport).InitializeAsync(active, read, write, CancellationToken.None);
            var key = Encoding.ASCII.GetBytes(new string('k', 32));
            await File.WriteAllBytesAsync(keyFile, key);
            var fixture = FixturePath();
            var digest = Digest(fixture);
            var signature = Convert.ToHexStringLower(HMACSHA256.HashData(key, await File.ReadAllBytesAsync(fixture)));
            Task<string> Admin(params string[] arguments) =>
                RunAdminCommandAsync(endpoint, provider, port, stream, group, read, write, arguments);

            await Admin("--reconstruct", id, target, fixture, digest, "--signature", signature);
            Assert.Equal("Paperless", (await ReadRunAsync(database, stream, group, runId)).SourceKind);
            await Admin("--activate-reconstruction", id, fixture, digest, "--mode", "authoritative",
                "--confirm-publication-paused", "--confirm-integrity-reviewed");

            var activation = await ReadActivationRunAsync(database, stream, group, runId);
            Assert.Equal(("Authoritative", "Activated"), (activation.Mode, activation.Phase));
            Assert.True(activation.AuthoritativeEvidenceEstablished);
            Assert.True(activation.PublicationPaused);
            Assert.False(activation.WritersStopped);
            await AssertPublicTopologyAsync(client, target, read, write);
            // An event held by the publication barrier now reaches the new generation.
            var operation = new SearchIndexingRepository(transport, write);
            Assert.Equal(IndexingOutcome.Applied,
                await operation.ApplyAsync(RevisionEvent("index-upsert-valid", 42, 5), CancellationToken.None));
            Assert.Equal(5, (await ReadDocumentAsync(client, target, 42))["_source"]!["revision"]!.GetValue<long>());
        }
        finally
        {
            File.Delete(keyFile);
            var failures = await CleanupAsync(client, database, stream, group, [active, target], [read, write, target + "-read", target + "-write"]);
            Assert.Empty(failures);
        }
    }

    private static string SnapshotKeyFile(string stream) => Path.Combine(Path.GetTempPath(), $"{stream}.key");

    private static async Task VerifyEarlierReplacementsAsync(string endpointVariable, string provider)
    {
        // Without visibility keys, then without autocomplete words either.
        foreach (var autocomplete in new[] { true, false })
        {
            var definition = SearchIndexDefinition.Create();
            SearchIndexDefinition.RemoveVisibility(definition);
            if (!autocomplete) { SearchIndexDefinition.RemoveAutocomplete(definition); }
            await ActivateEarlierReplacementAsync(endpointVariable, provider, definition);
        }
    }

    private static async Task ActivateEarlierReplacementAsync(string endpointVariable, string provider, JsonObject definition)
    {
        var endpoint = new Uri(Environment.GetEnvironmentVariable(endpointVariable)!);
        Assert.True(endpoint.IsLoopback);
        var port = int.Parse(Environment.GetEnvironmentVariable("US037_TEST_VALKEY_PORT")!, System.Globalization.CultureInfo.InvariantCulture);
        var suffix = Guid.NewGuid().ToString("N");
        var (stream, group) = ($"us037-earlier-{suffix}", $"earlier-{suffix}");
        var (active, read, write) = ($"us037-active-{suffix}", $"us037-read-{suffix}", $"us037-write-{suffix}");
        var runId = Guid.NewGuid();
        var target = $"paperless-rebuild-{runId:N}";
        var (temporaryRead, temporaryWrite) = (target + "-read", target + "-write");
        using var broker = await ConnectionMultiplexer.ConnectAsync($"127.0.0.1:{port}");
        var database = broker.GetDatabase();
        using var client = new HttpClient { BaseAddress = endpoint };
        using var transport = new SearchEngineTransport(new HttpClient { BaseAddress = endpoint }, Options.Create(new SearchEngineOptions { Provider = provider }));
        var state = new ValkeyIndexingStream(Options.Create(new IndexingConsumerOptions
        {
            Enabled = true,
            Host = "127.0.0.1",
            Port = port,
            Tls = false,
            AllowInsecureLocal = true,
            Stream = stream,
            Group = group,
            Consumer = "reconstruction-test",
        }));
        try
        {
            var manager = new ElasticsearchIndexManager(transport);
            await manager.InitializeAsync(active, read, write, CancellationToken.None);
            using (var created = await client.PutAsync($"/{target}", new StringContent(definition.ToJsonString(), Encoding.UTF8, "application/json")))
            {
                created.EnsureSuccessStatusCode();
            }
            await manager.InitializeAsync(target, temporaryRead, temporaryWrite, CancellationToken.None);

            var fixture = FixturePath();
            var digest = Digest(fixture);
            string boundary;
            using (var feed = new FileReconstructionFeed(fixture, digest))
            {
                boundary = feed.Boundary;
                var operation = new SearchIndexingRepository(transport, temporaryWrite);
                await foreach (var envelope in feed.EventsAsync(CancellationToken.None))
                {
                    Assert.Equal(IndexingOutcome.Applied, await operation.ApplyAsync(envelope, CancellationToken.None));
                }
            }
            var original = await manager.GetGenerationIdentityAsync(active, CancellationToken.None);
            var replacement = await manager.GetGenerationIdentityAsync(target, CancellationToken.None);
            var run = new RebuildRun(runId.ToString("N"), boundary, digest, provider,
                Reconstruction.CreateEnvironmentId(endpoint.ToString()), target, read, write, temporaryRead, temporaryWrite, 2, 2,
                "Validated", "Passed", await manager.GetClusterIdentityAsync(CancellationToken.None), active, original.Uuid,
                replacement.Uuid, original.SupportsTimestampSort, "Fixture");
            await database.HashSetAsync($"{stream}:{group}:rebuilds", run.Id, JsonSerializer.Serialize(run));

            await new ReconstructionActivation(transport, manager, state, provider, endpoint.ToString(), read, write, true)
                .ActivateFixtureAsync(runId, fixture, digest, FixtureConfirmations(), CancellationToken.None);

            await AssertPublicTopologyAsync(client, target, read, write);
            Assert.Equal("Activated", (await ReadActivationRunAsync(database, stream, group, runId)).Phase);
        }
        finally
        {
            var failures = await CleanupAsync(client, database, stream, group, [active, target], [read, write, temporaryRead, temporaryWrite]);
            await state.DisposeAsync();
            Assert.Empty(failures);
        }
    }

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

            var tamperedSource = live.DeepClone();
            tamperedSource["_source"]!["title"] = "directly-tampered-after-snapshot";
            using (var tamper = await client.PutAsJsonAsync($"/{target}/_doc/42", tamperedSource["_source"]))
            {
                tamper.EnsureSuccessStatusCode();
            }
            using (var refresh = await client.PostAsync($"/{target}/_refresh", null)) { refresh.EnsureSuccessStatusCode(); }
            var tamperActivation = new ReconstructionActivation(transport, manager, state, provider, endpoint.ToString(), read, write, true);
            await Assert.ThrowsAsync<InvalidDataException>(() => tamperActivation.ActivateFixtureAsync(
                runId, fixturePath, Digest(fixturePath), FixtureConfirmations(), CancellationToken.None));
            Assert.Equal(activeIndex, JsonNode.Parse(await (await client.GetAsync($"/_alias/{read},{write}")).Content.ReadAsStringAsync())!.AsObject().Single().Key);

            using (var restore = await client.PutAsJsonAsync($"/{target}/_doc/42", live["_source"]))
            {
                restore.EnsureSuccessStatusCode();
            }
            using (var refresh = await client.PostAsync($"/{target}/_refresh", null)) { refresh.EnsureSuccessStatusCode(); }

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

            var originalPit = await OpenPitAsync(client, provider, read);

            var uncertainTransport = new LoseSwitchResponseTransport(transport);
            var activationManager = new ElasticsearchIndexManager(uncertainTransport);
            var interruptedState = new FailActivationCompletionState(state);
            var activation = new ReconstructionActivation(
                uncertainTransport,
                activationManager,
                interruptedState,
                provider,
                endpoint.ToString(),
                read,
                write,
                true);
            var activationError = await Record.ExceptionAsync(() => activation.ActivateFixtureAsync(
                runId,
                fixturePath,
                digest,
                FixtureConfirmations(),
                CancellationToken.None));
            Assert.True(uncertainTransport.DidLoseResponse, $"Switch response was not lost; observed {uncertainTransport.LastAliasResponseSummary}; activation error: {activationError}");
            Assert.IsType<IOException>(activationError);

            var pendingActivation = await ReadActivationRunAsync(database, streamName, group, runId);
            Assert.Equal("Switching", pendingActivation.Phase);
            Assert.True(await state.IsActivationOwnerAsync(runId, CancellationToken.None));
            var concurrentRebuildId = Guid.NewGuid();
            using (var conflictFeed = new FileReconstructionFeed(fixturePath, digest))
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.RunAsync(
                    concurrentRebuildId,
                    $"paperless-rebuild-{concurrentRebuildId:N}",
                    conflictFeed,
                    CancellationToken.None));
            }
            Assert.Null(await state.RebuildStatusAsync(concurrentRebuildId, CancellationToken.None));

            var recovery = new ReconstructionActivation(transport, manager, state, provider, endpoint.ToString(), read, write, true);
            await recovery.RecoverFixtureAsync(runId, FixtureConfirmations(), true, CancellationToken.None);
            var recoveredActivation = await ReadActivationRunAsync(database, streamName, group, runId);
            Assert.Equal("Activated", recoveredActivation.Phase);
            Assert.False(await state.IsActivationOwnerAsync(runId, CancellationToken.None));
            await AssertPublicTopologyAsync(client, target, read, write);
            await AssertTemporaryAliasesRemovedAsync(client, target);

            Assert.True(await PitCanSearchAsync(client, originalPit), "Existing PIT should retain the original generation snapshot.");
            await ClosePitAsync(client, provider, originalPit);
            var replacementPit = await OpenPitAsync(client, provider, read);
            Assert.True(await PitCanSearchAsync(client, replacementPit), "New PIT should use the replacement generation.");
            await ClosePitAsync(client, provider, replacementPit);

            var cliOutput = await RunAdminCommandAsync(endpoint, provider, port, streamName, group, read, write,
                "--reconstruct", cliId.ToString("N"), cliTarget, fixturePath, digest);
            Assert.Contains($"Validated replacement for run {cliId:N}.", cliOutput, StringComparison.Ordinal);
            var statusOutput = await RunAdminCommandAsync(endpoint, provider, port, streamName, group, read, write,
                "--reconstruction-status", cliId.ToString("N"));
            Assert.Contains("ownerActive=False", statusOutput, StringComparison.Ordinal);
            Assert.Contains("\"Phase\":\"Validated\"", statusOutput, StringComparison.Ordinal);
            Assert.Contains("\"ValidationResult\":\"Passed\"", statusOutput, StringComparison.Ordinal);

            var cliActivationOutput = await RunAdminCommandAsync(endpoint, provider, port, streamName, group, read, write,
                "--activate-reconstruction", cliId.ToString("N"), fixturePath, digest,
                "--mode", "fixture", "--confirm-fixture-only", "--confirm-writers-stopped",
                "--confirm-publication-drained", "--confirm-integrity-reviewed");
            Assert.Contains($"Fixture generation activation completed for run {cliId:N}.", cliActivationOutput, StringComparison.Ordinal);
            var activationStatusOutput = await RunAdminCommandAsync(endpoint, provider, port, streamName, group, read, write,
                "--activation-status", cliId.ToString("N"));
            Assert.Contains("ownerActive=False", activationStatusOutput, StringComparison.Ordinal);
            Assert.Contains("\"Phase\":\"Activated\"", activationStatusOutput, StringComparison.Ordinal);
            await AssertPublicTopologyAsync(client, cliTarget, read, write);
            await AssertTemporaryAliasesRemovedAsync(client, cliTarget);

            var publicOperation = new SearchIndexingRepository(transport, write);
            Assert.Equal(IndexingOutcome.Applied,
                await publicOperation.ApplyAsync(RevisionEvent("index-upsert-valid", 42, 5), CancellationToken.None));
            Assert.Equal(IndexingOutcome.Stale,
                await publicOperation.ApplyAsync(RevisionEvent("index-upsert-valid", 43, 4), CancellationToken.None));
            using (var refresh = await client.PostAsync($"/{cliTarget}/_refresh", null)) { refresh.EnsureSuccessStatusCode(); }
            Assert.Equal(5, (await ReadDocumentAsync(client, cliTarget, 42))["_source"]!["revision"]!.GetValue<long>());
            Assert.Equal(5, (await ReadDocumentAsync(client, cliTarget, 43))["_source"]!["revision"]!.GetValue<long>());
            Assert.Equal(1, await CountAsync(client, read));
            Assert.Equal(0, await CountIdAsync(client, read, 43));
            Assert.Equal(1, await CountAsync(client, activeIndex));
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

    private static async Task<ActivationRun> ReadActivationRunAsync(IDatabase database, string stream, string group, Guid id)
    {
        var json = (string?)await database.HashGetAsync($"{stream}:{group}:activations", id.ToString("N"));
        return JsonSerializer.Deserialize<ActivationRun>(json ?? throw new InvalidDataException("Activation state is missing."))
            ?? throw new InvalidDataException("Activation state is invalid.");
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
        start.Environment["Reconstruction__SnapshotKeyFile"] = SnapshotKeyFile(stream);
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
            $"{stream}:{group}:replays", $"{stream}:{group}:rebuild-owner", $"{stream}:{group}:rebuilds",
            $"{stream}:{group}:activation-owner", $"{stream}:{group}:activations" })
        {
            await Run(async () => await database.KeyDeleteAsync(key));
        }

        return failures;
    }

    private static FixtureActivationConfirmations FixtureConfirmations() => new(true, true, true, true);

    private static async Task<string> OpenPitAsync(HttpClient client, string provider, string alias)
    {
        var path = provider == "OpenSearch"
            ? $"/{alias}/_search/point_in_time?keep_alive=120s"
            : $"/{alias}/_pit?keep_alive=120s";
        using var response = await client.PostAsync(path, null);
        response.EnsureSuccessStatusCode();
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        var id = body["pit_id"]?.GetValue<string>() ?? body["id"]?.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(id));
        return id!;
    }

    private static async Task<bool> PitCanSearchAsync(HttpClient client, string pit)
    {
        using var response = await client.PostAsJsonAsync("/_search", new
        {
            pit = new { id = pit, keep_alive = "120s" },
            size = 10,
            query = new { match_all = new { } },
        });
        return response.IsSuccessStatusCode
            && JsonNode.Parse(await response.Content.ReadAsStringAsync())?["hits"]?["hits"]?.AsArray().Count > 0;
    }

    private static async Task ClosePitAsync(HttpClient client, string provider, string pit)
    {
        HttpRequestMessage request = provider == "OpenSearch"
            ? new(HttpMethod.Delete, "/_search/point_in_time") { Content = JsonContent.Create(new { pit_id = new[] { pit } }) }
            : new(HttpMethod.Delete, "/_pit") { Content = JsonContent.Create(new { id = pit }) };
        using (request)
        using (var response = await client.SendAsync(request))
        {
            response.EnsureSuccessStatusCode();
        }
    }

    private static async Task AssertPublicTopologyAsync(HttpClient client, string target, string read, string write)
    {
        var readGuard = ElasticsearchIndexManager.GenerationGuard(read);
        var writeGuard = ElasticsearchIndexManager.GenerationGuard(write);
        using var aliases = JsonDocument.Parse(await client.GetStringAsync($"/_alias/{read},{write},{readGuard},{writeGuard}"));
        foreach (var alias in new[] { read, write, readGuard, writeGuard })
        {
            Assert.Equal(target, aliases.RootElement.EnumerateObject()
                .Single(index => index.Value.GetProperty("aliases").TryGetProperty(alias, out _)).Name);
        }

        var readRoleGuard = ElasticsearchIndexManager.RoleGuard(read);
        var writeRoleGuard = ElasticsearchIndexManager.RoleGuard(write);
        using var roleAliases = JsonDocument.Parse(await client.GetStringAsync($"/_alias/{readRoleGuard},{writeRoleGuard}"));
        Assert.True(roleAliases.RootElement.TryGetProperty(".paperless-search-role-read", out var readRole));
        Assert.True(readRole.GetProperty("aliases").TryGetProperty(readRoleGuard, out _));
        Assert.True(roleAliases.RootElement.TryGetProperty(".paperless-search-role-write", out var writeRole));
        Assert.True(writeRole.GetProperty("aliases").TryGetProperty(writeRoleGuard, out _));
    }

    private static async Task AssertTemporaryAliasesRemovedAsync(HttpClient client, string target)
    {
        var aliases = new[]
        {
            target + "-read",
            target + "-write",
            ElasticsearchIndexManager.GenerationGuard(target + "-read"),
            ElasticsearchIndexManager.GenerationGuard(target + "-write"),
            ElasticsearchIndexManager.RoleGuard(target + "-read"),
            ElasticsearchIndexManager.RoleGuard(target + "-write"),
        };
        using var response = await client.GetAsync($"/_alias/{string.Join(',', aliases)}");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
    }

    private sealed class LoseSwitchResponseTransport(ISearchEngineTransport inner) : ISearchEngineTransport
    {
        private int _lost;
        public bool DidLoseResponse => Volatile.Read(ref _lost) == 1;
        public string LastAliasResponseSummary { get; private set; } = "no alias response";

        public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var isSwitch = request.Method == HttpMethod.Post && request.RequestUri?.OriginalString.TrimStart('/') == "_aliases";
            var response = await inner.SendAsync(request, cancellationToken);
            if (isSwitch)
            {
                var summary = $"status={(int)response.StatusCode}";
                if (response.IsSuccessStatusCode)
                {
                    var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                    summary += $"; acknowledged={body?["acknowledged"]}; errors={body?["errors"]}";
                }
                LastAliasResponseSummary = summary;
            }
            if (isSwitch && Interlocked.Exchange(ref _lost, 1) == 0)
            {
                response.Dispose();
                throw new SearchEngineConnectionException();
            }

            return response;
        }
    }

    private sealed class FailActivationCompletionState(IActivationState inner) : IActivationState
    {
        private int _failed;

        public Task<string?> RebuildStatusAsync(Guid run, CancellationToken ct) => inner.RebuildStatusAsync(run, ct);
        public Task<string?> ActivationStatusAsync(Guid run, CancellationToken ct) => inner.ActivationStatusAsync(run, ct);
        public Task<bool> IsActivationOwnerAsync(Guid run, CancellationToken ct) => inner.IsActivationOwnerAsync(run, ct);
        public Task BeginActivationAsync(ActivationRun run, CancellationToken ct) => inner.BeginActivationAsync(run, ct);
        public Task EnsureActivationOwnerAsync(Guid run, CancellationToken ct) => inner.EnsureActivationOwnerAsync(run, ct);
        public Task ClaimActivationRecoveryAsync(Guid run, CancellationToken ct) => inner.ClaimActivationRecoveryAsync(run, ct);

        public Task SaveActivationAsync(ActivationRun run, bool release, CancellationToken ct)
        {
            if (run.Phase == "Activated" && Interlocked.Exchange(ref _failed, 1) == 0)
            {
                return Task.FromException(new IOException("Injected interruption before activation completion was persisted."));
            }
            return inner.SaveActivationAsync(run, release, ct);
        }
    }
}
