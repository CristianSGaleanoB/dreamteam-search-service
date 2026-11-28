using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

namespace SearchService.Api;

internal static class SearchAuthentication
{
    internal static bool AddSearchAuthentication(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection("SearchAuthentication");
        if (!section.GetValue<bool>("Enabled")) { return false; }

        var authority = section["Authority"];
        var audience = section["Audience"];
        var scope = section["Scope"];
        var permittedClient = section["ClientId"];
        // Relative dates such as "today" need the same calendar Paperless users see.
        var zoneId = section["QueryTimeZone"] ?? "UTC";
        if (!Uri.TryCreate(authority, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)
            || string.IsNullOrWhiteSpace(audience) || string.IsNullOrWhiteSpace(scope) || scope.Any(char.IsWhiteSpace)
            || string.IsNullOrWhiteSpace(permittedClient) || permittedClient.Any(char.IsWhiteSpace)
            || !TimeZoneInfo.TryFindSystemTimeZoneById(zoneId, out var queryZone))
        {
            throw new InvalidOperationException("Invalid Search authentication configuration.");
        }

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
        {
            options.Authority = authority;
            options.RequireHttpsMetadata = true;
            options.MapInboundClaims = false;
            options.IncludeErrorDetails = false;
            options.SaveToken = false;
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = authority,
                ValidateAudience = true,
                ValidAudience = audience,
                RequireSignedTokens = true,
                ValidateIssuerSigningKey = true,
                ValidateLifetime = true,
                RequireExpirationTime = true,
                ClockSkew = TimeSpan.Zero,
                ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            };
            options.Events = new JwtBearerEvents
            {
                OnTokenValidated = context =>
                {
                    var clientId = context.Principal?.FindFirst("azp")?.Value;
                    if (!string.IsNullOrWhiteSpace(clientId))
                    {
                        var allowed = context.Principal!.FindAll("azp").Select(claim => claim.Value).SequenceEqual([permittedClient], StringComparer.Ordinal)
                            && context.Principal.FindAll("scope")
                            .SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                            .Contains(scope, StringComparer.Ordinal);
                        context.HttpContext.Features.Set(new CandidateServiceCaller(clientId, allowed, QueryZone: queryZone));
                    }
                    return Task.CompletedTask;
                },
            };
        });
        return true;
    }
}
