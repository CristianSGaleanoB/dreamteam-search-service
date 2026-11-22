using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace SearchService.Infrastructure.SearchEngine;

public sealed class SearchEngineOptionsValidator(IHostEnvironment environment) : IValidateOptions<SearchEngineOptions>
{
    public static SearchProvider ParseProvider(string? provider)
    {
        if (provider is null)
        {
            return SearchProvider.Elasticsearch;
        }

        if (string.Equals(provider, "Elasticsearch", StringComparison.OrdinalIgnoreCase))
        {
            return SearchProvider.Elasticsearch;
        }

        if (string.Equals(provider, "OpenSearch", StringComparison.OrdinalIgnoreCase))
        {
            return SearchProvider.OpenSearch;
        }

        throw new ArgumentException("Unsupported search provider.", nameof(provider));
    }

    public ValidateOptionsResult Validate(string? name, SearchEngineOptions options)
    {
        var errors = new List<string>();
        try { ParseProvider(options.Provider); }
        catch (ArgumentException) { errors.Add("SearchEngine:Provider must be Elasticsearch or OpenSearch."); }

        if (!Uri.TryCreate(options.Endpoint, UriKind.Absolute, out var endpoint)
            || (endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(endpoint.UserInfo)
            || !string.IsNullOrEmpty(endpoint.Query)
            || !string.IsNullOrEmpty(endpoint.Fragment))
        {
            errors.Add("SearchEngine:Endpoint must be an absolute HTTP(S) URL without credentials, query or fragment.");
        }
        else if (!environment.IsDevelopment() && endpoint.Scheme != Uri.UriSchemeHttps)
        {
            errors.Add("SearchEngine:Endpoint must use HTTPS outside development.");
        }

        var hasUser = !string.IsNullOrWhiteSpace(options.Username);
        var hasPassword = !string.IsNullOrWhiteSpace(options.Password);
        var hasKey = !string.IsNullOrWhiteSpace(options.ApiKey);
        if (hasUser != hasPassword || (hasKey && (hasUser || hasPassword)))
        {
            errors.Add("SearchEngine credentials must be either a username and password or an API key.");
        }

        if (hasKey && options.ApiKey!.Any(character => character <= ' ' || character > '~'))
        {
            errors.Add("SearchEngine:ApiKey contains invalid header characters.");
        }

        if ((hasKey || hasUser || hasPassword) && endpoint is not null && endpoint.Scheme != Uri.UriSchemeHttps)
        {
            errors.Add("SearchEngine credentials require HTTPS.");
        }

        if (!environment.IsDevelopment() && !hasKey && !hasUser)
        {
            errors.Add("SearchEngine credentials are required outside development.");
        }

        if (options.TimeoutSeconds is < 1 or > 300)
        {
            errors.Add("SearchEngine:TimeoutSeconds must be between 1 and 300.");
        }

        if (options.MaxResponseBytes is < 1 or > 16777216)
        {
            errors.Add("SearchEngine:MaxResponseBytes must be between 1 and 16777216.");
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
