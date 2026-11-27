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
        if (delivery.Recovered) logger.LogInformation("Recovered indexing delivery {DeliveryId}", delivery.Id);
        if (delivery.Payload is null) { logger.LogWarning("Indexing delivery {DeliveryId} has invalid payload fields or size", delivery.Id); return; }
        try
        {
            using var document = JsonDocument.Parse(delivery.Payload);
            using var scope = scopes.CreateScope();
            var operation = scope.ServiceProvider.GetRequiredService<IIndexingOperation>();
            var outcome = await operation.ApplyAsync(document.RootElement, cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (outcome is IndexingOutcome.Applied or IndexingOutcome.Duplicate or IndexingOutcome.Stale)
            {
                try { await stream.AcknowledgeAsync(delivery.Id, cancellation); }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
                catch (Exception) { logger.LogWarning("Indexing acknowledgement unconfirmed for {DeliveryId}", delivery.Id); return; }
                logger.LogInformation("Indexing delivery {DeliveryId} completed with {Outcome}", delivery.Id, outcome);
            }
            else logger.LogWarning("Indexing delivery {DeliveryId} remains pending with {Outcome}", delivery.Id, outcome);
        }
        catch (JsonException) { logger.LogWarning("Indexing delivery {DeliveryId} has malformed JSON", delivery.Id); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Indexing consumer starting");
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await stream.EnsureGroupAsync(stoppingToken);
                    var deliveries = await stream.ReadAsync(stoppingToken);
                    foreach (var delivery in deliveries) await ProcessAsync(delivery, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception) { logger.LogWarning("Indexing consumer transport or processing failure; deliveries remain pending"); }
                await Task.Delay(settings.Value.PollMilliseconds, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { logger.LogInformation("Indexing consumer stopped"); }
    }
}
