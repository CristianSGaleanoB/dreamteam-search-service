using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using SearchService.Application.Abstractions;
using SearchService.Application.Indexing;
using SearchService.Application.Search;
using SearchService.Infrastructure.SearchEngine.Queries;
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
        SearchProvider Provider() => SearchEngineOptionsValidator.ParseProvider(configuration["SearchEngine:Provider"]);
        services.AddSingleton(_ => new CandidateCursor(configuration["CandidatePagination:Key"], Provider(),
            configuration["SearchIndex:ReadAlias"], configuration["SearchEngine:Endpoint"]));
        services.AddTransient(provider => new SearchReadSession(
            provider.GetRequiredService<ISearchEngineTransport>(), configuration["SearchIndex:ReadAlias"],
            configuration["SearchIndex:WriteAlias"] ?? "paperless-search-write", Provider(), configuration["SearchIndex:Language"]));
        services.AddTransient<ICandidateQueryExecutor>(provider => new CandidateQueryExecutor(
            provider.GetRequiredService<SearchReadSession>(), provider.GetRequiredService<CandidateCursor>()));
        services.AddTransient<IHighlightQueryExecutor>(provider => new HighlightQueryExecutor(
            provider.GetRequiredService<SearchReadSession>()));
        services.TryAddSingleton(TimeProvider.System);
        services.AddTransient<ISuggestionQueryExecutor>(provider => new SuggestionQueryExecutor(
            provider.GetRequiredService<SearchReadSession>(), new ProtectedTokens(configuration["CandidatePagination:Key"]),
            configuration["SearchEngine:Endpoint"], provider.GetRequiredService<TimeProvider>()));
        services.AddTransient<CandidateSearch>();
        services.AddTransient<HighlightSearch>();
        services.AddTransient<SuggestionSearch>();
        return services;
    }
}
