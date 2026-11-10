using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using YamlDotNet.Serialization;

namespace SearchService.Api.Tests.Contracts;

internal static class ContractTestData
{
    internal static readonly string Root = FindRoot();
    internal static readonly string Examples = Path.Combine(Root, "examples");
    internal static readonly JsonObject Api = ReadApi();
    private static readonly Dictionary<string, JsonSchema> s_indexSchemas = LoadIndexSchemas();
    internal static readonly EvaluationOptions EvaluateOptions = new()
    {
        RequireFormatValidation = true,
        OutputFormat = OutputFormat.List,
    };

    internal static JsonElement ReadJson(string path) =>
        JsonSerializer.SerializeToElement(JsonNode.Parse(File.ReadAllText(path)));

    internal static JsonElement Example(string name) =>
        ReadJson(Path.Combine(Examples, name + ".json"));

    internal static JsonSchema IndexSchema(string name) => s_indexSchemas[name];

    internal static JsonSchema ApiSchema(string name)
    {
        var wrapper = new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["$ref"] = "#/components/schemas/" + name,
            ["components"] = Api["components"]!.DeepClone(),
        };
        return JsonSchema.Build(JsonSerializer.SerializeToElement(wrapper), NewBuildOptions());
    }

    internal static EvaluationResults Evaluate(JsonSchema schema, JsonElement instance) =>
        schema.Evaluate(instance, EvaluateOptions);

    private static Dictionary<string, JsonSchema> LoadIndexSchemas()
    {
        var options = NewBuildOptions();
        // Register the referenced schema before building UPSERT. Unknown URIs
        // throw rather than falling back to a network request.
        var schemas = new Dictionary<string, JsonSchema>();
        foreach (var name in new[] { "search-document", "search-upsert", "search-delete" })
        {
            schemas[name] = JsonSchema.FromFile(Path.Combine(Root, name + ".v1.schema.json"), options);
        }
        return schemas;
    }

    private static BuildOptions NewBuildOptions() => new()
    {
        Dialect = Dialect.Draft202012,
        SchemaRegistry = new SchemaRegistry
        {
            Fetch = (uri, _) => throw new InvalidOperationException($"Unregistered schema URI: {uri}"),
        },
    };

    private static JsonObject ReadApi()
    {
        var yaml = File.ReadAllText(Path.Combine(Root, "search-api.v1.yaml"));
        var deserializer = new DeserializerBuilder().WithAttemptingUnquotedStringTypeDeserialization().Build();
        var serializer = new SerializerBuilder().JsonCompatible().Build();
        return JsonNode.Parse(serializer.Serialize(deserializer.Deserialize<object>(yaml)))!.AsObject();
    }

    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "docs", "interfaces", "search");
            if (File.Exists(Path.Combine(path, "search-api.v1.yaml")))
            {
                return path;
            }
        }
        throw new DirectoryNotFoundException("Search contract directory not found.");
    }
}
