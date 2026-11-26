using System.Collections.Frozen;
using System.Numerics;

namespace SearchService.Application.Search.Advanced;

public enum FieldKind { Text, Keyword, Number, Date, Timestamp, Structured }

public sealed record QueryField(string Name, FieldKind Kind, ulong? Maximum = null)
{
    private static readonly QueryField[] s_fields =
    [
        new("title", FieldKind.Text), new("content", FieldKind.Text), new("correspondent", FieldKind.Text),
        new("document_type", FieldKind.Text), new("storage_path", FieldKind.Text), new("original_filename", FieldKind.Text),
        new("tag", FieldKind.Text), new("checksum", FieldKind.Keyword), new("asn", FieldKind.Number, uint.MaxValue),
        new("page_count", FieldKind.Number, long.MaxValue), new("num_notes", FieldKind.Number, long.MaxValue),
        new("created", FieldKind.Date), new("added", FieldKind.Timestamp), new("modified", FieldKind.Timestamp),
        new("notes.user", FieldKind.Structured), new("notes.note", FieldKind.Structured),
        new("custom_fields.name", FieldKind.Structured), new("custom_fields.value", FieldKind.Structured),
    ];

    private static readonly FrozenDictionary<string, QueryField> s_registry = s_fields.ToFrozenDictionary(f => f.Name);
    internal static QueryField? Resolve(string name) => s_registry.GetValueOrDefault(name switch
    {
        "type" => "document_type",
        "path" => "storage_path",
        "notes" => "notes.note",
        "custom_fields" => "custom_fields.value",
        _ => name,
    });

    // Unfielded leaves expand in place. The boost applies only to the implicit title alternative.
    public static IReadOnlyList<(QueryField Field, int Boost)> Defaults { get; } =
        Array.AsReadOnly(new[] { "title", "content", "correspondent", "document_type", "tag" }
            .Select(name => (s_registry[name], name == "title" ? 2 : 1)).ToArray());
}

public readonly record struct SourceSpan(int Start, int Length);
public enum BooleanOperation { And, Or, AndNot, AndMaybe, Require }
public abstract record Expression;
public sealed record Junction(BooleanOperation Operation, IReadOnlyList<Expression> Children) : Expression;
public sealed record Negation(Expression Child) : Expression;
public sealed record Weighted(Expression Child, string Factor) : Expression;
public sealed record Nothing : Expression;
public sealed record MatchAll : Expression;
public abstract record Leaf(QueryField? Field, SourceSpan Span) : Expression;
public sealed record Exists(QueryField? Field, SourceSpan Span) : Leaf(Field, Span);
// Null slop denotes a term. Keep phrase adjacency, field and negation ancestry for the leaf rewrites.
public sealed record Words(QueryField? Field, SourceSpan Span, string Text, BigInteger? Slop) : Leaf(Field, Span);
public enum PatternKind { Prefix, Glob }
public readonly record struct Bounds<T>(T? Lower, T? Upper, bool IncludeLower, bool IncludeUpper) where T : struct;
public sealed record Numeric(QueryField Field, SourceSpan Span, Bounds<ulong> Values) : Leaf(Field, Span)
{
    // Keep the u64 predicate intact even when no v1 projection can satisfy it.
    public bool CanMatchProjection
    {
        get
        {
            ulong first = Values.Lower ?? 0;
            if (Values.Lower.HasValue && !Values.IncludeLower)
            {
                if (first == ulong.MaxValue)
                {
                    return false;
                }
                first++;
            }
            return first <= Field!.Maximum && (Values.Upper is not { } hi || first < hi || first == hi && Values.IncludeUpper);
        }
    }
}
public sealed record Temporal(QueryField Field, SourceSpan Span, Bounds<DateTimeOffset> Values) : Leaf(Field, Span);
internal sealed record TemporalContext(DateTimeOffset ReferenceInstant, TimeZoneInfo Zone);

internal enum QueryIssueKind { InvalidNumber, InvalidDate, InvalidPattern, InvalidRange, TooDeep }
internal sealed record QueryIssue(QueryIssueKind Kind, string? LogicalField, int Start, int Length);
public sealed record AdvancedQuery(string Source, Expression Root);
internal abstract record ParseResult
{
    internal sealed record NeedsContext : ParseResult;
    internal sealed record Valid(AdvancedQuery Query) : ParseResult;
    internal sealed record Invalid(IReadOnlyList<QueryIssue> Issues) : ParseResult;
}
