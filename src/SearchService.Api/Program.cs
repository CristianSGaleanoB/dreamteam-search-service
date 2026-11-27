using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using SearchService.Api;
using SearchService.Infrastructure.Messaging;
using SearchService.Infrastructure.Reconstruction;
using SearchService.Infrastructure.SearchEngine;
using SearchService.Infrastructure.SearchIndex;

var initializeIndex = args.Length == 1 && args[0] == "--initialize-search-index";
var prepareIndex = args.Length == 1 && args[0] == "--prepare-search-index";
var administrative = args.Length > 0 && args[0] is "--indexing-status" or "--replay-indexing";
var reconstruction = args.Length > 0 && args[0] is "--reconstruct" or "--reconstruction-status" or "--abandon-reconstruction"
    or "--activate-reconstruction" or "--activation-status" or "--recover-activation";
var builder = WebApplication.CreateBuilder(initializeIndex || prepareIndex || administrative || reconstruction ? [] : args);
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
var searchAuthentication = builder.Services.AddSearchAuthentication(builder.Configuration);
builder.Services.AddSearchEngine(builder.Configuration);
if (!initializeIndex && !prepareIndex && !reconstruction)
{
    builder.Services.AddIndexingConsumer(builder.Configuration);
}
builder.Services.AddHealthChecks().AddCheck<SearchEngineHealthCheck>("search-engine", tags: ["ready"]);

var app = builder.Build();

if (reconstruction)
{
    try
    {
        var status = args[0] == "--reconstruction-status";
        var abandon = args[0] == "--abandon-reconstruction";
        var activate = args[0] == "--activate-reconstruction";
        var activationStatus = args[0] == "--activation-status";
        var recoverActivation = args[0] == "--recover-activation";
        var requiredArguments = args[0] switch
        {
            "--reconstruct" => 5,
            "--reconstruction-status" => 2,
            "--abandon-reconstruction" => 3,
            "--activate-reconstruction" => 10,
            "--activation-status" => 2,
            "--recover-activation" => 9,
            _ => -1,
        };
        if (args.Length != requiredArguments || !Guid.TryParseExact(args[1], "N", out var id))
        {
            throw new ArgumentException("Invalid reconstruction command arguments.");
        }

        var broker = builder.Configuration.GetSection(IndexingConsumerOptions.Section).Get<IndexingConsumerOptions>()
            ?? throw new InvalidOperationException();
        broker.Enabled = true;
        if (!new IndexingConsumerOptionsValidator(builder.Environment).Validate(null, broker).Succeeded)
        {
            throw new InvalidOperationException("Reconstruction broker configuration is invalid.");
        }

        await using var store = new ValkeyIndexingStream(Microsoft.Extensions.Options.Options.Create(broker));
        var ct = CancellationToken.None;
        var provider = SearchEngineOptionsValidator.ParseProvider(builder.Configuration["SearchEngine:Provider"]).ToString();
        var endpoint = builder.Configuration["SearchEngine:Endpoint"] ?? "";
        var environmentId = Reconstruction.CreateEnvironmentId(endpoint);
        var read = builder.Configuration["SearchIndex:ReadAlias"] ?? "paperless-search-read";
        var write = builder.Configuration["SearchIndex:WriteAlias"] ?? "paperless-search-write";

        if (activationStatus)
        {
            var activationJson = await store.ActivationStatusAsync(id, ct);
            if (activationJson is null)
            {
                Console.WriteLine("Unknown activation run.");
            }
            else
            {
                var run = System.Text.Json.JsonSerializer.Deserialize<ActivationRun>(activationJson)
                    ?? throw new InvalidDataException("Invalid activation state.");
                if (run.Id != id.ToString("N")
                    || run.Provider != provider
                    || run.EnvironmentId != environmentId
                    || run.ReadAlias != read
                    || run.WriteAlias != write)
                {
                    throw new InvalidDataException("Activation run belongs to a different engine or configuration.");
                }

                Console.WriteLine($"ownerActive={await store.IsActivationOwnerAsync(id, ct)}");
                Console.WriteLine(activationJson);
            }
        }
        else if (status)
        {
            var json = await store.RebuildStatusAsync(id, ct);
            if (json is null)
            {
                Console.WriteLine("Unknown reconstruction run.");
            }
            else
            {
                var run = System.Text.Json.JsonSerializer.Deserialize<RebuildRun>(json)
                    ?? throw new InvalidDataException("Invalid reconstruction state.");
                Reconstruction.ValidateRunIdentity(run, id, provider, environmentId, read, write);
                Console.WriteLine($"ownerActive={await store.IsRebuildOwnerAsync(id, ct)}");
                Console.WriteLine(json);
            }
        }
        else
        {
            var coordinator = new Reconstruction(
                app.Services.GetRequiredService<ISearchEngineTransport>(),
                app.Services.GetRequiredService<ElasticsearchIndexManager>(),
                new SearchIndexBootstrap(
                    new SearchEngineHealthCheck(
                        app.Services.GetRequiredService<ISearchEngineTransport>(),
                        app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<SearchEngineOptions>>()),
                    app.Services.GetRequiredService<ElasticsearchIndexManager>()),
                store,
                provider,
                endpoint,
                read,
                write,
                builder.Configuration["SearchIndex:Language"]);
            if (abandon)
            {
                if (args[2] != "--confirm-process-stopped")
                {
                    throw new ArgumentException("Offline process-stop confirmation is required.");
                }

                await coordinator.AbandonAsync(id, true, ct);
                Console.WriteLine($"Reconstruction recovery completed without deleting engine resources for run {id:N}.");
            }
            else if (activate || recoverActivation)
            {
                var expectedMode = activate
                    ? args[4] == "--mode" && args[5] == "fixture"
                    : args[3] == "--mode" && args[4] == "fixture";
                var expectedConfirmations = activate
                    ? args[6] == "--confirm-fixture-only"
                        && args[7] == "--confirm-writers-stopped"
                        && args[8] == "--confirm-publication-drained"
                        && args[9] == "--confirm-integrity-reviewed"
                    : args[2] == "--confirm-process-stopped"
                        && args[5] == "--confirm-fixture-only"
                        && args[6] == "--confirm-writers-stopped"
                        && args[7] == "--confirm-publication-drained"
                        && args[8] == "--confirm-integrity-reviewed";
                if (!expectedMode || !expectedConfirmations)
                {
                    throw new ArgumentException("Explicit fixture mode and all offline activation confirmations are required.");
                }

                var confirmations = new FixtureActivationConfirmations(true, true, true, true);
                var activation = new ReconstructionActivation(
                    app.Services.GetRequiredService<ISearchEngineTransport>(),
                    app.Services.GetRequiredService<ElasticsearchIndexManager>(),
                    store,
                    provider,
                    endpoint,
                    read,
                    write,
                    builder.Environment.IsDevelopment());
                if (activate)
                {
                    await activation.ActivateFixtureAsync(id, args[2], args[3], confirmations, ct);
                    Console.WriteLine($"Fixture generation activation completed for run {id:N}.");
                }
                else
                {
                    await activation.RecoverFixtureAsync(id, confirmations, true, ct);
                    Console.WriteLine($"Fixture generation activation recovery completed for run {id:N}.");
                }
            }
            else
            {
                using var feed = new FileReconstructionFeed(args[3], args[4]);
                await coordinator.RunAsync(id, args[2], feed, ct);
                Console.WriteLine($"Validated replacement for run {id:N}.");
            }
        }
    }
    catch (Exception error)
    {
        Console.Error.WriteLine($"Reconstruction command failed ({error.GetType().Name}). Check run status and engine/broker configuration.");
        Environment.ExitCode = 1;
    }
    await app.DisposeAsync();
    return;
}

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
