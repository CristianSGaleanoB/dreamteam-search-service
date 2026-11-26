using System.Text.Json.Nodes;
using SearchService.Application.Search.Advanced;
using SearchService.Infrastructure.SearchEngine.Queries;

namespace SearchService.Api.Tests.Search;

public class AdvancedQueryTranslationTests
{
    private static AdvancedQuery Parse(string source) =>
        Assert.IsType<ParseResult.Valid>(AdvancedParser.Parse(source, new(DateTimeOffset.UnixEpoch, TimeZoneInfo.Utc))).Query;

    private static JsonObject Translate(string source) =>
        Assert.IsType<AdvancedTranslation.Translated>(AdvancedQueryTranslation.Translate(Parse(source))).Query;

    [Theory]
    [InlineData("*:*", "match_all")]
    [InlineData("", "match_none")]
    [InlineData("asn:4294967296", "match_none")]
    [InlineData("page_count:{9223372036854775807 TO]", "match_none")]
    public void UniversalAndEmptySets(string source, string clause)
        => Assert.True(Translate(source).ContainsKey(clause));

    [Fact]
    public void NumericLeavesPreserveBoundsAndField()
    {
        Assert.Equal(long.MaxValue, (long)Translate("page_count:9223372036854775807")["term"]!["page_count"]!);
        var range = Translate("asn:{0 TO 4]")["range"]!["asn"]!.AsObject();
        Assert.Equal(0L, (long)range["gt"]!);
        Assert.Equal(4L, (long)range["lte"]!);
        Assert.Equal("asn", (string?)Translate("asn:[TO 18446744073709551615]")["exists"]!["field"]);
        Assert.Equal("num_notes", (string?)Translate("num_notes:*")["exists"]!["field"]);
    }

    [Fact]
    public void CalendarDayHasExclusiveUtcEnd()
    {
        var bounds = Translate("created:1970-01-01")["range"]!["created"]!;
        Assert.Equal("1970-01-01T00:00:00.0000000Z", (string?)bounds["gte"]);
        Assert.Equal("1970-01-02T00:00:00.0000000Z", (string?)bounds["lt"]);
    }

    [Theory]
    [InlineData("ANDNOT", "must_not")]
    [InlineData("ANDMAYBE", "should")]
    [InlineData("REQUIRE", "filter")]
    public void BinaryOperatorsKeepOperandRoles(string op, string role)
    {
        var body = Translate($"asn:1 {op} asn:2")["bool"]!;
        Assert.Equal(1L, (long)body["must"]!["term"]!["asn"]!);
        Assert.Equal(2L, (long)body[role]!["term"]!["asn"]!);
    }

    [Fact]
    public void NestedGroupsPreserveOrderBoostAndNegativeScope()
    {
        const string Source = "(asn:1 OR asn:2^3) AND NOT (NOT asn:3)";
        var query = Translate(Source);
        var required = query["bool"]!["must"]!.AsArray();
        var alternatives = required[0]!["bool"]!;
        Assert.Equal(1, (int)alternatives["minimum_should_match"]!);
        Assert.Equal(1L, (long)alternatives["should"]![0]!["term"]!["asn"]!);
        Assert.Equal(3f, (float)alternatives["should"]![1]!["bool"]!["boost"]!);
        var outer = required[1]!["bool"]!;
        Assert.NotNull(outer["filter"]!["match_all"]);
        Assert.NotNull(outer["must_not"]!["bool"]!["filter"]!["match_all"]);
        Assert.Equal(3L, (long)outer["must_not"]!["bool"]!["must_not"]!["term"]!["asn"]!);
        Assert.Equal(query.ToJsonString(), Translate(Source).ToJsonString());
    }

    [Fact]
    public void TextPhrasesDefaultsAndKeywordTermsUseMappedAnalyzers()
    {
        var title = Translate("title:\"quick brown fox\"~4")["match_phrase"]!["title"]!;
        Assert.Equal("quick brown fox", (string?)title["query"]);
        Assert.Equal("paperless_advanced", (string?)title["analyzer"]);
        Assert.Equal(4, (int)title["slop"]!);

        var defaults = Translate("invoice")["bool"]!["should"]!.AsArray();
        Assert.Equal(5, defaults.Count);
        Assert.Equal(2, (int)defaults[0]!["match"]!["title"]!["boost"]!);
        Assert.Equal("paperless_advanced", (string?)defaults[1]!["match"]!["content"]!["analyzer"]);
        Assert.Equal("abc", (string?)Translate("checksum:abc")["term"]!["checksum"]);
    }

    [Fact]
    public void AliasesTagsAndNestedPredicatesStayFieldScoped()
    {
        Assert.True(Translate("type:invoice")["match"]!.AsObject().ContainsKey("document_type"));
        var tags = Translate("tag:bills,unpaid")["bool"]!["must"]!.AsArray();
        Assert.Equal("bills", (string?)tags[0]!["match"]!["tag"]!["query"]);
        Assert.Equal("unpaid", (string?)tags[1]!["match"]!["tag"]!["query"]);

        var notes = Translate("notes:body notes.user:ada")["nested"]!;
        Assert.Equal("notes", (string?)notes["path"]);
        var predicates = notes["query"]!["bool"]!["must"]!.AsArray();
        Assert.Equal("notes.text", predicates[0]!["match"]!.AsObject().First().Key);
        Assert.Equal("notes.user", predicates[1]!["match"]!.AsObject().First().Key);

        var custom = Translate("custom_fields.name:region AND custom_fields.value:north")["nested"]!;
        Assert.Equal("customFields", (string?)custom["path"]);
    }

    [Fact]
    public void PrefixGlobAndCjkQueriesUseBoundedFieldQueries()
    {
        Assert.Equal("copy", (string?)Translate("title:copy*")["prefix"]!["title"]!["value"]);
        var glob = Translate("title:20[!0-3]?")["regexp"]!["title"]!;
        Assert.Equal("20[^0-3].", (string?)glob["value"]);
        Assert.Equal(10000, (int)glob["max_determinized_states"]!);
        Assert.Equal("9f86", (string?)Translate("checksum:9F86*")["prefix"]!["checksum"]!["value"]);

        var cjk = Translate("東京");
        Assert.Contains("title_cjk", cjk.ToJsonString(), StringComparison.Ordinal);
        Assert.True(Translate("title:東京")["match"]!.AsObject().ContainsKey("title"));
    }

    [Fact]
    public void TimestampRangesKeepExactMicrosecondsAndExclusiveBoundaries()
    {
        var query = Parse("added:'1970-01-01 00:00:00.123456'");
        Assert.Equal(1234560L, Assert.IsType<Temporal>(query.Root).Values.Lower!.Value.Ticks % TimeSpan.TicksPerSecond);
        var exact = Translate("added:'1970-01-01 00:00:00.123456'")["range"]!["added_epoch_micros"]!;
        Assert.Equal(123456L, (long)exact["gte"]!);
        Assert.Equal(123456L, (long)exact["lte"]!);

        var exclusive = Translate("added:{'1970-01-01 00:00:00.123456' TO '1970-01-01 00:00:00.123458'}")
            ["range"]!["added_epoch_micros"]!;
        Assert.Equal(123457L, (long)exclusive["gte"]!);
        Assert.Equal(123457L, (long)exclusive["lte"]!);
    }

    [Fact]
    public void StemmedTextPatternsRequireAnalyzerDerivedAlternatives()
    {
        var pattern = Parse("title:invoice*");
        var unresolved = Assert.IsType<AdvancedTranslation.Translated>(
            AdvancedQueryTranslation.Translate(pattern, language: "English"));
        Assert.True(unresolved.RequiresPatternStems);

        var resolved = Assert.IsType<AdvancedTranslation.Translated>(
            AdvancedQueryTranslation.Translate(pattern, language: "English",
                patternStems: new Dictionary<string, string>(StringComparer.Ordinal) { ["invoice"] = "invoic" }));
        var alternatives = resolved.Query["bool"]!["should"]!.AsArray();
        Assert.Equal(2, alternatives.Count);
        Assert.Equal("invoice", (string?)alternatives[0]!["prefix"]!["title"]!["value"]);
        Assert.Equal("invoic", (string?)alternatives[1]!["prefix"]!["title"]!["value"]);

        var glob = Assert.IsType<AdvancedTranslation.Translated>(
            AdvancedQueryTranslation.Translate(Parse("title:copy?ght"), language: "English",
                patternStems: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["copy"] = "copi",
                    ["ght"] = "ght",
                }));
        Assert.Equal("(copy|copi).ght", (string?)glob.Query["regexp"]!["title"]!["value"]);
        Assert.IsType<AdvancedTranslation.Translated>(AdvancedQueryTranslation.Translate(Parse("checksum:invoice*"), language: "English"));
    }

    [Fact]
    public void MixedTextAndKeywordPatternsKeepStemmingScopedToTextFields()
    {
        var translated = Assert.IsType<AdvancedTranslation.Translated>(
            AdvancedQueryTranslation.Translate(Parse("title:copies? AND checksum:copies?"), language: "English",
                patternStems: new Dictionary<string, string>(StringComparer.Ordinal) { ["copies"] = "copi" }));
        var clauses = translated.Query["bool"]!["must"]!.AsArray();

        Assert.Equal("(copies|copi).", (string?)clauses[0]!["regexp"]!["title"]!["value"]);
        Assert.Equal("copies.", (string?)clauses[1]!["regexp"]!["checksum"]!["value"]);
    }

    [Theory]
    [InlineData("added:'1970-01-01 00:00:00.123456'")]
    [InlineData("modified:'1970-01-01 00:00:00.123456'")]
    [InlineData("added:[TO]")]
    [InlineData("modified:[TO]")]
    public void TimestampPredicatesDeclareTheirPhysicalMappingRequirement(string source)
    {
        var translated = Assert.IsType<AdvancedTranslation.Translated>(
            AdvancedQueryTranslation.Translate(Parse(source)));
        Assert.True(translated.RequiresEpochMicrosecondFields);
    }

    [Fact]
    public void PatternStemInputsAreUniqueAndLimitedToTextPatternRuns()
    {
        var query = Parse("title:copies* AND checksum:9f86* AND correspondent:copies*");
        Assert.Equal(new[] { "copies" }, AdvancedQueryTranslation.PatternStemInputs(query, "en"));
    }

    [Fact]
    public void ExcessiveNestingReturnsALimitation()
    {
        Expression expression = new MatchAll();
        for (int i = 0; i < 64; i++)
        {
            expression = new Negation(expression);
        }
        Assert.Equal(TranslationLimit.Depth, Assert.IsType<AdvancedTranslation.Unsupported>(
            AdvancedQueryTranslation.Translate(new AdvancedQuery("", expression))).Reason);
    }

    [Fact]
    public void TranslationHonorsCallerCancellation()
    {
        var query = Parse("asn:1");
        Assert.Throws<OperationCanceledException>(() => AdvancedQueryTranslation.Translate(query, new CancellationToken(true)));
    }
}
