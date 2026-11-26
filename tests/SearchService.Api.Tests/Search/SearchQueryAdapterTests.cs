using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using SearchService.Infrastructure.SearchEngine;
using SearchService.Infrastructure.SearchEngine.Queries;

namespace SearchService.Api.Tests.Search;

public class SearchQueryAdapterTests
{
    private const string Complete = """{"timed_out":false,"_shards":{"total":2,"successful":2,"failed":0,"skipped":1},"hits":{"total":{"value":2,"relation":"eq"},"hits":[{"_id":"opaque-b"},{"_id":"opaque-a"}]}}""";
    private static JsonObject Fragment() => JsonNode.Parse("""{"bool":{"must_not":{"term":{"asn":7}}}}""")!.AsObject();

    [Theory]
    [InlineData("Elasticsearch")]
    [InlineData("OpenSearch")]
    public async Task SharedTransportPreservesPathQueryAndOpaqueIdentifiers(string provider)
    {
        var bodies = new List<string>();
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseSetting("SearchEngine:Provider", provider);
            host.UseSetting("SearchEngine:Endpoint", "https://fixture.example.test/prefix/");
            host.UseSetting("SearchEngine:ApiKey", "synthetic-key");
            host.ConfigureServices(s => s.AddHttpClient(SearchEngineRegistration.ClientName)
                .ConfigurePrimaryHttpMessageHandler(() => new Handler(async (request, token) =>
                {
                    Assert.Equal(HttpMethod.Post, request.Method);
                    Assert.Equal("https://fixture.example.test/prefix/caf%C3%A9-1/_search", request.RequestUri!.AbsoluteUri);
                    Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
                    bodies.Add(await request.Content.ReadAsStringAsync(token));
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Complete) };
                })));
        });
        using var scope = factory.Services.CreateScope();
        var adapter = new SearchQueryAdapter(scope.ServiceProvider.GetRequiredService<ISearchEngineTransport>());
        var query = Fragment();
        var direct = await adapter.SearchAsync("café-1", query, 2, default);
        var advanced = await adapter.SearchAsync("café-1", new AdvancedTranslation.Translated(query), 2, default);
        foreach (var result in new[] { direct, advanced })
        {
            Assert.Equal(new[] { "opaque-b", "opaque-a" }, Assert.IsType<EngineQueryResult.Success>(result).EngineIds);
        }
        Assert.Equal(bodies[0], bodies[1]);
        var body = JsonNode.Parse(bodies[0])!.AsObject();
        Assert.Equal(3, body.Count);
        Assert.True(JsonNode.DeepEquals(query, body["query"]));
        Assert.Equal(2, (int)body["size"]!);
        Assert.False((bool)body["_source"]!);
    }

    [Theory]
    [InlineData(400, "RejectedQuery")]
    [InlineData(401, "AccessDenied")]
    [InlineData(403, "AccessDenied")]
    [InlineData(404, "TargetUnavailable")]
    [InlineData(408, "Timeout")]
    [InlineData(504, "Timeout")]
    [InlineData(429, "Overloaded")]
    [InlineData(500, "DependencyUnavailable")]
    [InlineData(503, "DependencyUnavailable")]
    [InlineData(206, "IncompleteSearch")]
    public async Task StatusIsClassifiedWithoutReturningDiagnostics(int status, string expected)
    {
        var result = await Send((HttpStatusCode)status, "synthetic internal detail");
        Assert.Equal(expected, Assert.IsType<EngineQueryResult.Failure>(result).Kind.ToString());
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("""{"timed_out":false,"timed_out":true}""")]
    [InlineData("""{"error":{}}""")]
    public async Task InvalidJsonOrMetadataIsRejected(string json)
        => Assert.Equal(EngineQueryFailure.InvalidResponse, Assert.IsType<EngineQueryResult.Failure>(await Send(HttpStatusCode.OK, json)).Kind);

    [Theory]
    [InlineData("\"failed\":0", "\"failed\":1", "IncompleteSearch")]
    [InlineData("\"successful\":2", "\"successful\":1", "IncompleteSearch")]
    [InlineData("\"failed\":0", "\"failed\":0,\"failures\":[{}]", "IncompleteSearch")]
    [InlineData("\"timed_out\":false", "\"timed_out\":true", "Timeout")]
    [InlineData("\"timed_out\":false", "\"terminated_early\":true,\"timed_out\":false", "IncompleteSearch")]
    [InlineData("\"hits\":[", "\"other\":[", "InvalidResponse")]
    [InlineData("\"total\":2", "\"total\":\"2\"", "InvalidResponse")]
    [InlineData("\"_id\":\"opaque-a\"", "\"_id\":7", "InvalidResponse")]
    public async Task PartialOrIncompatibleResultsAreRejected(string before, string after, string expected)
    {
        var result = await Send(HttpStatusCode.OK, Complete.Replace(before, after));
        Assert.Equal(expected, Assert.IsType<EngineQueryResult.Failure>(result).Kind.ToString());
    }

    [Fact]
    public async Task EmptyHitsAndBoundedWindows()
    {
        Assert.Empty(Assert.IsType<EngineQueryResult.Success>(await Send(HttpStatusCode.OK,
            Complete.Replace("""[{"_id":"opaque-b"},{"_id":"opaque-a"}]""", "[]"))).EngineIds);
        Assert.Equal(EngineQueryFailure.InvalidResponse,
            Assert.IsType<EngineQueryResult.Failure>(await Send(HttpStatusCode.OK, Complete, 1)).Kind);
    }

    [Theory]
    [InlineData("eq", true)]
    [InlineData("gte", false)]
    public async Task PreservesTotalRelation(string relation, bool exact)
    {
        var result = Assert.IsType<EngineQueryResult.Success>(await Send(HttpStatusCode.OK,
            Complete.Replace("\"relation\":\"eq\"", $"\"relation\":\"{relation}\"")));
        Assert.Equal(2, result.Total);
        Assert.Equal(exact, result.TotalIsExact);
    }

    [Fact]
    public async Task MissingOrInvalidTotalIsRejected()
    {
        foreach (var replacement in new[] { "null", "{\"value\":-1,\"relation\":\"eq\"}", "{\"value\":2,\"relation\":\"unknown\"}" })
        {
            string body = Complete.Replace("{\"value\":2,\"relation\":\"eq\"}", replacement);
            Assert.Equal(EngineQueryFailure.InvalidResponse, Assert.IsType<EngineQueryResult.Failure>(await Send(HttpStatusCode.OK, body)).Kind);
        }
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("_all")]
    [InlineData("one,two")]
    [InlineData("a*")]
    [InlineData("a%2fb")]
    [InlineData("a?size=10")]
    [InlineData("remote:logs")]
    [InlineData("https://example.test")]
    public async Task RejectsNonliteralTargetBeforeIo(string target)
    {
        var adapter = new SearchQueryAdapter(new Stub((_, _) => throw new Exception("Unexpected I/O")));
        Assert.Equal(EngineQueryFailure.InvalidTarget,
            Assert.IsType<EngineQueryResult.Failure>(await adapter.SearchAsync(target, Fragment(), 1, default)).Kind);
    }

    [Fact]
    public async Task UnsupportedTranslationAndInvalidSizeStopBeforeIo()
    {
        var adapter = new SearchQueryAdapter(new Stub((_, _) => throw new Exception("Unexpected I/O")));
        var unsupported = new AdvancedTranslation.Unsupported(TranslationLimit.FieldMapping);
        Assert.Equal(EngineQueryFailure.UnsupportedTranslation,
            Assert.IsType<EngineQueryResult.Failure>(await adapter.SearchAsync("fixture", unsupported, 1, default)).Kind);
        foreach (int size in new[] { 0, 1001 })
        {
            Assert.Equal(EngineQueryFailure.RejectedQuery,
                Assert.IsType<EngineQueryResult.Failure>(await adapter.SearchAsync("fixture", Fragment(), size, default)).Kind);
        }
    }

    [Fact]
    public async Task TransportFailuresAndDeadlinesAreDistinct()
    {
        foreach (var (error, kind) in new (Exception, EngineQueryFailure)[]
        {
            (new SearchEngineConnectionException(), EngineQueryFailure.DependencyUnavailable),
            (new TimeoutException(), EngineQueryFailure.Timeout),
            (new OperationCanceledException(), EngineQueryFailure.TransportFailure),
        })
        {
            var adapter = new SearchQueryAdapter(new Stub((_, _) => throw error));
            Assert.Equal(kind, Assert.IsType<EngineQueryResult.Failure>(await adapter.SearchAsync("fixture", Fragment(), 1, default)).Kind);
        }
    }

    [Fact]
    public async Task CallerCancellationSurvivesTransport()
    {
        using var caller = new CancellationTokenSource();
        var adapter = new SearchQueryAdapter(new Stub((_, token) =>
        {
            Assert.Equal(caller.Token, token);
            caller.Cancel();
            token.ThrowIfCancellationRequested();
            throw new Exception("Expected cancellation");
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adapter.SearchAsync("fixture", Fragment(), 1, caller.Token));
    }

    [Fact]
    public async Task SharedResponseSizeLimitIsRespected()
    {
        using var client = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(Complete),
        })))
        { BaseAddress = new Uri("https://fixture.example.test/") };
        using var transport = new SearchEngineTransport(client, Microsoft.Extensions.Options.Options.Create(
            new SearchEngineOptions { MaxResponseBytes = 32 }));
        var result = await new SearchQueryAdapter(transport).SearchAsync("fixture", Fragment(), 2, default);
        Assert.Equal(EngineQueryFailure.TransportFailure, Assert.IsType<EngineQueryResult.Failure>(result).Kind);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailureOpeningContentReturnsDependencyUnavailable(bool httpError)
    {
        var content = new UnreadableContent(httpError ? new HttpRequestException() : new IOException());
        var result = await WithBody(content).SearchAsync("fixture", Fragment(), 1, default);
        Assert.Equal(EngineQueryFailure.DependencyUnavailable, Assert.IsType<EngineQueryResult.Failure>(result).Kind);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => content.ReadAsStreamAsync());
    }

    [Fact]
    public async Task InterruptedBodyReadsAreClassifiedAndDisposed()
    {
        foreach (var (error, expected) in new (Exception, EngineQueryFailure)[]
        {
            (new IOException(), EngineQueryFailure.DependencyUnavailable),
            (new TimeoutException(), EngineQueryFailure.Timeout),
            (new OperationCanceledException(), EngineQueryFailure.TransportFailure),
            (new TaskCanceledException("deadline", new TimeoutException()), EngineQueryFailure.Timeout),
        })
        {
            var stream = new InterruptedStream(_ => error);
            var result = await WithBody(new StreamContent(stream)).SearchAsync("fixture", Fragment(), 1, default);
            Assert.Equal(expected, Assert.IsType<EngineQueryResult.Failure>(result).Kind);
            Assert.False(stream.CanRead);
        }
    }

    [Fact]
    public async Task CallerCancellationDuringBodyReadPropagatesAndDisposesStream()
    {
        using var caller = new CancellationTokenSource();
        var stream = new InterruptedStream(token =>
        {
            Assert.Equal(caller.Token, token);
            caller.Cancel();
            return new OperationCanceledException(token);
        });
        var adapter = WithBody(new StreamContent(stream));
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adapter.SearchAsync("fixture", Fragment(), 1, caller.Token));
        Assert.Equal(caller.Token, error.CancellationToken);
        Assert.False(stream.CanRead);
    }

    private static SearchQueryAdapter WithBody(HttpContent content) => new(new Stub((_, _) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content })));

    private sealed class UnreadableContent(Exception error) : ByteArrayContent([])
    {
        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
            => Task.FromException<Stream>(error);
    }

    private sealed class InterruptedStream(Func<CancellationToken, Exception> fail) : MemoryStream("{"u8.ToArray())
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => Position == 0 ? base.ReadAsync(buffer, cancellationToken) : ValueTask.FromException<int>(fail(cancellationToken));
    }

    private static async Task<EngineQueryResult> Send(HttpStatusCode status, string body, int size = 2)
    {
        var content = new StringContent(body);
        HttpContent? requestContent = null;
        var adapter = new SearchQueryAdapter(new Stub((request, _) =>
        {
            requestContent = request.Content;
            return Task.FromResult(new HttpResponseMessage(status) { Content = content });
        }));
        var result = await adapter.SearchAsync("fixture", Fragment(), size, default);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => content.ReadAsStringAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => requestContent!.ReadAsStringAsync());
        return result;
    }

    private sealed class Stub(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : ISearchEngineTransport
    {
        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
