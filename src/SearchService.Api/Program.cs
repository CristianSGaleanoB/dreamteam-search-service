using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using SearchService.Infrastructure.SearchEngine;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
var healthChecks = builder.Services.AddHealthChecks();
if (builder.Configuration.GetSection(SearchEngineOptions.SectionName).Exists())
{
    builder.Services.AddSearchEngine(builder.Configuration);
    healthChecks.AddCheck<SearchEngineHealthCheck>("search-engine", tags: ["ready"]);
}
else
{
    healthChecks.AddCheck("search-engine", () => HealthCheckResult.Unhealthy("Search engine is not configured."), tags: ["ready"]);
}

var app = builder.Build();

app.MapControllers();

app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });

app.Run();
