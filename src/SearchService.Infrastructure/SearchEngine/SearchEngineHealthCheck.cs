using System.Text.Json;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace SearchService.Infrastructure.SearchEngine;

public sealed class SearchEngineHealthCheck(ISearchEngineTransport transport, IOptions<SearchEngineOptions> options) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "");
            using var response = await transport.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return HealthCheckResult.Unhealthy("Search engine is unavailable.");
            }

            var provider = SearchEngineOptionsValidator.ParseProvider(options.Value.Provider);
            var matches = provider == SearchProvider.Elasticsearch
                ? response.Headers.TryGetValues("X-Elastic-Product", out var values) && values.Contains("Elasticsearch", StringComparer.Ordinal)
                : await IsOpenSearchAsync(response, cancellationToken);
            return matches ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("Search engine provider does not match the configuration.");
        }
        catch (Exception error) when (error is SearchEngineConnectionException or TimeoutException or InvalidOperationException or JsonException)
        {
            return HealthCheckResult.Unhealthy("Search engine is unavailable.");
        }
    }

    private static async Task<bool> IsOpenSearchAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        return document.RootElement.TryGetProperty("version", out var version)
            && version.TryGetProperty("distribution", out var distribution)
            && distribution.GetString() == "opensearch";
    }
}
