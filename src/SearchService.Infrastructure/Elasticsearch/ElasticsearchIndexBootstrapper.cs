using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SearchService.Application.Queries;
using SearchService.Domain;

namespace SearchService.Infrastructure.Elasticsearch;

public sealed class ElasticsearchIndexBootstrapper(
    HttpClient client,
    ElasticsearchOptions options,
    ITextEmbeddingProvider embeddingProvider)
{
    private static readonly JsonSerializerOptions s_serializerOptions = new(JsonSerializerDefaults.Web);

    public async Task RecreateIndexAsync(IEnumerable<SearchProjection> projections, CancellationToken cancellationToken)
    {
        using var deleteResponse = await client.DeleteAsync(options.IndexName, cancellationToken);
        if (deleteResponse.StatusCode != HttpStatusCode.NotFound)
        {
            deleteResponse.EnsureSuccessStatusCode();
        }

        using var createResponse = await client.PutAsJsonAsync(
            options.IndexName,
            ElasticsearchIndexDefinition.Create(),
            cancellationToken);
        createResponse.EnsureSuccessStatusCode();

        var projectionList = projections.ToArray();
        var embeddings = await embeddingProvider.EmbedAsync(
            projectionList.Select(projection => $"{projection.Title}\n{projection.Content}").ToArray(),
            cancellationToken);
        var bulkPayload = BuildBulkPayload(projectionList, embeddings);
        using var bulkContent = new StringContent(bulkPayload, Encoding.UTF8, "application/x-ndjson");
        // wait_for makes the documents searchable before the seed command returns.
        using var bulkResponse = await client.PostAsync($"{options.IndexName}/_bulk?refresh=wait_for", bulkContent, cancellationToken);
        bulkResponse.EnsureSuccessStatusCode();

        using var bulkBody = JsonDocument.Parse(await bulkResponse.Content.ReadAsStreamAsync(cancellationToken));
        if (bulkBody.RootElement.TryGetProperty("errors", out var errors) && errors.GetBoolean())
        {
            throw new InvalidOperationException("Elasticsearch rejected one or more fixture documents.");
        }
    }

    private static string BuildBulkPayload(
        IReadOnlyList<SearchProjection> projections,
        IReadOnlyList<IReadOnlyList<float>> embeddings)
    {
        if (projections.Count != embeddings.Count)
        {
            throw new InvalidOperationException("The embedding provider did not return one vector per projection.");
        }

        var builder = new StringBuilder();

        for (var index = 0; index < projections.Count; index++)
        {
            var projection = projections[index];
            builder.AppendLine(JsonSerializer.Serialize(new
            {
                index = new
                {
                    _id = projection.DocumentId,
                },
            }, s_serializerOptions));
            builder.AppendLine(JsonSerializer.Serialize(CreateDocument(projection, embeddings[index]), s_serializerOptions));
        }

        return builder.ToString();
    }

    private static JsonObject CreateDocument(SearchProjection projection, IReadOnlyList<float> embedding) => new()
    {
        ["documentId"] = projection.DocumentId,
        ["title"] = projection.Title,
        ["content"] = projection.Content,
        ["tags"] = new JsonArray(projection.Tags.Select(tag => JsonValue.Create(tag)).ToArray()),
        ["correspondent"] = projection.Correspondent,
        ["documentType"] = projection.DocumentType,
        ["createdAt"] = projection.CreatedAt,
        ["titleSuggest"] = new JsonObject
        {
            ["input"] = new JsonArray(projection.Title),
        },
        ["tagSuggest"] = new JsonObject
        {
            ["input"] = new JsonArray(projection.Tags.Select(tag => JsonValue.Create(tag)).ToArray()),
        },
        ["correspondentSuggest"] = new JsonObject
        {
            ["input"] = new JsonArray(projection.Correspondent),
        },
        ["embedding"] = new JsonArray(embedding.Select(value => JsonValue.Create(value)).ToArray()),
    };
}
