using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace SearchService.Api.Tests;

public class SearchEngineLiveIntegrationTests
{
    [EngineFact("SEARCH_TEST_ELASTICSEARCH")]
    public Task Elasticsearch_readiness_uses_a_real_engine() => VerifyAsync("Elasticsearch", "SEARCH_TEST_ELASTICSEARCH");

    [EngineFact("SEARCH_TEST_OPENSEARCH")]
    public Task OpenSearch_readiness_uses_a_real_engine() => VerifyAsync("OpenSearch", "SEARCH_TEST_OPENSEARCH");

    [EngineFact("SEARCH_TEST_SECURE_ENDPOINT")]
    public async Task Trusted_tls_engine_accepts_valid_credentials_and_rejects_invalid_credentials()
    {
        string? username = Environment.GetEnvironmentVariable("SEARCH_TEST_SECURE_USERNAME");
        string? password = Environment.GetEnvironmentVariable("SEARCH_TEST_SECURE_PASSWORD");
        Assert.False(string.IsNullOrWhiteSpace(username), "Set SEARCH_TEST_SECURE_USERNAME.");
        Assert.False(string.IsNullOrWhiteSpace(password), "Set SEARCH_TEST_SECURE_PASSWORD.");

        async Task<HttpStatusCode> ReadinessAsync(string credential)
        {
            using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Production");
                builder.UseSetting("SearchEngine:Provider", Environment.GetEnvironmentVariable("SEARCH_TEST_SECURE_PROVIDER") ?? "Elasticsearch");
                builder.UseSetting("SearchEngine:Endpoint", Environment.GetEnvironmentVariable("SEARCH_TEST_SECURE_ENDPOINT"));
                builder.UseSetting("SearchEngine:Username", username);
                builder.UseSetting("SearchEngine:Password", credential);
                builder.UseSetting("SearchEngine:TimeoutSeconds", "5");
            });
            using var client = factory.CreateClient();
            using var response = await client.GetAsync("/health/ready");
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.OK, await ReadinessAsync(password));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await ReadinessAsync(Guid.NewGuid().ToString("N")));
    }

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
