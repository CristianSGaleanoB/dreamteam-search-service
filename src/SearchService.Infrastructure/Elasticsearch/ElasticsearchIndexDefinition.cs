using System.Text.Json.Nodes;

namespace SearchService.Infrastructure.Elasticsearch;

public static class ElasticsearchIndexDefinition
{
    public const int EmbeddingDimensions = 384;

    public static JsonObject Create() => new()
    {
        ["mappings"] = new JsonObject
        {
            ["dynamic"] = false,
            ["properties"] = new JsonObject
            {
                ["documentId"] = Field("keyword"),
                ["title"] = Field("text"),
                ["content"] = Field("text"),
                ["tags"] = Field("keyword"),
                ["correspondent"] = Field("keyword"),
                ["documentType"] = Field("keyword"),
                ["createdAt"] = Field("date"),
                ["titleSuggest"] = Field("completion"),
                ["tagSuggest"] = Field("completion"),
                ["correspondentSuggest"] = Field("completion"),
                ["embedding"] = new JsonObject
                {
                    ["type"] = "dense_vector",
                    ["dims"] = EmbeddingDimensions,
                    ["index"] = true,
                    ["similarity"] = "cosine",
                },
            },
        },
    };

    private static JsonObject Field(string type) => new()
    {
        ["type"] = type,
    };
}
