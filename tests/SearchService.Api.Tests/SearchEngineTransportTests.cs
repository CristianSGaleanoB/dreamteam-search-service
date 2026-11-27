using System.Net;
using System.Text;
using Microsoft.Extensions.Options;
using SearchService.Infrastructure.SearchEngine;

namespace SearchService.Api.Tests;

public class SearchEngineTransportTests
{
    [Fact]
    public async Task Successful_response_is_available_to_the_caller()
    {
        using var transport = Create((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"status\":\"ok\"}", Encoding.UTF8, "application/json"),
        }));
        using var request = new HttpRequestMessage(HttpMethod.Get, "/_cluster/health");
        using var response = await transport.SendAsync(request, CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("{\"status\":\"ok\"}", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Error_status_is_preserved_but_engine_diagnostics_are_not_exposed()
    {
        using var transport = Create((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("secret engine diagnostics"),
        }));
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        using var response = await transport.SendAsync(request, CancellationToken.None);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Requests_cannot_send_credentials_to_another_origin()
    {
        var called = false;
        using var transport = Create((_, _) => { called = true; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)); });
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://other.example.test/");

        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.SendAsync(request, CancellationToken.None));
        Assert.False(called);
    }

    [Fact]
    public async Task Oversized_responses_are_rejected()
    {
        using var transport = Create((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(new string('x', 33)),
        }), maxResponseBytes: 32);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");

        await Assert.ThrowsAsync<SearchEngineResponseLimitException>(() => transport.SendAsync(request, CancellationToken.None));
    }

    [Fact]
    public async Task Caller_cancellation_is_propagated()
    {
        using var transport = Create(async (_, token) => { await Task.Delay(Timeout.InfiniteTimeSpan, token); return new HttpResponseMessage(); });
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transport.SendAsync(request, cancellation.Token));
    }

    [Fact]
    public async Task Request_deadline_is_reported_as_a_timeout()
    {
        using var transport = Create(async (_, token) => { await Task.Delay(Timeout.InfiniteTimeSpan, token); return new HttpResponseMessage(); }, timeoutSeconds: 1);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");

        await Assert.ThrowsAsync<TimeoutException>(() => transport.SendAsync(request, CancellationToken.None));
    }

    [Fact]
    public async Task Connection_errors_do_not_expose_engine_diagnostics()
    {
        using var transport = Create((_, _) => throw new HttpRequestException("credential-or-document-secret"));
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");

        var error = await Assert.ThrowsAsync<SearchEngineConnectionException>(() => transport.SendAsync(request, CancellationToken.None));
        Assert.DoesNotContain("credential-or-document-secret", error.ToString());
    }

    [Fact]
    public async Task Interrupted_response_does_not_expose_engine_diagnostics()
    {
        using var transport = Create((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new InterruptedStream()),
        }));
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");

        var error = await Assert.ThrowsAsync<SearchEngineConnectionException>(() => transport.SendAsync(request, CancellationToken.None));
        Assert.DoesNotContain("credential-or-document-secret", error.ToString());
    }

    private sealed class InterruptedStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException<int>(new IOException("credential-or-document-secret"));
    }

    private static SearchEngineTransport Create(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler, int maxResponseBytes = 1024, int timeoutSeconds = 5)
    {
        var client = new HttpClient(new TestHandler(handler)) { BaseAddress = new Uri("http://localhost:9200/") };
        return new SearchEngineTransport(client, Options.Create(new SearchEngineOptions { TimeoutSeconds = timeoutSeconds, MaxResponseBytes = maxResponseBytes }));
    }

    private sealed class TestHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => handler(request, cancellationToken);
    }
}
