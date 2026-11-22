using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace SearchService.Api.Tests;

public class SearchEngineHealthTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Missing_endpoint_prevents_startup(bool partialSection)
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.Sources.Clear();
                if (partialSection)
                {
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["SearchEngine:ApiKey"] = "synthetic-test-key",
                    });
                }
            });
        });

        var error = Assert.Throws<OptionsValidationException>(() => factory.CreateClient());
        Assert.Contains("SearchEngine:Endpoint", error.Message);
        Assert.DoesNotContain("synthetic-test-key", error.ToString());
    }

    [Theory]
    [InlineData(null, HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.OK, HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Unauthorized, HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable)]
    public async Task Readiness_reflects_the_engine_while_liveness_stays_independent(HttpStatusCode? engineStatus, HttpStatusCode expected)
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddHttpClient("SearchEngine")
                .ConfigurePrimaryHttpMessageHandler(() => new StatusHandler(engineStatus))));
        using var client = factory.CreateClient();

        using var live = await client.GetAsync("/health/live");
        using var ready = await client.GetAsync("/health/ready");
        using var legacy = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal(expected, ready.StatusCode);
        Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
    }

    [Theory]
    [InlineData("Elasticsearch")]
    [InlineData("OpenSearch")]
    public async Task Readiness_uses_configured_provider_endpoint_and_credentials(string provider)
    {
        Uri? actualUri = null;
        string? authorization = null;
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("SearchEngine:Provider", provider);
            builder.UseSetting("SearchEngine:Endpoint", "https://engine.example.test/base/");
            builder.UseSetting("SearchEngine:ApiKey", "test-key");
            builder.ConfigureServices(services => services.AddHttpClient("SearchEngine")
                .ConfigurePrimaryHttpMessageHandler(() => new RecordingHandler(provider, request =>
                {
                    actualUri = request.RequestUri;
                    authorization = request.Headers.Authorization?.ToString();
                })));
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("https://engine.example.test/base/", actualUri?.ToString());
        Assert.Equal("ApiKey test-key", authorization);
    }

    [Fact]
    public async Task Readiness_rejects_a_different_engine_than_the_selected_provider()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("SearchEngine:Provider", "OpenSearch");
            builder.ConfigureServices(services => services.AddHttpClient("SearchEngine")
                .ConfigurePrimaryHttpMessageHandler(() => new StatusHandler(HttpStatusCode.OK)));
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public void Invalid_configuration_prevents_the_host_from_starting_without_exposing_secrets()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("SearchEngine:Provider", "unsupported");
            builder.UseSetting("SearchEngine:Endpoint", "https://engine.example.test/");
            builder.UseSetting("SearchEngine:ApiKey", "private-test-key");
        });

        var error = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.DoesNotContain("private-test-key", error.ToString());
        Assert.Contains("Provider", error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Host_rejects_credentials_over_http_without_exposing_them()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("SearchEngine:Provider", "Elasticsearch");
            builder.UseSetting("SearchEngine:Endpoint", "http://localhost:9200/");
            builder.UseSetting("SearchEngine:ApiKey", "private-test-key");
        });

        var error = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.DoesNotContain("private-test-key", error.ToString());
    }

    [Fact]
    public async Task Readiness_rejects_an_untrusted_tls_certificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(5));
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        await using var engine = builder.Build();
        int requests = 0;
        engine.MapGet("/", (Microsoft.AspNetCore.Http.HttpContext context) =>
        {
            Interlocked.Increment(ref requests);
            context.Response.Headers["X-Elastic-Product"] = "Elasticsearch";
            return "{}";
        });
        await engine.StartAsync();
        var address = engine.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseSetting("SearchEngine:Provider", "Elasticsearch");
            host.UseSetting("SearchEngine:Endpoint", address);
            host.UseSetting("SearchEngine:ApiKey", "test-key");
        });
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(0, requests);
    }

    private sealed class StatusHandler(HttpStatusCode? status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => status.HasValue ? Task.FromResult(EngineResponse(status.Value, "Elasticsearch"))
                : throw new HttpRequestException("Simulated connection failure.");
    }

    private sealed class RecordingHandler(string provider, Action<HttpRequestMessage> record) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            record(request);
            return Task.FromResult(EngineResponse(HttpStatusCode.OK, provider));
        }
    }

    private static HttpResponseMessage EngineResponse(HttpStatusCode status, string provider)
    {
        var response = new HttpResponseMessage(status);
        if (provider == "Elasticsearch")
        {
            response.Headers.Add("X-Elastic-Product", "Elasticsearch");
        }
        else
        {
            response.Content = new StringContent("{\"version\":{\"distribution\":\"opensearch\"}}");
        }

        return response;
    }
}
