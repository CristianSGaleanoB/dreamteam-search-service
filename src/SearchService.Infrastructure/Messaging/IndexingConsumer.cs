using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SearchService.Application.Indexing;

namespace SearchService.Infrastructure.Messaging;

public sealed class IndexingConsumer(IIndexingStream stream, IServiceScopeFactory scopes, IOptions<IndexingConsumerOptions> settings, ILogger<IndexingConsumer> logger) : BackgroundService
{
    public async Task ProcessAsync(IndexingDelivery delivery, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var id = delivery.Id;
        if (await stream.IsTerminalAsync(id, cancellation))
        {
            await ConfirmAsync(id, cancellation);
            return;
        }
        var previous = await stream.ReadAttemptAsync(id, cancellation);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (previous?.NextEligible > now)
        {
            return;
        }
        var attempts = previous?.Attempts ?? 0;
        Guid? eventId = null;
        long? revision = null;
        async Task Terminal(string reason)
        {
            await stream.RecordTerminalAsync(new(settings.Value.Stream, id, reason, attempts,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), eventId, revision), cancellation);
            logger.LogWarning("Indexing delivery {DeliveryId} quarantined: {Reason} after {Attempts} attempts", id, reason, attempts);
            await ConfirmAsync(id, cancellation);
        }

        JsonDocument document;
        try { document = JsonDocument.Parse(delivery.Payload ?? ""); }
        catch (JsonException)
        {
            await Terminal("MalformedEnvelope");
            return;
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("eventId", out var e) && e.ValueKind == JsonValueKind.String && e.TryGetGuid(out var guid))
                {
                    eventId = guid;
                }
                if (root.TryGetProperty("revision", out var r) && r.ValueKind == JsonValueKind.Number && r.TryGetInt64(out var number))
                {
                    revision = number;
                }
            }
            if (attempts >= settings.Value.MaximumAttempts)
            {
                await Terminal("AttemptLimitAfterInterruption");
                return;
            }
            using var scope = scopes.CreateScope();
            var operation = scope.ServiceProvider.GetRequiredService<IIndexingOperation>();
            attempts++;
            var delay = settings.Value.DelayForAttempt(attempts);
            await stream.SaveAttemptAsync(id, new(attempts, now + delay, "InFlight"), cancellation);
            var outcome = await operation.ApplyAsync(root, cancellation);
            cancellation.ThrowIfCancellationRequested();
            switch (outcome)
            {
                case IndexingOutcome.Applied:
                case IndexingOutcome.Duplicate:
                case IndexingOutcome.Stale:
                    await ConfirmAsync(id, cancellation);
                    logger.LogInformation("Indexing delivery {DeliveryId} acknowledged with {Outcome}", id, outcome);
                    return;
                case IndexingOutcome.IncompatibleDestination:
                    attempts--;
                    delay = settings.Value.MaximumDelayMilliseconds;
                    _blockedUntil = DateTimeOffset.UtcNow.AddMilliseconds(delay);
                    break;
                case IndexingOutcome.RetryableFailure when attempts < settings.Value.MaximumAttempts:
                    break;
                default:
                    await Terminal(outcome == IndexingOutcome.RetryableFailure ? "RetryExhausted" : outcome.ToString());
                    return;
            }
            var deadline = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + delay;
            await stream.SaveAttemptAsync(id, new(attempts, deadline, outcome.ToString()), cancellation);
            logger.LogWarning("Delivery {DeliveryId} pending with {Outcome}, attempts {Attempts}, eligible at {Deadline}",
                id, outcome, attempts, deadline);
        }
    }

    private async Task ConfirmAsync(string id, CancellationToken cancellation)
    {
        try { await stream.AcknowledgeAsync(id, cancellation); }
        catch (Exception) when (!cancellation.IsCancellationRequested)
        {
            logger.LogWarning("Indexing acknowledgement unconfirmed for delivery {DeliveryId}", id);
            throw;
        }
    }

    private DateTimeOffset _blockedUntil;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Indexing consumer starting");
        bool initialized = false;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (!initialized)
                    {
                        await stream.EnsureGroupAsync(stoppingToken);
                        initialized = true;
                    }
                    var pause = _blockedUntil - DateTimeOffset.UtcNow;
                    if (pause > TimeSpan.Zero)
                    {
                        await Task.Delay(pause, stoppingToken);
                    }
                    var deliveries = await stream.ReadAsync(stoppingToken);
                    foreach (var delivery in deliveries)
                    {
                        await ProcessAsync(delivery, stoppingToken);
                        if (_blockedUntil > DateTimeOffset.UtcNow)
                        {
                            break;
                        }
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception) { initialized = false; logger.LogWarning("Indexing consumer transport or processing failure; deliveries remain pending"); }
                await Task.Delay(settings.Value.PollMilliseconds, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { logger.LogInformation("Indexing consumer stopped"); }
    }
}
