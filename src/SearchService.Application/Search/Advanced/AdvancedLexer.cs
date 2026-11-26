using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace SearchService.Application.Search.Advanced;

internal enum TokenKind { Word, Wildcard, Pattern, InvalidDate, QuotedWord, Phrase, Range, Field, Operator, Open, Close, Every, Boost }
internal sealed record Token(TokenKind Kind, string Value, int Start, int End, BigInteger? Slop = null, int RangeSeparator = 0)
{
    internal SourceSpan Span => new(Start, End - Start);
}

internal static partial class AdvancedLexer
{
    [GeneratedRegex(@"\b[tT][oO]\b")]
    private static partial Regex RangeSeparators();

    // Index the delimiters, rather than pre-tokenizing ranges across quotes. A
    // bracket without a separator before its closer can still belong to a glob.
    private sealed class RangeScanner(string text)
    {
        private readonly int[] _separators = RangeSeparators().Matches(text).Select(m => m.Index).ToArray();
        private readonly int[] _closers = Enumerable.Range(0, text.Length).Where(i => text[i] is ']' or '}').ToArray();

        internal Token? At(int start)
        {
            int separator = Next(_separators, start + 1);
            int close = Next(_closers, start + 1);
            if (separator < 0 || close < 0)
            {
                return null;
            }
            if (text[start + 1] == '\'')
            {
                int quote = text.IndexOf('\'', start + 2);
                if (quote >= 0)
                {
                    int following = quote + 1;
                    while (following < text.Length && IsSpace(text[following]))
                    {
                        following++;
                    }
                    if (following > quote + 1 && Array.BinarySearch(_separators, following) >= 0)
                    {
                        separator = following;
                        close = Next(_closers, following + 2);
                    }
                }
            }
            if (close < separator)
            {
                return null;
            }
            int bound = separator + 2;
            while (bound < close && IsSpace(text[bound]))
            {
                bound++;
            }
            if (bound > separator + 2 && text[bound] == '\'')
            {
                int quote = text.IndexOf('\'', bound + 1);
                if (quote >= 0 && quote + 1 < text.Length && text[quote + 1] is ']' or '}')
                {
                    close = quote + 1;
                }
            }
            return new(TokenKind.Range, text[start..(close + 1)], start, close + 1, RangeSeparator: separator - start);
        }

        private static int Next(int[] positions, int start)
        {
            int i = Array.BinarySearch(positions, start);
            if (i < 0)
            {
                i = ~i;
            }
            return i < positions.Length ? positions[i] : -1;
        }
    }

    [GeneratedRegex("""\^(?:[0-9]+(?:\.[0-9]+)?|\.[0-9]+)(?=$|[ \t\r\n)])""")]
    private static partial Regex Boosts();

    internal static bool IsSpace(char value) => char.IsWhiteSpace(value) || value is >= '\u001c' and <= '\u001f';

    private static int FieldStart(string source, int start, int colon)
    {
        // All registered spellings are ASCII. Limit lookbehind to their longest spelling
        // so repeated colons in unknown text do not allocate growing source prefixes.
        int i = colon;
        while (i > start && colon - i <= "custom_fields.value".Length &&
            (char.IsLetterOrDigit(source[i - 1]) || source[i - 1] is '_' or '.'))
        {
            i--;
        }
        return i;
    }

    private static int[] SingleQuoteEnds(string source)
    {
        var ends = new int[source.Length + 1];
        int next = -1;
        for (int i = source.Length - 1; i >= 0; i--)
        {
            ends[i] = next;
            if (source[i] == '\n')
            {
                next = -1;
            }
            if (source[i] == '\'' && (i + 1 == source.Length || IsSpace(source[i + 1]) || source[i + 1] is ']' or ')' or '}'))
            {
                next = i;
            }
        }
        return ends;
    }

    internal static List<Token> Scan(string source, CancellationToken cancellation)
    {
        var tokens = new List<Token>();
        var singleQuotes = SingleQuoteEnds(source);
        var ranges = new RangeScanner(source);
        var boosts = Boosts().Matches(source).ToDictionary(m => m.Index);
        int start = 0;
        void Flush(int end)
        {
            if (start == end)
            {
                return;
            }
            var word = source[start..end];
            bool before = start > 0 && IsSpace(source[start - 1]);
            bool after = end < source.Length && IsSpace(source[end]);
            bool op = after && (word switch
            {
                "AND" or "OR" or "ANDNOT" or "ANDMAYBE" => before,
                "REQUIRE" => before || start == 0,
                "NOT" => before || start == 0 || source[start - 1] is '(' or ')',
                _ => false,
            });
            tokens.Add(new(op ? TokenKind.Operator : TokenKind.Word, word, start, end));
        }

        for (int i = 0; i < source.Length;)
        {
            cancellation.ThrowIfCancellationRequested();
            char c = source[i];
            int end = i + 1;
            Token? token = null;
            if (IsSpace(c))
            {
                Flush(i);
                start = ++i;
                continue;
            }
            if (c is '(' or ')')
            {
                token = new(c == '(' ? TokenKind.Open : TokenKind.Close, source[i..end], i, end);
            }
            else if (source.AsSpan(i).StartsWith("*:*", StringComparison.Ordinal))
            {
                end = i + 3;
                token = new(TokenKind.Every, "*:*", i, end);
            }
            else if (c == '*' && end < source.Length && source[end] == ':')
            {
                i += 2;
                continue; // Unrecognized '*:' prefix (the match-all spelling was handled above).
            }
            else if (c is '*' or '?' or '՞' or '؟' or '፧')
            {
                token = new(TokenKind.Wildcard, source[i..end], i, end);
            }
            else if (c == ':' && end < source.Length && !IsSpace(source[end]) && source[end] != ')'
                && FieldStart(source, start, i) is int fieldStart && QueryField.Resolve(source[fieldStart..i]) is { } field)
            {
                Flush(fieldStart);
                token = new(TokenKind.Field, field.Name, fieldStart, end);
                start = i;
            }
            else if (c is '[' or '{' && ranges.At(i) is { } range)
            {
                end = range.End;
                token = range;
            }
            else if (boosts.TryGetValue(i, out var boost))
            {
                end = i + boost.Length;
                token = new(TokenKind.Boost, boost.Value[1..], i, end);
            }
            else if (c == '"' || (c == '\'' && (i == 0 || !char.IsLetterOrDigit(source[i - 1]) && source[i - 1] != '_')))
            {
                int close = c == '\'' ? singleQuotes[i] : source.IndexOf(c, end);
                if (close < 0 || source.AsSpan(end, close - end).Contains('\n')) { i++; continue; }
                end = close + 1;
                BigInteger slop = 1;
                if (c == '"' && end + 1 < source.Length && source[end] == '~' && source[end + 1] is >= '1' and <= '9')
                {
                    int digits = ++end;
                    while (end < source.Length && char.IsAsciiDigit(source[end]))
                    {
                        end++;
                    }
                    slop = BigInteger.Parse(source.AsSpan(digits, end - digits));
                }
                bool unknownPrefix = start < i && source[i - 1] == ':';
                token = new(c == '"' ? TokenKind.Phrase : TokenKind.QuotedWord,
                    (unknownPrefix ? source[start..i] : "") + source[(i + 1)..close],
                    unknownPrefix ? start : i, end, c == '"' ? slop : null);
                if (unknownPrefix)
                {
                    start = i;
                }
            }
            else { i++; continue; }

            Flush(i);
            if (token is not null)
            {
                tokens.Add(token);
            }
            start = i = end;
        }
        Flush(source.Length);
        return MergeWildcards(tokens, cancellation);
    }
    private static List<Token> MergeWildcards(List<Token> tokens, CancellationToken cancellation)
    {
        var result = new List<Token>();
        Token? pending = null;
        StringBuilder? glob = null;
        int end = 0;
        void Flush()
        {
            if (pending is not null)
            {
                result.Add(glob is null ? pending : new(TokenKind.Pattern, glob.ToString(), pending.Start, end));
            }
            pending = null;
            glob = null;
        }
        static bool Text(Token token) => token.Kind is TokenKind.Word or TokenKind.Wildcard or TokenKind.Phrase or TokenKind.QuotedWord;

        for (int i = 0; i < tokens.Count; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            var t = tokens[i];
            if (t.Kind == TokenKind.Wildcard)
            {
                if (pending is null || !Text(pending) || end != t.Start)
                {
                    Flush();
                }
                glob ??= new StringBuilder(pending?.Value);
                pending ??= t;
                glob.Append(t.Value);
                end = t.End;
                // A wildcard tag consumes at most one right-hand text token, even
                // when that token is another wildcard. Preserve that recovery rule.
                if (i + 1 < tokens.Count && Text(tokens[i + 1]) && tokens[i + 1].Start == end)
                {
                    var next = tokens[++i];
                    glob.Append(next.Value);
                    end = next.End;
                }
            }
            else
            {
                Flush();
                pending = t;
                end = t.End;
            }
        }
        Flush();
        return result;
    }

}
