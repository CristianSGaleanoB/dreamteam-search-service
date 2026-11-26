using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using SearchService.Api.Contracts;
using SearchService.Infrastructure.SearchEngine;

namespace SearchService.Api.Tests.Search;

public class CandidateEndpointTests
{
    internal const string Route = "/api/v1/search/candidates";
    private const string Correlation = "16c915c4-fc7a-41cf-95dd-5c8768765510";
    private const string Request = """{"mode":"TEXT","queryText":"hello","limit":1}""";
    private static readonly CandidateServiceCaller s_caller = new("test-acl", true, QueryZone: TimeZoneInfo.Utc);

    internal sealed class CallerMiddleware(CandidateServiceCaller caller) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, proceed) =>
            {
                context.Features.Set(caller);
                await proceed();
            });
            next(app);
        };
    }

    internal static WebApplicationFactory<Program> Host(ISearchEngineTransport engine, CandidateServiceCaller? caller,
        string alias = "test-read", string provider = "Elasticsearch", string? key = null)
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseSetting("SearchEngine:Endpoint", "https://engine.invalid");
            host.UseSetting("SearchIndex:ReadAlias", alias);
            host.UseSetting("SearchEngine:Provider", provider);
            host.UseSetting("CandidatePagination:Key", key ?? Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
            host.ConfigureServices(services =>
            {
                services.AddSingleton<ISearchEngineTransport>(engine);
                if (caller is not null) { services.AddSingleton<IStartupFilter>(new CallerMiddleware(caller)); }
            });
        });
    }

    internal static async Task<HttpResponseMessage> PostAsync(HttpClient client, string body, string? correlation = Correlation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Route) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (correlation is not null) { request.Headers.Add("X-Correlation-Id", correlation); }
        request.Headers.Add("X-Caller-Id", "spoofed-service");
        return await client.SendAsync(request);
    }

    private static async Task CheckError(HttpResponseMessage response, int status, string code, bool retryable = false)
    {
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        var error = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal(code, (string?)error["code"]);
        Assert.Equal(retryable, (bool?)error["retryable"]);
        Assert.False(string.IsNullOrWhiteSpace((string?)error["message"]));
        Assert.Equal(response.Headers.GetValues("X-Correlation-Id").Single(), (string?)error["correlationId"]);
        Assert.All(error, item => Assert.Contains(item.Key, new[] { "code", "message", "retryable", "correlationId", "details" }));
        Assert.DoesNotContain("engine-secret", error.ToJsonString());
    }

    [Theory]
    [InlineData("TEXT", "hello", "content_simple")]
    [InlineData("TITLE", "hello", "title_simple")]
    [InlineData("ADVANCED", "asn:7", "asn")]
    public async Task TraversesCanonicalPages(string mode, string query, string field)
    {
        var engine = new Engine();
        using var host = Host(engine, s_caller);
        using var client = host.CreateClient();
        var request = new JsonObject { ["mode"] = mode, ["queryText"] = query, ["limit"] = 1 };
        using var first = await PostAsync(client, request.ToJsonString());
        first.EnsureSuccessStatusCode();
        Assert.Contains(field, engine.Body);
        Assert.Equal(Correlation, first.Headers.GetValues("X-Correlation-Id").Single());
        Assert.All(engine.CorrelationIds, value => Assert.Equal(Correlation, value));
        var page = CandidateJson.ReadPage(await first.Content.ReadAsByteArrayAsync());
        Assert.Equal(1, Assert.Single(page.Hits).CandidateRank);
        Assert.True(page.HasMore);
        Assert.Equal(2, page.CandidateCount!.Value);
        request["cursor"] = page.NextCursor;
        using var last = await PostAsync(client, request.ToJsonString());
        last.EnsureSuccessStatusCode();
        Assert.All(engine.CorrelationIds, value => Assert.Equal(Correlation, value));
        var json = JsonNode.Parse(await last.Content.ReadAsStringAsync())!;
        Assert.True(JsonNode.DeepEquals(json, JsonNode.Parse("""
            {"hits":[{"rootDocumentId":9007199254740993,"candidateRank":2}],"candidateCount":{"value":2,"relation":"AT_LEAST"},"hasMore":false,"nextCursor":null}
            """)));
        engine.Status = HttpStatusCode.NotFound;
        using var expired = await PostAsync(client, request.ToJsonString());
        await CheckError(expired, 410, "CURSOR_EXPIRED");
    }

    [Theory]
    [InlineData("{", "INVALID_QUERY")]
    [InlineData("""{"mode":"OTHER","limit":1,"queryText":"x"}""", "INVALID_MODE")]
    [InlineData("""{"mode":"TITLE","mode":"TEXT","queryText":"x","limit":1}""", "INVALID_QUERY")]
    [InlineData("""{"mode":"TITLE","limit":1,"unknown":2}""", "INVALID_QUERY")]
    [InlineData("""{"mode":"TEXT","limit":"1","queryText":"x"}""", "INVALID_NUMBER")]
    [InlineData("""{"mode":"TEXT","limit":1}""", "INVALID_QUERY")]
    [InlineData("""{"mode":"TEXT","limit":1,"queryText":"x","cursor":"broken"}""", "INVALID_CURSOR")]
    [InlineData("""{"mode":"ADVANCED","limit":1,"queryText":"asn:bad"}""", "INVALID_NUMBER")]
    [InlineData("""{"mode":"ADVANCED","limit":1,"queryText":"created:bad"}""", "INVALID_DATE")]
    [InlineData("""{"mode":"ADVANCED","limit":1,"queryText":"checksum:\"hello\"~2"}""", "INVALID_QUERY")]
    public async Task RejectsInvalidOrUnsupportedRequests(string body, string code)
    {
        using var host = Host(new Engine(), s_caller);
        using var client = host.CreateClient();
        using var response = await PostAsync(client, body);
        await CheckError(response, 400, code);
    }

    [Fact]
    public async Task TimestampSortReturnsUnavailableWhenReadGenerationIsIncompatible()
    {
        using var host = Host(new Engine(), s_caller);
        using var client = host.CreateClient();
        using var response = await PostAsync(client,
            """{"mode":"TEXT","limit":1,"queryText":"x","sort":{"field":"ADDED","direction":"ASC"}}""");

        await CheckError(response, 503, "SERVICE_UNAVAILABLE");
    }

    [Theory]
    [InlineData("added:20240310151230123456")]
    [InlineData("modified:20240310151230123456")]
    public async Task AdvancedTimestampFilterReturnsUnavailableOnV2(string query)
    {
        var engine = new Engine
        {
            MappingResponse = """{"fixture":{"mappings":{"_meta":{"paperless_schema_version":"2"},"properties":{"added":{"type":"date"},"modified":{"type":"date"}}}}}""",
        };
        using var host = Host(engine, s_caller);
        using var client = host.CreateClient();

        using var response = await PostAsync(client,
            JsonSerializer.Serialize(new { mode = "ADVANCED", queryText = query, limit = 1 }));

        await CheckError(response, 503, "SERVICE_UNAVAILABLE");
        Assert.Contains("GET test-read/_mapping", engine.Requests);
        Assert.DoesNotContain(engine.Requests, path => path.Contains("_pit", StringComparison.Ordinal));
        Assert.DoesNotContain(engine.Requests, path => path.Contains("_search?", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RequiresCorrelationAndBoundsQueryLength()
    {
        using var host = Host(new Engine(), s_caller);
        using var client = host.CreateClient();
        foreach (var header in new string?[] { null, "bad" })
        {
            using var response = await PostAsync(client, Request, header);
            await CheckError(response, 400, "INVALID_QUERY");
            Assert.True(Guid.TryParseExact(response.Headers.GetValues("X-Correlation-Id").Single(), "D", out _));
        }
        using var tooLong = await PostAsync(client, Request.Replace("hello", new string('a', 4097)));
        await CheckError(tooLong, 400, "QUERY_TOO_LONG");
    }

    [Theory]
    [InlineData(false, 401, "UNAUTHENTICATED_SERVICE")]
    [InlineData(true, 403, "FORBIDDEN_SERVICE")]
    public async Task RejectsSpoofedIdentityBeforeIo(bool authenticated, int status, string code)
    {
        var engine = new Engine();
        using var host = Host(engine, authenticated ? s_caller with { MaySearch = false } : null);
        using var client = host.CreateClient();
        using var response = await PostAsync(client, Request);
        await CheckError(response, status, code);
        Assert.Equal(0, engine.Calls);
    }

    [Fact]
    public async Task CursorBindsTheVerifiedServiceEvenWithIdenticalHeadersAndKey()
    {
        string key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        using var origin = Host(new Engine(), s_caller, key: key);
        using var firstClient = origin.CreateClient();
        using var first = await PostAsync(firstClient, Request);
        first.EnsureSuccessStatusCode();
        var page = CandidateJson.ReadPage(await first.Content.ReadAsByteArrayAsync());
        var engine = new Engine();
        using var other = Host(engine, s_caller with { ServiceId = "other-acl" }, key: key);
        using var otherClient = other.CreateClient();
        var resume = JsonNode.Parse(Request)!;
        resume["cursor"] = page.NextCursor;
        using var response = await PostAsync(otherClient, resume.ToJsonString());
        await CheckError(response, 400, "INVALID_CURSOR");
        Assert.Equal(0, engine.Calls);
    }

    [Fact]
    public async Task TrustedDeadlineStopsBeforeEngineIo()
    {
        var engine = new Engine();
        using var host = Host(engine, s_caller with { Deadline = DateTimeOffset.UnixEpoch });
        using var client = host.CreateClient();
        using var response = await PostAsync(client, Request);
        await CheckError(response, 504, "TIMEOUT", true);
        Assert.Equal(0, engine.Calls);
    }

    [Fact]
    public async Task ParserDetailsIdentifyLogicalFieldsWithoutEchoingValues()
    {
        using var host = Host(new Engine(), s_caller);
        using var client = host.CreateClient();
        using var response = await PostAsync(client, """{"mode":"ADVANCED","limit":1,"queryText":"asn:private-value created:private-value"}""");
        await CheckError(response, 400, "INVALID_NUMBER");
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("private-value", body);
        var details = JsonNode.Parse(body)!["details"]!.AsArray();
        Assert.Equal(new[] { "asn", "created" }, details.Select(detail => (string?)detail!["field"]));
    }

    [Theory]
    [InlineData(503, "SERVICE_UNAVAILABLE", true)]
    [InlineData(429, "OVERLOADED", true)]
    [InlineData(504, "TIMEOUT", true)]
    [InlineData(500, "INTERNAL_ERROR", false)]
    public async Task DependencyFailuresAreSanitized(int status, string code, bool retryable)
    {
        using var host = Host(new Engine { Status = (HttpStatusCode)status }, s_caller);
        using var client = host.CreateClient();
        using var response = await PostAsync(client, Request);
        await CheckError(response, status, code, retryable);
    }

    private sealed class Engine : ISearchEngineTransport
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public int Calls { get; private set; }
        public string Body { get; private set; } = "";
        public List<string?> CorrelationIds { get; } = [];
        public List<string> Requests { get; } = [];
        public string MappingResponse { get; init; } =
            """{"fixture":{"mappings":{"_meta":{"paperless_schema_version":"2"},"properties":{"added":{"type":"date"},"modified":{"type":"date"}}}}}""";

        public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Requests.Add($"{request.Method} {request.RequestUri}");
            CorrelationIds.Add(request.Headers.TryGetValues("X-Correlation-Id", out var values) ? values.Single() : null);
            if (request.Method == HttpMethod.Get)
            {
                if (request.RequestUri!.ToString().EndsWith("/_mapping", StringComparison.Ordinal))
                {
                    return Ok(MappingResponse);
                }
                return Ok("""{"fixture":{"aliases":{"test-read":{"is_write_index":false,"filter":{"bool":{"must_not":[{"term":{"search_deleted":true}}]}}}}}}""");
            }
            if (request.Method == HttpMethod.Delete) { return Ok("{}"); }
            if (request.RequestUri!.ToString().StartsWith("test-read/_pit", StringComparison.Ordinal)) { return Ok("""{"id":"engine-secret"}"""); }
            if (Status == HttpStatusCode.InternalServerError) { throw new ArithmeticException("engine-secret"); }
            if (Status != HttpStatusCode.OK) { return new HttpResponseMessage(Status); }
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            var after = JsonNode.Parse(Body)!["search_after"];
            if (after is not null) { Assert.Equal("[1,2,7]", after.ToJsonString()); }
            var ids = after is null ? new long[] { 2, 9007199254740993 } : [9007199254740993];
            return Ok(JsonSerializer.Serialize(new
            {
                timed_out = false,
                _shards = new { total = 1, successful = 1, failed = 0 },
                hits = new { total = new { value = 2, relation = "gte" }, hits = ids.Select(id => new { _id = id.ToString(System.Globalization.CultureInfo.InvariantCulture), sort = new long[] { 1, id, 7 } }) },
            }));
        }

        private static HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };
    }
}
