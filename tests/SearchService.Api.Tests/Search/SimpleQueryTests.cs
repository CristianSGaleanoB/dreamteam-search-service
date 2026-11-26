using System.Text.RegularExpressions;
using SearchService.Application.Search;
using SearchService.Infrastructure.SearchEngine.Queries;

namespace SearchService.Api.Tests.Search;

public class SimpleQueryTests
{
    private static SimpleQuery Compile(string text, SearchMode mode = SearchMode.Text) =>
        SimpleQueryCompiler.Compile(new(mode, text, 10));

    [Theory]
    [InlineData("STRASSE Straße Ø Æ", "strasse strasse o ae")]
    [InlineData("Cafe\u0301  か\u3099", "cafe が")]
    [InlineData("İ ΟΣ", "i\u0307 οσ")]
    [InlineData("x\u00A0y\u2028z\u0085w", "x y z w")]
    [InlineData("A\u001CB", "a\u001cb")]
    [InlineData("𐐀 💡 ﾊﾟﾝ", "𐐨 💡 ﾊﾟﾝ")]
    [InlineData("X\uFFFEY", "x\uFFFEy")]
    [InlineData("tag:Invoice -NOT +x \"quoted\" *", "tag:invoice -not +x \"quoted\" *")]
    public void RequiredLiteralsPreserveLegacyAnalysis(string text, string expected) =>
        Assert.Equal(expected.Split(' '), Compile(text).RequiredTokens.Select(token => token.Literal));

    [Theory]
    [InlineData("6", "6", TokenMatch.Infix)]
    [InlineData("６ invoice", "6", TokenMatch.DecimalAtBoundary)]
    [InlineData("invoice ٦", "٦", TokenMatch.DecimalAtBoundary)]
    [InlineData("ref-6 invoice", "ref-6", TokenMatch.Infix)]
    public void DecimalBoundaryDependsOnAnalyzedTokens(string text, string literal, TokenMatch match) =>
        Assert.Contains(new SimpleToken(literal, match), Compile(text).RequiredTokens);

    [Fact]
    public void LongFilterUsesNfcUtf8BytesBeforeFoldingAndCountingTokens()
    {
        string keep = new('é', 64);
        Assert.Equal(new string('e', 64), Assert.Single(Compile(keep).RequiredTokens).Literal);
        Assert.Equal(new SimpleToken("6", TokenMatch.Infix), Assert.Single(Compile(keep + "é 6").RequiredTokens));
        Assert.Empty(Compile(new string('a', 129)).RequiredTokens);
        Assert.Equal(128, Assert.Single(Compile(new string('a', 128)).RequiredTokens).Literal.Length);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  \t\n ")]
    public void EmptyQueryTranslatesToMatchNone(string input) =>
        Assert.True(SimpleQueryTranslation.Translate(Compile(input)).ContainsKey("match_none"));

    [Theory]
    [InlineData("summary invoice")]
    [InlineData("invoice summary")]
    public void TextRequiresEveryTokenOnEitherField(string text)
    {
        var plan = Compile(text);
        Assert.Equal(new SimpleTarget[] { new(SimpleField.Title, 2), new(SimpleField.Content, 1) }, plan.Targets);
        var required = SimpleQueryTranslation.Translate(plan)["bool"]!["must"]!.AsArray();
        Assert.Equal(2, required.Count);
        for (int index = 0; index < required.Count; index++)
        {
            var group = required[index]!["bool"]!;
            Assert.Equal(1, (int)group["minimum_should_match"]!);
            var fields = group["should"]!.AsArray();
            Assert.Equal(2, fields.Count);
            string pattern = ".*" + text.Split(' ')[index] + ".*";
            Assert.Equal(pattern, (string?)fields[0]!["regexp"]!["title_simple"]!["value"]);
            Assert.Equal(2d, (double)fields[0]!["regexp"]!["title_simple"]!["boost"]!);
            Assert.Equal(pattern, (string?)fields[1]!["regexp"]!["content_simple"]!["value"]);
        }
    }

    [Fact]
    public void TitlePatternsEscapeLuceneOperatorsAndConstrainDecimalPrefix()
    {
        var plan = Compile("tag:i*? [6] 6 \\", SearchMode.Title);
        Assert.Equal(new SimpleTarget(SimpleField.Title, 2), Assert.Single(plan.Targets));
        var required = SimpleQueryTranslation.Translate(plan)["bool"]!["must"]!.AsArray();
        var patterns = required.Select(clause => (string?)clause!["regexp"]!["title_simple"]!["value"]);
        Assert.Equal(new[] { @".*tag:i\*\?.*", @".*\[6\].*", @"(.*[ -/:-@\[-`{-~])?6.*", @".*\\.*" }, patterns);
    }

    [Theory]
    [InlineData(SearchMode.Text, "content_cjk")]
    [InlineData(SearchMode.Title, "title_cjk")]
    public void MixedCjkUsesAlternativesWithAllBigramsPerRun(SearchMode mode, string field)
    {
        var plan = Compile("absent 𠀀東京/大阪 東", mode);
        Assert.Equal(3, plan.RequiredTokens.Count);
        Assert.Collection(plan.CjkRuns, run => Assert.Equal(new[] { "𠀀東", "東京" }, run),
            run => Assert.Equal("大阪", Assert.Single(run)));
        var group = SimpleQueryTranslation.Translate(plan)["bool"]!;
        Assert.Equal(1, (int)group["minimum_should_match"]!);
        var choices = group["should"]!.AsArray();
        Assert.Equal(3, choices.Count);
        Assert.Equal(3, choices[0]!["bool"]!["must"]!.AsArray().Count);
        var grams = choices[1]!["bool"]!["must"]!.AsArray();
        Assert.Equal(new[] { "𠀀東", "東京" }, grams.Select(g => (string?)g!["term"]![field]));
        Assert.Equal("大阪", (string?)choices[2]!["term"]![field]);
    }

    [Fact]
    public void IsolatedCharactersDoNotCreateBigramsAcrossRuns()
    {
        Assert.Empty(Compile("東/京").CjkRuns);
        Assert.Equal(new[] { "ﾊﾟ", "ﾟﾝ" }, Assert.Single(Compile("ﾊﾟﾝ").CjkRuns));
        Assert.Equal(49, Assert.Single(Compile(new string('東', 50)).CjkRuns).Count);
    }

    [Fact]
    public void MaximumLengthSupplementaryRunRetainsAllRepeatedBigrams()
    {
        string text = string.Concat(Enumerable.Repeat("𠀀", 4096));
        var request = new TextCandidateRequest(SearchMode.Title, text, 1);
        Assert.Empty(CandidateValidation.Validate(request));
        var plan = SimpleQueryCompiler.Compile(request);
        Assert.Empty(plan.RequiredTokens);
        var run = Assert.Single(plan.CjkRuns);
        Assert.Equal(4095, run.Count);
        Assert.All(run, gram => Assert.Equal("𠀀𠀀", gram));
        var clauses = SimpleQueryTranslation.Translate(plan)["bool"]!["must"]!.AsArray();
        Assert.Equal(run.Count, clauses.Count);
        Assert.All(clauses, clause => Assert.Equal("𠀀𠀀", (string?)clause!["term"]!["title_cjk"]));
    }

    [Fact]
    public void MaximumLengthRepeatedOrdinaryTokensRemainSeparateClauses()
    {
        string text = string.Concat(Enumerable.Repeat("a ", 2048));
        var plan = Compile(text, SearchMode.Title);
        Assert.Equal(2048, plan.RequiredTokens.Count);
        var clauses = SimpleQueryTranslation.Translate(plan)["bool"]!["must"]!.AsArray();
        Assert.Equal(2048, clauses.Count);
        Assert.All(clauses, clause => Assert.Equal(".*a.*", (string?)clause!["regexp"]!["title_simple"]!["value"]));
    }

    [Fact]
    public void SupplementaryChunkBoundaryUsesUtf8Bytes()
    {
        string chunk = string.Concat(Enumerable.Repeat("💡", 32));
        Assert.Equal(chunk, Assert.Single(Compile(chunk).RequiredTokens).Literal);
        Assert.Empty(Compile(chunk + "a").RequiredTokens);
    }

    public static TheoryData<char> RegexpSymbols => new(""".?+*|{}[]()"\#$@&<>~""".ToCharArray());

    [Theory]
    [MemberData(nameof(RegexpSymbols))]
    public void IndividualPatternOperatorIsLiteral(char symbol)
    {
        var query = SimpleQueryTranslation.Translate(Compile(symbol.ToString(), SearchMode.Title));
        Assert.Equal($".*\\{symbol}.*", (string?)query["regexp"]!["title_simple"]!["value"]);
    }

    [Fact]
    public void DecimalPrefixAcceptsExactlyTheLegacyAsciiBoundaries()
    {
        var query = SimpleQueryTranslation.Translate(Compile("invoice 6", SearchMode.Title));
        string pattern = (string)query["bool"]!["must"]![1]!["regexp"]!["title_simple"]!["value"]!;
        var matcher = new Regex($@"\A(?:{pattern})\z", RegexOptions.Singleline);
        Assert.Matches(matcher, "60");
        for (int code = 0; code <= 127; code++)
        {
            bool boundary = code is >= 0x20 and <= 0x2F or >= 0x3A and <= 0x40
                or >= 0x5B and <= 0x60 or >= 0x7B and <= 0x7E;
            Assert.Equal(boundary, matcher.IsMatch($"x{(char)code}60"));
        }
        Assert.DoesNotMatch(matcher, "x。6");
    }
}
