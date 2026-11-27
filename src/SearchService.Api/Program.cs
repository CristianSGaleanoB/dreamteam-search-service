using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using SearchService.Api;
using SearchService.Infrastructure.Messaging;
using SearchService.Infrastructure.SearchEngine;
using SearchService.Infrastructure.SearchIndex;

var initializeIndex = args.Length == 1 && args[0] == "--initialize-search-index";
var prepareIndex = args.Length == 1 && args[0] == "--prepare-search-index";
var administrative = args.Length > 0 && args[0] is "--indexing-status" or "--replay-indexing";
var builder = WebApplication.CreateBuilder(initializeIndex || prepareIndex || administrative ? [] : args);
if (administrative)
{
    try
    {
        var options = builder.Configuration.GetSection(IndexingConsumerOptions.Section).Get<IndexingConsumerOptions>()
            ?? throw new InvalidOperationException();
        options.Enabled = true;
        if (!new IndexingConsumerOptionsValidator(builder.Environment).Validate(null, options).Succeeded ||
            !options.Tls || (args[0] == "--indexing-status" ? args.Length != 1 : args.Length != 2))
        {
            throw new InvalidOperationException();
        }
        await using var stream = new ValkeyIndexingStream(Microsoft.Extensions.Options.Options.Create(options));
        if (args.Length == 1)
        {
            Console.WriteLine(await stream.StatusAsync(CancellationToken.None));
        }
        else
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(args[1], @"\A[0-9]{1,20}-[0-9]{1,20}\z"))
            {
                throw new ArgumentException();
            }
            Console.WriteLine($"Replay of {args[1]} published as {await stream.ReplayAsync(args[1], CancellationToken.None)}");
        }
    }
    catch (Exception)
    {
        Console.Error.WriteLine("Indexing command unconfirmed. Check configuration, broker authorization and source retention.");
        Environment.ExitCode = 1;
    }
    return;
}

builder.Services.AddControllers();
builder.Services.AddSearchEngine(builder.Configuration);
if (!initializeIndex && !prepareIndex)
{
    builder.Services.AddIndexingConsumer(builder.Configuration);
}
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

app.MapControllers();
app.MapPost("/api/v1/search/candidates", (Delegate)CandidateEndpoint.HandleAsync);

app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });

app.Run();
