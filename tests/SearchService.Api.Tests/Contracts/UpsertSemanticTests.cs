using System.Text.Json.Nodes;

namespace SearchService.Api.Tests.Contracts;

/// <summary>
/// Checks single-event invariants from the draft contract. JSON Schema and
/// OpenAPI validation still require independent validators; these tests do not
/// implement those specifications or prove event ordering over time.
/// </summary>
public class UpsertSemanticTests
{
    private static readonly string s_examplePath = FindExamplePath();

    [Fact]
    public void ValidExample_HasConsistentEnvelopeAndPayload()
    {
        var upsert = ReadExample();

        Assert.Empty(FindSemanticErrors(upsert));
    }

    [Theory]
    [InlineData("rootDocumentId")]
    [InlineData("revision")]
    public void DifferentEnvelopeValue_IsReported(string field)
    {
        var upsert = ReadExample();
        upsert[field] = upsert[field]!.GetValue<long>() + 1;

        Assert.Contains($"{field} mismatch", FindSemanticErrors(upsert));
    }

    [Fact]
    public void NoteCountMismatch_IsReported()
    {
        var upsert = ReadExample();
        upsert["payload"]!["numNotes"] = 99;

        Assert.Contains("numNotes mismatch", FindSemanticErrors(upsert));
    }

    [Fact]
    public void EffectiveVersionCannotBeTheRoot()
    {
        var upsert = ReadExample();
        upsert["payload"]!["effectiveContentVersionId"] = upsert["rootDocumentId"]!.GetValue<long>();

        Assert.Contains("effective version is root", FindSemanticErrors(upsert));
    }

    private static JsonObject ReadExample() =>
        JsonNode.Parse(File.ReadAllText(s_examplePath))!.AsObject();

    private static List<string> FindSemanticErrors(JsonObject upsert)
    {
        var payload = upsert["payload"]!.AsObject();
        List<string> errors = [];
        foreach (var field in new[] { "rootDocumentId", "revision" })
        {
            if (upsert[field]!.GetValue<long>() != payload[field]!.GetValue<long>())
            {
                errors.Add($"{field} mismatch");
            }
        }

        if (payload["numNotes"]!.GetValue<int>() != payload["notes"]!.AsArray().Count)
        {
            errors.Add("numNotes mismatch");
        }

        if (payload["effectiveContentVersionId"] is JsonNode version &&
            version.GetValue<long>() == payload["rootDocumentId"]!.GetValue<long>())
        {
            errors.Add("effective version is root");
        }

        return errors;
    }

    private static string FindExamplePath()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "docs", "interfaces", "search", "examples", "index-upsert-valid.json");
            if (File.Exists(path))
            {
                return path;
            }
        }

        throw new FileNotFoundException("The Search contract example directory was not found.");
    }
}
