using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using SearchService.Api;
using SearchService.Infrastructure.SearchEngine;
using SearchService.Infrastructure.SearchIndex;

var initializeIndex = args.Length == 1 && args[0] == "--initialize-search-index";
var prepareIndex = args.Length == 1 && args[0] == "--prepare-search-index";
var builder = WebApplication.CreateBuilder(initializeIndex || prepareIndex ? [] : args);

builder.Services.AddControllers();
var searchAuthentication = builder.Services.AddSearchAuthentication(builder.Configuration);
builder.Services.AddSearchEngine(builder.Configuration);
builder.Services.AddHealthChecks().AddCheck<SearchEngineHealthCheck>("search-engine", tags: ["ready"]);

var app = builder.Build();

if (initializeIndex || prepareIndex)
{
    try
    {
        var health = new SearchEngineHealthCheck(
            app.Services.GetRequiredService<ISearchEngineTransport>(),
            app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<SearchEngineOptions>>());
        var bootstrap = new SearchIndexBootstrap(health, app.Services.GetRequiredService<ElasticsearchIndexManager>());
        var index = builder.Configuration["SearchIndex:Name"] ?? "paperless-search-v3-000001";
        if (prepareIndex)
        {
            await bootstrap.RunAsync(index, null, null, CancellationToken.None);
            Console.WriteLine("Search index generation prepared.");
        }
        else
        {
            var read = builder.Configuration["SearchIndex:ReadAlias"] ?? "paperless-search-read";
            var write = builder.Configuration["SearchIndex:WriteAlias"] ?? "paperless-search-write";
            await bootstrap.RunAsync(index, read, write, CancellationToken.None);
            Console.WriteLine("Search index initialized.");
        }
    }
    catch (SearchIndexException error)
    {
        Console.Error.WriteLine($"Search index initialization failed: {error.Message}");
        Environment.ExitCode = 1;
    }
    catch (SearchEngineConnectionException)
    {
        Console.Error.WriteLine("Search index initialization failed: unable to connect to the search engine.");
        Environment.ExitCode = 1;
    }
    catch (Exception)
    {
        Console.Error.WriteLine("Search index initialization failed. Check configuration and engine availability before retrying.");
        Environment.ExitCode = 1;
    }

    await app.DisposeAsync();
    return;
}

if (searchAuthentication) { app.UseAuthentication(); }
app.MapControllers();
app.MapPost("/api/v1/search/candidates", (Delegate)CandidateEndpoint.HandleAsync);

app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });

app.Run();
