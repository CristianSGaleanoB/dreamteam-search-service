using System.Text.Json;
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

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Authoritative_activation_fails_closed_without_both_confirmations(
        bool publicationPaused,
        bool integrityReviewed)
    {
        var activation = Activation(new UnusedActivationState(), "https://search.internal:9200/", development: false);

        await Assert.ThrowsAsync<InvalidOperationException>(() => activation.ActivateAsync(
            Guid.NewGuid(),
            "unused.ndjson",
            new string('a', 64),
            new AuthoritativeActivationConfirmations(publicationPaused, integrityReviewed),
            CancellationToken.None));
    }

    [Theory]
    [InlineData("Fixture", true, "Paperless")]
    [InlineData("Paperless", false, "Fixture")]
    public async Task Each_mode_only_activates_reconstructions_of_its_own_source(
        string storedSource,
        bool authoritative,
        string requiredSource)
    {
        var id = Guid.NewGuid();
        const string Endpoint = "http://127.0.0.1:19200/";
        var target = $"paperless-rebuild-{id:N}";
        var rebuild = new RebuildRun(id.ToString("N"), Guid.NewGuid().ToString("D"), new string('a', 64), "Elasticsearch",
            Reconstruction.CreateEnvironmentId(Endpoint), target, "paperless-search-read", "paperless-search-write",
            target + "-read", target + "-write", 0, 0, "Validated", "Passed", "cluster", "original", "uuid-1", "uuid-2",
            true, storedSource);
        IActivationApproval approval = authoritative
            ? new AuthoritativeActivationConfirmations(true, true)
            : new FixtureActivationConfirmations(true, true, true, true);
        var activation = Activation(new StoredRebuildState(JsonSerializer.Serialize(rebuild)), Endpoint, development: true);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => activation.ActivateAsync(
            id, "unused.ndjson", rebuild.Digest, approval, CancellationToken.None));

        Assert.Contains($"{requiredSource} reconstruction", error.Message);
    }

    [Fact]
    public void Command_line_requires_every_confirmation_of_the_selected_mode()
    {
        var authoritative = ActivationApproval.Parse(
            ["--mode", "authoritative", "--confirm-publication-paused", "--confirm-integrity-reviewed"]);
        var fixture = ActivationApproval.Parse(["--mode", "fixture", "--confirm-fixture-only",
            "--confirm-writers-stopped", "--confirm-publication-drained", "--confirm-integrity-reviewed"]);

        Assert.Equal(new AuthoritativeActivationConfirmations(true, true), authoritative);
        Assert.Equal(new FixtureActivationConfirmations(true, true, true, true), fixture);
        Assert.Throws<ArgumentException>(() => ActivationApproval.Parse(["--mode", "authoritative", "--confirm-integrity-reviewed"]));
        Assert.Throws<ArgumentException>(() => ActivationApproval.Parse(["--mode", "fixture", "--confirm-integrity-reviewed"]));
    }

    private static ReconstructionActivation Activation(IActivationState state, string endpoint, bool development) =>
        new(
            new UnusedTransport(),
            new ElasticsearchIndexManager(new UnusedTransport()),
            state,
            "Elasticsearch",
            endpoint,
            "paperless-search-read",
            "paperless-search-write",
            development);

    private sealed class StoredRebuildState(string rebuild) : UnusedActivationState
    {
        public override Task<string?> RebuildStatusAsync(Guid run, CancellationToken ct) => Task.FromResult<string?>(rebuild);
    }

    private sealed class UnusedTransport : ISearchEngineTransport
    {
        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The fixture gate should run before engine access.");
    }

    private class UnusedActivationState : IActivationState
    {
        public virtual Task<string?> RebuildStatusAsync(Guid run, CancellationToken ct) => throw new InvalidOperationException();
        public Task<string?> ActivationStatusAsync(Guid run, CancellationToken ct) => throw new InvalidOperationException();
        public Task<bool> IsActivationOwnerAsync(Guid run, CancellationToken ct) => throw new InvalidOperationException();
        public Task BeginActivationAsync(ActivationRun run, CancellationToken ct) => throw new InvalidOperationException();
        public Task SaveActivationAsync(ActivationRun run, bool release, CancellationToken ct) => throw new InvalidOperationException();
        public Task EnsureActivationOwnerAsync(Guid run, CancellationToken ct) => throw new InvalidOperationException();
        public Task ClaimActivationRecoveryAsync(Guid run, CancellationToken ct) => throw new InvalidOperationException();
    }
}
