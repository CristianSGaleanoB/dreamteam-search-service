namespace SearchService.Infrastructure.Elasticsearch;

public sealed class ElasticsearchOptions
{
    public const string SectionName = "Elasticsearch";

    public string Url { get; init; } = "http://localhost:9200";

    public string IndexName { get; init; } = "paperless-search-lab06";
}

public sealed class OllamaOptions
{
    public const string SectionName = "Ollama";

    public string Url { get; init; } = "http://localhost:11434";

    public string Model { get; init; } = "all-minilm";
}
