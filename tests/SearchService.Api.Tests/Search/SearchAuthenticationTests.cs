using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace SearchService.Api.Tests.Search;

public sealed class SearchAuthenticationTests
{
    [Theory]
    [InlineData("search.query", "search-service", "paperless-acl-search", false, false, false, HttpStatusCode.BadRequest)]
    [InlineData("ocr.status.read", "search-service", "paperless-acl-search", false, false, false, HttpStatusCode.Forbidden)]
    [InlineData("search.query", "search-service", "other-client", false, false, false, HttpStatusCode.Forbidden)]
    [InlineData("search.query", "ocr-service", "paperless-acl-search", false, false, false, HttpStatusCode.Unauthorized)]
    [InlineData("search.query", "search-service", "paperless-acl-search", true, false, false, HttpStatusCode.Unauthorized)]
    [InlineData("search.query", "search-service", "paperless-acl-search", false, true, false, HttpStatusCode.Unauthorized)]
    [InlineData("search.query", "search-service", "paperless-acl-search", false, false, true, HttpStatusCode.Unauthorized)]
    public async Task Search_requires_a_signed_token_with_search_scope(string scope, string audience, string clientId, bool expired, bool invalidSignature, bool invalidIssuer, HttpStatusCode expected)
    {
        using var rsa = RSA.Create(2048);
        using var otherRsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "test-key" };
        using var host = AuthenticatedHost(key);
        using var client = host.CreateClient();
        var signingKey = invalidSignature ? new RsaSecurityKey(otherRsa) { KeyId = "test-key" } : key;
        var issuer = invalidIssuer ? "https://other.invalid/realms/test" : Issuer;
        var token = new JwtSecurityToken(issuer, audience,
            [new Claim("azp", clientId), new Claim("scope", scope)],
            expires: DateTime.UtcNow.AddMinutes(expired ? -1 : 1), signingCredentials: new SigningCredentials(signingKey, SecurityAlgorithms.RsaSha256));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/search/candidates");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        request.Headers.Add("X-Correlation-Id", Guid.NewGuid().ToString());
        request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request);
        Assert.Equal(expected, response.StatusCode);
    }

    internal const string Issuer = "https://issuer.invalid/realms/test";

    internal static WebApplicationFactory<Program> AuthenticatedHost(SecurityKey key, Action<IWebHostBuilder>? customize = null)
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("SearchEngine:Endpoint", "https://engine.invalid");
            builder.UseSetting("SearchAuthentication:Enabled", "true");
            builder.UseSetting("SearchAuthentication:Authority", Issuer);
            builder.UseSetting("SearchAuthentication:Audience", "search-service");
            builder.UseSetting("SearchAuthentication:Scope", "search.query");
            builder.UseSetting("SearchAuthentication:ClientId", "paperless-acl-search");
            builder.ConfigureServices(services => services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                var configuration = new Microsoft.IdentityModel.Protocols.OpenIdConnect.OpenIdConnectConfiguration
                {
                    Issuer = Issuer,
                    SigningKeys = { key },
                };
                options.ConfigurationManager = new Microsoft.IdentityModel.Protocols.StaticConfigurationManager<Microsoft.IdentityModel.Protocols.OpenIdConnect.OpenIdConnectConfiguration>(configuration);
            }));
            customize?.Invoke(builder);
        });
    }
}
