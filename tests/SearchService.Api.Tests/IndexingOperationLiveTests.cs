using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using SearchService.Api.Tests.Contracts;
using SearchService.Application.Indexing;
using SearchService.Infrastructure.SearchEngine;
using SearchService.Infrastructure.SearchIndex;

namespace SearchService.Api.Tests;

public class IndexingOperationLiveTests
{
    [EngineFact("US034_TEST_ELASTICSEARCH")]
    public Task Elasticsearch_applies_revision_aware_operations() => VerifyAsync("US034_TEST_ELASTICSEARCH");

    [EngineFact("US034_TEST_OPENSEARCH")]
    public Task OpenSearch_applies_revision_aware_operations() => VerifyAsync("US034_TEST_OPENSEARCH");

    private static async Task VerifyAsync(string variable)
    {
        var endpoint = new Uri(Environment.GetEnvironmentVariable(variable)!);
        var suffix = Guid.NewGuid().ToString("N");
        var index = $"us034-events-{suffix}";
        var read = $"us034-read-{suffix}";
        var write = $"us034-write-{suffix}";
        using var client = new HttpClient { BaseAddress = endpoint };
        using var transport = new SearchEngineTransport(new HttpClient { BaseAddress = endpoint }, Options.Create(new SearchEngineOptions()));
        try
        {
            await new ElasticsearchIndexManager(transport).InitializeAsync(index, read, write, CancellationToken.None);
            var repository = new SearchIndexingRepository(transport, write);
            var initial = Event("index-upsert-valid", 4);
            Assert.Equal(IndexingOutcome.Applied, await repository.ApplyAsync(initial, CancellationToken.None));
            Assert.Equal(IndexingOutcome.Duplicate, await repository.ApplyAsync(initial, CancellationToken.None));
            using var equivalent = JsonDocument.Parse(initial.GetRawText()
                .Replace("\"rootDocumentId\":42", "\"rootDocumentId\":42.0", StringComparison.Ordinal)
                .Replace("\"revision\":4", "\"revision\":4.0", StringComparison.Ordinal));
            Assert.Equal(IndexingOutcome.Duplicate, await repository.ApplyAsync(equivalent.RootElement, CancellationToken.None));
            Assert.Equal(IndexingOutcome.Conflict, await repository.ApplyAsync(Event("index-upsert-valid", 4), CancellationToken.None));
            Assert.Equal(IndexingOutcome.Stale, await repository.ApplyAsync(Event("index-upsert-valid", 3), CancellationToken.None));
            Assert.Equal(IndexingOutcome.Applied, await repository.ApplyAsync(Event("index-upsert-valid", 5), CancellationToken.None));
            var deletion = Event("index-delete-valid", 6);
            Assert.Equal(IndexingOutcome.Applied, await repository.ApplyAsync(deletion, CancellationToken.None));
            Assert.Equal(IndexingOutcome.Duplicate, await repository.ApplyAsync(deletion, CancellationToken.None));
            using (var refresh = await client.PostAsync($"/{index}/_refresh", null)) { refresh.EnsureSuccessStatusCode(); }
            Assert.Equal(0, await CountAsync(client, read));

            // A fresh repository instance models a process restart; the durable record remains in the engine.
            repository = new SearchIndexingRepository(transport, write);
            Assert.Equal(IndexingOutcome.Stale, await repository.ApplyAsync(Event("index-upsert-valid", 5), CancellationToken.None));
            Assert.Equal(IndexingOutcome.Conflict, await repository.ApplyAsync(Event("index-upsert-valid", 6), CancellationToken.None));
            Assert.Equal(IndexingOutcome.Applied, await repository.ApplyAsync(Event("index-upsert-valid", 7), CancellationToken.None));
            using (var refresh = await client.PostAsync($"/{index}/_refresh", null)) { refresh.EnsureSuccessStatusCode(); }
            Assert.Equal(1, await CountAsync(client, read));

            var concurrent = Enumerable.Range(8, 12).Select(revision => repository.ApplyAsync(Event("index-upsert-valid", revision), CancellationToken.None));
            var outcomes = await Task.WhenAll(concurrent);
            Assert.All(outcomes, outcome => Assert.Contains(outcome, new[] { IndexingOutcome.Applied, IndexingOutcome.Stale }));
            using var document = await client.GetAsync($"/{write}/_doc/42");
            document.EnsureSuccessStatusCode();
            Assert.Equal(19, JsonNode.Parse(await document.Content.ReadAsStringAsync())!["_source"]!["revision"]!.GetValue<int>());

            var repeated = Event("index-upsert-valid", 20);
            var redeliveries = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => repository.ApplyAsync(repeated, CancellationToken.None)));
            Assert.Single(redeliveries, outcome => outcome == IndexingOutcome.Applied);
            Assert.Equal(7, redeliveries.Count(outcome => outcome == IndexingOutcome.Duplicate));

            var competing = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => repository.ApplyAsync(Event("index-upsert-valid", 21), CancellationToken.None)));
            Assert.Single(competing, outcome => outcome == IndexingOutcome.Applied);
            Assert.Equal(7, competing.Count(outcome => outcome == IndexingOutcome.Conflict));

            var uncertain = Event("index-upsert-valid", 22);
            var unreliable = new SearchIndexingRepository(new LoseWriteResponse(transport), write);
            Assert.Equal(IndexingOutcome.RetryableFailure, await unreliable.ApplyAsync(uncertain, CancellationToken.None));
            Assert.Equal(IndexingOutcome.Duplicate, await repository.ApplyAsync(uncertain, CancellationToken.None));

            await RunInNewProcessAsync(endpoint, write, Event("index-delete-valid", 23), IndexingOutcome.Applied);
            await RunInNewProcessAsync(endpoint, write, Event("index-upsert-valid", 22), IndexingOutcome.Stale);
            using (var refresh = await client.PostAsync($"/{index}/_refresh", null)) { refresh.EnsureSuccessStatusCode(); }
            Assert.Equal(0, await CountAsync(client, read));
            await RunInNewProcessAsync(endpoint, write, Event("index-upsert-valid", 24), IndexingOutcome.Applied);
            Assert.Equal(IndexingOutcome.Stale, await repository.ApplyAsync(Event("index-delete-valid", 23), CancellationToken.None));
            using (var refresh = await client.PostAsync($"/{index}/_refresh", null)) { refresh.EnsureSuccessStatusCode(); }
            Assert.Equal(1, await CountAsync(client, read));

            // Non-ASCII text is stored escaped, far beyond the transport response limit.
            Assert.Equal(IndexingOutcome.Applied, await repository.ApplyAsync(LargeEvent(25), CancellationToken.None));
            Assert.Equal(IndexingOutcome.Applied, await repository.ApplyAsync(LargeEvent(26), CancellationToken.None));
            Assert.Equal(IndexingOutcome.Applied, await repository.ApplyAsync(Event("index-delete-valid", 27), CancellationToken.None));
            using (var refresh = await client.PostAsync($"/{index}/_refresh", null)) { refresh.EnsureSuccessStatusCode(); }
            Assert.Equal(0, await CountAsync(client, read));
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

    private static JsonElement Event(string name, int revision)
    {
        var value = JsonNode.Parse(ContractTestData.Example(name).GetRawText())!.AsObject();
        value["eventId"] = Guid.NewGuid().ToString();
        value["revision"] = revision;
        if (value["payload"] is JsonNode payload) { payload["revision"] = revision; }
        return JsonSerializer.SerializeToElement(value);
    }

    private static JsonElement LargeEvent(int revision)
    {
        var value = JsonNode.Parse(Event("index-upsert-valid", revision).GetRawText())!;
        value["payload"]!["effectiveContent"] = new string('д', 300_000);
        return JsonSerializer.SerializeToElement(value);
    }

    private static async Task<int> CountAsync(HttpClient client, string alias)
    {
        using var response = await client.GetAsync($"/{alias}/_count");
        response.EnsureSuccessStatusCode();
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!["count"]!.GetValue<int>();
    }

    private static async Task RunInNewProcessAsync(Uri endpoint, string alias, JsonElement operation, IndexingOutcome expected)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add("vstest");
        start.ArgumentList.Add(typeof(IndexingRestartChildTests).Assembly.Location);
        start.ArgumentList.Add("--TestCaseFilter:FullyQualifiedName~IndexingRestartChildTests");
        start.ArgumentList.Add("--logger:console;verbosity=normal");
        start.Environment["US034_RESTART_CHILD"] = "1";
        start.Environment["US034_RESTART_ENDPOINT"] = endpoint.ToString();
        start.Environment["US034_RESTART_ALIAS"] = alias;
        start.Environment["US034_RESTART_EVENT"] = operation.GetRawText();
        start.Environment["US034_RESTART_EXPECTED"] = expected.ToString();
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
        var result = await output + await error;
        Assert.True(process.ExitCode == 0, result);
        Assert.Contains("IndexingRestartChildTests.Applies_operation", result, StringComparison.Ordinal);
    }

    private sealed class LoseWriteResponse(ISearchEngineTransport inner) : ISearchEngineTransport
    {
        public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await inner.SendAsync(request, cancellationToken);
            if (request.Method == HttpMethod.Put && response.IsSuccessStatusCode)
            {
                response.Dispose();
                throw new TimeoutException("Simulated lost acknowledgement.");
            }
            return response;
        }
    }
}

public class IndexingRestartChildTests
{
    [EngineFact("US034_RESTART_CHILD")]
    public async Task Applies_operation()
    {
        var endpoint = new Uri(Environment.GetEnvironmentVariable("US034_RESTART_ENDPOINT")!);
        using var transport = new SearchEngineTransport(new HttpClient { BaseAddress = endpoint }, Options.Create(new SearchEngineOptions()));
        var repository = new SearchIndexingRepository(transport, Environment.GetEnvironmentVariable("US034_RESTART_ALIAS")!);
        using var operation = JsonDocument.Parse(Environment.GetEnvironmentVariable("US034_RESTART_EVENT")!);
        var expected = Enum.Parse<IndexingOutcome>(Environment.GetEnvironmentVariable("US034_RESTART_EXPECTED")!);
        Assert.Equal(expected, await repository.ApplyAsync(operation.RootElement, CancellationToken.None));
    }
}
