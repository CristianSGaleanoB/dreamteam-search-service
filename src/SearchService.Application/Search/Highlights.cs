using System.Text.RegularExpressions;
using SearchService.Application.Search.Advanced;

namespace SearchService.Application.Search;

public sealed record HighlightRequest(SearchMode Mode, string QueryText, IReadOnlyList<long> RootDocumentIds)
{
    public const int MaximumRoots = 100;
}

public sealed record HighlightHit(long RootDocumentId, string? Content, string? Notes);

internal sealed record HighlightTerm(string Text, bool Phrase);

/// <summary>Which query words are marked in each field. Follows legacy <c>highlight_hits</c>.</summary>
internal sealed partial record HighlightTerms(IReadOnlyList<HighlightTerm> Content, IReadOnlyList<HighlightTerm> Notes)
{
    [GeneratedRegex(@"[^\s\-+]+")]
    private static partial Regex PlainWords();

    // Legacy highlights each whitespace chunk as one phrase and treats + and - as separators.
    internal static HighlightTerms ForText(string queryText) => new(
        [.. PlainWords().Matches(SimpleQueryCompiler.Normalize(queryText)).Select(match => new HighlightTerm(match.Value, true))], []);

    // A title query never marked content in legacy.
    internal static HighlightTerms ForTitle() => new([], []);

    // Content marks unfielded and content: words. Notes mark every word, because legacy
    // strips field prefixes before building its note snippet. Excluded words are not marked.
    internal static HighlightTerms ForAdvanced(AdvancedQuery query)
    {
        var content = new List<HighlightTerm>();
        var notes = new List<HighlightTerm>();
        Visit(query.Root);
        return new(content, notes);

        void Visit(Expression expression)
        {
            switch (expression)
            {
                case Words words:
                    var term = new HighlightTerm(words.Text, words.Slop is not null);
                    if (words.Field is null or { Name: "content" }) { content.Add(term); }
                    notes.Add(term);
                    break;
                case Junction junction:
                    var children = junction.Operation == BooleanOperation.AndNot ? junction.Children.Take(1) : junction.Children;
                    foreach (var child in children) { Visit(child); }
                    break;
                case Weighted weighted:
                    Visit(weighted.Child);
                    break;
            }
        }
    }
}
