using System.Text.Json;
using System.Text.Json.Nodes;
using SearchService.Api.Tests.Contracts;
using SearchService.Application.Indexing;

namespace SearchService.Api.Tests;

public class IndexingValidationTests
{
    [Theory]
    [InlineData("index-upsert-valid")]
    [InlineData("index-delete-valid")]
    public void Canonical_event_is_accepted(string example)
    {
        Assert.True(IndexingValidation.TryValidate(ContractTestData.Example(example), out _));
    }

    [Theory]
    [InlineData("rootDocumentId")]
    [InlineData("revision")]
    public void Envelope_and_payload_identity_must_match(string field)
    {
        var value = Example("index-upsert-valid");
        value[field] = value[field]!.GetValue<long>() + 1;
        Assert.False(IndexingValidation.TryValidate(JsonSerializer.SerializeToElement(value), out _));
    }

    [Fact]
    public void Invalid_projection_and_semantic_invariants_are_rejected()
    {
        var value = Example("index-upsert-valid");
        value["payload"]!["numNotes"] = 99;
        Assert.False(IndexingValidation.TryValidate(JsonSerializer.SerializeToElement(value), out _));
        value = Example("index-upsert-valid");
        value["payload"]!["effectiveContentVersionId"] = value["rootDocumentId"]!.GetValue<long>();
        Assert.False(IndexingValidation.TryValidate(JsonSerializer.SerializeToElement(value), out _));
        value = Example("index-upsert-valid");
        value["payload"]!.AsObject().Remove("title");
        Assert.False(IndexingValidation.TryValidate(JsonSerializer.SerializeToElement(value), out _));
        value = Example("index-upsert-valid");
        value["payload"]!["effectiveContentVersionId"] = null;
        Assert.False(IndexingValidation.TryValidate(JsonSerializer.SerializeToElement(value), out _));
    }

    [Fact]
    public void Equivalent_json_integer_representations_are_accepted()
    {
        var original = JsonSerializer.Serialize(Example("index-upsert-valid"));
        var json = original
            .Replace("\"rootDocumentId\":42", "\"rootDocumentId\":42.0", StringComparison.Ordinal)
            .Replace("\"revision\":4", "\"revision\":4.0", StringComparison.Ordinal)
            .Replace("\"numNotes\":2", "\"numNotes\":2.0", StringComparison.Ordinal);
        Assert.Contains("\"rootDocumentId\":42.0", json, StringComparison.Ordinal);
        Assert.Contains("\"revision\":4.0", json, StringComparison.Ordinal);
        Assert.Contains("\"numNotes\":2.0", json, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(json);
        Assert.True(IndexingValidation.TryValidate(document.RootElement, out _));
    }

    [Fact]
    public void Long_fractional_values_are_not_rounded_into_integers()
    {
        using var number = JsonDocument.Parse("1.00000000000000000000000000001");
        Assert.False(IndexingValidation.TryReadInt64(number.RootElement, out _));
    }

    [Theory]
    [InlineData("42.0", true, 42L)]
    [InlineData("1e3", true, 1000L)]
    [InlineData("100e-2", true, 1L)]
    [InlineData("0e999999999999999", true, 0L)]
    [InlineData("9223372036854775807.0", true, long.MaxValue)]
    [InlineData("-9223372036854775808.0", true, long.MinValue)]
    [InlineData("9223372036854775808.0", false, 0L)]
    [InlineData("1e-30", false, 0L)]
    public void Integer_conversion_is_exact(string json, bool valid, long expected)
    {
        using var number = JsonDocument.Parse(json);
        Assert.Equal(valid, IndexingValidation.TryReadInt64(number.RootElement, out var actual));
        if (valid) { Assert.Equal(expected, actual); }
    }

    [Fact]
    public void Unknown_event_type_and_unexpected_fields_are_rejected()
    {
        var value = Example("index-delete-valid");
        value["eventType"] = "other";
        Assert.False(IndexingValidation.TryValidate(JsonSerializer.SerializeToElement(value), out _));
        value = Example("index-delete-valid");
        value["payload"] = new JsonObject();
        Assert.False(IndexingValidation.TryValidate(JsonSerializer.SerializeToElement(value), out _));
    }

    private static JsonObject Example(string name) => JsonNode.Parse(ContractTestData.Example(name).GetRawText())!.AsObject();
}
