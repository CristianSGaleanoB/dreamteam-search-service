namespace SearchService.Application.Search.Advanced;

/// <summary>Compile canonical ADVANCED text. Offsets identify UTF-16 slices of the original source.</summary>
internal sealed class AdvancedParser
{
    private const int LegacyDepthLimit = 200;
    private readonly List<QueryIssue> _issues = [];
    private readonly AdvancedValues _values;

    private AdvancedParser(TemporalContext? temporal) => _values = new(temporal, _issues);

    internal static ParseResult Parse(string source, TemporalContext? temporal, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!CandidateValidation.ValidText(source, allowEmpty: true))
        {
            throw new ArgumentException("Expected validated canonical query text.", nameof(source));
        }
        return new AdvancedParser(temporal).Compile(source, cancellation);
    }

    private sealed record Item(Expression? Node, string? Operator = null);
    private sealed class Group(QueryField? field, int firstIssue)
    {
        internal QueryField? Scope { get; } = field;
        internal int FirstIssue { get; } = firstIssue;
        internal Token? FirstToken { get; set; }
        internal LinkedList<Item> Items { get; } = new();
        internal void Add(Expression node) => Items.AddLast(new Item(node));
    }

    private ParseResult Compile(string source, CancellationToken cancellation)
    {
        var tokens = AdvancedLexer.Scan(source, cancellation);
        var opens = new Stack<int>();
        var matched = new HashSet<int>();
        var overflowRegions = new Dictionary<int, int>();
        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Kind == TokenKind.Open)
            {
                opens.Push(i);
                if (opens.Count == LegacyDepthLimit)
                {
                    overflowRegions[i] = tokens.Count - 1;
                }
            }
            else if (tokens[i].Kind == TokenKind.Close && opens.TryPop(out int open))
            {
                if (overflowRegions.ContainsKey(open))
                {
                    overflowRegions[open] = i;
                }
                matched.Add(open);
                matched.Add(i);
            }
        }

        var groups = new Stack<Group>();
        var group = new Group(null, 0);
        QueryField? pendingField = null;
        for (int i = 0; i < tokens.Count; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            var token = tokens[i];
            group.FirstToken ??= token;
            if (overflowRegions.TryGetValue(i, out int last))
            {
                _issues.Add(new(QueryIssueKind.TooDeep, null, token.Start, token.Span.Length));
                i = last;
                pendingField = null;
                group.Add(new Nothing());
                continue;
            }
            var field = pendingField ?? group.Scope;
            switch (token.Kind)
            {
                case TokenKind.Field:
                    if (pendingField is not null)
                    {
                        var previous = tokens[i - 1];
                        group.Add(new Words(group.Scope, previous.Span, source[previous.Start..previous.End], null));
                    }
                    pendingField = QueryField.Resolve(token.Value);
                    continue;
                case TokenKind.Open or TokenKind.Close when !matched.Contains(i):
                    continue; // Whoosh flattens unclosed groups and ignores spare closers.
                case TokenKind.Open:
                    groups.Push(group);
                    group = new(field, _issues.Count);
                    break;
                case TokenKind.Close:
                    var subtree = Reduce(group, cancellation);
                    group = groups.Pop();
                    group.Items.AddLast(new Item(subtree is Nothing ? null : subtree));
                    break;
                case TokenKind.Operator:
                    group.Items.AddLast(new Item(null, token.Value));
                    break;
                case TokenKind.Boost when group.Items.Last?.Value.Node is { } child && i > 0 && tokens[i - 1].End == token.Start:
                    // Preserve the decimal spelling even when a provider's score type cannot
                    // represent it. Scoring policy is outside the parser.
                    group.Items.Last.Value = new(token.Value == "1" ? child : new Weighted(child, token.Value));
                    break;
                case TokenKind.Every:
                    group.Add(new MatchAll());
                    break;
                default:
                    if (token.Kind == TokenKind.Boost)
                    {
                        token = token with { Kind = TokenKind.Word, Value = "^" + token.Value };
                    }
                    if (field?.Kind is FieldKind.Date or FieldKind.Timestamp && token.Kind == TokenKind.Word)
                    {
                        token = _values.JoinDateWords(tokens, ref i, source);
                    }
                    group.Add(_values.Read(token, field));
                    break;
            }
            pendingField = null;
        }

        var root = Reduce(group, cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (_issues.Count > 0)
        {
            return new ParseResult.Invalid(_issues.AsReadOnly());
        }
        if (_values.NeedsTemporalContext)
        {
            return new ParseResult.NeedsContext();
        }
        // Legacy reports parse diagnostics before attempting emission. A range in a
        // branch absorbed by match-all never reaches the unsupported-operation check.
        if (FindTextRange(root, cancellation) is { } range)
        {
            return new ParseResult.Invalid([new(QueryIssueKind.InvalidRange, range.Field?.Name ?? QueryField.Defaults[0].Field.Name,
                range.Span.Start, range.Span.Length)]);
        }
        return new ParseResult.Valid(new(source, root));
    }

    private static TextRange? FindTextRange(Expression root, CancellationToken cancellation)
    {
        var stack = new Stack<Expression>();
        stack.Push(root);
        while (stack.TryPop(out var node))
        {
            cancellation.ThrowIfCancellationRequested();
            switch (node)
            {
                case TextRange range: return range;
                case Weighted weighted: stack.Push(weighted.Child); break;
                case Negation negated: stack.Push(negated.Child); break;
                case Junction group:
                    for (int i = group.Children.Count - 1; i >= 0; i--)
                    {
                        stack.Push(group.Children[i]);
                    }
                    break;
            }
        }
        return null;
    }

    private Expression Reduce(Group group, CancellationToken cancellation)
    {
        var items = group.Items;
        if (items.Count(i => i.Operator is "ANDNOT" or "ANDMAYBE" or "REQUIRE") >= LegacyDepthLimit)
        {
            _issues.RemoveRange(group.FirstIssue, _issues.Count - group.FirstIssue);
            var location = group.FirstToken!;
            _issues.Add(new(QueryIssueKind.TooDeep, null, location.Start, location.Span.Length));
            return new Nothing();
        }

        // Separate passes are significant. Adjacency is the *last* operation. A
        // linked list avoids shifting the whole suffix for every explicit operator.
        foreach (string op in new[] { "NOT", "AND", "OR", "ANDNOT", "ANDMAYBE", "REQUIRE" })
        {
            var current = items.First;
            while (current is not null)
            {
                cancellation.ThrowIfCancellationRequested();
                var next = current.Next;
                if (current.Value.Operator == op)
                {
                    var left = current.Previous;
                    var right = current.Next;
                    items.Remove(current);
                    if (op == "NOT" && right is not null)
                    {
                        if (right.Value.Node is { } operand)
                        {
                            right.Value = new(new Negation(operand));
                        }
                        else
                        {
                            items.Remove(right);
                        }
                        next = left?.Next ?? items.First;
                    }
                    else if (op != "NOT" && left is not null && right is not null)
                    {
                        var combined = Combine(op, left.Value.Node, right.Value.Node);
                        left.Value = new(combined);
                        next = right.Next;
                        items.Remove(right);
                    }
                }
                current = next;
            }
        }
        var nodes = items.Select(i => i.Node).OfType<Expression>().ToArray();
        return nodes.Length switch { 0 => new Nothing(), 1 => nodes[0], _ => new Junction(BooleanOperation.And, nodes) };
    }

    private static Expression? Combine(string op, Expression? left, Expression? right)
    {
        if (left is null || right is null)
        {
            return left ?? right;
        }
        var kind = op switch
        {
            "AND" => BooleanOperation.And,
            "OR" => BooleanOperation.Or,
            "ANDNOT" => BooleanOperation.AndNot,
            "ANDMAYBE" => BooleanOperation.AndMaybe,
            _ => BooleanOperation.Require,
        };
        if (kind == BooleanOperation.Or && (left is MatchAll || right is MatchAll))
        {
            return new MatchAll();
        }
        if (kind is BooleanOperation.And or BooleanOperation.Or)
        {
            if (left is Junction prior && prior.Operation == kind && prior.Children is List<Expression> children)
            {
                children.Add(right);
                return prior;
            }
            return new Junction(kind, new List<Expression> { left, right });
        }
        return new Junction(kind, new[] { left, right });
    }
}
