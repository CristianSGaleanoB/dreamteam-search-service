using System.Net.Http.Json;
using System.Text.Json;

namespace SearchService.Infrastructure.SearchEngine.Queries;

internal sealed class SearchSnapshot(ISearchEngineTransport transport, SearchProvider provider, Guid? correlationId = null,
    int lifetimeSeconds = SearchSnapshot.LifetimeSeconds)
{
    internal const int LifetimeSeconds = 120;
    private bool OpenSearch => provider == SearchProvider.OpenSearch;

    internal static string KeepAlive(int seconds) => $"{seconds}s";

    internal static bool IsLiteralId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id != "_all" && id.IndexOfAny(['*', '?', ',']) < 0;

    internal async Task<string> OpenAsync(string alias, CancellationToken cancellation)
    {
        var path = OpenSearch ? "_search/point_in_time?allow_partial_pit_creation=false" : "_pit?allow_partial_search_results=false";
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Uri.EscapeDataString(alias)}/{path}&keep_alive={KeepAlive(lifetimeSeconds)}");
        AddCorrelationId(request);
        using var response = await transport.SendAsync(request, cancellation);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellation));
        var root = doc.RootElement;
        var id = root.GetProperty(OpenSearch ? "pit_id" : "id").GetString();
        if (!IsLiteralId(id)) { throw new JsonException(); }
        try
        {
            if (root.TryGetProperty("_shards", out var shards)
                && (shards.GetProperty("failed").GetInt32() != 0 || shards.GetProperty("total").GetInt32() <= 0
                    || shards.GetProperty("total").GetInt32() != shards.GetProperty("successful").GetInt32()))
            {
                throw new JsonException();
            }
            return id!;
        }
        catch
        {
            await CloseAsync(id!);
            throw;
        }
    }

    internal async Task CloseAsync(string id)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        using var request = new HttpRequestMessage(HttpMethod.Delete, OpenSearch ? "_search/point_in_time" : "_pit")
        {
            Content = OpenSearch ? JsonContent.Create(new { pit_id = new[] { id } }) : JsonContent.Create(new { id }),
        };
        AddCorrelationId(request);
        try
        {
            using var response = await transport.SendAsync(request, timeout.Token);
        }
        catch (Exception error) when (error is OperationCanceledException or HttpRequestException or IOException
            or TimeoutException or SearchEngineConnectionException or InvalidOperationException)
        {
            // The bounded engine lease also releases an abandoned or unreachable snapshot.
        }
    }

    private void AddCorrelationId(HttpRequestMessage request)
    {
        if (correlationId is { } id)
        {
            request.Headers.TryAddWithoutValidation("X-Correlation-Id", id.ToString("D"));
        }
    }
}
