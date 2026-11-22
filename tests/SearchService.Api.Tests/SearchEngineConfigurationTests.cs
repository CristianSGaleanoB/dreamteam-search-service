using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using SearchService.Infrastructure.SearchEngine;

namespace SearchService.Api.Tests;

public class SearchEngineConfigurationTests
{
    [Theory]
    [InlineData(null, SearchProvider.Elasticsearch)]
    [InlineData("Elasticsearch", SearchProvider.Elasticsearch)]
    [InlineData("OpenSearch", SearchProvider.OpenSearch)]
    public void Provider_selection_is_explicit_and_defaults_to_elasticsearch(string? provider, SearchProvider expected)
    {
        var options = ValidOptions();
        options.Provider = provider;

        Assert.Equal(expected, SearchEngineOptionsValidator.ParseProvider(options.Provider));
        Assert.True(Validate(options).Succeeded);
    }

    [Fact]
    public void Unknown_provider_is_rejected()
    {
        var options = ValidOptions();
        options.Provider = "other";

        Assert.True(Validate(options).Failed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-url")]
    [InlineData("ftp://example.test")]
    [InlineData("https://user:password@example.test")]
    [InlineData("https://example.test/path?token=secret")]
    public void Invalid_endpoints_are_rejected_without_echoing_secrets(string endpoint)
    {
        var options = ValidOptions();
        options.Endpoint = endpoint;

        var result = Validate(options);
        Assert.True(result.Failed);
        Assert.DoesNotContain("password", result.FailureMessage ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret", result.FailureMessage ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Production_rejects_unsecured_or_unauthenticated_connections()
    {
        var options = ValidOptions();
        Assert.True(Validate(options, Environments.Production).Failed);
        options.Endpoint = "https://engine.example.test";
        Assert.True(Validate(options, Environments.Production).Failed);
        options.ApiKey = "test-key";
        Assert.True(Validate(options, Environments.Production).Succeeded);
    }

    [Fact]
    public void Credentials_must_be_complete_and_unambiguous()
    {
        var options = ValidOptions();
        options.Endpoint = "https://engine.example.test";
        options.Username = "user";
        Assert.True(Validate(options).Failed);
        options.Password = "secret";
        Assert.True(Validate(options).Succeeded);
        options.ApiKey = "key";
        Assert.True(Validate(options).Failed);
    }

    [Fact]
    public void Credentials_cannot_be_sent_over_plaintext_http_even_in_development()
    {
        var options = ValidOptions();
        options.ApiKey = "key";
        Assert.True(Validate(options).Failed);
        options.Endpoint = "https://engine.example.test";
        Assert.True(Validate(options).Succeeded);
    }

    [Theory]
    [InlineData("bad\nkey")]
    [InlineData("bad key")]
    public void Invalid_api_key_header_values_are_rejected_at_startup(string apiKey)
    {
        var options = ValidOptions();
        options.Endpoint = "https://engine.example.test";
        options.ApiKey = apiKey;
        Assert.True(Validate(options).Failed);
    }

    [Theory]
    [InlineData(0, 1024)]
    [InlineData(5, 0)]
    [InlineData(301, 1024)]
    public void Limits_must_be_valid(int timeoutSeconds, int maxResponseBytes)
    {
        var options = ValidOptions();
        options.TimeoutSeconds = timeoutSeconds;
        options.MaxResponseBytes = maxResponseBytes;
        Assert.True(Validate(options).Failed);
    }

    private static SearchEngineOptions ValidOptions() => new()
    {
        Endpoint = "http://localhost:9200",
        TimeoutSeconds = 5,
        MaxResponseBytes = 1024,
    };

    private static ValidateOptionsResult Validate(SearchEngineOptions options, string? environment = null)
        => new SearchEngineOptionsValidator(new TestEnvironment { EnvironmentName = environment ?? Environments.Development }).Validate(null, options);

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "Tests";
        public string ContentRootPath { get; set; } = ".";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}
