namespace SearchService.Application.Search.Advanced;

public enum GlobPartKind { Literal, AnySequence, AnyCharacter, CharacterClass }
public readonly record struct GlobPart(GlobPartKind Kind, string Spelling);

public sealed record Pattern(QueryField? Field, SourceSpan Span, PatternKind Kind, string Glob) : Leaf(Field, Span)
{
    // Preserve typed class bodies for the field-specific normalizer, including negation,
    // hyphens and a leading literal ']'. An unmatched '[' is part of a literal run.
    public IEnumerable<GlobPart> Parts()
    {
        int lastClose = Glob.LastIndexOf(']');
        int literal = 0;
        for (int i = 0; i < Glob.Length; i++)
        {
            int end = i + 1;
            GlobPartKind kind;
            switch (Glob[i])
            {
                case '*': kind = GlobPartKind.AnySequence; break;
                case '?': kind = GlobPartKind.AnyCharacter; break;
                case '[':
                    if (end < Glob.Length && Glob[end] == '!')
                    {
                        end++;
                    }
                    if (end < Glob.Length && Glob[end] == ']')
                    {
                        end++;
                    }
                    if (end > lastClose)
                    {
                        continue;
                    }
                    end = Glob.IndexOf(']', end) + 1;
                    kind = GlobPartKind.CharacterClass;
                    break;
                default: continue;
            }
            if (literal < i)
            {
                yield return new(GlobPartKind.Literal, Glob[literal..i]);
            }
            yield return new(kind, Glob[i..end]);
            literal = end;
            i = end - 1;
        }
        if (literal < Glob.Length)
        {
            yield return new(GlobPartKind.Literal, Glob[literal..]);
        }
    }
}
