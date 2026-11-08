using System.Net.Http.Json;
using System.Text.Json;
using SearchService.Application.Queries;

namespace SearchService.Infrastructure.Elasticsearch;

public sealed class OllamaEmbeddingProvider(HttpClient client, OllamaOptions options) : ITextEmbeddingProvider
{
    public async Task<IReadOnlyList<IReadOnlyList<float>>> EmbedAsync(
        IReadOnlyList<string> inputs,
        CancellationToken cancellationToken)
    {
        var request = new OllamaEmbedRequest(options.Model, inputs);
        IReadOnlyList<float>[] embeddings;

        try
        {
            using var response = await client.PostAsJsonAsync("api/embed", request, cancellationToken);
            response.EnsureSuccessStatusCode();

            using var body = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
            embeddings = body.RootElement
                .GetProperty("embeddings")
                .EnumerateArray()
                .Select(vector => (IReadOnlyList<float>)vector.EnumerateArray().Select(value => value.GetSingle()).ToArray())
                .ToArray();
        }
        catch (HttpRequestException exception)
        {
            throw new EmbeddingProviderUnavailableException(
                $"The embedding provider at {client.BaseAddress} is unavailable or rejected the model '{options.Model}'.",
                exception);
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new EmbeddingProviderUnavailableException("The embedding provider timed out.", exception);
        }

        if (embeddings.Length != inputs.Count || embeddings.Any(vector => vector.Count != ElasticsearchIndexDefinition.EmbeddingDimensions))
        {
            throw new InvalidOperationException("The embedding provider returned an unexpected vector count or dimension.");
        }

        return embeddings;
    }

    private sealed record OllamaEmbedRequest(string Model, IReadOnlyList<string> Input);
}
