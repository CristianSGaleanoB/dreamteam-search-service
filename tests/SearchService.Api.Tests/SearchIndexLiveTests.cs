using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using SearchService.Infrastructure.SearchEngine;
using SearchService.Infrastructure.SearchIndex;

namespace SearchService.Api.Tests;

public class SearchIndexLiveTests
{
    [EngineFact("US033_TEST_ELASTICSEARCH")]
    public async Task Configured_stemming_matches_legacy_english_and_spanish_examples()
    {
        var endpoint = Environment.GetEnvironmentVariable("US033_TEST_ELASTICSEARCH")!;
        using var client = new HttpClient { BaseAddress = new Uri(endpoint) };
        using var transport = new SearchEngineTransport(new HttpClient { BaseAddress = new Uri(endpoint) }, Options.Create(new SearchEngineOptions()));
        foreach (var (language, input, expected) in new[]
        {
            ("en", "running runners jumped bicycles", new[] { "run", "runner", "jump", "bicycl" }),
            ("es", "corriendo documentos facturas caminaron", new[] { "corr", "document", "factur", "camin" }),
        })
        {
            var index = $"us033-language-{Guid.NewGuid():N}";
            try
            {
                var manager = new ElasticsearchIndexManager(transport, language);
                await manager.PrepareGenerationAsync(index, CancellationToken.None);
                Assert.Equal(expected, await AnalyzeAsync(client, index, input, "paperless_advanced"));
                var differentLanguage = new ElasticsearchIndexManager(transport, language == "en" ? "es" : "en");
                await Assert.ThrowsAsync<SearchIndexException>(() => differentLanguage.PrepareGenerationAsync(index, CancellationToken.None));
            }
            finally
            {
                await client.DeleteAsync($"/{index}");
            }
        }
    }

    [Fact]
    public async Task Initialization_command_rejects_invalid_configuration_without_exposing_credentials()
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.ArgumentList.Add("--initialize-search-index");
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["SearchEngine__Endpoint"] = "http://127.0.0.1:1";
        start.Environment["SearchEngine__ApiKey"] = "private-test-key";

        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
        var output = await process.StandardOutput.ReadToEndAsync() + await process.StandardError.ReadToEndAsync();

        Assert.NotEqual(0, process.ExitCode);
        Assert.Contains("initialization failed", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private-test-key", output);
    }

    [EngineFact("US033_TEST_ELASTICSEARCH")]
    public async Task Timed_out_creation_is_reconciled_without_deleting_the_index()
    {
        var endpoint = Environment.GetEnvironmentVariable("US033_TEST_ELASTICSEARCH")!;
        var index = $"us033-timeout-{Guid.NewGuid():N}";
        using var client = new HttpClient { BaseAddress = new Uri(endpoint) };
        using var real = new SearchEngineTransport(new HttpClient { BaseAddress = new Uri(endpoint) }, Options.Create(new SearchEngineOptions()));
        var manager = new ElasticsearchIndexManager(new LoseCreationResponse(real));
        try
        {
            await Assert.ThrowsAsync<TimeoutException>(() => manager.PrepareGenerationAsync(index, CancellationToken.None));
            using var check = await client.GetAsync($"/{index}");
            Assert.Equal(HttpStatusCode.OK, check.StatusCode);
            await manager.PrepareGenerationAsync(index, CancellationToken.None);
            using var stillThere = await client.GetAsync($"/{index}");
            Assert.Equal(HttpStatusCode.OK, stillThere.StatusCode);
        }
        finally
        {
            await client.DeleteAsync($"/{index}");
        }
    }

    private sealed class LoseCreationResponse(ISearchEngineTransport inner) : ISearchEngineTransport
    {
        private bool _lost;

        public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await inner.SendAsync(request, cancellationToken);
            if (!_lost && request.Method == HttpMethod.Put && response.IsSuccessStatusCode)
            {
                _lost = true;
                response.Dispose();
                throw new TimeoutException("Simulated lost response.");
            }

            return response;
        }
    }

    [EngineFact("US033_TEST_ELASTICSEARCH")]
    public async Task Initialization_command_explains_an_unsupported_language()
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.ArgumentList.Add("--initialize-search-index");
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        start.Environment["SearchEngine__Endpoint"] = Environment.GetEnvironmentVariable("US033_TEST_ELASTICSEARCH")!;
        start.Environment["SearchEngine__Provider"] = Environment.GetEnvironmentVariable("US033_TEST_PROVIDER") ?? "Elasticsearch";
        var suffix = Guid.NewGuid().ToString("N");
        start.Environment["SearchIndex__Name"] = $"us033-invalid-{suffix}";
        start.Environment["SearchIndex__ReadAlias"] = $"us033-read-{suffix}";
        start.Environment["SearchIndex__WriteAlias"] = $"us033-write-{suffix}";
        start.Environment["SearchIndex__Language"] = "unsupported";
        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
        var error = await process.StandardError.ReadToEndAsync();
        Assert.NotEqual(0, process.ExitCode);
        Assert.Contains("language is not supported", error, StringComparison.OrdinalIgnoreCase);
    }

    [EngineFact("US033_TEST_ELASTICSEARCH")]
    public async Task Generation_command_prepares_index_without_publishing_aliases()
    {
        var endpoint = Environment.GetEnvironmentVariable("US033_TEST_ELASTICSEARCH")!;
        var suffix = Guid.NewGuid().ToString("N");
        var index = $"us033-generation-{suffix}";
        var read = $"us033-read-{suffix}";
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.ArgumentList.Add("--prepare-search-index");
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        start.Environment["SearchEngine__Endpoint"] = endpoint;
        start.Environment["SearchEngine__Provider"] = Environment.GetEnvironmentVariable("US033_TEST_PROVIDER") ?? "Elasticsearch";
        start.Environment["SearchIndex__Name"] = index;
        start.Environment["SearchIndex__ReadAlias"] = read;
        using var client = new HttpClient { BaseAddress = new Uri(endpoint) };

        try
        {
            using var process = Process.Start(start)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
            var error = await process.StandardError.ReadToEndAsync();
            Assert.True(process.ExitCode == 0, error);
            using var response = await client.GetAsync($"/{index}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var alias = await client.GetAsync($"/_alias/{read}");
            Assert.Equal(HttpStatusCode.NotFound, alias.StatusCode);
        }
        finally
        {
            await client.DeleteAsync($"/{index}");
        }
    }

    [EngineFact("US033_TEST_ELASTICSEARCH")]
    public async Task Initialization_command_creates_index_and_exits()
    {
        var endpoint = Environment.GetEnvironmentVariable("US033_TEST_ELASTICSEARCH")!;
        var suffix = Guid.NewGuid().ToString("N");
        var index = $"us033-cli-{suffix}";
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.ArgumentList.Add("--initialize-search-index");
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        start.Environment["SearchEngine__Endpoint"] = endpoint;
        start.Environment["SearchEngine__Provider"] = Environment.GetEnvironmentVariable("US033_TEST_PROVIDER") ?? "Elasticsearch";
        start.Environment["SearchIndex__Name"] = index;
        start.Environment["SearchIndex__ReadAlias"] = $"us033-read-{suffix}";
        start.Environment["SearchIndex__WriteAlias"] = $"us033-write-{suffix}";
        using var client = new HttpClient { BaseAddress = new Uri(endpoint) };

        try
        {
            using var process = Process.Start(start)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
            var error = await process.StandardError.ReadToEndAsync();
            Assert.True(process.ExitCode == 0, $"Initialization failed: {error}");
            using var response = await client.GetAsync($"/{index}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        finally
        {
            await client.DeleteAsync($"/{index}");
            await CleanupRoleGuardsAsync(client, $"us033-read-{suffix}", $"us033-write-{suffix}");
        }
    }

    [EngineFact("US033_TEST_ELASTICSEARCH")]
    public async Task Existing_index_with_disabled_title_is_rejected()
    {
        var endpoint = Environment.GetEnvironmentVariable("US033_TEST_ELASTICSEARCH")!;
        var suffix = Guid.NewGuid().ToString("N");
        var reference = $"us033-reference-{suffix}";
        var incompatible = $"us033-disabled-{suffix}";
        using var client = new HttpClient { BaseAddress = new Uri(endpoint) };
        using var transport = new SearchEngineTransport(new HttpClient { BaseAddress = new Uri(endpoint) }, Options.Create(new SearchEngineOptions()));
        var manager = new ElasticsearchIndexManager(transport);
        try
        {
            await manager.PrepareGenerationAsync(reference, CancellationToken.None);
            using var response = await client.GetAsync($"/{reference}");
            response.EnsureSuccessStatusCode();
            var definition = JsonNode.Parse(await response.Content.ReadAsStringAsync())![reference]!;
            var mappings = definition["mappings"]!.DeepClone();
            mappings["properties"]!["title"]!["index"] = false;
            var body = new JsonObject
            {
                ["mappings"] = mappings,
                ["settings"] = new JsonObject { ["analysis"] = definition["settings"]!["index"]!["analysis"]!.DeepClone() },
            };
            using var created = await client.PutAsJsonAsync($"/{incompatible}", body);
            created.EnsureSuccessStatusCode();

            await Assert.ThrowsAsync<SearchIndexException>(() => manager.PrepareGenerationAsync(incompatible, CancellationToken.None));
        }
        finally
        {
            await client.DeleteAsync($"/{reference}");
            await client.DeleteAsync($"/{incompatible}");
        }
    }

    [EngineFact("US033_TEST_ELASTICSEARCH")]
    public async Task New_unhealthy_generation_does_not_publish_aliases()
    {
        var endpoint = Environment.GetEnvironmentVariable("US033_TEST_ELASTICSEARCH")!;
        var suffix = Guid.NewGuid().ToString("N");
        var index = $"us033-new-health-{suffix}";
        var read = $"us033-read-{suffix}";
        using var client = new HttpClient { BaseAddress = new Uri(endpoint) };
        using var transport = new SearchEngineTransport(new HttpClient { BaseAddress = new Uri(endpoint) }, Options.Create(new SearchEngineOptions()));
        try
        {
            var manager = new ElasticsearchIndexManager(new UnhealthyTransport(transport));
            await Assert.ThrowsAsync<SearchIndexException>(() => manager.InitializeAsync(index, read, $"us033-write-{suffix}", CancellationToken.None));
            using var alias = await client.GetAsync($"/_alias/{read}");
            Assert.Equal(HttpStatusCode.NotFound, alias.StatusCode);
        }
        finally { await client.DeleteAsync($"/{index}"); }
    }

    [EngineFact("US033_TEST_ELASTICSEARCH")]
    public async Task Initialization_recovers_after_interruption_around_alias_publication()
    {
        var endpoint = Environment.GetEnvironmentVariable("US033_TEST_ELASTICSEARCH")!;
        foreach (var afterPublication in new[] { false, true })
        {
            var suffix = Guid.NewGuid().ToString("N");
            var index = $"us033-recovery-{suffix}";
            var read = $"us033-read-{suffix}";
            var write = $"us033-write-{suffix}";
            using var client = new HttpClient { BaseAddress = new Uri(endpoint) };
            using var transport = new SearchEngineTransport(new HttpClient { BaseAddress = new Uri(endpoint) }, Options.Create(new SearchEngineOptions()));
            try
            {
                var interrupted = new ElasticsearchIndexManager(new InterruptAliasPublication(transport, afterPublication));
                await Assert.ThrowsAsync<TimeoutException>(() => interrupted.InitializeAsync(index, read, write, CancellationToken.None));
                using var stored = await client.PutAsJsonAsync($"/{index}/_doc/1?refresh=true", new { root_id = 42, title = "Original" });
                stored.EnsureSuccessStatusCode();
                await new ElasticsearchIndexManager(transport).InitializeAsync(index, read, write, CancellationToken.None);
                using var document = await client.GetAsync($"/{index}/_doc/1");
                document.EnsureSuccessStatusCode();
                using var alias = await client.GetAsync($"/_alias/{read}");
                alias.EnsureSuccessStatusCode();
                Assert.Single(JsonNode.Parse(await alias.Content.ReadAsStringAsync())!.AsObject());
            }
            finally
            {
                await client.DeleteAsync($"/{index}");
                await CleanupRoleGuardsAsync(client, read, write);
            }
        }
    }

    private sealed class InterruptAliasPublication(ISearchEngineTransport inner, bool afterPublication) : ISearchEngineTransport
    {
        public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.ToString() == "_aliases")
            {
                if (afterPublication) { using var response = await inner.SendAsync(request, cancellationToken); response.EnsureSuccessStatusCode(); }
                throw new TimeoutException("Simulated interruption around alias publication.");
            }
            return await inner.SendAsync(request, cancellationToken);
        }
    }

    [EngineFact("US033_TEST_ELASTICSEARCH")]
    public async Task Compatible_initialized_index_does_not_require_an_alias_write()
    {
        var endpoint = Environment.GetEnvironmentVariable("US033_TEST_ELASTICSEARCH")!;
        var suffix = Guid.NewGuid().ToString("N");
        var index = $"us033-retry-{suffix}";
        var read = $"us033-read-{suffix}";
        var write = $"us033-write-{suffix}";
        using var client = new HttpClient { BaseAddress = new Uri(endpoint) };
        using var transport = new SearchEngineTransport(new HttpClient { BaseAddress = new Uri(endpoint) }, Options.Create(new SearchEngineOptions()));
        try
        {
            await new ElasticsearchIndexManager(transport).InitializeAsync(index, read, write, CancellationToken.None);
            await new ElasticsearchIndexManager(new RejectAliasWrites(transport)).InitializeAsync(index, read, write, CancellationToken.None);
        }
        finally
        {
            await client.DeleteAsync($"/{index}");
            await CleanupRoleGuardsAsync(client, read, write);
        }
    }

    private sealed class RejectAliasWrites(ISearchEngineTransport inner) : ISearchEngineTransport
    {
        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => request.Method == HttpMethod.Post && request.RequestUri!.ToString() == "_aliases"
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))
                : inner.SendAsync(request, cancellationToken);
    }

    [EngineFact("US033_TEST_ELASTICSEARCH")]
    public async Task Concurrent_swapped_alias_roles_cannot_change_the_winner()
    {
        var endpoint = Environment.GetEnvironmentVariable("US033_TEST_ELASTICSEARCH")!;
        var suffix = Guid.NewGuid().ToString("N");
        var index = $"us033-swap-{suffix}";
        var first = $"us033-first-{suffix}";
        var second = $"us033-second-{suffix}";
        using var client = new HttpClient { BaseAddress = new Uri(endpoint) };
        using var transport = new SearchEngineTransport(new HttpClient { BaseAddress = new Uri(endpoint) }, Options.Create(new SearchEngineOptions()));
        var barrier = new SwappedAliasTransport(transport, first);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        async Task<bool> Initialize(string read, string write)
        {
            try { await new ElasticsearchIndexManager(barrier).InitializeAsync(index, read, write, timeout.Token); return true; }
            catch (SearchIndexException) { return false; }
        }
        try
        {
            await new ElasticsearchIndexManager(transport).PrepareGenerationAsync(index, timeout.Token);
            var firstTask = Initialize(first, second);
            var secondTask = Initialize(second, first);
            var firstResult = await firstTask;
            barrier.FirstCompleted.TrySetResult();
            var secondResult = await secondTask;
            Assert.True(firstResult);
            Assert.False(secondResult);
            using var firstResponse = await client.GetAsync($"/_alias/{first}");
            using var secondResponse = await client.GetAsync($"/_alias/{second}");
            var firstWrite = JsonNode.Parse(await firstResponse.Content.ReadAsStringAsync())![index]!["aliases"]![first]!["is_write_index"]!.GetValue<bool>();
            var secondWrite = JsonNode.Parse(await secondResponse.Content.ReadAsStringAsync())![index]!["aliases"]![second]!["is_write_index"]!.GetValue<bool>();
            Assert.False(firstWrite);
            Assert.True(secondWrite);
        }
        finally
        {
            await client.DeleteAsync($"/{index}");
            await CleanupRoleGuardsAsync(client, first, second);
        }
    }

    private sealed class SwappedAliasTransport(ISearchEngineTransport inner, string firstRead) : ISearchEngineTransport
    {
        private readonly TaskCompletionSource _bothArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;
        public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.ToString() == "_aliases")
            {
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
                var isFirst = body["actions"]![0]!["add"]!["alias"]!.GetValue<string>() == firstRead;
                if (Interlocked.Increment(ref _arrived) == 2) { _bothArrived.TrySetResult(); }
                await _bothArrived.Task.WaitAsync(cancellationToken);
                if (!isFirst) { await FirstCompleted.Task.WaitAsync(cancellationToken); }
            }
            return await inner.SendAsync(request, cancellationToken);
        }
    }

    [EngineFact("US033_TEST_ELASTICSEARCH")]
    public async Task Concurrent_initializers_with_shared_read_alias_publish_only_one_generation()
    {
        var endpoint = Environment.GetEnvironmentVariable("US033_TEST_ELASTICSEARCH")!;
        var suffix = Guid.NewGuid().ToString("N");
        var first = $"us033-first-{suffix}";
        var second = $"us033-second-{suffix}";
        var read = $"us033-read-{suffix}";
        using var client = new HttpClient { BaseAddress = new Uri(endpoint) };
        using var transport = new SearchEngineTransport(new HttpClient { BaseAddress = new Uri(endpoint) }, Options.Create(new SearchEngineOptions()));
        var barrier = new AliasBarrierTransport(transport);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        async Task<bool> Initialize(string index, string write)
        {
            try { await new ElasticsearchIndexManager(barrier).InitializeAsync(index, read, write, timeout.Token); return true; }
            catch (SearchIndexException) { return false; }
        }
        try
        {
            var results = await Task.WhenAll(Initialize(first, $"us033-write-a-{suffix}"), Initialize(second, $"us033-write-b-{suffix}"));
            Assert.Single(results, result => result);
            using var alias = await client.GetAsync($"/_alias/{read}");
            alias.EnsureSuccessStatusCode();
            Assert.Single(JsonNode.Parse(await alias.Content.ReadAsStringAsync())!.AsObject());
        }
        finally
        {
            await client.DeleteAsync($"/{first}");
            await client.DeleteAsync($"/{second}");
            await CleanupRoleGuardsAsync(client, read, $"us033-write-a-{suffix}", $"us033-write-b-{suffix}");
        }
    }

    private sealed class AliasBarrierTransport(ISearchEngineTransport inner) : ISearchEngineTransport
    {
        private int _arrived;
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.ToString() == "_aliases")
            {
                if (Interlocked.Increment(ref _arrived) == 2) { _release.TrySetResult(); }
                await _release.Task.WaitAsync(cancellationToken);
            }
            return await inner.SendAsync(request, cancellationToken);
        }
    }

    [EngineFact("US033_TEST_ELASTICSEARCH")]
    public async Task Unhealthy_generation_does_not_publish_aliases()
    {
        var endpoint = Environment.GetEnvironmentVariable("US033_TEST_ELASTICSEARCH")!;
        var suffix = Guid.NewGuid().ToString("N");
        var index = $"us033-health-{suffix}";
        var read = $"us033-read-{suffix}";
        var write = $"us033-write-{suffix}";
        using var client = new HttpClient { BaseAddress = new Uri(endpoint) };
        using var transport = new SearchEngineTransport(new HttpClient { BaseAddress = new Uri(endpoint) }, Options.Create(new SearchEngineOptions()));
        try
        {
            await new ElasticsearchIndexManager(transport).PrepareGenerationAsync(index, CancellationToken.None);
            var manager = new ElasticsearchIndexManager(new UnhealthyTransport(transport));
            await Assert.ThrowsAsync<SearchIndexException>(() => manager.InitializeAsync(index, read, write, CancellationToken.None));
            using var alias = await client.GetAsync($"/_alias/{read}");
            Assert.Equal(HttpStatusCode.NotFound, alias.StatusCode);
        }
        finally { await client.DeleteAsync($"/{index}"); }
    }

    [EngineFact("US033_TEST_ELASTICSEARCH")]
    public async Task Write_blocked_generation_does_not_publish_aliases()
    {
        var endpoint = Environment.GetEnvironmentVariable("US033_TEST_ELASTICSEARCH")!;
        var suffix = Guid.NewGuid().ToString("N");
        var index = $"us033-block-{suffix}";
        var read = $"us033-read-{suffix}";
        using var client = new HttpClient { BaseAddress = new Uri(endpoint) };
        using var transport = new SearchEngineTransport(new HttpClient { BaseAddress = new Uri(endpoint) }, Options.Create(new SearchEngineOptions()));
        var manager = new ElasticsearchIndexManager(transport);
        try
        {
            await manager.PrepareGenerationAsync(index, CancellationToken.None);
            using var blocked = await client.PutAsJsonAsync($"/{index}/_settings", new { index = new { blocks = new { write = true } } });
            blocked.EnsureSuccessStatusCode();
            await Assert.ThrowsAsync<SearchIndexException>(() => manager.InitializeAsync(index, read, $"us033-write-{suffix}", CancellationToken.None));
            using var alias = await client.GetAsync($"/_alias/{read}");
            Assert.Equal(HttpStatusCode.NotFound, alias.StatusCode);
        }
        finally { await client.DeleteAsync($"/{index}"); }
    }

    private sealed class UnhealthyTransport(ISearchEngineTransport inner) : ISearchEngineTransport
    {
        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => request.RequestUri!.ToString().StartsWith("_cluster/health/", StringComparison.Ordinal)
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"status\":\"red\",\"timed_out\":false}") })
                : inner.SendAsync(request, cancellationToken);
    }

    [EngineFact("US033_TEST_ELASTICSEARCH")]
    public async Task Existing_incompatible_index_is_never_overwritten()
    {
        var endpoint = Environment.GetEnvironmentVariable("US033_TEST_ELASTICSEARCH")!;
        var index = $"us033-test-{Guid.NewGuid():N}";
        using var client = new HttpClient { BaseAddress = new Uri(endpoint) };
        using var transport = new SearchEngineTransport(new HttpClient { BaseAddress = new Uri(endpoint) }, Options.Create(new SearchEngineOptions()));
        var manager = new ElasticsearchIndexManager(transport);

        try
        {
            using var created = await client.PutAsJsonAsync($"/{index}", new { mappings = new { properties = new { root_id = new { type = "keyword" } } } });
            created.EnsureSuccessStatusCode();
            using var stored = await client.PutAsJsonAsync($"/{index}/_doc/1?refresh=true", new { root_id = "original" });
            stored.EnsureSuccessStatusCode();

            await Assert.ThrowsAsync<SearchIndexException>(() => manager.PrepareGenerationAsync(index, CancellationToken.None));
            using var document = await client.GetAsync($"/{index}/_doc/1");
            document.EnsureSuccessStatusCode();
            var body = JsonNode.Parse(await document.Content.ReadAsStringAsync())!;
            Assert.Equal("original", body["_source"]!["root_id"]!.GetValue<string>());
        }
        finally
        {
            await client.DeleteAsync($"/{index}");
        }
    }

    [EngineFact("US033_TEST_ELASTICSEARCH")]
    public async Task Initialization_is_repeatable_and_preserves_documents_and_active_aliases()
    {
        var endpoint = Environment.GetEnvironmentVariable("US033_TEST_ELASTICSEARCH")!;
        var suffix = Guid.NewGuid().ToString("N");
        var first = $"us033-test-{suffix}-000001";
        var second = $"us033-test-{suffix}-000002";
        var read = $"us033-read-{suffix}";
        var write = $"us033-write-{suffix}";
        using var client = new HttpClient { BaseAddress = new Uri(endpoint) };
        using var transport = new SearchEngineTransport(new HttpClient { BaseAddress = new Uri(endpoint) }, Options.Create(new SearchEngineOptions()));
        var manager = new ElasticsearchIndexManager(transport);

        try
        {
            await manager.InitializeAsync(first, read, write, CancellationToken.None);
            using var stored = await client.PutAsJsonAsync($"/{first}/_doc/1?refresh=true", new { root_id = 1, title = "Invoice がっこう ﾊﾟﾝ コーヒー" });
            Assert.True(stored.IsSuccessStatusCode);
            await manager.InitializeAsync(first, read, write, CancellationToken.None);
            await manager.PrepareGenerationAsync(second, CancellationToken.None);

            using var document = await client.GetAsync($"/{first}/_doc/1");
            Assert.Equal(HttpStatusCode.OK, document.StatusCode);
            using var aliases = await client.GetAsync($"/_alias/{read},{write}");
            var aliasJson = JsonNode.Parse(await aliases.Content.ReadAsStringAsync())!;
            Assert.NotNull(aliasJson[first]);
            Assert.Null(aliasJson[second]);

            var secondRead = $"us033-read-next-{suffix}";
            var secondWrite = $"us033-write-next-{suffix}";
            await manager.InitializeAsync(second, secondRead, secondWrite, CancellationToken.None);

            var tokens = await AnalyzeAsync(client, first, "cafe\u0301 ß ø æ");
            Assert.Equal(["cafe", "ss", "o", "ae"], tokens);
            Assert.Equal(["foo_bar", "co-operate", "o'reilly", "42test"], await AnalyzeAsync(client, first, "foo_bar co-operate O’Reilly 42test"));
            Assert.Equal(["a", "b"], await AnalyzeAsync(client, first, "a\u00a0b"));
            Assert.Empty(await AnalyzeAsync(client, first, new string('a', 129)));
            Assert.Single(await AnalyzeAsync(client, first, new string('a', 128)));
            Assert.Equal(["factura", "arbol", "invoice"], await AnalyzeAsync(client, first, "FACTURA \u00c1rbol INVOICE"));
            Assert.Single(await AnalyzeAsync(client, first, new string('é', 64)));
            Assert.Empty(await AnalyzeAsync(client, first, new string('é', 65)));
            Assert.Equal(["foo", "bar", "co", "operate", "o", "reilly", "42test"], await AnalyzeAsync(client, first, "foo_bar co-operate O’Reilly 42test", "paperless_advanced"));
            Assert.Equal(["がっ", "っこ", "こう", "ﾊﾟ", "ﾟﾝ", "コー", "ーヒ", "ヒー"], await AnalyzeAsync(client, first, "か\u3099っこう ﾊﾟﾝ コーヒー", "paperless_cjk"));
            Assert.Empty(await AnalyzeAsync(client, first, "東 x 京", "paperless_cjk"));

            using var query = await client.PostAsJsonAsync($"/{first}/_search", new { query = new { term = new Dictionary<string, string> { ["title_cjk"] = "がっ" } } });
            query.EnsureSuccessStatusCode();
            var results = JsonNode.Parse(await query.Content.ReadAsStringAsync())!;
            Assert.Equal(1, results["hits"]!["total"]!["value"]!.GetValue<int>());

            using var filter = await client.PostAsJsonAsync("/_aliases", new
            {
                actions = new object[]
                {
                    new { remove = new { index = first, alias = read } },
                    new { add = new { index = first, alias = read, is_write_index = false, filter = new { term = new { root_id = 999 } } } },
                },
            });
            filter.EnsureSuccessStatusCode();
            await Assert.ThrowsAsync<SearchIndexException>(() => manager.InitializeAsync(first, read, write, CancellationToken.None));
            using var restore = await client.PostAsJsonAsync("/_aliases", new
            {
                actions = new object[]
                {
                    new { remove = new { index = first, alias = read } },
                    new { add = new { index = first, alias = read, is_write_index = false } },
                },
            });
            restore.EnsureSuccessStatusCode();

            using var attach = await client.PostAsJsonAsync("/_aliases", new { actions = new[] { new { add = new { index = second, alias = read, is_write_index = false } } } });
            attach.EnsureSuccessStatusCode();
            await Assert.ThrowsAsync<SearchIndexException>(() => manager.InitializeAsync(first, read, write, CancellationToken.None));
            using var stillStored = await client.GetAsync($"/{first}/_doc/1");
            Assert.Equal(HttpStatusCode.OK, stillStored.StatusCode);
        }
        finally
        {
            await client.DeleteAsync($"/{first}");
            await client.DeleteAsync($"/{second}");
            await CleanupRoleGuardsAsync(client, read, write, $"us033-read-next-{suffix}", $"us033-write-next-{suffix}");
        }
    }


    [EngineFact("US033_TEST_ELASTICSEARCH")]
    public async Task Template_cannot_attach_active_alias_to_a_second_generation()
    {
        var endpoint = new Uri(Environment.GetEnvironmentVariable("US033_TEST_ELASTICSEARCH")!);
        var provider = Environment.GetEnvironmentVariable("US033_TEST_PROVIDER") ?? "Elasticsearch";
        var suffix = Guid.NewGuid().ToString("N");
        var first = $"us033-template-first-{suffix}";
        var second = $"us033-template-second-{suffix}";
        var read = $"us033-template-read-{suffix}";
        var write = $"us033-template-write-{suffix}";
        var template = $"us033-template-{suffix}";
        using var client = new HttpClient { BaseAddress = endpoint };
        using var transport = new SearchEngineTransport(new HttpClient { BaseAddress = endpoint },
            Options.Create(new SearchEngineOptions { Provider = provider }));
        var health = new SearchEngineHealthCheck(transport, Options.Create(new SearchEngineOptions { Provider = provider }));
        var identity = await health.CheckHealthAsync(new Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckContext());
        Assert.Equal(Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Healthy, identity.Status);
        var manager = new ElasticsearchIndexManager(transport);
        bool templateCreated = false;
        try
        {
            await manager.InitializeAsync(first, read, write, CancellationToken.None);
            using var putTemplate = await client.PutAsJsonAsync($"/_index_template/{template}", new
            {
                index_patterns = new[] { second },
                template = new { aliases = new Dictionary<string, object> { [read] = new { } } },
            });
            putTemplate.EnsureSuccessStatusCode();
            templateCreated = true;

            await Assert.ThrowsAsync<SearchIndexException>(() => manager.PrepareGenerationAsync(second, CancellationToken.None));
            using var secondResponse = await client.GetAsync($"/{second}");
            Assert.Equal(HttpStatusCode.NotFound, secondResponse.StatusCode);
            using var aliases = await client.GetAsync($"/_alias/{read}");
            aliases.EnsureSuccessStatusCode();
            var targets = JsonNode.Parse(await aliases.Content.ReadAsStringAsync())!.AsObject();
            Assert.Single(targets);
            Assert.NotNull(targets[first]);
        }
        finally
        {
            if (templateCreated)
            {
                using var removed = await client.DeleteAsync($"/_index_template/{template}");
                removed.EnsureSuccessStatusCode();
            }
            await client.DeleteAsync($"/{first}");
            await client.DeleteAsync($"/{second}");
            await CleanupRoleGuardsAsync(client, read, write);
        }
    }

    private static async Task CleanupRoleGuardsAsync(HttpClient client, params string[] aliases)
    {
        foreach (var alias in aliases)
        {
            var guard = "paperless-search-role-guard-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(alias)));
            foreach (var role in new[] { "read", "write" })
            {
                using var response = await client.DeleteAsync($"/.paperless-search-role-{role}/_alias/{guard}");
                if (response.StatusCode != HttpStatusCode.NotFound) { response.EnsureSuccessStatusCode(); }
            }
        }
    }

    private static async Task<string[]> AnalyzeAsync(HttpClient client, string index, string text, string analyzer = "paperless_simple")
    {
        using var response = await client.PostAsJsonAsync($"/{index}/_analyze", new { analyzer, text });
        response.EnsureSuccessStatusCode();
        var document = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        return document["tokens"]!.AsArray().Select(token => token!["token"]!.GetValue<string>()).ToArray();
    }
}
