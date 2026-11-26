using System.Text;
using System.Text.Json.Nodes;
using SearchService.Application.Search;

namespace SearchService.Infrastructure.SearchEngine.Queries;

public static class SimpleQueryTranslation
{
    // A Lucene character class covering U+0020..002F, 003A..0040, 005B..0060, 007B..007E.
    private const string DecimalPrefix = "(.*[ -/:-@\\[-\u0060{-~])?";

    public static JsonObject Translate(SimpleQuery query)
    {
        var alternatives = new List<JsonObject>();
        if (query.RequiredTokens.Count > 0)
        {
            alternatives.Add(Group("must", query.RequiredTokens.Select(token =>
                Group("should", query.Targets.Select(target => Pattern(token, target))))));
        }
        string cjkField = FieldName(query.CjkTarget) + "_cjk";
        foreach (var run in query.CjkRuns)
        {
            alternatives.Add(Group("must", run.Select(gram =>
                new JsonObject { ["term"] = new JsonObject { [cjkField] = gram } })));
        }
        return alternatives.Count == 0
            ? new JsonObject { ["match_none"] = new JsonObject() }
            : Group("should", alternatives);
    }

    private static JsonObject Group(string occurrence, IEnumerable<JsonObject> children)
    {
        var clauses = children.ToArray();
        if (clauses.Length == 1)
        {
            return clauses[0];
        }
        var body = new JsonObject { [occurrence] = new JsonArray(clauses) };
        if (occurrence == "should")
        {
            body["minimum_should_match"] = 1;
        }
        return new JsonObject { ["bool"] = body };
    }

    private static string FieldName(SimpleField field) => field switch
    {
        SimpleField.Title => "title",
        SimpleField.Content => "content",
        _ => throw new ArgumentOutOfRangeException(nameof(field)),
    };

    private static JsonObject Pattern(SimpleToken token, SimpleTarget target)
    {
        var pattern = new StringBuilder(token.Match == TokenMatch.DecimalAtBoundary ? DecimalPrefix : ".*");
        foreach (char ch in token.Literal)
        {
            if (""".?+*|{}[]()"\#$@&<>~""".Contains(ch))
            {
                pattern.Append('\\');
            }
            pattern.Append(ch);
        }
        pattern.Append(".*");
        var options = new JsonObject
        {
            ["value"] = pattern.ToString(),
            ["flags"] = "NONE",
            ["rewrite"] = "constant_score",
            ["max_determinized_states"] = 10000,
            ["boost"] = target.Boost,
        };
        return new JsonObject { ["regexp"] = new JsonObject { [FieldName(target.Field) + "_simple"] = options } };
    }
}
