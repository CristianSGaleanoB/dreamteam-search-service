using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using SearchService.Infrastructure.SearchEngine;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
builder.Services.AddSearchEngine(builder.Configuration);
builder.Services.AddHealthChecks().AddCheck<SearchEngineHealthCheck>("search-engine", tags: ["ready"]);

var app = builder.Build();

app.MapControllers();

app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });

app.Run();
