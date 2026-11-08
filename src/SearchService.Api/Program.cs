using Microsoft.AspNetCore.Mvc;
using SearchService.Api.Controllers;
using SearchService.Application.Queries;
using SearchService.Infrastructure.Elasticsearch;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers()
    .ConfigureApiBehaviorOptions(options =>
    {
        // Binding failures must use the same problem body as every other 400 in the published contract.
        options.InvalidModelStateResponseFactory = context => new BadRequestObjectResult(
            new SearchController.ProblemBody(
                "invalid_request",
                "One or more query parameters have an invalid format."));
    });
builder.Services.AddHealthChecks();
var elasticsearchOptions = builder.Configuration
    .GetSection(ElasticsearchOptions.SectionName)
    .Get<ElasticsearchOptions>()
    ?? new ElasticsearchOptions();
var ollamaOptions = builder.Configuration
    .GetSection(OllamaOptions.SectionName)
    .Get<OllamaOptions>()
    ?? new OllamaOptions();
builder.Services.AddSingleton(elasticsearchOptions);
builder.Services.AddSingleton(ollamaOptions);
builder.Services.AddHttpClient<ITextEmbeddingProvider, OllamaEmbeddingProvider>(client =>
{
    client.BaseAddress = new Uri(ollamaOptions.Url);
});
builder.Services.AddHttpClient<ISearchQueryApplication, ElasticsearchSearchApplication>(client =>
{
    client.BaseAddress = new Uri(elasticsearchOptions.Url);
});
builder.Services.AddHttpClient<ElasticsearchIndexBootstrapper>(client =>
{
    client.BaseAddress = new Uri(elasticsearchOptions.Url);
});

var app = builder.Build();

if (args.Contains("--seed-elasticsearch", StringComparer.Ordinal))
{
    var bootstrapper = app.Services.GetRequiredService<ElasticsearchIndexBootstrapper>();
    await bootstrapper.RecreateIndexAsync(SearchProjectionFixture.Create(), CancellationToken.None);
    return;
}

app.MapControllers();

app.MapHealthChecks("/health");

app.Run();
