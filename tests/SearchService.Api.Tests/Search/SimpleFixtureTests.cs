using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SearchService.Api.Tests.Contracts;
using SearchService.Application.Search;
using SearchService.Infrastructure.SearchEngine.Queries;

namespace SearchService.Api.Tests.Search;

public class SimpleFixtureTests
{
    [Fact]
    public void TranslateFixtureBatch()
    {
        string path = Path.Combine(ContractTestData.Root, "../../../tests/SearchService.Api.Tests/Search/Fixtures/simple-search.json");
        using var fixture = JsonDocument.Parse(File.ReadAllBytes(path));
        int size = fixture.RootElement.GetProperty("documents").GetArrayLength();
        var cases = fixture.RootElement.GetProperty("cases");
        Assert.InRange(size, 1, 1000);
        Assert.NotEqual(0, cases.GetArrayLength());

        var batch = new StringBuilder();
        foreach (var item in cases.EnumerateArray())
        {
            var mode = item.GetProperty("mode").GetString() switch
            {
                "TEXT" => SearchMode.Text,
                "TITLE" => SearchMode.Title,
                _ => throw new InvalidDataException("Expected a simple fixture mode."),
            };
            var request = new TextCandidateRequest(mode, item.GetProperty("queryText").GetString()!, size);
            Assert.Empty(CandidateValidation.Validate(request));
            var query = SimpleQueryTranslation.Translate(SimpleQueryCompiler.Compile(request));
            Assert.Single(query);
            var body = new JsonObject
            {
                ["_source"] = new JsonArray("root_id"),
                ["size"] = size,
                ["track_total_hits"] = true,
                ["query"] = query,
            };
            batch.Append("{}\n").Append(body.ToJsonString()).Append('\n');
        }

        if (Environment.GetEnvironmentVariable("SIMPLE_MSEARCH_OUTPUT") is { Length: > 0 } output)
        {
            File.WriteAllText(output, batch.ToString());
        }
    }
}
