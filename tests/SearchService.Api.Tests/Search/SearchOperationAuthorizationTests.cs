using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.Tokens;
using static SearchService.Api.Tests.Search.SearchEnhancementTestHost;

namespace SearchService.Api.Tests.Search;

public class SearchOperationAuthorizationTests
{
    [Theory]
    [InlineData(Highlights)]
    [InlineData(Suggestions)]
    [InlineData(Support)]
    [InlineData(Candidates)]
    public async Task EveryOperationRequiresATrustedSearchCaller(string route)
    {
        var body = new { mode = "MORE_LIKE", seedRootDocumentId = 1, limit = 1 };
        var engine = new Engine();
        using var anonymous = Host(engine, null);
        using var anonymousClient = anonymous.CreateClient();
        await ErrorAsync(anonymousClient, route, body, 401, "UNAUTHENTICATED_SERVICE");
        using var forbidden = Host(engine, Caller with { MaySearch = false });
        using var forbiddenClient = forbidden.CreateClient();
        await ErrorAsync(forbiddenClient, route, body, 403, "FORBIDDEN_SERVICE");
        Assert.Empty(engine.Requests);
    }

    [Theory]
    [InlineData(Highlights, "search.query", HttpStatusCode.BadRequest)]
    [InlineData(Suggestions, "search.query", HttpStatusCode.BadRequest)]
    [InlineData(Support, "search.query", HttpStatusCode.BadRequest)]
    [InlineData(Highlights, "ocr.status.read", HttpStatusCode.Forbidden)]
    [InlineData(Suggestions, "ocr.status.read", HttpStatusCode.Forbidden)]
    [InlineData(Support, "ocr.status.read", HttpStatusCode.Forbidden)]
    public async Task NewRoutesUseTheSameSignedServiceToken(string route, string scope, HttpStatusCode expected)
    {
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "test-key" };
        using var host = SearchAuthenticationTests.AuthenticatedHost(key);
        using var client = host.CreateClient();
        var token = new JwtSecurityToken(SearchAuthenticationTests.Issuer, "search-service",
            [new Claim("azp", "paperless-acl-search"), new Claim("scope", scope)],
            expires: DateTime.UtcNow.AddMinutes(1), signingCredentials: new SigningCredentials(key, SecurityAlgorithms.RsaSha256));
        using var request = new HttpRequestMessage(HttpMethod.Post, route) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        request.Headers.Add("X-Correlation-Id", Correlation);
        using var response = await client.SendAsync(request);
        Assert.Equal(expected, response.StatusCode);
    }
}
