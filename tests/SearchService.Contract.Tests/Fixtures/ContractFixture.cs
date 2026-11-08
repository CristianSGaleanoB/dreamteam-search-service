using System.Text.Json;

namespace SearchService.Contract.Tests.Fixtures;

internal static class ContractFixture
{
    public static JsonDocument ReadEventSchema(string name) => Read(Path.Combine("contracts", "events", $"{name}.schema.json"));

    public static JsonDocument ReadQuerySchema(string name) => Read(Path.Combine("contracts", "queries", $"{name}.schema.json"));

    public static JsonDocument ReadEventExample(string name) => Read(Path.Combine("contracts", "events", "examples", $"{name}.example.json"));

    public static JsonDocument ReadQueryExample(string name) => Read(Path.Combine("contracts", "queries", "examples", $"{name}.example.json"));

    private static JsonDocument Read(string relativePath) => JsonDocument.Parse(File.ReadAllText(Path.Combine(SearchServiceRoot(), relativePath)));

    private static string SearchServiceRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "SearchService.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new InvalidOperationException("SearchService.slnx was not found above the test output.");
    }
}
