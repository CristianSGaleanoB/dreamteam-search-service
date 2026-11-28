using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using SearchService.Application.Indexing;

namespace SearchService.Api.Tests.Contracts;

public class SearchIndexingContractTests
{
    [Theory]
    [InlineData("search-document")]
    [InlineData("search-upsert")]
    [InlineData("search-delete")]
    public void Schema_IsValidDraft202012(string name)
    {
        var source = ContractTestData.ReadJson(Path.Combine(ContractTestData.Root, name + ".v1.schema.json"));
        Assert.Equal("https://json-schema.org/draft/2020-12/schema", source.GetProperty("$schema").GetString());
        Assert.True(ContractTestData.Evaluate(MetaSchemas.Draft202012, source).IsValid);
    }

    [Theory]
    [InlineData("index-root-valid", "search-document")]
    [InlineData("index-ocr-valid", "search-document")]
    [InlineData("index-upsert-valid", "search-upsert")]
    [InlineData("index-delete-valid", "search-delete")]
    public void PositiveExamples_ValidateWithLocalReferences(string example, string schema)
    {
        Assert.True(ContractTestData.Evaluate(ContractTestData.IndexSchema(schema), ContractTestData.Example(example)).IsValid);
    }

    [Theory]
    [InlineData("index-upsert-invalid-payload", "search-upsert", "required")]
    [InlineData("index-upsert-invalid-version", "search-upsert", "const")]
    [InlineData("index-upsert-invalid-id", "search-upsert", "minimum")]
    [InlineData("index-delete-invalid-revision", "search-delete", "minimum")]
    [InlineData("index-delete-invalid-payload", "search-delete", "additionalProperties")]
    public void NegativeExamples_FailForExpectedKeyword(string example, string schema, string keyword)
    {
        var result = ContractTestData.Evaluate(ContractTestData.IndexSchema(schema), ContractTestData.Example(example));
        Assert.False(result.IsValid);
        Assert.True(result.Errors?.ContainsKey(keyword) == true ||
                    result.Details!.Any(detail => detail.Errors?.ContainsKey(keyword) == true),
                    $"Expected schema keyword: {keyword}");
    }

    [Fact]
    public void Projection_NullEmptyAndForbiddenPermissions_AreValidated()
    {
        var schema = ContractTestData.IndexSchema("search-document");
        var document = JsonNode.Parse(ContractTestData.Example("index-root-valid").GetRawText())!.AsObject();
        document["originalFilename"] = "";
        Assert.True(ContractTestData.Evaluate(schema, JsonSerializer.SerializeToElement(document)).IsValid);
        document["effectiveContentVersionIndex"] = 1;
        Assert.False(ContractTestData.Evaluate(schema, JsonSerializer.SerializeToElement(document)).IsValid);
        document["effectiveContentVersionIndex"] = null;
        document["permissions"] = new JsonObject();
        Assert.False(ContractTestData.Evaluate(schema, JsonSerializer.SerializeToElement(document)).IsValid);
    }

    [Theory]
    [InlineData("{}", true)]
    [InlineData("""{"ownerId":null,"viewerUserIds":[],"viewerGroupIds":[]}""", true)]
    [InlineData("""{"ownerId":7,"viewerUserIds":[8],"viewerGroupIds":[2]}""", true)]
    [InlineData("""{"ownerId":7}""", false)]
    [InlineData("""{"viewerUserIds":[]}""", false)]
    [InlineData("""{"viewerGroupIds":[]}""", false)]
    [InlineData("""{"ownerId":7,"viewerUserIds":[]}""", false)]
    [InlineData("""{"ownerId":7,"viewerGroupIds":[]}""", false)]
    [InlineData("""{"viewerUserIds":[],"viewerGroupIds":[]}""", false)]
    [InlineData("""{"ownerId":0,"viewerUserIds":[],"viewerGroupIds":[]}""", false)]
    [InlineData("""{"ownerId":"7","viewerUserIds":[],"viewerGroupIds":[]}""", false)]
    [InlineData("""{"ownerId":7,"viewerUserIds":null,"viewerGroupIds":[]}""", false)]
    [InlineData("""{"ownerId":7,"viewerUserIds":[0],"viewerGroupIds":[]}""", false)]
    [InlineData("""{"ownerId":7,"viewerUserIds":[],"viewerGroupIds":[null]}""", false)]
    [InlineData("""{"ownerId":7,"viewerUserIds":[],"viewerGroupIds":[1.5]}""", false)]
    public void Projection_PermissionFields_ArePresentTogetherOrAbsent(string permissions, bool valid)
    {
        var upsert = JsonNode.Parse(ContractTestData.Example("index-upsert-valid").GetRawText())!.AsObject();
        var payload = upsert["payload"]!.AsObject();
        foreach (var name in new[] { "ownerId", "viewerUserIds", "viewerGroupIds" }) { payload.Remove(name); }
        foreach (var (name, value) in JsonNode.Parse(permissions)!.AsObject()) { payload[name] = value?.DeepClone(); }
        var envelope = JsonSerializer.SerializeToElement(upsert);

        Assert.Equal(valid, ContractTestData.Evaluate(ContractTestData.IndexSchema("search-upsert"), envelope).IsValid);
        // The consumer validates with the schemas embedded in the service.
        Assert.Equal(valid, IndexingValidation.TryValidate(envelope, out _));
    }

    [Fact]
    public void UpsertExample_CarriesThePermissionFields_AndRootExampleOmitsThem()
    {
        var payload = ContractTestData.Example("index-upsert-valid").GetProperty("payload");
        var root = ContractTestData.Example("index-root-valid");
        foreach (var name in new[] { "ownerId", "viewerUserIds", "viewerGroupIds" })
        {
            Assert.True(payload.TryGetProperty(name, out _), name);
            Assert.False(root.TryGetProperty(name, out _), name);
        }
    }

    [Theory]
    [InlineData("eventId", "not-a-uuid")]
    [InlineData("occurredAt", "not-a-date")]
    public void Formats_AreAsserted(string property, string invalid)
    {
        var value = JsonNode.Parse(ContractTestData.Example("index-upsert-valid").GetRawText())!.AsObject();
        value[property] = invalid;
        Assert.False(ContractTestData.Evaluate(ContractTestData.IndexSchema("search-upsert"), JsonSerializer.SerializeToElement(value)).IsValid);
    }

    [Theory]
    [InlineData("2024-01-01T00:00:00.123456Z", true)]
    [InlineData("2024-01-01T02:00:00.123456+02:00", true)]
    [InlineData("2024-01-01T00:00:00.1234567Z", false)]
    public void Timestamp_contract_limits_fractional_precision(string timestamp, bool expected)
    {
        var value = JsonNode.Parse(ContractTestData.Example("index-upsert-valid").GetRawText())!.AsObject();
        value["payload"]!["added"] = timestamp;
        value["payload"]!["modified"] = timestamp;
        Assert.Equal(expected, ContractTestData.Evaluate(ContractTestData.IndexSchema("search-upsert"),
            JsonSerializer.SerializeToElement(value)).IsValid);
    }

    [Theory]
    [InlineData("documentBytes")]
    [InlineData("archiveBytes")]
    [InlineData("binary")]
    [InlineData("contentEncoding")]
    [InlineData("contentTransferEncoding")]
    public void Projection_RejectsBinaryFieldsAndEncodingMetadata(string property)
    {
        var upsert = JsonNode.Parse(ContractTestData.Example("index-upsert-valid").GetRawText())!.AsObject();
        upsert["payload"]![property] = "base64";
        Assert.False(ContractTestData.Evaluate(ContractTestData.IndexSchema("search-upsert"), JsonSerializer.SerializeToElement(upsert)).IsValid);
    }

    [Fact]
    public void Projection_AcceptsSearchableTextThatResemblesBase64()
    {
        var upsert = JsonNode.Parse(ContractTestData.Example("index-upsert-valid").GetRawText())!.AsObject();
        upsert["payload"]!["effectiveContent"] = "VGhpcyBpcyBzZWFyY2hhYmxlIHRleHQ=";
        Assert.True(ContractTestData.Evaluate(ContractTestData.IndexSchema("search-upsert"), JsonSerializer.SerializeToElement(upsert)).IsValid);
    }

    [Theory]
    [InlineData("eventId")]
    [InlineData("eventType")]
    [InlineData("schemaVersion")]
    [InlineData("rootDocumentId")]
    [InlineData("revision")]
    [InlineData("occurredAt")]
    [InlineData("correlationId")]
    [InlineData("payload")]
    public void Upsert_RequiresEveryEnvelopeField(string property)
    {
        var upsert = JsonNode.Parse(ContractTestData.Example("index-upsert-valid").GetRawText())!.AsObject();
        upsert.Remove(property);
        Assert.False(ContractTestData.Evaluate(ContractTestData.IndexSchema("search-upsert"), JsonSerializer.SerializeToElement(upsert)).IsValid);
    }

    [Fact]
    public void Upsert_RejectsInvalidCorrelationId()
    {
        var upsert = JsonNode.Parse(ContractTestData.Example("index-upsert-valid").GetRawText())!.AsObject();
        upsert["correlationId"] = "not-a-uuid";
        Assert.False(ContractTestData.Evaluate(ContractTestData.IndexSchema("search-upsert"), JsonSerializer.SerializeToElement(upsert)).IsValid);
    }

    [Theory]
    [InlineData("eventId")]
    [InlineData("eventType")]
    [InlineData("schemaVersion")]
    [InlineData("rootDocumentId")]
    [InlineData("revision")]
    [InlineData("occurredAt")]
    [InlineData("correlationId")]
    public void Delete_RequiresEveryEnvelopeField(string property)
    {
        var delete = JsonNode.Parse(ContractTestData.Example("index-delete-valid").GetRawText())!.AsObject();
        delete.Remove(property);
        Assert.False(ContractTestData.Evaluate(ContractTestData.IndexSchema("search-delete"), JsonSerializer.SerializeToElement(delete)).IsValid);
    }

    [Theory]
    [InlineData("\"42\"")]
    [InlineData("9223372036854775808")]
    [InlineData("0")]
    public void RootId_RejectsWrongTypeAndOutOfRangeValues(string value)
    {
        var document = JsonNode.Parse(ContractTestData.Example("index-delete-valid").GetRawText())!.AsObject();
        document["rootDocumentId"] = JsonNode.Parse(value);
        Assert.False(ContractTestData.Evaluate(ContractTestData.IndexSchema("search-delete"), JsonSerializer.SerializeToElement(document)).IsValid);
    }

    [Theory]
    [InlineData("rootDocumentId")]
    [InlineData("revision")]
    public void EnvelopePayloadEquality_RequiresSemanticValidation(string field)
    {
        var upsert = JsonNode.Parse(ContractTestData.Example("index-upsert-valid").GetRawText())!.AsObject();
        upsert[field] = upsert[field]!.GetValue<long>() + 1;
        Assert.True(ContractTestData.Evaluate(ContractTestData.IndexSchema("search-upsert"), JsonSerializer.SerializeToElement(upsert)).IsValid);
        // UpsertSemanticTests covers rejection by a separate semantic check.
    }

    [Fact]
    public void Upsert_ReferencesLocalSearchDocument()
    {
        var schema = ContractTestData.ReadJson(Path.Combine(ContractTestData.Root, "search-upsert.v1.schema.json"));
        Assert.Equal("search-document.v1.schema.json", schema.GetProperty("properties").GetProperty("payload").GetProperty("$ref").GetString());
        Assert.True(ContractTestData.Evaluate(ContractTestData.IndexSchema("search-upsert"), ContractTestData.Example("index-upsert-valid")).IsValid);
    }

    [Fact]
    public void UnknownSchemaReference_IsRejectedWithoutNetwork()
    {
        var options = new BuildOptions
        {
            Dialect = Dialect.Draft202012,
            SchemaRegistry = new SchemaRegistry
            {
                Fetch = (uri, _) => throw new InvalidOperationException($"Blocked external schema: {uri}"),
            },
        };

        Assert.Throws<InvalidOperationException>(() =>
            JsonSchema.FromText("""{"$ref":"https://example.invalid/not-registered.json"}""", options));
    }
}
