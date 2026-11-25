using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SearchService.Application.Indexing;
using SearchService.Infrastructure.SearchIndex;

namespace SearchService.Infrastructure.SearchEngine;

public static class SearchEngineRegistration
{
    public const string ClientName = "SearchEngine";

    public static IServiceCollection AddSearchEngine(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<SearchEngineOptions>, SearchEngineOptionsValidator>();
        services.AddOptions<SearchEngineOptions>()
            .Bind(configuration.GetSection(SearchEngineOptions.SectionName))
            .ValidateOnStart();
        services.AddHttpClient(ClientName, (provider, client) =>
        {
            var options = provider.GetRequiredService<IOptions<SearchEngineOptions>>().Value;
            client.BaseAddress = new Uri(options.Endpoint.TrimEnd('/') + "/", UriKind.Absolute);
            client.Timeout = Timeout.InfiniteTimeSpan;
            if (!string.IsNullOrWhiteSpace(options.ApiKey))
            {
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("ApiKey", options.ApiKey);
            }
            else if (!string.IsNullOrWhiteSpace(options.Username))
            {
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.Username}:{options.Password}")));
            }
        })
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        .RemoveAllLoggers();
        services.AddTransient<ISearchEngineTransport>(provider => new SearchEngineTransport(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(ClientName),
            provider.GetRequiredService<IOptions<SearchEngineOptions>>()));
        services.AddTransient(provider => new ElasticsearchIndexManager(
            provider.GetRequiredService<ISearchEngineTransport>(), configuration["SearchIndex:Language"]));
        services.AddTransient<IIndexingOperation>(provider => new SearchIndexingRepository(
            provider.GetRequiredService<ISearchEngineTransport>(), configuration["SearchIndex:WriteAlias"] ?? "paperless-search-write",
            configuration["SearchIndex:Language"]));
        return services;
    }
}
