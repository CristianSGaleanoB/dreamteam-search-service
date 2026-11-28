using System.Text.Json;
using System.Text.Json.Nodes;

namespace SearchService.Api.Tests.Contracts;

public class SearchApiContractTests
{
    [Fact]
    public void QueryContractRequiresBearerAuthentication()
    {
        var scheme = ContractTestData.Api["components"]!["securitySchemes"]!["searchServiceBearer"]!;
        Assert.Equal("http", scheme["type"]!.GetValue<string>());
        Assert.Equal("bearer", scheme["scheme"]!.GetValue<string>());
        var requirements = ContractTestData.Api["security"]!.AsArray();
        Assert.Single(requirements);
        Assert.NotNull(requirements[0]!["searchServiceBearer"]);
        foreach (var path in ContractTestData.Api["paths"]!.AsObject())
        {
            foreach (var operation in path.Value!.AsObject())
            {
                Assert.False(operation.Value!.AsObject().ContainsKey("security"));
            }
        }
    }

    [Theory]
    [InlineData("text-request", "SearchCandidatesRequest")]
    [InlineData("title-request", "SearchCandidatesRequest")]
    [InlineData("advanced-request", "SearchCandidatesRequest")]
    [InlineData("more-like-request", "SearchCandidatesRequest")]
    [InlineData("empty-response", "SearchCandidatesResponse")]
    [InlineData("page-response", "SearchCandidatesResponse")]
    [InlineData("suggestions-request", "SuggestTermsRequest")]
    [InlineData("suggestions-response", "SuggestTermsResponse")]
    [InlineData("support-request", "SuggestionSupportRequest")]
    [InlineData("support-response", "SuggestionSupportResponse")]
    [InlineData("highlights-request", "GetHighlightsRequest")]
    [InlineData("highlights-response", "GetHighlightsResponse")]
    [InlineData("invalid-query-error", "ErrorResponse")]
    [InlineData("expired-cursor-error", "ErrorResponse")]
    public void PositiveExamples_Validate(string example, string schema)
    {
        Assert.True(ContractTestData.Evaluate(ContractTestData.ApiSchema(schema), ContractTestData.Example(example)).IsValid);
    }

    [Fact]
    public void MixedModes_FailOneOf()
    {
        var result = ContractTestData.Evaluate(ContractTestData.ApiSchema("SearchCandidatesRequest"), ContractTestData.Example("invalid-mixed-request"));
        Assert.False(result.IsValid);
        Assert.Contains(result.Details!, detail => detail.Errors?.ContainsKey("oneOf") == true);
    }

    [Theory]
    [InlineData("TEXT")]
    [InlineData("TITLE")]
    [InlineData("ADVANCED")]
    public void TextModes_EnforceLengthAndDiscriminator(string mode)
    {
        var schema = ContractTestData.ApiSchema("SearchCandidatesRequest");
        Assert.True(ContractTestData.Evaluate(schema, JsonSerializer.SerializeToElement(new { mode, queryText = new string('x', 4096), limit = 1 })).IsValid);
        Assert.False(ContractTestData.Evaluate(schema, JsonSerializer.SerializeToElement(new { mode, queryText = new string('x', 4097), limit = 1 })).IsValid);
    }

    [Fact]
    public void InvalidModeAndMissingSeed_AreRejected()
    {
        var schema = ContractTestData.ApiSchema("SearchCandidatesRequest");
        Assert.False(ContractTestData.Evaluate(schema, JsonSerializer.SerializeToElement(new { mode = "UNKNOWN", queryText = "x", limit = 1 })).IsValid);
        Assert.False(ContractTestData.Evaluate(schema, JsonSerializer.SerializeToElement(new { mode = "MORE_LIKE", limit = 1 })).IsValid);
    }

    [Fact]
    public void Discriminator_MapsEachModeToItsOwnVariant()
    {
        var discriminator = ContractTestData.Api["components"]!["schemas"]!["SearchCandidatesRequest"]!["discriminator"]!;
        Assert.Equal("mode", discriminator["propertyName"]!.GetValue<string>());
        var mapping = discriminator["mapping"]!;
        Assert.Equal("#/components/schemas/TextCandidatesRequest", mapping["TEXT"]!.GetValue<string>());
        Assert.Equal("#/components/schemas/TitleCandidatesRequest", mapping["TITLE"]!.GetValue<string>());
        Assert.Equal("#/components/schemas/AdvancedCandidatesRequest", mapping["ADVANCED"]!.GetValue<string>());
        Assert.Equal("#/components/schemas/MoreLikeCandidatesRequest", mapping["MORE_LIKE"]!.GetValue<string>());
    }

    [Fact]
    public void SuggestionContinuation_RequiresBothSessionAndCursor()
    {
        var schema = ContractTestData.ApiSchema("SuggestTermsRequest");
        var viewer = new { unrestricted = true };
        Assert.False(ContractTestData.Evaluate(schema, JsonSerializer.SerializeToElement(new { prefix = "in", limit = 1, viewer, cursor = "cursor" })).IsValid);
        Assert.False(ContractTestData.Evaluate(schema, JsonSerializer.SerializeToElement(new { prefix = "in", limit = 1, viewer, sessionToken = "session" })).IsValid);
        Assert.True(ContractTestData.Evaluate(schema, JsonSerializer.SerializeToElement(new { prefix = "in", limit = 1, viewer, sessionToken = "session", cursor = "cursor" })).IsValid);
    }

    [Theory]
    [InlineData("""{"unrestricted":true}""", true)]
    [InlineData("""{"userId":1,"groupIds":[]}""", true)]
    [InlineData("""{"userId":1,"groupIds":[2,3]}""", true)]
    [InlineData("""{"unrestricted":false}""", false)]
    [InlineData("""{"unrestricted":true,"userId":1,"groupIds":[]}""", false)]
    [InlineData("""{"userId":1}""", false)]
    [InlineData("""{"userId":0,"groupIds":[]}""", false)]
    [InlineData("""{"userId":1,"groupIds":[0]}""", false)]
    [InlineData("{}", false)]
    [InlineData(null, false)]
    public void SuggestionViewer_IsRequiredAndExactlyOneForm(string? viewer, bool valid)
    {
        var request = new JsonObject { ["prefix"] = "in", ["limit"] = 1 };
        if (viewer is not null) { request["viewer"] = JsonNode.Parse(viewer); }
        Assert.Equal(valid, ContractTestData.Evaluate(ContractTestData.ApiSchema("SuggestTermsRequest"),
            JsonSerializer.SerializeToElement(request)).IsValid);
    }

    [Theory]
    [InlineData(1000, true)]
    [InlineData(1001, false)]
    public void SuggestionViewer_AcceptsAtMostOneThousandGroups(int groups, bool valid)
    {
        var request = new { prefix = "in", limit = 1, viewer = new { userId = 1, groupIds = Enumerable.Range(1, groups) } };
        Assert.Equal(valid, ContractTestData.Evaluate(ContractTestData.ApiSchema("SuggestTermsRequest"),
            JsonSerializer.SerializeToElement(request)).IsValid);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public void TermSuggestion_RequiresAPositiveDocumentCount(int? count, bool valid)
    {
        var term = new JsonObject { ["term"] = "invoice", ["termToken"] = "token" };
        if (count is not null) { term["documentCount"] = count; }
        Assert.Equal(valid, ContractTestData.Evaluate(ContractTestData.ApiSchema("TermSuggestion"),
            JsonSerializer.SerializeToElement(term)).IsValid);
    }

    [Theory]
    [InlineData("{\"hits\":[],\"hasMore\":true,\"nextCursor\":null}")]
    [InlineData("{\"hits\":[],\"hasMore\":false,\"nextCursor\":\"cursor\"}")]
    [InlineData("{\"hits\":[],\"hasMore\":false,\"nextCursor\":null,\"authorizedCount\":0}")]
    public void CursorAndAdditionalProperties_AreEnforced(string json)
    {
        Assert.False(ContractTestData.Evaluate(ContractTestData.ApiSchema("SearchCandidatesResponse"), JsonSerializer.Deserialize<JsonElement>(json)).IsValid);
    }

    [Fact]
    public void CandidatePage_ExamplePreservesOrderAndContinuation()
    {
        var response = ContractTestData.Example("page-response");
        Assert.True(ContractTestData.Evaluate(ContractTestData.ApiSchema("SearchCandidatesResponse"), response).IsValid);
        var hits = response.GetProperty("hits").EnumerateArray().ToArray();
        Assert.Equal(new long[] { 42, 73 }, hits.Select(hit => hit.GetProperty("rootDocumentId").GetInt64()));
        Assert.Equal(new[] { 1, 2 }, hits.Select(hit => hit.GetProperty("candidateRank").GetInt32()));
        Assert.True(response.GetProperty("hasMore").GetBoolean());
        Assert.False(string.IsNullOrEmpty(response.GetProperty("nextCursor").GetString()));
        Assert.Equal("AT_LEAST", response.GetProperty("candidateCount").GetProperty("relation").GetString());
    }

    [Fact]
    public void EmptyCandidates_ExampleIsAnExhaustedTraversal()
    {
        var response = ContractTestData.Example("empty-response");
        Assert.True(ContractTestData.Evaluate(ContractTestData.ApiSchema("SearchCandidatesResponse"), response).IsValid);
        Assert.Empty(response.GetProperty("hits").EnumerateArray());
        Assert.False(response.GetProperty("hasMore").GetBoolean());
        Assert.Equal(JsonValueKind.Null, response.GetProperty("nextCursor").ValueKind);
    }

    [Fact]
    public void RootIdAndCorrelation_UseSameTypesAsEvent()
    {
        var api = ContractTestData.Api;
        var apiId = api["components"]!["schemas"]!["RootDocumentId"]!;
        var document = ContractTestData.ReadJson(Path.Combine(ContractTestData.Root, "search-document.v1.schema.json"));
        var indexId = document.GetProperty("properties").GetProperty("rootDocumentId");
        Assert.Equal(indexId.GetProperty("type").GetString(), apiId["type"]!.GetValue<string>());
        Assert.Equal(indexId.GetProperty("minimum").GetInt64(), apiId["minimum"]!.GetValue<long>());
        Assert.Equal(indexId.GetProperty("maximum").GetInt64(), apiId["maximum"]!.GetValue<long>());
        var upsert = ContractTestData.ReadJson(Path.Combine(ContractTestData.Root, "search-upsert.v1.schema.json"));
        Assert.Equal(upsert.GetProperty("properties").GetProperty("correlationId").GetProperty("format").GetString(), api["components"]!["parameters"]!["CorrelationId"]!["schema"]!["format"]!.GetValue<string>());
    }

    [Fact]
    public void AllOpenApiReferences_AreLocalAndResolvable()
    {
        static void Visit(JsonNode? node, JsonNode root)
        {
            if (node is JsonObject obj)
            {
                if (obj["$ref"] is JsonNode referenceNode)
                {
                    var reference = referenceNode.GetValue<string>();
                    Assert.StartsWith("#/", reference);
                    JsonNode? target = root;
                    foreach (var segment in reference[2..].Split('/'))
                    {
                        var key = segment.Replace("~1", "/").Replace("~0", "~");
                        target = target switch
                        {
                            JsonObject map => map[key],
                            JsonArray array when int.TryParse(key, out var index) && index >= 0 && index < array.Count => array[index],
                            _ => null,
                        };
                        Assert.NotNull(target);
                    }
                }

                foreach (var property in obj)
                {
                    Visit(property.Value, root);
                }
            }
            else if (node is JsonArray array)
            {
                foreach (var child in array)
                {
                    Visit(child, root);
                }
            }
        }

        Visit(ContractTestData.Api, ContractTestData.Api);
    }

    [Fact]
    public void AllInlineExamples_ValidateAgainstTheirSchemas()
    {
        var count = 0;
        foreach (var path in ContractTestData.Api["paths"]!.AsObject())
        {
            var operation = path.Value!["post"]!;
            var contents = new List<JsonNode> { operation["requestBody"]!["content"]!["application/json"]! };
            contents.AddRange(operation["responses"]!.AsObject().Where(x => x.Value!["content"] is not null).Select(x => x.Value!["content"]!["application/json"]!));
            foreach (var content in contents)
            {
                var schemaName = content["schema"]!["$ref"]!.GetValue<string>().Split('/').Last();
                var schema = ContractTestData.ApiSchema(schemaName);
                var examples = content["examples"]?.AsObject().Select(x => x.Value!["value"]!).ToList() ?? [];
                if (content["example"] is JsonNode example)
                {
                    examples.Add(example);
                }
                foreach (var value in examples)
                {
                    Assert.True(ContractTestData.Evaluate(schema, JsonSerializer.SerializeToElement(value)).IsValid, $"Invalid inline example in {path.Key}, schema {schemaName}");
                    count++;
                }
            }
        }
        Assert.True(count > 0);
    }

    [Fact]
    public void AllExamples_AreAccountedFor()
    {
        string[] names = ["text-request", "title-request", "advanced-request", "more-like-request", "empty-response", "page-response", "suggestions-request", "suggestions-response", "support-request", "support-response", "highlights-request", "highlights-response", "invalid-query-error", "expired-cursor-error", "index-root-valid", "index-ocr-valid", "index-upsert-valid", "index-delete-valid", "invalid-mixed-request", "index-upsert-invalid-payload", "index-upsert-invalid-version", "index-upsert-invalid-id", "index-delete-invalid-revision", "index-delete-invalid-payload"];
        Assert.Equal(names.Order(), Directory.GetFiles(ContractTestData.Examples, "*.json").Select(Path.GetFileNameWithoutExtension).Order());
    }
}
