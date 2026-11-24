using System.Net;
using System.Text.Json;
using SearchService.Api.Tests.Contracts;
using SearchService.Application.Indexing;
using SearchService.Infrastructure.SearchEngine;
using SearchService.Infrastructure.SearchIndex;

namespace SearchService.Api.Tests;

public class IndexingOperationTests
{
    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, IndexingOutcome.RetryableFailure)]
    [InlineData(HttpStatusCode.ServiceUnavailable, IndexingOutcome.RetryableFailure)]
    [InlineData(HttpStatusCode.Unauthorized, IndexingOutcome.TerminalFailure)]
    [InlineData(HttpStatusCode.BadRequest, IndexingOutcome.TerminalFailure)]
    public async Task Engine_failures_have_controlled_outcomes(HttpStatusCode status, IndexingOutcome expected)
    {
        var transport = new TestTransport((_, _) => Task.FromResult(new HttpResponseMessage(status)));
        var repository = new SearchIndexingRepository(transport, "write-alias");
        Assert.Equal(expected, await repository.ApplyAsync(ContractTestData.Example("index-upsert-valid"), CancellationToken.None));
    }

    [Fact]
    public async Task Failure_after_a_missing_document_is_classified_from_the_write_response()
    {
        var transport = new TestTransport((request, _) => Task.FromResult(new HttpResponseMessage(
            request.Method == HttpMethod.Get ? HttpStatusCode.NotFound : HttpStatusCode.ServiceUnavailable)));
        var repository = new SearchIndexingRepository(transport, "write-alias");
        Assert.Equal(IndexingOutcome.RetryableFailure, await repository.ApplyAsync(ContractTestData.Example("index-upsert-valid"), CancellationToken.None));
        Assert.Equal(2, transport.RequestCount);
    }

    [Fact]
    public async Task Invalid_events_never_reach_the_engine()
    {
        var transport = new TestTransport((_, _) => throw new InvalidOperationException("Unexpected engine access"));
        var repository = new SearchIndexingRepository(transport, "write-alias");
        Assert.Equal(IndexingOutcome.Invalid, await repository.ApplyAsync(JsonSerializer.SerializeToElement(new { invalid = true }), CancellationToken.None));
        Assert.Equal(0, transport.RequestCount);
    }

    [Fact]
    public async Task Network_timeout_is_retryable_and_cancellation_propagates()
    {
        var timeout = new SearchIndexingRepository(new TestTransport((_, _) => throw new TimeoutException()), "write-alias");
        Assert.Equal(IndexingOutcome.RetryableFailure, await timeout.ApplyAsync(ContractTestData.Example("index-delete-valid"), CancellationToken.None));
        var canceled = new SearchIndexingRepository(new TestTransport((_, token) => throw new OperationCanceledException(token)), "write-alias");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled.ApplyAsync(ContractTestData.Example("index-delete-valid"), cancellation.Token));
    }

    private sealed class TestTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : ISearchEngineTransport
    {
        public int RequestCount { get; private set; }
        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return send(request, cancellationToken);
        }
    }
}
