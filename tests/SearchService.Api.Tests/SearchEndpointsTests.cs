using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SearchService.Application.Queries;

namespace SearchService.Api.Tests;

public sealed class SearchEndpointsTests
{
    [Fact]
    public async Task Search_translates_http_parameters_and_returns_candidate_hits()
    {
        var application = new CapturingSearchApplication();
        using var factory = CreateFactory(application);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/search?q=expense%20report&mode=hybrid&page=2&pageSize=10&tag=finance&highlight=true");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(SearchMode.Hybrid, application.Query!.Mode);
        Assert.Equal(2, application.Query.Page);
        Assert.Equal(10, application.Query.PageSize);
        Assert.Equal(["finance"], application.Query.Filters.Tags);
        Assert.True(application.Query.IncludeHighlights);
        Assert.Equal("relevance", body.RootElement.GetProperty("ordering").GetString());
        Assert.Equal("42", body.RootElement.GetProperty("hits")[0].GetProperty("documentId").GetString());
        Assert.Equal(1, body.RootElement.GetProperty("hits")[0].GetProperty("rank").GetInt32());
        Assert.Equal("Quarterly expense report", body.RootElement.GetProperty("hits")[0].GetProperty("highlights").GetProperty("title")[0].GetString());
    }

    [Fact]
    public async Task Suggest_returns_ordered_values_for_the_requested_field()
    {
        var application = new CapturingSearchApplication();
        using var factory = CreateFactory(application);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/suggest?q=exp&field=title&limit=5");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(SearchSuggestionField.Title, application.Suggestion!.Field);
        Assert.Equal(5, application.Suggestion.Limit);
        Assert.Equal("expense report", body.RootElement.GetProperty("items")[0].GetString());
    }

    [Fact]
    public async Task Search_rejects_unknown_modes()
    {
        using var factory = CreateFactory(new CapturingSearchApplication());
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/search?q=expense&mode=unsupported");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Search_rejects_invalid_pagination()
    {
        using var factory = CreateFactory(new CapturingSearchApplication());
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/search?q=expense&mode=fulltext&page=0&pageSize=101");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Search_passes_document_type_and_date_filters_to_the_application()
    {
        var application = new CapturingSearchApplication();
        using var factory = CreateFactory(application);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/search?q=tax&documentType=form&correspondent=Tax%20Office&ordering=createdDescending");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("form", application.Query!.Filters.DocumentType);
        Assert.Equal("Tax Office", application.Query.Filters.Correspondent);
        Assert.Equal(SearchOrdering.CreatedDescending, application.Query.Ordering);
    }

    [Theory]
    [InlineData("/search?q=x&mode=unsupported")]
    [InlineData("/search?q=x&page=0")]
    [InlineData("/search?q=x&ordering=oldest")]
    [InlineData("/suggest?q=x&field=unknown")]
    [InlineData("/suggest?q=x&field=title&limit=21")]
    public async Task Invalid_requests_return_the_contract_problem_body(string url)
    {
        using var factory = CreateFactory(new CapturingSearchApplication());
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(url);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("invalid_request", body.RootElement.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.RootElement.GetProperty("message").GetString()));
    }

    [Theory]
    [InlineData("/search?q=x&page=abc")]
    [InlineData("/search?q=x&createdAfter=yesterday")]
    [InlineData("/suggest?q=x&field=title&limit=many")]
    public async Task Unparseable_values_return_the_contract_problem_body(string url)
    {
        using var factory = CreateFactory(new CapturingSearchApplication());
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(url);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_request", body.RootElement.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.RootElement.GetProperty("message").GetString()));
    }

    [Fact]
    public async Task Search_rejects_values_longer_than_the_published_limits()
    {
        using var factory = CreateFactory(new CapturingSearchApplication());
        using var client = factory.CreateClient();

        using var longQuery = await client.GetAsync($"/search?q={new string('a', 501)}");
        using var longTag = await client.GetAsync($"/search?q=x&tag={new string('a', 101)}");
        using var longSuggestion = await client.GetAsync($"/suggest?q={new string('a', 101)}&field=title");

        Assert.Equal(HttpStatusCode.BadRequest, longQuery.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, longTag.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, longSuggestion.StatusCode);
    }

    [Fact]
    public async Task Search_rejects_pages_beyond_the_engine_result_window()
    {
        using var factory = CreateFactory(new CapturingSearchApplication());
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/search?q=x&page=101&pageSize=100");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Search_returns_service_unavailable_when_the_embedding_provider_is_down()
    {
        var application = new CapturingSearchApplication
        {
            SearchFailure = new EmbeddingProviderUnavailableException("Ollama is unreachable."),
        };
        using var factory = CreateFactory(application);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/search?q=payment&mode=semantic");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("embedding_provider_unavailable", body.RootElement.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("/search?q=expense")]
    [InlineData("/suggest?q=exp&field=title")]
    public async Task Endpoints_return_service_unavailable_when_the_search_engine_is_down(string url)
    {
        var failure = new SearchEngineUnavailableException("Elasticsearch is unreachable.", new HttpRequestException());
        using var factory = CreateFactory(new CapturingSearchApplication { SearchFailure = failure });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(url);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("search_engine_unavailable", body.RootElement.GetProperty("code").GetString());
    }

    private static WebApplicationFactory<Program> CreateFactory(CapturingSearchApplication application) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ISearchQueryApplication>();
                services.AddSingleton<ISearchQueryApplication>(application);
            });
        });

    private sealed class CapturingSearchApplication : ISearchQueryApplication
    {
        public SearchQuery? Query { get; private set; }

        public SearchSuggestionQuery? Suggestion { get; private set; }

        public Exception? SearchFailure { get; init; }

        public Task<SearchPage> SearchAsync(SearchQuery query, CancellationToken cancellationToken)
        {
            Query = query;
            if (SearchFailure is not null)
            {
                throw SearchFailure;
            }

            return Task.FromResult(new SearchPage(
                Guid.Parse("66666666-6666-4666-8666-666666666666"),
                query.Page,
                query.PageSize,
                1,
                SearchOrdering.Relevance,
                [new SearchHit("42", 12.5, 1, ["Quarterly expense report"], ["Approved expense total"])]));
        }

        public Task<IReadOnlyList<string>> SuggestAsync(SearchSuggestionQuery query, CancellationToken cancellationToken)
        {
            Suggestion = query;
            if (SearchFailure is not null)
            {
                throw SearchFailure;
            }

            return Task.FromResult<IReadOnlyList<string>>(["expense report"]);
        }
    }
}
