using System.Globalization;
using System.Text;

namespace SearchService.Application.Search;

/// <summary>
/// The words autocomplete can suggest: runs of letters and digits, lowercased and ASCII-folded,
/// as legacy <c>autocomplete_tokens</c> produced them. Indexing and prefix queries share these rules.
/// </summary>
internal static class AutocompleteWords
{
    // The same bound legacy search applies to indexed tokens; it also bounds term tokens.
    private const int MaximumUtf8Bytes = 128;

    internal static IReadOnlyList<string> Extract(IEnumerable<string?> texts)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        var word = new StringBuilder();
        foreach (var text in texts)
        {
            foreach (var rune in SimpleQueryCompiler.Normalize(text ?? "").EnumerateRunes())
            {
                if (IsWordRune(rune)) { word.Append(rune.ToString()); }
                else { Complete(); }
            }
            Complete();
        }
        return [.. words.Order(StringComparer.Ordinal)];

        void Complete()
        {
            if (word.Length == 0) { return; }
            string value = word.ToString();
            word.Clear();
            if (Fits(value)) { words.Add(SimpleQueryCompiler.Fold(value)); }
        }
    }

    /// <summary>The folded prefix, or null when no indexed word can start with it.</summary>
    internal static string? Prefix(string prefix)
    {
        string value = SimpleQueryCompiler.Normalize(prefix.Trim());
        return value.Length > 0 && Fits(value) && value.EnumerateRunes().All(IsWordRune) ? SimpleQueryCompiler.Fold(value) : null;
    }

    private static bool Fits(string value) => Encoding.UTF8.GetByteCount(value) <= MaximumUtf8Bytes;

    private static bool IsWordRune(Rune rune) => Rune.IsLetter(rune) || Rune.IsNumber(rune)
        || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;
}
