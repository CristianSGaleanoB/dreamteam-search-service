using System.Text;
using System.Text.RegularExpressions;

namespace SearchService.Application.Search;

public enum SimpleField { Title, Content }
public enum TokenMatch { Infix, DecimalAtBoundary }
public sealed record SimpleToken(string Literal, TokenMatch Match);
public sealed record SimpleTarget(SimpleField Field, double Boost);

// All required tokens must match, each on any ordinary target. Alternatively,
// any CJK run may match, with all of its bigrams on the CJK target.
public sealed record SimpleQuery(IReadOnlyList<SimpleTarget> Targets, IReadOnlyList<SimpleToken> RequiredTokens,
    SimpleField CjkTarget, IReadOnlyList<IReadOnlyList<string>> CjkRuns);

internal static partial class SimpleQueryCompiler
{
    [GeneratedRegex(@"\S+")]
    private static partial Regex Chunks();

    internal static SimpleQuery Compile(TextCandidateRequest request) => Compile(request.Mode, request.QueryText);

    internal static SimpleQuery Compile(SearchMode mode, string queryText)
    {
        SimpleTarget[] targets = mode switch
        {
            SearchMode.Title => [new(SimpleField.Title, 2)],
            SearchMode.Text => [new(SimpleField.Title, 2), new(SimpleField.Content, 1)],
            _ => throw new ArgumentException("Expected a simple query mode.", nameof(mode)),
        };
        string text = Normalize(queryText);

        var literals = new List<string>();
        foreach (var match in Chunks().EnumerateMatches(text))
        {
            var chunk = text.AsSpan(match.Index, match.Length);
            if (Encoding.UTF8.GetByteCount(chunk) < 129)
            {
                literals.Add(Fold(chunk));
            }
        }
        var tokens = literals.Select(literal => new SimpleToken(literal,
            literals.Count > 1 && literal.EnumerateRunes().All(SimpleUnicodeData.IsDecimal)
                ? TokenMatch.DecimalAtBoundary : TokenMatch.Infix)).ToArray();
        return new(targets, tokens, mode == SearchMode.Text ? SimpleField.Content : SimpleField.Title, BigramRuns(text));
    }

    // ICU-backed String.Normalize rejects U+FFFE on .NET. This noncharacter
    // is a valid scalar and a canonical composition boundary.
    internal static string Normalize(string value) => value.Contains('\uFFFE')
        ? string.Join('\uFFFE', value.Split('\uFFFE').Select(part => part.Normalize()))
        : value.Normalize();

    /// <summary>Lowercase and ASCII-fold with the table generated from the legacy tokenizer.</summary>
    internal static string Fold(ReadOnlySpan<char> chunk)
    {
        var output = new StringBuilder();
        foreach (var rune in chunk.EnumerateRunes())
        {
            output.Append(SimpleUnicodeData.Folding.TryGetValue(rune, out string? folded) ? folded : rune.ToString());
        }
        return output.ToString();
    }

    private static List<IReadOnlyList<string>> BigramRuns(string text)
    {
        var runs = new List<IReadOnlyList<string>>();
        List<string>? grams = null;
        Rune? previous = null;
        foreach (var rune in text.EnumerateRunes())
        {
            if (!SimpleUnicodeData.IsCjk(rune))
            {
                previous = null;
                grams = null;
                continue;
            }
            if (previous is { } first)
            {
                if (grams is null)
                {
                    grams = [];
                    runs.Add(grams);
                }
                grams.Add(first.ToString() + rune.ToString());
            }
            previous = rune;
        }
        return runs;
    }
}
