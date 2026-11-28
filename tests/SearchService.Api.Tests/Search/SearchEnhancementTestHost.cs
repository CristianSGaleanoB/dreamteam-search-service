using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using SearchService.Api.Tests.Contracts;
using SearchService.Infrastructure.SearchEngine;

namespace SearchService.Api.Tests.Search;

internal static class SearchEnhancementTestHost
{
    internal const string Candidates = "/api/v1/search/candidates";
    internal const string Highlights = "/api/v1/search/highlights";
    internal const string Suggestions = "/api/v1/search/suggestions";
    internal const string Support = "/api/v1/search/suggestions/supporting-documents";
    internal const string Correlation = "16c915c4-fc7a-41cf-95dd-5c8768765510";
    internal static readonly CandidateServiceCaller Caller = new("test-acl", true, QueryZone: TimeZoneInfo.Utc);

    internal static WebApplicationFactory<Program> Host(ISearchEngineTransport engine, CandidateServiceCaller? caller,
        string provider = "Elasticsearch", string? key = null, TimeProvider? clock = null)
    {
        var host = CandidateEndpointTests.Host(engine, caller, provider: provider, key: key);
        return clock is null ? host
            : host.WithWebHostBuilder(builder => builder.ConfigureServices(services => services.AddSingleton(clock)));
    }

    internal static async Task<(HttpStatusCode Status, JsonObject Body)> PostAsync(HttpClient client, string route, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, route)
        {
            Content = new StringContent(body as string ?? JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-Correlation-Id", Correlation);
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? [] : JsonNode.Parse(text)!.AsObject());
    }

    internal static async Task<JsonObject> OkAsync(HttpClient client, string route, object body, string schema)
    {
        var (status, response) = await PostAsync(client, route, body);
        Assert.True(status == HttpStatusCode.OK, $"{(int)status}: {response.ToJsonString()}");
        var validation = ContractTestData.Evaluate(ContractTestData.ApiSchema(schema), JsonSerializer.SerializeToElement(response));
        Assert.True(validation.IsValid, response.ToJsonString());
        return response;
    }

    internal static async Task ErrorAsync(HttpClient client, string route, object body, int status, string code, bool retryable = false)
    {
        var (actual, response) = await PostAsync(client, route, body);
        Assert.True((int)actual == status && (string?)response["code"] == code, $"{(int)actual}: {response.ToJsonString()}");
        Assert.Equal(retryable, (bool?)response["retryable"]);
        Assert.Equal(Correlation, (string?)response["correlationId"]);
        Assert.True(ContractTestData.Evaluate(ContractTestData.ApiSchema("ErrorResponse"),
            JsonSerializer.SerializeToElement(response)).IsValid, response.ToJsonString());
    }

    internal sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>Scripted engine: a healthy alias, mapping, seed and snapshot; tests supply search responses.</summary>
    internal sealed class Engine : ISearchEngineTransport
    {
        public List<(string Method, string Path, JsonObject? Body)> Requests { get; } = [];
        public Func<JsonObject, string> Search { get; set; } = _ => Hits();
        public HttpStatusCode SearchStatus { get; set; } = HttpStatusCode.OK;
        public string Pit { get; set; } = "pit-1";
        public string? Seed { get; set; } = """{"found":true,"_seq_no":3,"_primary_term":1,"_source":{}}""";
        public string Mapping { get; set; } =
            """{"generation":{"mappings":{"_meta":{"paperless_schema_version":"3","paperless_autocomplete_version":"1","paperless_visibility_version":"1"},"properties":{"autocomplete_word":{"type":"keyword"},"visibility_keys":{"type":"keyword"}}}}}""";

        public IEnumerable<JsonObject> Searches => Requests.Where(r => r.Path.StartsWith("_search?", StringComparison.Ordinal)
            || r.Path.Contains("/_search?", StringComparison.Ordinal)).Select(r => r.Body!);
        public int Opened => Requests.Count(r => r.Method == "POST"
            && (r.Path.Contains("_pit", StringComparison.Ordinal) || r.Path.Contains("point_in_time", StringComparison.Ordinal)));
        public int Closed => Requests.Count(r => r.Method == "DELETE");

        public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.ToString();
            var text = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method.Method, path, string.IsNullOrEmpty(text) ? null : JsonNode.Parse(text)!.AsObject()));
            if (request.Method == HttpMethod.Delete) { return Ok("{}"); }
            if (request.Method == HttpMethod.Get)
            {
                if (path.Contains("/_mapping", StringComparison.Ordinal)) { return Ok(Mapping); }
                if (path.Contains("/_doc/", StringComparison.Ordinal))
                {
                    return Seed is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Ok(Seed);
                }
                return Ok("""{"generation":{"aliases":{"test-read":{"is_write_index":false,"filter":{"bool":{"must_not":[{"term":{"search_deleted":true}}]}}}}}}""");
            }
            if (path.Contains("_pit?", StringComparison.Ordinal)) { return Ok($$"""{"id":"{{Pit}}"}"""); }
            if (path.Contains("point_in_time?", StringComparison.Ordinal)) { return Ok($$"""{"pit_id":"{{Pit}}"}"""); }
            return SearchStatus == HttpStatusCode.OK ? Ok(Search(Requests[^1].Body!)) : new HttpResponseMessage(SearchStatus);
        }

        internal static string Hits(params object[] hits) => Response(new { total = new { value = hits.Length, relation = "eq" }, hits });

        internal static string Terms(params string[] terms) => Counted([.. terms.Select(term => (term, 1L))]);

        /// <summary>A terms aggregation answer; buckets are given already ordered, as the engine returns them.</summary>
        internal static string Counted(params (string Term, long Count)[] buckets) => JsonSerializer.Serialize(new
        {
            timed_out = false,
            _shards = new { total = 1, successful = 1, failed = 0 },
            hits = new { hits = Array.Empty<object>() },
            aggregations = new { terms = new { doc_count_error_upper_bound = 0, sum_other_doc_count = 0, buckets = buckets.Select(bucket => new { key = bucket.Term, doc_count = bucket.Count }) } },
        });

        internal static string Roots(params long[] ids) => Response(new
        {
            hits = ids.Select(id => new { _id = id.ToString(System.Globalization.CultureInfo.InvariantCulture), sort = new[] { id, 0L } }),
        });

        private static string Response(object hits) => JsonSerializer.Serialize(new
        {
            timed_out = false,
            _shards = new { total = 1, successful = 1, failed = 0 },
            hits,
        });

        private static HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };
    }
}
