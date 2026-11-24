using Microsoft.Extensions.Diagnostics.HealthChecks;
using SearchService.Infrastructure.SearchEngine;

namespace SearchService.Infrastructure.SearchIndex;

public sealed class SearchIndexBootstrap(SearchEngineHealthCheck health, ElasticsearchIndexManager manager)
{
    public async Task RunAsync(string index, string? readAlias, string? writeAlias, CancellationToken cancellationToken)
    {
        var identity = await health.CheckHealthAsync(new HealthCheckContext(), cancellationToken);
        if (identity.Status != HealthStatus.Healthy)
        {
            throw new SearchIndexException("Search engine provider identity could not be verified.");
        }

        if (readAlias is null && writeAlias is null)
        {
            await manager.PrepareGenerationAsync(index, cancellationToken);
            return;
        }

        if (readAlias is null || writeAlias is null)
        {
            throw new ArgumentException("Both aliases are required.");
        }

        await manager.InitializeAsync(index, readAlias, writeAlias, cancellationToken);
    }
}
