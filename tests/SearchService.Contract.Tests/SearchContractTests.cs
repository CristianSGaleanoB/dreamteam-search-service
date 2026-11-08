using System.Text.Json;
using System.Text.Json.Nodes;
using SearchService.Contract.Tests.Fixtures;

namespace SearchService.Contract.Tests;

public sealed class SearchContractTests
{
    [Fact]
    public void Local_v1_examples_conform_to_their_strict_schemas()
    {
        Assert.Empty(ValidateEvent("search-projection-upsert.v1", "search-projection-upsert"));
        Assert.Empty(ValidateEvent("search-projection-delete.v1", "search-projection-delete"));
        Assert.Empty(ValidateQuery("search-query-request.v1", "search-query-request"));
        Assert.Empty(ValidateQuery("search-query-response.v1", "search-query-response"));
        Assert.Empty(ValidateQuery("search-query-response.v1", "search-query-zero-results"));
    }

    [Fact]
    public void Projection_events_preserve_identity_correlation_idempotency_and_versioning()
    {
        using var upsert = ContractFixture.ReadEventExample("search-projection-upsert");
        using var delete = ContractFixture.ReadEventExample("search-projection-delete");

        Assert.Equal("search.projection-upsert", upsert.RootElement.GetProperty("eventType").GetString());
        Assert.Equal("search.projection-delete", delete.RootElement.GetProperty("eventType").GetString());
        Assert.Equal("1.0", upsert.RootElement.GetProperty("schemaVersion").GetString());
        Assert.Equal("1.0", delete.RootElement.GetProperty("schemaVersion").GetString());
        Assert.Equal(upsert.RootElement.GetProperty("correlationId").GetString(), delete.RootElement.GetProperty("correlationId").GetString());
        Assert.NotEqual(upsert.RootElement.GetProperty("idempotencyKey").GetString(), delete.RootElement.GetProperty("idempotencyKey").GetString());
        Assert.True(delete.RootElement.GetProperty("payload").GetProperty("documentVersion").GetInt32()
            > upsert.RootElement.GetProperty("payload").GetProperty("documentVersion").GetInt32());
    }

    [Theory]
    [InlineData("documentBytes", "base64-document")]
    [InlineData("archiveBytes", "base64-archive")]
    [InlineData("binary", "base64-document")]
    [InlineData("contentEncoding", "base64")]
    [InlineData("contentTransferEncoding", "base64")]
    public void Upsert_rejects_binary_fields_and_content_encoding_metadata(string propertyName, string value)
    {
        using var schema = ContractFixture.ReadEventSchema("search-projection-upsert.v1");
        using var example = ContractFixture.ReadEventExample("search-projection-upsert");
        using var message = WithPayloadProperty(example.RootElement, propertyName, JsonValue.Create(value)!);

        var errors = ContractValidator.Validate(schema.RootElement, message.RootElement);

        Assert.Contains(errors, error => error.Contains($"$.payload.{propertyName}", StringComparison.Ordinal));
    }

    [Fact]
    public void Upsert_treats_content_as_searchable_text_without_inspecting_its_character_pattern()
    {
        using var schema = ContractFixture.ReadEventSchema("search-projection-upsert.v1");
        using var example = ContractFixture.ReadEventExample("search-projection-upsert");
        using var message = WithPayloadProperty(example.RootElement, "content", JsonValue.Create("VGhpcyB0ZXh0IGNhbiByZXNlbWJsZSBCYXNlNjQ=")!);

        Assert.Empty(ContractValidator.Validate(schema.RootElement, message.RootElement));
    }

    [Fact]
    public void Delete_rejects_projected_content_and_requires_a_document_version()
    {
        using var schema = ContractFixture.ReadEventSchema("search-projection-delete.v1");
        using var example = ContractFixture.ReadEventExample("search-projection-delete");
        using var withContent = WithPayloadProperty(example.RootElement, "content", JsonValue.Create("not valid on delete")!);
        using var withoutVersion = WithoutPayloadProperty(example.RootElement, "documentVersion");

        Assert.Contains(ContractValidator.Validate(schema.RootElement, withContent.RootElement), error => error.Contains("$.payload.content", StringComparison.Ordinal));
        Assert.Contains(ContractValidator.Validate(schema.RootElement, withoutVersion.RootElement), error => error.Contains("$.payload.documentVersion", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("FULL_TEXT")]
    [InlineData("PHRASE")]
    [InlineData("SEMANTIC")]
    [InlineData("HYBRID")]
    public void Query_request_accepts_each_supported_mode(string mode)
    {
        using var schema = ContractFixture.ReadQuerySchema("search-query-request.v1");
        using var example = ContractFixture.ReadQueryExample("search-query-request");
        using var message = WithProperty(example.RootElement, "mode", JsonValue.Create(mode)!);

        Assert.Empty(ContractValidator.Validate(schema.RootElement, message.RootElement));
    }

    [Fact]
    public void Query_request_accepts_metadata_filters_and_highlight_preference()
    {
        using var schema = ContractFixture.ReadQuerySchema("search-query-request.v1");
        using var example = ContractFixture.ReadQueryExample("search-query-request");
        using var message = WithProperty(example.RootElement, "filters", new JsonObject
        {
            ["tags"] = new JsonArray("finance"),
            ["correspondent"] = "Acme Corp",
            ["documentType"] = "invoice",
            ["createdAfter"] = "2026-01-01T00:00:00Z",
        });
        using var highlightedMessage = WithProperty(message.RootElement, "includeHighlights", JsonValue.Create(true)!);

        Assert.Empty(ContractValidator.Validate(schema.RootElement, highlightedMessage.RootElement));
    }

    [Fact]
    public void Query_request_rejects_duplicate_tag_filters()
    {
        using var schema = ContractFixture.ReadQuerySchema("search-query-request.v1");
        using var example = ContractFixture.ReadQueryExample("search-query-request");
        using var message = WithProperty(example.RootElement, "filters", new JsonObject
        {
            ["tags"] = new JsonArray("finance", "finance"),
        });

        Assert.Contains(ContractValidator.Validate(schema.RootElement, message.RootElement), error => error.Contains("$.filters.tags", StringComparison.Ordinal));
    }

    [Fact]
    public void Query_request_rejects_unknown_mode_and_invalid_paging()
    {
        using var schema = ContractFixture.ReadQuerySchema("search-query-request.v1");
        using var example = ContractFixture.ReadQueryExample("search-query-request");
        using var unknownMode = WithProperty(example.RootElement, "mode", JsonValue.Create("UNSUPPORTED")!);
        using var invalidPage = WithProperty(example.RootElement, "page", JsonValue.Create(0)!);
        using var oversizedPage = WithProperty(example.RootElement, "pageSize", JsonValue.Create(101)!);

        Assert.Contains(ContractValidator.Validate(schema.RootElement, unknownMode.RootElement), error => error.Contains("$.mode", StringComparison.Ordinal));
        Assert.Contains(ContractValidator.Validate(schema.RootElement, invalidPage.RootElement), error => error.Contains("$.page", StringComparison.Ordinal));
        Assert.Contains(ContractValidator.Validate(schema.RootElement, oversizedPage.RootElement), error => error.Contains("$.pageSize", StringComparison.Ordinal));
    }

    [Fact]
    public void Query_response_preserves_candidate_order_score_rank_and_highlights()
    {
        using var schema = ContractFixture.ReadQuerySchema("search-query-response.v1");
        using var response = ContractFixture.ReadQueryExample("search-query-response");

        Assert.Empty(ContractValidator.Validate(schema.RootElement, response.RootElement));
        var hits = response.RootElement.GetProperty("hits").EnumerateArray().ToArray();
        Assert.Equal(["42", "84"], hits.Select(hit => hit.GetProperty("documentId").GetString()));
        Assert.Equal([1, 2], hits.Select(hit => hit.GetProperty("rank").GetInt32()));
        Assert.True(hits[0].GetProperty("score").GetDouble() > hits[1].GetProperty("score").GetDouble());
        Assert.All(hits, hit => Assert.NotEmpty(hit.GetProperty("highlights").GetProperty("content").EnumerateArray()));
    }

    [Fact]
    public void Query_response_represents_zero_results_without_permission_claims()
    {
        using var schema = ContractFixture.ReadQuerySchema("search-query-response.v1");
        using var response = ContractFixture.ReadQueryExample("search-query-zero-results");
        using var withUserId = WithProperty(response.RootElement, "userId", JsonValue.Create("not-a-search-concern")!);

        Assert.Empty(ContractValidator.Validate(schema.RootElement, response.RootElement));
        Assert.Equal(0, response.RootElement.GetProperty("totalHits").GetInt32());
        Assert.Empty(response.RootElement.GetProperty("hits").EnumerateArray());
        Assert.Contains(ContractValidator.Validate(schema.RootElement, withUserId.RootElement), error => error.Contains("$.userId", StringComparison.Ordinal));
    }

    private static IReadOnlyList<string> ValidateEvent(string schemaName, string exampleName)
    {
        using var schema = ContractFixture.ReadEventSchema(schemaName);
        using var example = ContractFixture.ReadEventExample(exampleName);
        return ContractValidator.Validate(schema.RootElement, example.RootElement);
    }

    private static IReadOnlyList<string> ValidateQuery(string schemaName, string exampleName)
    {
        using var schema = ContractFixture.ReadQuerySchema(schemaName);
        using var example = ContractFixture.ReadQueryExample(exampleName);
        return ContractValidator.Validate(schema.RootElement, example.RootElement);
    }

    private static JsonDocument WithProperty(JsonElement message, string propertyName, JsonNode value)
    {
        var copy = JsonNode.Parse(message.GetRawText())!.AsObject();
        copy[propertyName] = value;
        return JsonDocument.Parse(copy.ToJsonString());
    }

    private static JsonDocument WithPayloadProperty(JsonElement message, string propertyName, JsonNode value)
    {
        var copy = JsonNode.Parse(message.GetRawText())!.AsObject();
        copy["payload"]!.AsObject()[propertyName] = value;
        return JsonDocument.Parse(copy.ToJsonString());
    }

    private static JsonDocument WithoutPayloadProperty(JsonElement message, string propertyName)
    {
        var copy = JsonNode.Parse(message.GetRawText())!.AsObject();
        copy["payload"]!.AsObject().Remove(propertyName);
        return JsonDocument.Parse(copy.ToJsonString());
    }
}
