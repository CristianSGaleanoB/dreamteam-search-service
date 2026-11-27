using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using SearchService.Application.Abstractions;
using SearchService.Application.Search;
using SearchService.Application.Search.Advanced;

namespace SearchService.Api.Tests.Search;

public sealed class SearchQueryTimeZoneTests
{
    [Theory]
    [InlineData(null, "UTC")]
    [InlineData("America/Bogota", "America/Bogota")]
    public async Task Relative_dates_are_resolved_in_the_configured_query_time_zone(string? configured, string expected)
    {
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "test-key" };
        var executor = new RecordingExecutor();
        using var host = SearchAuthenticationTests.AuthenticatedHost(key, builder =>
        {
            if (configured is not null) { builder.UseSetting("SearchAuthentication:QueryTimeZone", configured); }
            builder.ConfigureTestServices(services => services.AddSingleton<ICandidateQueryExecutor>(executor));
        });
        using var client = host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/search/candidates")
        {
            Content = new StringContent("""{"mode":"ADVANCED","queryText":"created:today","limit":10}""", Encoding.UTF8, "application/json"),
        };
        var token = new JwtSecurityToken(SearchAuthenticationTests.Issuer, "search-service",
            [new Claim("azp", "paperless-acl-search"), new Claim("scope", "search.query")],
            expires: DateTime.UtcNow.AddMinutes(1), signingCredentials: new SigningCredentials(key, SecurityAlgorithms.RsaSha256));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        request.Headers.Add("X-Correlation-Id", Guid.NewGuid().ToString());

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(expected, executor.Context?.Temporal?.Zone.Id);
    }

    [Fact]
    public void An_unknown_query_time_zone_stops_startup()
    {
        using var rsa = RSA.Create(2048);
        using var host = SearchAuthenticationTests.AuthenticatedHost(new RsaSecurityKey(rsa),
            builder => builder.UseSetting("SearchAuthentication:QueryTimeZone", "Mars/Olympus"));

        var error = Assert.Throws<InvalidOperationException>(() => host.CreateClient());
        Assert.Equal("Invalid Search authentication configuration.", error.Message);
    }

    private sealed class RecordingExecutor : ICandidateQueryExecutor
    {
        public CandidateExecutionContext? Context { get; private set; }

        public Task<CandidateResult> ExecuteAsync(TextCandidateRequest request, SimpleQuery query,
            CandidateExecutionContext context, CancellationToken cancellationToken) => Record(context);

        public Task<CandidateResult> ExecuteAsync(TextCandidateRequest request, AdvancedQuery query,
            CandidateExecutionContext context, CancellationToken cancellationToken) => Record(context);

        public Task<CandidateResult> ExecuteAsync(MoreLikeCandidateRequest request, CandidateExecutionContext context,
            CancellationToken cancellationToken) => Record(context);

        private Task<CandidateResult> Record(CandidateExecutionContext context)
        {
            Context = context;
            return Task.FromResult<CandidateResult>(new CandidateResult.Success(new CandidatePage([], null)));
        }
    }
}
