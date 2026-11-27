using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SearchService.Api.Tests.Contracts;
using SearchService.Application.Indexing;
using SearchService.Infrastructure.Messaging;

namespace SearchService.Api.Tests;

public class IndexingConsumerTests
{
    [Theory]
    [InlineData(IndexingOutcome.Applied, true)]
    [InlineData(IndexingOutcome.Duplicate, true)]
    [InlineData(IndexingOutcome.Stale, true)]
    [InlineData(IndexingOutcome.RetryableFailure, false)]
    [InlineData(IndexingOutcome.Invalid, false)]
    [InlineData(IndexingOutcome.Conflict, false)]
    [InlineData(IndexingOutcome.TerminalFailure, false)]
    [InlineData(IndexingOutcome.IncompatibleDestination, false)]
    public async Task Only_successful_outcomes_are_acknowledged(IndexingOutcome outcome, bool ack)
    {
        var stream = new FakeStream();
        var operation = new FakeOperation { Outcome = outcome };
        var consumer = Create(stream, operation);
        var payload = ContractTestData.Example("index-upsert-valid").GetRawText();
        await consumer.ProcessAsync(new("1-0", payload, true), CancellationToken.None);
        var terminal = outcome is IndexingOutcome.Invalid or IndexingOutcome.Conflict or IndexingOutcome.TerminalFailure;
        Assert.Equal(ack || terminal, stream.Acknowledged);
        Assert.Equal(terminal, stream.Terminal is not null);
        if (!ack && !terminal)
        {
            Assert.Equal(outcome == IndexingOutcome.IncompatibleDestination ? 0 : 1, stream.State!.Attempts);
            Assert.True(stream.State.NextEligible > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        Assert.Equal(payload, operation.Received);
    }

    [Theory]
    [InlineData("index-upsert-valid")]
    [InlineData("index-delete-valid")]
    public async Task Canonical_events_preserve_the_original_envelope(string example)
    {
        var op = new FakeOperation();
        var payload = ContractTestData.Example(example).GetRawText();
        await Create(new FakeStream(), op).ProcessAsync(new("2-0", payload, false), CancellationToken.None);
        Assert.Equal(payload, op.Received);
        using var parsed = JsonDocument.Parse(op.Received!);
        Assert.True(IndexingValidation.TryValidate(parsed.RootElement, out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{invalid")]
    public async Task Missing_or_malformed_payload_is_quarantined_before_ack(string? payload)
    {
        var stream = new FakeStream(); var op = new FakeOperation();
        await Create(stream, op).ProcessAsync(new("3-0", payload, false), CancellationToken.None);
        Assert.True(stream.Acknowledged); Assert.Equal("MalformedEnvelope", stream.Terminal!.Reason); Assert.Null(op.Received);
    }

    [Fact]
    public async Task Ack_failure_leaves_delivery_for_redelivery()
    {
        var stream = new FakeStream { FailAck = true }; var op = new FakeOperation();
        var consumer = Create(stream, op); var payload = ContractTestData.Example("index-delete-valid").GetRawText();
        await Assert.ThrowsAsync<InvalidOperationException>(() => consumer.ProcessAsync(new("4-0", payload, false), CancellationToken.None));
        Assert.False(stream.Acknowledged);
        stream.State = stream.State! with { NextEligible = 0 };
        stream.FailAck = false; op.Outcome = IndexingOutcome.Duplicate;
        await consumer.ProcessAsync(new("4-0", payload, true), CancellationToken.None);
        Assert.True(stream.Acknowledged); Assert.Equal(payload, op.Received);
    }

    [Fact]
    public async Task Cancelled_processing_is_not_acknowledged()
    {
        var stream = new FakeStream(); var op = new FakeOperation { Cancel = true };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Create(stream, op).ProcessAsync(new("5-0", "{}", false), CancellationToken.None));
        Assert.False(stream.Acknowledged);
    }

    [Fact]
    public async Task Persisted_deadline_and_exhausted_reservation_survive_worker_replacement()
    {
        var stream = new FakeStream();
        var operation = new FakeOperation { Outcome = IndexingOutcome.RetryableFailure };
        var delivery = new IndexingDelivery("1-0", "{}", true);
        await Create(stream, operation).ProcessAsync(delivery, default);
        var saved = stream.State!;
        var replacement = new FakeOperation();
        await Create(stream, replacement).ProcessAsync(delivery, default);
        Assert.Equal(saved, stream.State);
        Assert.Null(replacement.Received);
        stream.State = new(5, 0, "InFlight");
        await Create(stream, replacement).ProcessAsync(delivery, default);
        Assert.Equal("AttemptLimitAfterInterruption", stream.Terminal!.Reason);
        Assert.Null(replacement.Received);
    }

    [Fact]
    public async Task Terminal_storage_and_ack_can_fail_independently()
    {
        var stream = new FakeStream { FailRecord = true };
        var delivery = new IndexingDelivery("1-0", null, true);
        var worker = Create(stream, new FakeOperation());
        await Assert.ThrowsAsync<IOException>(() => worker.ProcessAsync(delivery, default));
        Assert.False(stream.Acknowledged);
        stream.FailRecord = false;
        stream.FailAck = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.ProcessAsync(delivery, default));
        var saved = stream.Terminal;
        stream.FailAck = false;
        await worker.ProcessAsync(delivery, default);
        Assert.Same(saved, stream.Terminal);
        Assert.True(stream.Acknowledged);
    }

    [Fact]
    public async Task Final_retryable_outcome_records_safe_metadata_and_acks()
    {
        var stream = new FakeStream { State = new(4, 0, "RetryableFailure") };
        var original = ContractTestData.Example("index-delete-valid");
        var worker = Create(stream, new FakeOperation { Outcome = IndexingOutcome.RetryableFailure });
        await worker.ProcessAsync(new("17-0", original.GetRawText(), true), default);
        Assert.True(stream.Acknowledged);
        var terminal = Assert.IsType<DeadLetter>(stream.Terminal);
        Assert.Equal("RetryExhausted", terminal.Reason);
        Assert.Equal(5, terminal.Attempts);
        Assert.Equal(original.GetProperty("eventId").GetGuid(), terminal.EventId);
        Assert.Equal(original.GetProperty("revision").GetInt64(), terminal.Revision);
        Assert.DoesNotContain(original.GetRawText(), JsonSerializer.Serialize(terminal));
    }

    [Fact]
    public void Retry_delays_double_up_to_the_configured_cap()
    {
        var options = new IndexingConsumerOptions();
        Assert.Equal(new[] { 5000, 10000, 20000, 40000, 60000, 60000 },
            Enumerable.Range(1, 6).Select(options.DelayForAttempt));
    }

    [Fact]
    public void Configuration_is_opt_in_and_secure()
    {
        var development = new IndexingConsumerOptionsValidator(new EnvironmentStub { EnvironmentName = "Development" });
        var production = new IndexingConsumerOptionsValidator(new EnvironmentStub { EnvironmentName = "Production" });
        Assert.True(production.Validate(null, new()).Succeeded);
        Assert.True(production.Validate(null, new() { Enabled = true }).Failed);
        var local = new IndexingConsumerOptions { Enabled = true, Host = "127.0.0.1", Consumer = "test", Tls = false, AllowInsecureLocal = true };
        Assert.True(development.Validate(null, local).Succeeded);
        Assert.True(production.Validate(null, local).Failed);
        local.Tls = true; local.Username = "user"; local.Password = "secret"; local.TlsHost = "broker";
        Assert.True(production.Validate(null, local).Succeeded);
        local.MaximumAttempts = 0;
        Assert.True(production.Validate(null, local).Failed);
        local.MaximumAttempts = 5;
        local.BatchSize = 0;
        Assert.True(production.Validate(null, local).Failed);
    }

    private static IndexingConsumer Create(FakeStream stream, FakeOperation operation)
    {
        var provider = new ServiceCollection().AddSingleton<IIndexingOperation>(operation).BuildServiceProvider();
        return new(stream, provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(new IndexingConsumerOptions()), NullLogger<IndexingConsumer>.Instance);
    }
    private sealed class FakeOperation : IIndexingOperation
    {
        public IndexingOutcome Outcome { get; set; } = IndexingOutcome.Applied;
        public string? Received { get; private set; }
        public bool Cancel { get; set; }
        public Task<IndexingOutcome> ApplyAsync(JsonElement envelope, CancellationToken cancellationToken)
        {
            if (Cancel)
            {
                throw new OperationCanceledException();
            }
            Received = envelope.GetRawText(); return Task.FromResult(Outcome);
        }
    }
    private sealed class FakeStream : IIndexingStream
    {
        public bool Acknowledged { get; private set; }
        public AttemptState? State { get; set; }
        public DeadLetter? Terminal { get; set; }
        public bool FailRecord { get; set; }
        public Task<AttemptState?> ReadAttemptAsync(string id, CancellationToken ct) => Task.FromResult(State);
        public Task SaveAttemptAsync(string id, AttemptState state, CancellationToken ct)
        {
            State = state;
            return Task.CompletedTask;
        }
        public Task<bool> IsTerminalAsync(string id, CancellationToken ct) => Task.FromResult(Terminal is not null);
        public Task RecordTerminalAsync(DeadLetter record, CancellationToken ct)
        {
            if (FailRecord) { throw new IOException(); }
            Terminal ??= record;
            return Task.CompletedTask;
        }
        public bool FailAck { get; set; }
        public Task EnsureGroupAsync(CancellationToken cancellation) => Task.CompletedTask;
        public Task<IReadOnlyList<IndexingDelivery>> ReadAsync(CancellationToken cancellation) => Task.FromResult<IReadOnlyList<IndexingDelivery>>([]);
        public Task AcknowledgeAsync(string id, CancellationToken cancellation)
        {
            if (FailAck)
            {
                throw new InvalidOperationException();
            }
            Acknowledged = true;
            return Task.CompletedTask;
        }
    }
    private sealed class EnvironmentStub : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "";
        public string ApplicationName { get; set; } = "";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}
