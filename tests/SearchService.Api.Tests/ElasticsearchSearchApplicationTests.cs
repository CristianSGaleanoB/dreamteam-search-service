using System.Net;
using System.Text;
using System.Text.Json;
using SearchService.Application.Queries;
using SearchService.Infrastructure.Elasticsearch;

namespace SearchService.Api.Tests;

public sealed class ElasticsearchSearchApplicationTests
{
    [Fact]
    public async Task Search_builds_full_text_query_with_filters_and_highlights()
    {
        using var handler = new RecordingHandler("""
            {"hits":{"total":{"value":1},"hits":[{"_id":"42","_score":3.5,"highlight":{"title":["<em>expense</em> report"],"content":["approved <em>expense</em>"]}}]}}
            """);
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://elasticsearch.test") };
        var application = CreateApplication(client);

        var result = await application.SearchAsync(
            new SearchQuery(
                "expense report",
                SearchMode.FullText,
                2,
                10,
                SearchOrdering.Relevance,
                new SearchFilters(["finance"], "Acme Corp", null, null, null),
                true),
            CancellationToken.None);

        using var requestBody = JsonDocument.Parse(handler.RequestBody!);
        var query = requestBody.RootElement.GetProperty("query").GetProperty("bool");

        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.Equal("/documents/_search", handler.Path);
        Assert.Equal(10, requestBody.RootElement.GetProperty("from").GetInt32());
        Assert.Equal(10, requestBody.RootElement.GetProperty("size").GetInt32());
        Assert.Equal("expense report", query.GetProperty("must")[0].GetProperty("multi_match").GetProperty("query").GetString());
        Assert.Equal("finance", query.GetProperty("filter")[0].GetProperty("terms").GetProperty("tags")[0].GetString());
        Assert.True(requestBody.RootElement.TryGetProperty("highlight", out _));
        Assert.Equal(1, result.TotalHits);
        Assert.Equal("42", result.Hits[0].DocumentId);
        Assert.Equal("<em>expense</em> report", result.Hits[0].TitleHighlights[0]);
    }

    [Fact]
    public async Task Suggest_uses_the_completion_field_for_requested_metadata()
    {
        using var handler = new RecordingHandler("""
            {"suggest":{"suggestions":[{"options":[{"text":"finance"},{"text":"financial"}]}]}}
            """);
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://elasticsearch.test") };
        var application = CreateApplication(client);

        var result = await application.SuggestAsync(
            new SearchSuggestionQuery("fin", SearchSuggestionField.Tag, 5),
            CancellationToken.None);

        using var requestBody = JsonDocument.Parse(handler.RequestBody!);

        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.Equal("/documents/_search", handler.Path);
        Assert.Equal("tagSuggest", requestBody.RootElement.GetProperty("suggest").GetProperty("suggestions").GetProperty("completion").GetProperty("field").GetString());
        Assert.Equal(["finance", "financial"], result);
    }

    [Fact]
    public async Task Search_builds_vector_query_for_semantic_mode()
    {
        using var handler = new RecordingHandler("""{"hits":{"total":{"value":0},"hits":[]}}""");
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://elasticsearch.test") };
        var application = CreateApplication(client);

        await application.SearchAsync(
            new SearchQuery(
                "payment receipt",
                SearchMode.Semantic,
                1,
                5,
                SearchOrdering.Relevance,
                SearchFilters.Empty,
                false),
            CancellationToken.None);

        using var requestBody = JsonDocument.Parse(handler.RequestBody!);
        var knn = requestBody.RootElement
            .GetProperty("query")
            .GetProperty("bool")
            .GetProperty("must")[0]
            .GetProperty("knn");

        Assert.Equal("embedding", knn.GetProperty("field").GetString());
        Assert.Equal(384, knn.GetProperty("query_vector").GetArrayLength());
    }

    [Fact]
    public async Task Search_requests_relevance_scores_when_sorting_by_created_date()
    {
        using var handler = new RecordingHandler("""{"hits":{"total":{"value":0},"hits":[]}}""");
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://elasticsearch.test") };
        var application = CreateApplication(client);

        await application.SearchAsync(
            new SearchQuery("expense", SearchMode.FullText, 1, 5, SearchOrdering.CreatedDescending, SearchFilters.Empty, false),
            CancellationToken.None);

        using var requestBody = JsonDocument.Parse(handler.RequestBody!);

        Assert.True(requestBody.RootElement.GetProperty("track_scores").GetBoolean());
        Assert.Equal("desc", requestBody.RootElement.GetProperty("sort")[0].GetProperty("createdAt").GetProperty("order").GetString());
    }

    [Theory]
    [InlineData(SearchMode.Semantic)]
    [InlineData(SearchMode.Hybrid)]
    public async Task Vector_search_applies_filters_inside_knn_so_they_narrow_candidates_before_top_k(SearchMode mode)
    {
        using var handler = new RecordingHandler("""{"hits":{"total":{"value":0},"hits":[]}}""");
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://elasticsearch.test") };
        var application = CreateApplication(client);

        await application.SearchAsync(
            new SearchQuery("payment", mode, 1, 5, SearchOrdering.Relevance, new SearchFilters(["finance"], "Acme Corp", null, null, null), false),
            CancellationToken.None);

        using var requestBody = JsonDocument.Parse(handler.RequestBody!);
        var booleanQuery = requestBody.RootElement.GetProperty("query").GetProperty("bool");
        var knn = mode == SearchMode.Semantic
            ? booleanQuery.GetProperty("must")[0].GetProperty("knn")
            : booleanQuery.GetProperty("should")[1].GetProperty("knn");
        var knnFilter = knn.GetProperty("filter");

        Assert.Equal("finance", knnFilter[0].GetProperty("terms").GetProperty("tags")[0].GetString());
        Assert.Equal("Acme Corp", knnFilter[1].GetProperty("term").GetProperty("correspondent").GetString());
    }

    [Theory]
    [InlineData(1, 5, 100)]
    [InlineData(3, 100, 300)]
    public async Task Vector_search_keeps_num_candidates_at_least_k(int page, int pageSize, int expectedMinimum)
    {
        using var handler = new RecordingHandler("""{"hits":{"total":{"value":0},"hits":[]}}""");
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://elasticsearch.test") };
        var application = CreateApplication(client);

        await application.SearchAsync(
            new SearchQuery("payment", SearchMode.Semantic, page, pageSize, SearchOrdering.Relevance, SearchFilters.Empty, false),
            CancellationToken.None);

        using var requestBody = JsonDocument.Parse(handler.RequestBody!);
        var knn = requestBody.RootElement.GetProperty("query").GetProperty("bool").GetProperty("must")[0].GetProperty("knn");

        Assert.True(knn.GetProperty("num_candidates").GetInt32() >= knn.GetProperty("k").GetInt32());
        Assert.True(knn.GetProperty("num_candidates").GetInt32() >= expectedMinimum);
    }

    [Fact]
    public async Task Bootstrapper_waits_for_refresh_so_seeded_documents_are_searchable_immediately()
    {
        using var handler = new RecordingHandler("""{"errors":false,"items":[]}""");
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://elasticsearch.test") };
        var bootstrapper = new ElasticsearchIndexBootstrapper(client, new ElasticsearchOptions { IndexName = "documents" }, new TestEmbeddingProvider());

        await bootstrapper.RecreateIndexAsync(SearchProjectionFixture.Create().Take(2).ToArray(), CancellationToken.None);

        Assert.Equal("/documents/_bulk", handler.Path);
        Assert.Equal("?refresh=wait_for", handler.Query);
    }

    [Fact]
    public async Task Ollama_provider_reports_unreachable_service_as_embedding_provider_unavailable()
    {
        using var handler = new ThrowingHandler();
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://ollama.test") };
        var provider = new OllamaEmbeddingProvider(client, new OllamaOptions());

        await Assert.ThrowsAsync<EmbeddingProviderUnavailableException>(
            () => provider.EmbedAsync(["payment"], CancellationToken.None));
    }

    [Fact]
    public async Task Search_and_suggest_report_an_unreachable_engine_as_search_engine_unavailable()
    {
        using var client = new HttpClient(new ThrowingHandler()) { BaseAddress = new Uri("http://elasticsearch.test") };
        var application = CreateApplication(client);

        await Assert.ThrowsAsync<SearchEngineUnavailableException>(() => application.SearchAsync(
            new SearchQuery("expense", SearchMode.FullText, 1, 5, SearchOrdering.Relevance, SearchFilters.Empty, false),
            CancellationToken.None));
        await Assert.ThrowsAsync<SearchEngineUnavailableException>(() => application.SuggestAsync(
            new SearchSuggestionQuery("exp", SearchSuggestionField.Title, 5),
            CancellationToken.None));
    }

    [Fact]
    public async Task Search_reports_an_engine_error_status_as_search_engine_unavailable()
    {
        using var client = new HttpClient(new StatusHandler(HttpStatusCode.ServiceUnavailable)) { BaseAddress = new Uri("http://elasticsearch.test") };
        var application = CreateApplication(client);

        await Assert.ThrowsAsync<SearchEngineUnavailableException>(() => application.SearchAsync(
            new SearchQuery("expense", SearchMode.FullText, 1, 5, SearchOrdering.Relevance, SearchFilters.Empty, false),
            CancellationToken.None));
    }

    private sealed class StatusHandler(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status));
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("connection refused");
    }

    private static ElasticsearchSearchApplication CreateApplication(HttpClient client) =>
        new(client, new ElasticsearchOptions { IndexName = "documents" }, new TestEmbeddingProvider());

    private sealed class RecordingHandler(string responseBody) : HttpMessageHandler
    {
        public HttpMethod? Method { get; private set; }

        public string? Path { get; private set; }

        public string? Query { get; private set; }

        public string? RequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method;
            Path = request.RequestUri!.AbsolutePath;
            Query = request.RequestUri.Query;
            if (request.Content is null)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json"),
                };
            }

            RequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class TestEmbeddingProvider : ITextEmbeddingProvider
    {
        public Task<IReadOnlyList<IReadOnlyList<float>>> EmbedAsync(
            IReadOnlyList<string> inputs,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<IReadOnlyList<float>>>(
                inputs.Select(_ => (IReadOnlyList<float>)Enumerable.Repeat(0.01f, 384).ToArray()).ToArray());
    }
}
