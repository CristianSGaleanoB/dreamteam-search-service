using SearchService.Infrastructure.Reconstruction;
using SearchService.Infrastructure.SearchEngine;
using SearchService.Infrastructure.SearchIndex;

namespace SearchService.Api.Tests;

public sealed class ReconstructionActivationTests
{
    [Theory]
    [InlineData(false, "http://127.0.0.1:19200/", true, true, true, true)]
    [InlineData(true, "http://search.internal:9200/", true, true, true, true)]
    [InlineData(true, "http://127.0.0.1:19200/", false, true, true, true)]
    [InlineData(true, "http://127.0.0.1:19200/", true, false, true, true)]
    [InlineData(true, "http://127.0.0.1:19200/", true, true, false, true)]
    [InlineData(true, "http://127.0.0.1:19200/", true, true, true, false)]
    public async Task Fixture_activation_fails_closed_without_development_loopback_and_all_confirmations(
        bool development,
        string endpoint,
        bool fixtureOnly,
        bool writersStopped,
        bool publicationDrained,
        bool integrityReviewed)
    {
        var activation = new ReconstructionActivation(
            new UnusedTransport(),
            new ElasticsearchIndexManager(new UnusedTransport()),
            new UnusedActivationState(),
            "Elasticsearch",
            endpoint,
            "paperless-search-read",
            "paperless-search-write",
            development);

        await Assert.ThrowsAsync<InvalidOperationException>(() => activation.ActivateFixtureAsync(
            Guid.NewGuid(),
            "unused.ndjson",
            new string('a', 64),
            new FixtureActivationConfirmations(fixtureOnly, writersStopped, publicationDrained, integrityReviewed),
            CancellationToken.None));
    }

    [Fact]
    public async Task Recovery_requires_original_activation_process_stop_confirmation()
    {
        var activation = new ReconstructionActivation(
            new UnusedTransport(),
            new ElasticsearchIndexManager(new UnusedTransport()),
            new UnusedActivationState(),
            "Elasticsearch",
            "http://127.0.0.1:19200/",
            "paperless-search-read",
            "paperless-search-write",
            true);

        await Assert.ThrowsAsync<InvalidOperationException>(() => activation.RecoverFixtureAsync(
            Guid.NewGuid(),
            new FixtureActivationConfirmations(true, true, true, true),
            false,
            CancellationToken.None));
    }

    private sealed class UnusedTransport : ISearchEngineTransport
    {
        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The fixture gate should run before engine access.");
    }

    private sealed class UnusedActivationState : IActivationState
    {
        public Task<string?> RebuildStatusAsync(Guid run, CancellationToken ct) => throw new InvalidOperationException();
        public Task<string?> ActivationStatusAsync(Guid run, CancellationToken ct) => throw new InvalidOperationException();
        public Task<bool> IsActivationOwnerAsync(Guid run, CancellationToken ct) => throw new InvalidOperationException();
        public Task BeginActivationAsync(ActivationRun run, CancellationToken ct) => throw new InvalidOperationException();
        public Task SaveActivationAsync(ActivationRun run, bool release, CancellationToken ct) => throw new InvalidOperationException();
        public Task EnsureActivationOwnerAsync(Guid run, CancellationToken ct) => throw new InvalidOperationException();
        public Task ClaimActivationRecoveryAsync(Guid run, CancellationToken ct) => throw new InvalidOperationException();
    }
}
