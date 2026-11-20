using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;

namespace SearchService.Api.Tests;

public class SearchEngineLiveIntegrationTests
{
    [EngineFact("SEARCH_TEST_ELASTICSEARCH")]
    public Task Elasticsearch_readiness_uses_a_real_engine() => VerifyAsync("Elasticsearch", "SEARCH_TEST_ELASTICSEARCH");

    [EngineFact("SEARCH_TEST_OPENSEARCH")]
    public Task OpenSearch_readiness_uses_a_real_engine() => VerifyAsync("OpenSearch", "SEARCH_TEST_OPENSEARCH");

    private static async Task VerifyAsync(string provider, string variable)
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("SearchEngine:Provider", provider);
            builder.UseSetting("SearchEngine:Endpoint", Environment.GetEnvironmentVariable(variable));
            builder.UseSetting("SearchEngine:TimeoutSeconds", "5");
        });
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}

public sealed class EngineFactAttribute : FactAttribute
{
    public EngineFactAttribute(string environmentVariable)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(environmentVariable)))
        {
            Skip = $"Set {environmentVariable} to run this integration test against a real engine.";
        }
    }
}
