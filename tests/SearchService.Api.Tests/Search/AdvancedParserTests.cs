using System.Globalization;
using System.Text.Json.Nodes;
using SearchService.Api.Tests.Contracts;
using SearchService.Application.Search.Advanced;

namespace SearchService.Api.Tests.Search;

public class AdvancedParserTests
{
    private static readonly TemporalContext s_context = new(DateTimeOffset.UnixEpoch, TimeZoneInfo.Utc);

    public static IEnumerable<object[]> OracleCases()
    {
        var path = Path.Combine(ContractTestData.Root, "../../../tests/SearchService.Api.Tests/Search/Fixtures/advanced-query.jsonl");
        return File.ReadLines(path).Select(line =>
        {
            var row = JsonNode.Parse(line)!;
            return new object[] { (string)row["query"]!, (string)row["instant"]!, (string)row["zone"]!, row["expected"]!.ToJsonString() };
        });
    }

    [Theory]
    [MemberData(nameof(OracleCases))]
    public void MatchesReferenceParser(string source, string instant, string zone, string expected)
    {
        var context = new TemporalContext(DateTimeOffset.Parse(instant, CultureInfo.InvariantCulture), TimeZoneInfo.FindSystemTimeZoneById(zone));
        var result = AdvancedParser.Parse(source, context);
        var actual = result switch
        {
            ParseResult.Valid valid => Shape(valid.Query.Root),
            ParseResult.Invalid invalid => new JsonArray(["Issues", .. invalid.Issues.Select(i => new JsonArray(i.Kind.ToString(), i.LogicalField))]),
            _ => throw new InvalidOperationException(),
        };
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), $"{source}\nexpected {expected}\nactual {actual.ToJsonString()}");
    }

    private static JsonArray Shape(Expression expression, QueryField? implicitField = null)
    {
        if (expression is Leaf { Field: null } && implicitField is null)
        {
            return Join("Or", QueryField.Defaults.Select(target => target.Boost == 1
                            ? Shape(expression, target.Field) : new JsonArray("Boost", target.Boost, Shape(expression, target.Field))));
        }
        string? field = expression is Leaf leaf ? (leaf.Field ?? implicitField)!.Name : null;
        return expression switch
        {
            Words { Slop: { } slop } w => new("Phrase", field, w.Text, slop.ToString(CultureInfo.InvariantCulture)),
            Words w => new("Term", field, w.Text),
            Pattern p => new(p.Kind.ToString(), field, p.Glob),
            Numeric n => new("Number", field, n.Values.Lower?.ToString(CultureInfo.InvariantCulture),
                n.Values.Upper?.ToString(CultureInfo.InvariantCulture), n.Values.IncludeLower, n.Values.IncludeUpper),
            Temporal t => new("Date", field, Stamp(t.Values.Lower), Stamp(t.Values.Upper), t.Values.IncludeLower, t.Values.IncludeUpper),
            Exists => new("Exists", field),
            MatchAll => new("All"),
            Nothing => new("Nothing"),
            Negation n => new("Not", Shape(n.Child)),
            Weighted w => new("Boost", double.Parse(w.Factor, CultureInfo.InvariantCulture), Shape(w.Child)),
            Junction j => Join(j.Operation.ToString(), j.Children.Select(c => Shape(c))),
            _ => throw new InvalidOperationException(),
        };
    }

    private static string? Stamp(DateTimeOffset? value) => value?.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);

    private static JsonArray Join(string op, IEnumerable<JsonArray> children)
    {
        var group = new JsonArray(op);
        foreach (var child in children)
        {
            if (op is "And" or "Or" && (string?)child[0] == op)
            {
                foreach (var element in child.Skip(1))
                {
                    group.Add(element!.DeepClone());
                }
            }
            else
            {
                group.Add(child);
            }
        }
        return group;
    }

    [Theory]
    [InlineData("asn:4294967295", true)]
    [InlineData("asn:4294967296", false)]
    [InlineData("page_count:9223372036854775808", false)]
    [InlineData("num_notes:{18446744073709551615 TO]", false)]
    [InlineData("asn:[7 to 5]", false)]
    [InlineData("asn:{2 TO 3}", false)]
    [InlineData("asn:[TO 0]", true)]
    public void NumericDomainIsIndependentOfQueryValidity(string query, bool possible)
    {
        var parsed = Assert.IsType<ParseResult.Valid>(AdvancedParser.Parse(query, s_context));
        Assert.Equal(possible, Assert.IsType<Numeric>(parsed.Query.Root).CanMatchProjection);
    }

    [Fact]
    public void OriginalOffsetsSurviveSupplementaryAndDecomposedText()
    {
        const string Source = "📚e\u0301 asn:secret created:wrong";
        var issues = Assert.IsType<ParseResult.Invalid>(AdvancedParser.Parse(Source, s_context)).Issues;
        Assert.Equal(new[] { "secret", "wrong" }, issues.Select(i => Source.Substring(i.Start, i.Length)));
        Assert.DoesNotContain("secret", string.Join(" ", issues));
        var query = Assert.IsType<ParseResult.Valid>(AdvancedParser.Parse(Source[..4], s_context)).Query;
        Assert.Equal(Source[..4], query.Source);
        Assert.Equal("📚é", Assert.IsType<Words>(query.Root).Text);
    }

    [Fact]
    public void GlobKeepsLiteralRunsAndClassSpellingForFieldSpecificAnalysis()
    {
        var parsed = Assert.IsType<ParseResult.Valid>(AdvancedParser.Parse("checksum:É[!A-C]?x[*", s_context));
        var pattern = Assert.IsType<Pattern>(parsed.Query.Root);
        Assert.Equal("checksum", pattern.Field!.Name);
        Assert.Equal(new GlobPart[] { new(GlobPartKind.Literal, "É"), new(GlobPartKind.CharacterClass, "[!A-C]"),
            new(GlobPartKind.AnyCharacter, "?"), new(GlobPartKind.Literal, "x["), new(GlobPartKind.AnySequence, "*") },
            pattern.Parts());
    }

    [Fact]
    public void DateContextIsAParserDependency()
    {
        Assert.IsType<ParseResult.NeedsContext>(AdvancedParser.Parse("created:today", null));
        Assert.IsType<ParseResult.Valid>(AdvancedParser.Parse("content:today", null));
        Assert.IsType<ParseResult.Invalid>(AdvancedParser.Parse("asn:x", null));
    }

    [Fact]
    public void FuzzyAndCjkConsumersCanIdentifyNegativePhrasesAndFieldScope()
    {
        var result = Assert.IsType<ParseResult.Valid>(AdvancedParser.Parse("title:tax ANDNOT (content:\"東京 京都\" OR notes:tax)", s_context));
        var root = Assert.IsType<Junction>(result.Query.Root);
        Assert.Equal(BooleanOperation.AndNot, root.Operation);
        Assert.Equal("tax", Assert.IsType<Words>(root.Children[0]).Text);
        var negative = Assert.IsType<Junction>(root.Children[1]);
        var phrase = Assert.IsType<Words>(negative.Children[0]);
        Assert.Equal("東京 京都", phrase.Text);
        Assert.Equal(System.Numerics.BigInteger.One, phrase.Slop);
        Assert.Equal("content", phrase.Field!.Name);
        Assert.Equal("notes.note", Assert.IsType<Words>(negative.Children[1]).Field!.Name);
    }

    [Fact]
    public void MalformedFragmentsAlwaysReturnAClassifiedResult()
    {
        string[] fragments = ["a", "asn:", "created:", "\uFFFE", "📚", "(", ")", "[", "}", "TO", "~", "*",
            "?", " AND ", " OR ", " NOT ", "^", "99", "2024", " ", "\n", "\"", "'", ":", "𐐨", "-"];
        var random = new Random(3504);
        for (int i = 0; i < 1000; i++)
        {
            string source = string.Concat(Enumerable.Range(0, random.Next(5, 75)).Select(_ => fragments[random.Next(fragments.Length)]));
            Assert.True(AdvancedParser.Parse(source, s_context) is ParseResult.Valid or ParseResult.Invalid);
        }
    }

    [Fact]
    public void PathologicalInputsStayWithinContract()
    {
        static ParseResult Parse(string s) => AdvancedParser.Parse(s, s_context);
        Assert.IsType<ParseResult.Valid>(Parse(string.Concat(Enumerable.Repeat("📚", 4096))));
        Assert.IsType<ParseResult.Valid>(Parse("title:" + new string('[', 4089) + "*"));
        Assert.IsType<ParseResult.Valid>(Parse("title:" + new string('*', 4090)));
        Assert.IsType<ParseResult.Valid>(Parse(string.Join(" OR ", Enumerable.Repeat("a", 820))));
        Assert.IsType<ParseResult.Valid>(Parse(string.Concat(Enumerable.Repeat("NOT ", 1023)) + "x"));
        Assert.IsType<ParseResult.Valid>(Parse(new string('(', 199) + "x" + new string(')', 199)));
        Assert.Equal(QueryIssueKind.TooDeep, Assert.Single(Assert.IsType<ParseResult.Invalid>(Parse(new string('(', 4096))).Issues).Kind);
        Assert.Equal(QueryIssueKind.InvalidNumber, Assert.Single(Assert.IsType<ParseResult.Invalid>(Parse("asn:" + new string('9', 4092))).Issues).Kind);
        Assert.Equal(682, Assert.IsType<ParseResult.Invalid>(Parse(string.Concat(Enumerable.Repeat("asn:x ", 682)))).Issues.Count);
        Assert.IsType<ParseResult.Valid>(Parse(string.Concat(Enumerable.Repeat("a ANDNOT ", 199)) + "b"));
        var deep = Parse("asn:x (" + string.Concat(Enumerable.Repeat("a ANDNOT ", 200)) + "b) created:bad");
        Assert.Equal(new[] { QueryIssueKind.InvalidNumber, QueryIssueKind.TooDeep, QueryIssueKind.InvalidDate },
            Assert.IsType<ParseResult.Invalid>(deep).Issues.Select(i => i.Kind));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => AdvancedParser.Parse("x", s_context, cts.Token));
    }
}
