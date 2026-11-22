namespace SearchService.Infrastructure.SearchEngine;

public enum SearchProvider
{
    Elasticsearch,
    OpenSearch,
}

public sealed class SearchEngineOptions
{
    public const string SectionName = "SearchEngine";
    public string? Provider { get; set; }
    public string Endpoint { get; set; } = "";
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string? ApiKey { get; set; }
    public int TimeoutSeconds { get; set; } = 10;
    public int MaxResponseBytes { get; set; } = 1048576;
}
