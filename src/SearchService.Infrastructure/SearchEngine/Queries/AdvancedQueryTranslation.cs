using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using SearchService.Application.Indexing;
using SearchService.Application.Search.Advanced;

namespace SearchService.Infrastructure.SearchEngine.Queries;

public enum TranslationLimit { FieldMapping, TimestampPrecision, Boost, ExpressionShape, Depth, PatternNormalization }

public abstract record AdvancedTranslation
{
    public sealed record Translated(JsonObject Query, bool RequiresEpochMicrosecondFields = false,
        bool RequiresPatternStems = false) : AdvancedTranslation;
    public sealed record Unsupported(TranslationLimit Reason) : AdvancedTranslation;
}

public static class AdvancedQueryTranslation
{
    private const long UnixEpochTicks = 621355968000000000;
    private const int MaximumDeterminizedStates = 10000;
    internal const int MaximumPatternStemInputs = 256;
    private static readonly HashSet<string> s_stemmedLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        "ar", "arabic", "da", "danish", "nl", "dutch", "en", "english", "fi", "finnish", "fr", "french",
        "de", "german", "hu", "hungarian", "it", "italian", "no", "norwegian", "pt", "portuguese",
        "ro", "romanian", "ru", "russian", "es", "spanish", "sv", "swedish", "tr", "turkish",
    };

    private sealed record Plan(JsonObject Query, string? NestedPath = null);

    public static AdvancedTranslation Translate(AdvancedQuery query, CancellationToken cancellation = default,
        string? language = null, IReadOnlyDictionary<string, string>? patternStems = null)
    {
        var result = Visit(query.Root, cancellation, 0, language, patternStems);
        if (result is Plan plan)
        {
            return new AdvancedTranslation.Translated(
                plan.NestedPath is null ? plan.Query : Nested(plan.NestedPath, plan.Query),
                RequiresEpochMicrosecondFields(query.Root), RequiresPatternStems(query.Root, language));
        }
        return result is JsonObject clause
            ? new AdvancedTranslation.Translated(clause, RequiresEpochMicrosecondFields(query.Root),
                RequiresPatternStems(query.Root, language))
            : (AdvancedTranslation)result;
    }

    internal static IReadOnlyList<string> PatternStemInputs(AdvancedQuery query, string? language)
    {
        if (string.IsNullOrWhiteSpace(language) || !s_stemmedLanguages.Contains(language)) { return []; }
        var values = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<Expression>();
        stack.Push(query.Root);
        while (stack.Count > 0)
        {
            switch (stack.Pop())
            {
                case Pattern { Field: null } pattern:
                    foreach (var (field, _) in QueryField.Defaults)
                    {
                        if (field.Kind == FieldKind.Text) { AddLiterals(pattern); }
                    }
                    break;
                case Pattern { Field.Kind: FieldKind.Text } pattern:
                    AddLiterals(pattern);
                    break;
                case Junction junction:
                    foreach (var child in junction.Children) { stack.Push(child); }
                    break;
                case Negation negation:
                    stack.Push(negation.Child);
                    break;
                case Weighted weighted:
                    stack.Push(weighted.Child);
                    break;
            }
        }
        return values.Take(MaximumPatternStemInputs + 1).ToArray();

        void AddLiterals(Pattern pattern)
        {
            foreach (var part in pattern.Parts().Where(part => part.Kind == GlobPartKind.Literal))
            {
                string normalized = NormalizeLiteral(part.Spelling);
                if (normalized.EnumerateRunes().Count() is > 0 and < 129) { values.Add(normalized); }
            }
        }
    }

    private static bool RequiresEpochMicrosecondFields(Expression expression) => expression switch
    {
        Temporal { Field.Name: "added" or "modified" } => true,
        Junction junction => junction.Children.Any(RequiresEpochMicrosecondFields),
        Negation negation => RequiresEpochMicrosecondFields(negation.Child),
        Weighted weighted => RequiresEpochMicrosecondFields(weighted.Child),
        _ => false,
    };

    private static bool RequiresPatternStems(Expression expression, string? language) => expression switch
    {
        Pattern { Field: null } when !string.IsNullOrWhiteSpace(language) && s_stemmedLanguages.Contains(language) => true,
        Pattern { Field.Kind: FieldKind.Text } when !string.IsNullOrWhiteSpace(language) && s_stemmedLanguages.Contains(language) => true,
        Junction junction => junction.Children.Any(child => RequiresPatternStems(child, language)),
        Negation negation => RequiresPatternStems(negation.Child, language),
        Weighted weighted => RequiresPatternStems(weighted.Child, language),
        _ => false,
    };

    private static object Visit(Expression expression, CancellationToken cancellation, int depth, string? language,
        IReadOnlyDictionary<string, string>? patternStems)
    {
        cancellation.ThrowIfCancellationRequested();
        if (depth > 19) { return new AdvancedTranslation.Unsupported(TranslationLimit.Depth); }

        switch (expression)
        {
            case Nothing:
                return Clause("match_none", new());
            case MatchAll:
                return Clause("match_all", new());
            case Negation negation:
                {
                    var child = Visit(negation.Child, cancellation, depth + 1, language, patternStems);
                    return AsPlan(child) is { } negative
                        ? Clause("bool", new()
                        {
                            ["filter"] = new JsonObject { ["match_all"] = new JsonObject() },
                            ["must_not"] = AtRoot(negative),
                        })
                        : child;
                }
            case Weighted weighted:
                {
                    if (!float.TryParse(weighted.Factor, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out float factor)
                        || !float.IsFinite(factor) || factor == 0 && weighted.Factor.Any(c => c is >= '1' and <= '9'))
                    {
                        return new AdvancedTranslation.Unsupported(TranslationLimit.Boost);
                    }
                    var operand = Visit(weighted.Child, cancellation, depth + 1, language, patternStems);
                    return AsPlan(operand) is { } scored
                        ? new Plan(new JsonObject { ["bool"] = new JsonObject { ["must"] = scored.Query, ["boost"] = factor } }, scored.NestedPath)
                        : operand;
                }
            case Junction junction:
                return Group(junction, cancellation, depth, language, patternStems);
            case Numeric number when number.Field is { } numberField && NumericField(numberField) is { } numericField:
                return Number(number, numericField);
            case Exists exists:
                return ExistsQuery(exists.Field);
            case Temporal temporal when temporal.Field is not null:
                return Time(temporal);
            case Temporal:
                return new AdvancedTranslation.Unsupported(TranslationLimit.FieldMapping);
            case Words words:
                return WordsQuery(words);
            case Pattern pattern:
                return PatternQuery(pattern, patternStems);
            case Leaf:
                return new AdvancedTranslation.Unsupported(TranslationLimit.FieldMapping);
            default:
                return new AdvancedTranslation.Unsupported(TranslationLimit.ExpressionShape);
        }
    }

    private static object WordsQuery(Words words)
    {
        var fields = words.Field is null ? QueryField.Defaults.Select(item => (item.Field, item.Boost))
            : [(words.Field!, 1)];
        var plans = new List<Plan>();
        foreach (var (field, boost) in fields)
        {
            if (Map(field) is not { } target) { return new AdvancedTranslation.Unsupported(TranslationLimit.FieldMapping); }
            JsonObject clause;
            if (field.Kind == FieldKind.Keyword)
            {
                if (words.Slop is not null) { return new AdvancedTranslation.Unsupported(TranslationLimit.ExpressionShape); }
                clause = Clause("term", new() { [target.Field] = words.Text });
            }
            else if (words.Slop is { } slop)
            {
                if (slop < 1 || slop > int.MaxValue) { return new AdvancedTranslation.Unsupported(TranslationLimit.ExpressionShape); }
                var body = new JsonObject
                {
                    ["query"] = words.Text,
                    ["analyzer"] = "paperless_advanced",
                    ["slop"] = (int)slop,
                };
                if (boost != 1) { body["boost"] = boost; }
                clause = Clause("match_phrase", new() { [target.Field] = body });
            }
            else
            {
                var body = new JsonObject
                {
                    ["query"] = words.Text,
                    ["analyzer"] = "paperless_advanced",
                    ["operator"] = "and",
                };
                if (boost != 1) { body["boost"] = boost; }
                clause = Clause("match", new() { [target.Field] = body });
            }

            Plan primary = new(clause, target.NestedPath);
            if (words.Field is null && target.NestedPath is null && CjkField(field) is { } cjkField)
            {
                var cjk = CjkAlternative(words.Text, cjkField, words.Slop is not null);
                if (cjk is not null) { primary = new Plan(Disjunction([primary.Query, cjk]), null); }
            }
            plans.Add(primary);
        }
        return plans.Count == 1 ? plans[0] : new Plan(Disjunction(plans.Select(AtRoot)));
    }

    private static object PatternQuery(Pattern pattern, IReadOnlyDictionary<string, string>? patternStems)
    {
        if (pattern.Field is null)
        {
            var alternatives = new List<JsonObject>();
            foreach (var (field, boost) in QueryField.Defaults)
            {
                if (Map(field) is not { } target) { return new AdvancedTranslation.Unsupported(TranslationLimit.FieldMapping); }
                var translated = PatternClause(pattern, field, target.Field, boost, patternStems);
                if (translated is not JsonObject query) { return translated; }
                alternatives.Add(target.NestedPath is null ? query : AtRoot(new Plan(query, target.NestedPath)));
            }
            return new Plan(Disjunction(alternatives));
        }
        if (pattern.Field.Kind == FieldKind.Structured || Map(pattern.Field) is not { } mapping)
        {
            return new AdvancedTranslation.Unsupported(TranslationLimit.FieldMapping);
        }
        var result = PatternClause(pattern, pattern.Field, mapping.Field, 1, patternStems);
        return result is JsonObject clause ? new Plan(clause, mapping.NestedPath) : result;
    }

    private static object PatternClause(Pattern pattern, QueryField field, string physicalField, int boost,
        IReadOnlyDictionary<string, string>? patternStems)
    {
        IReadOnlyDictionary<string, string>? applicableStems = field.Kind == FieldKind.Text ? patternStems : null;
        string normalized = NormalizeGlob(pattern, applicableStems);
        if (normalized.Length == 0) { return new AdvancedTranslation.Unsupported(TranslationLimit.ExpressionShape); }
        JsonObject query;
        if (pattern.Kind == PatternKind.Prefix)
        {
            string prefix = NormalizeLiteral(pattern.Glob[..^1]);
            if (prefix.Length == 0) { return new AdvancedTranslation.Unsupported(TranslationLimit.ExpressionShape); }
            var alternatives = new List<JsonObject> { PrefixClause(prefix, physicalField, boost) };
            if (field.Kind == FieldKind.Text && patternStems?.GetValueOrDefault(prefix) is { } stem && stem != prefix)
            {
                alternatives.Add(PrefixClause(stem, physicalField, boost));
            }
            query = alternatives.Count == 1 ? alternatives[0] : Disjunction(alternatives);
        }
        else
        {
            var body = new JsonObject
            {
                ["value"] = normalized,
                ["flags"] = "NONE",
                ["rewrite"] = "constant_score",
                ["max_determinized_states"] = MaximumDeterminizedStates,
            };
            if (boost != 1) { body["boost"] = boost; }
            query = Clause("regexp", new() { [physicalField] = body });
        }
        return query;
    }

    private static JsonObject PrefixClause(string prefix, string field, int boost)
    {
        var body = new JsonObject { ["value"] = prefix, ["rewrite"] = "constant_score" };
        if (boost != 1) { body["boost"] = boost; }
        return Clause("prefix", new() { [field] = body });
    }

    private static string NormalizeGlob(Pattern pattern, IReadOnlyDictionary<string, string>? patternStems)
    {
        var result = new StringBuilder(pattern.Glob.Length * 2);
        foreach (var part in pattern.Parts())
        {
            switch (part.Kind)
            {
                case GlobPartKind.Literal:
                    string foldedLiteral = NormalizeLiteral(part.Spelling);
                    if (patternStems?.GetValueOrDefault(foldedLiteral) is { } stem && stem != foldedLiteral)
                    {
                        result.Append('(').Append(EscapeRegex(foldedLiteral)).Append('|').Append(EscapeRegex(stem)).Append(')');
                    }
                    else
                    {
                        result.Append(EscapeRegex(foldedLiteral));
                    }
                    break;
                case GlobPartKind.AnySequence:
                    result.Append(".*");
                    break;
                case GlobPartKind.AnyCharacter:
                    result.Append('.');
                    break;
                case GlobPartKind.CharacterClass:
                    {
                        var contents = part.Spelling[1..^1];
                        bool negate = contents.StartsWith('!');
                        if (negate) { contents = contents[1..]; }
                        result.Append('[');
                        if (negate) { result.Append('^'); }
                        foreach (char value in contents)
                        {
                            char normalizedValue = value;
                            if (value is not '-' and not '\\')
                            {
                                string folded = NormalizeLiteral(value.ToString());
                                if (folded.Length != 1) { return ""; }
                                normalizedValue = folded[0];
                            }
                            if (normalizedValue is ']' or '^') { result.Append('\\'); }
                            result.Append(normalizedValue);
                        }
                        result.Append(']');
                        break;
                    }
            }
        }
        return result.ToString();
    }

    private static string EscapeRegex(string value)
    {
        var result = new StringBuilder(value.Length * 2);
        foreach (char character in value)
        {
            if (".?+*|{}[]()\"\\#@&~<>".Contains(character)) { result.Append('\\'); }
            result.Append(character);
        }
        return result.ToString();
    }

    private static string NormalizeLiteral(string value)
    {
        var lower = value.Normalize(NormalizationForm.FormC).ToLowerInvariant();
        var decomposed = lower.Normalize(NormalizationForm.FormD);
        var result = new StringBuilder(decomposed.Length);
        foreach (var rune in decomposed.EnumerateRunes())
        {
            switch (rune.Value)
            {
                case 0x00DF: result.Append("ss"); break;
                case 0x00E6: result.Append("ae"); break;
                case 0x0153: result.Append("oe"); break;
                case 0x00F8: result.Append('o'); break;
                case 0x0142: result.Append('l'); break;
                case 0x0111: result.Append('d'); break;
                case 0x00FE: result.Append("th"); break;
                case 0x0131: result.Append('i'); break;
                default:
                    if (Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark))
                    {
                        result.Append(rune.ToString());
                    }
                    break;
            }
        }
        return result.ToString();
    }

    private static JsonObject? CjkAlternative(string text, string field, bool phrase)
    {
        var runs = CjkRuns(text).ToArray();
        if (runs.Length == 0) { return null; }
        var clauses = runs.Select(run => Clause("match", new()
        {
            [field] = new JsonObject
            {
                ["query"] = run,
                ["analyzer"] = "paperless_cjk",
                ["operator"] = "and",
            },
        })).ToArray();
        return phrase ? Conjunction(clauses) : Disjunction(clauses);
    }

    private static IEnumerable<string> CjkRuns(string text)
    {
        var current = new StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            if (IsCjk(rune))
            {
                current.Append(rune.ToString());
            }
            else if (current.Length > 0)
            {
                yield return current.ToString();
                current.Clear();
            }
        }
        if (current.Length > 0) { yield return current.ToString(); }
    }

    private static bool IsCjk(Rune rune)
    {
        int value = rune.Value;
        return value is >= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF
            or >= 0xF900 and <= 0xFAFF or >= 0x20000 and <= 0x2FA1F or >= 0x30000 and <= 0x323AF
            or >= 0x3040 and <= 0x30FF or >= 0x31F0 and <= 0x31FF or >= 0x1B000 and <= 0x1B16F
            or >= 0x1AFF0 and <= 0x1AFFF or >= 0x1100 and <= 0x11FF or >= 0x3130 and <= 0x318F
            or >= 0xA960 and <= 0xA97F or >= 0xAC00 and <= 0xD7FF
            || value is 0x3006 or 0x30FC or 0xFF70 or 0xFF9E or 0xFF9F;
    }

    private static object ExistsQuery(QueryField? field)
    {
        var fields = field is null ? QueryField.Defaults.Select(item => item.Field) : [field!];
        var plans = new List<Plan>();
        foreach (var item in fields)
        {
            if (Map(item) is not { } target) { return new AdvancedTranslation.Unsupported(TranslationLimit.FieldMapping); }
            plans.Add(new Plan(ExistsClause(target.Field), target.NestedPath));
        }
        return plans.Count == 1 ? plans[0] : new Plan(Disjunction(plans.Select(AtRoot)));
    }

    private static object Number(Numeric number, string field)
    {
        if (!number.CanMatchProjection) { return Clause("match_none", new()); }
        var bounds = number.Values;
        if (bounds.Lower == bounds.Upper && bounds.Lower is { } exact && bounds.IncludeLower && bounds.IncludeUpper)
        {
            return Clause("term", new() { [field] = checked((long)exact) });
        }
        var range = new JsonObject();
        if (bounds.Lower is { } lower) { range[bounds.IncludeLower ? "gte" : "gt"] = checked((long)lower); }
        if (bounds.Upper is { } upper && upper <= number.Field!.Maximum)
        {
            range[bounds.IncludeUpper ? "lte" : "lt"] = checked((long)upper);
        }
        return range.Count == 0 ? ExistsClause(field) : Clause("range", new() { [field] = range });
    }

    private static object Time(Temporal temporal)
    {
        string field = temporal.Field!.Name;
        var bounds = temporal.Values;
        if (bounds.Lower is null && bounds.Upper is null)
        {
            return ExistsQuery(temporal.Field);
        }
        if (field == "created")
        {
            var range = new JsonObject();
            if (bounds.Lower is { } lower) { range[bounds.IncludeLower ? "gte" : "gt"] = TimestampText(lower); }
            if (bounds.Upper is { } upper) { range[bounds.IncludeUpper ? "lte" : "lt"] = TimestampText(upper); }
            return Clause("range", new() { ["created"] = range });
        }

        long? min = bounds.Lower is { } start ? LowerEpochMicroseconds(start, bounds.IncludeLower) : null;
        long? max = bounds.Upper is { } end ? UpperEpochMicroseconds(end, bounds.IncludeUpper) : null;
        if (min > SearchTimestamp.MaximumEpochMicroseconds || max < SearchTimestamp.MinimumEpochMicroseconds
            || min is { } minimum && max is { } maximum && minimum > maximum)
        {
            return Clause("match_none", new());
        }
        min = min < SearchTimestamp.MinimumEpochMicroseconds ? null : min;
        max = max > SearchTimestamp.MaximumEpochMicroseconds ? null : max;
        var timestampRange = new JsonObject();
        string physical = field == "added" ? "added_epoch_micros" : "modified_epoch_micros";
        if (min is { } lowerMicros) { timestampRange["gte"] = lowerMicros; }
        if (max is { } upperMicros) { timestampRange["lte"] = upperMicros; }
        return timestampRange.Count == 0 ? ExistsClause(physical) : Clause("range", new() { [physical] = timestampRange });
    }

    private static string TimestampText(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    private static long LowerEpochMicroseconds(DateTimeOffset value, bool inclusive)
    {
        long ticks = value.UtcDateTime.Ticks - UnixEpochTicks;
        return inclusive ? CeilingDivide(ticks, 10) : FloorDivide(ticks, 10) + 1;
    }

    private static long UpperEpochMicroseconds(DateTimeOffset value, bool inclusive)
    {
        long ticks = value.UtcDateTime.Ticks - UnixEpochTicks;
        return inclusive ? FloorDivide(ticks, 10) : CeilingDivide(ticks, 10) - 1;
    }

    private static long FloorDivide(long value, long divisor)
    {
        long quotient = Math.DivRem(value, divisor, out long remainder);
        return remainder < 0 ? quotient - 1 : quotient;
    }

    private static long CeilingDivide(long value, long divisor) =>
        -FloorDivide(-value, divisor);

    private static object Group(Junction group, CancellationToken cancellation, int depth, string? language,
        IReadOnlyDictionary<string, string>? patternStems)
    {
        bool variadic = group.Operation is BooleanOperation.And or BooleanOperation.Or;
        if (group.Children.Count == 0 || !variadic && group.Children.Count != 2)
        {
            return new AdvancedTranslation.Unsupported(TranslationLimit.ExpressionShape);
        }
        var children = new List<Plan>(group.Children.Count);
        foreach (var expression in group.Children)
        {
            var result = Visit(expression, cancellation, depth + 1, language, patternStems);
            if (AsPlan(result) is not { } plan) { return result; }
            children.Add(plan);
        }
        if (group.Operation == BooleanOperation.And) { return ConjoinPlans(children); }
        if (group.Operation == BooleanOperation.Or) { return new Plan(Disjunction(children.Select(AtRoot))); }

        var left = AtRoot(children[0]);
        var right = AtRoot(children[1]);
        return group.Operation switch
        {
            BooleanOperation.AndNot => Clause("bool", new() { ["must"] = left, ["must_not"] = right }),
            BooleanOperation.AndMaybe => Clause("bool", new() { ["must"] = left, ["should"] = right }),
            BooleanOperation.Require => Clause("bool", new() { ["must"] = left, ["filter"] = right }),
            _ => new AdvancedTranslation.Unsupported(TranslationLimit.ExpressionShape),
        };
    }

    private static Plan ConjoinPlans(IReadOnlyList<Plan> children)
    {
        if (children.Count == 1) { return children[0]; }
        var clauses = new List<JsonObject>();
        var nested = new Dictionary<string, List<JsonObject>>(StringComparer.Ordinal);
        foreach (var child in children)
        {
            if (child.NestedPath is null) { clauses.Add(child.Query); }
            else
            {
                if (!nested.TryGetValue(child.NestedPath, out var samePath)) { nested[child.NestedPath] = samePath = []; }
                samePath.Add(child.Query);
            }
        }
        foreach (var (path, samePath) in nested)
        {
            var query = samePath.Count == 1 ? samePath[0] : Conjunction(samePath);
            clauses.Add(Nested(path, query));
        }
        return new Plan(Conjunction(clauses));
    }

    private static JsonObject AtRoot(Plan plan) =>
        plan.NestedPath is null ? plan.Query : Nested(plan.NestedPath, plan.Query);

    private static Plan? AsPlan(object result) => result switch
    {
        Plan plan => plan,
        JsonObject query => new Plan(query),
        _ => null,
    };

    private static JsonObject Nested(string path, JsonObject query) =>
        Clause("nested", new() { ["path"] = path, ["query"] = query });

    private static JsonObject Conjunction(IEnumerable<JsonObject> children)
    {
        var clauses = children.ToArray();
        return clauses.Length == 1 ? clauses[0] : Clause("bool", new() { ["must"] = new JsonArray(clauses) });
    }

    private static JsonObject Disjunction(IEnumerable<JsonObject> children)
    {
        var clauses = children.ToArray();
        return clauses.Length == 1 ? clauses[0]
            : Clause("bool", new() { ["should"] = new JsonArray(clauses), ["minimum_should_match"] = 1 });
    }

    private sealed record PhysicalField(string Field, string? NestedPath = null);

    private static PhysicalField? Map(QueryField field) => field.Name switch
    {
        "title" => new("title"),
        "content" => new("content"),
        "correspondent" => new("correspondent"),
        "document_type" => new("document_type"),
        "storage_path" => new("storage_path"),
        "original_filename" => new("original_filename"),
        "tag" => new("tag"),
        "checksum" => new("checksum"),
        "asn" => new("asn"),
        "page_count" => new("page_count"),
        "num_notes" => new("num_notes"),
        "created" => new("created"),
        "added" => new("added_epoch_micros"),
        "modified" => new("modified_epoch_micros"),
        "notes.user" => new("notes.user", "notes"),
        "notes.note" => new("notes.text", "notes"),
        "custom_fields.name" => new("customFields.name", "customFields"),
        "custom_fields.value" => new("customFields.value", "customFields"),
        _ => null,
    };

    private static string? CjkField(QueryField field) =>
        field.Name is "title" or "content" or "correspondent" or "document_type" or "tag"
            ? field.Name + "_cjk" : null;

    private static string? NumericField(QueryField field) =>
        field.Kind == FieldKind.Number && (field.Name is "asn" or "page_count" or "num_notes")
            ? field.Name : null;

    private static JsonObject ExistsClause(string field) => Clause("exists", new() { ["field"] = field });

    private static JsonObject Clause(string name, JsonObject body) =>
        new() { [name] = body };
}
