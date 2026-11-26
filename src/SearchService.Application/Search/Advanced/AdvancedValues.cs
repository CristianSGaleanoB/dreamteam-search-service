using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SearchService.Application.Search.Advanced;

// A text range parses successfully in Whoosh. Only a surviving range fails at emission.
internal sealed record TextRange(QueryField? Field, SourceSpan Span) : Leaf(Field, Span);

internal sealed partial class AdvancedValues(TemporalContext? context, List<QueryIssue> issues)
{
    internal bool NeedsTemporalContext { get; private set; }

    [GeneratedRegex(@"\[[a-zA-Z0-9]-[a-zA-Z0-9]\]")]
    private static partial Regex BareBracketRange();

    internal Expression Read(Token token, QueryField? field)
    {
        // NFC per leaf keeps original spans and grammar punctuation intact. U+FFFE
        // is a valid scalar and composition boundary rejected by ICU String.Normalize.
        string value = token.Value.Contains('\uFFFE')
            ? string.Join('\uFFFE', token.Value.Split('\uFFFE').Select(v => v.Normalize())) : token.Value.Normalize();
        bool isRange = token.Kind == TokenKind.Range;
        string? lo = value, hi = value;
        bool includeLo = true, includeHi = true;
        if (isRange)
        {
            // The separator offset belongs to the original, pre-NFC token.
            lo = Bound(token.Value[1..token.RangeSeparator], lower: true);
            hi = Bound(token.Value[(token.RangeSeparator + 2)..^1], lower: false);
            includeLo = value[0] == '[';
            includeHi = value[^1] == ']';
        }

        if (field?.Kind is FieldKind.Date or FieldKind.Timestamp)
        {
            if (context is null)
            {
                NeedsTemporalContext = true;
                return new Nothing();
            }
            if (token.Kind == TokenKind.InvalidDate || !isRange && (string.IsNullOrWhiteSpace(value) || token.Kind == TokenKind.Word && value.Contains(':') && !AdvancedDates.IsClock(value)))
            {
                return Error(QueryIssueKind.InvalidDate);
            }
            if (!isRange && token.Kind is TokenKind.QuotedWord or TokenKind.Phrase &&
                value.IndexOf(" to ", StringComparison.OrdinalIgnoreCase) is int at && at >= 0)
            {
                lo = value[..at];
                hi = value[(at + 4)..];
                if (string.IsNullOrWhiteSpace(lo) || string.IsNullOrWhiteSpace(hi))
                {
                    return Error(QueryIssueKind.InvalidDate);
                }
            }
            var dates = AdvancedDates.Interpret(lo, hi, includeLo, includeHi, context, field.Kind == FieldKind.Date);
            return dates is { } bounds ? new Temporal(field, token.Span, bounds) : Error(QueryIssueKind.InvalidDate);
        }

        if (isRange && field?.Kind != FieldKind.Number)
        {
            return new TextRange(field, token.Span);
        }
        if (!isRange && value == "*" && (token.Kind == TokenKind.Pattern || field?.Kind == FieldKind.Number))
        {
            return new Exists(field, token.Span);
        }
        if (token.Kind == TokenKind.Pattern && value.AsSpan().IndexOfAny('*', '?') >= 0)
        {
            if (field?.Kind is FieldKind.Number or FieldKind.Structured)
            {
                return Error(QueryIssueKind.InvalidPattern);
            }
            bool prefix = value.EndsWith('*') && value.AsSpan(0, value.Length - 1).IndexOfAny('*', '?', '[') < 0;
            return new Pattern(field, token.Span, prefix ? PatternKind.Prefix : PatternKind.Glob, value);
        }
        if (field?.Kind == FieldKind.Number)
        {
            if (!Number(lo, out var lower) || !Number(hi, out var upper))
            {
                return Error(QueryIssueKind.InvalidNumber);
            }
            return new Numeric(field, token.Span, new(lower, upper, includeLo, includeHi));
        }
        if (token.Kind != TokenKind.Phrase && !value.Contains('*') && !value.Contains('?') && BareBracketRange().IsMatch(value))
        {
            return Error(QueryIssueKind.InvalidPattern);
        }
        if (field?.Name == "tag" && token.Kind == TokenKind.Word && value.Contains(','))
        {
            var parts = value.Split(',', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0)
            {
                var terms = parts.Select(s => new Words(field, token.Span, s, null)).ToArray();
                return terms.Length == 1 ? terms[0] : new Junction(BooleanOperation.And, terms);
            }
        }
        return new Words(field, token.Span, value, token.Slop);

        Expression Error(QueryIssueKind kind)
        {
            if (field is null && kind == QueryIssueKind.InvalidPattern)
            {
                foreach (var target in QueryField.Defaults)
                {
                    Add(target.Field.Name);
                }
            }
            else
            {
                Add(field?.Name);
            }
            return new Nothing();
            void Add(string? name) => issues.Add(new(kind, name, token.Start, token.Span.Length));
        }
    }

    private static string? Bound(string value, bool lower)
    {
        if (value.Length == 0)
        {
            return null;
        }
        value = lower ? value.TrimEnd() : value.TrimStart();
        return value.Length >= 2 && value[0] == '\'' && value[^1] == '\'' ? value[1..^1] : value;
    }

    // Python int() accepts decimal Unicode digits and a single underscore between digits.
    private static bool Number(string? value, out ulong? result)
    {
        result = null;
        if (value is null)
        {
            return true;
        }
        var input = value.AsSpan().Trim();
        bool negative = input.StartsWith("-");
        if (negative || input.StartsWith("+"))
        {
            input = input[1..];
        }
        bool digit = false;
        ulong number = 0;
        foreach (var rune in input.EnumerateRunes())
        {
            if (digit && rune.Value == '_') { digit = false; continue; }
            if (Rune.GetUnicodeCategory(rune) != UnicodeCategory.DecimalDigitNumber)
            {
                return false;
            }
            uint next = (uint)Rune.GetNumericValue(rune);
            if (number > (ulong.MaxValue - next) / 10)
            {
                return false;
            }
            number = number * 10 + next;
            digit = true;
        }
        result = number;
        return digit && (!negative || number == 0);
    }

    internal Token JoinDateWords(List<Token> tokens, ref int i, string source)
    {
        var head = tokens[i];
        if (context is null || i + 1 == tokens.Count || tokens[i + 1].Kind != TokenKind.Word)
        {
            return head;
        }
        string first = head.Value.ToLowerInvariant();
        string second = tokens[i + 1].Value.ToLowerInvariant();
        bool keyword = first == "previous" && second is "week" or "month" or "quarter" or "year"
            || first == "this" && second is "month" or "year";
        if (keyword)
        {
            var last = tokens[++i];
            head = head with { Value = first + " " + second, End = last.End };
        }

        // Same bounded lookahead as DateParserPlugin. Only a complete date spelling
        // consumes adjacent ordinary words. An unrelated term remains in the Boolean tree.
        int lastWord = i;
        while (lastWord + 1 < tokens.Count && lastWord - i < 15 && tokens[lastWord + 1].Kind == TokenKind.Word
            && tokens[lastWord + 1].Start > tokens[lastWord].End)
        {
            lastWord++;
        }
        for (int end = lastWord; end > i; end--)
        {
            var candidate = string.Join(' ', new[] { head.Value }.Concat(tokens.GetRange(i + 1, end - i).Select(t => t.Value)));
            bool periodWithClock = keyword && end == i + 1 && AdvancedDates.IsClock(tokens[end].Value);
            if (!periodWithClock && !AdvancedDates.Recognizes(candidate, context))
            {
                continue;
            }
            i = end;
            return head with { Value = source[head.Start..tokens[end].End], End = tokens[end].End, Kind = TokenKind.InvalidDate };
        }
        return head;
    }
}
