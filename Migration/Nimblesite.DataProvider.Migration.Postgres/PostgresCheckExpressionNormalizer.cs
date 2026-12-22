using SqlParser;
using SqlParser.Ast;
using SqlParser.Dialects;

namespace Nimblesite.DataProvider.Migration.Postgres;

/// <summary>
/// Implements [MIG-CHECK-CONSTRAINT-EXPRESSION-DRIFT] (#57): PostgreSQL
/// reformats check-constraint predicates when reading them back from
/// <c>pg_get_expr</c> — it wraps everything in parens, replaces
/// <c>col IN ('a', 'b')</c> with <c>(col = ANY (ARRAY['a'::text, 'b'::text]))</c>,
/// and adds <c>::text</c> casts around plain identifiers. To make drift
/// detection stable across reapply, the inspector reverses those rewrites
/// so the live expression matches the YAML literal form before storage in
/// <see cref="CheckConstraintDefinition.Expression"/>.
/// </summary>
internal static class PostgresCheckExpressionNormalizer
{
    /// <summary>
    /// Normalise a check-constraint expression read from <c>pg_get_expr</c>
    /// into the form the user is likely to have written in YAML. Strips
    /// added <c>::text</c> casts, unwraps superfluous outer parens, and
    /// rewrites <c>(col = ANY (ARRAY[lit, ...]))</c> back to <c>col IN (...)</c>.
    /// Returns the input unchanged when parsing fails.
    /// </summary>
    public static string Normalize(string expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            return expression;
        }

        var parsed = TryParseExpression(expression.Trim());
        if (parsed is null)
        {
            return expression;
        }

        return RenderCanonical(parsed);
    }

    private static Expression? TryParseExpression(string expression)
    {
        try
        {
            var sql = $"SELECT 1 WHERE {expression}";
            var statements = new Parser().ParseSql(sql, new PostgreSqlDialect());
            if (statements.Count == 0 || statements[0] is not Statement.Select select)
            {
                return null;
            }
            if (select.Query.Body is not SetExpression.SelectExpression body)
            {
                return null;
            }
            return body.Select.Selection;
        }
        catch (ParserException)
        {
            return null;
        }
    }

    /// <summary>
    /// Canonical rendering shared with [MIG-POSTGRES-CATALOG-EQUIVALENT-EXPRESSIONS]:
    /// both live catalog predicates and desired YAML predicates pass through
    /// PostgreSQL's parser, and the resulting AST is rendered here so the two
    /// sides compare in one canonical form.
    /// </summary>
    internal static string RenderCanonical(Expression expression)
    {
        var simplified = Simplify(expression);
        var rewritten = TryRewriteAnyArrayToIn(simplified);
        if (rewritten is not null)
        {
            return rewritten;
        }
        return Render(simplified);
    }

    // Strip noise added by pg_get_expr: outer Nested wrappers, redundant
    // (x)::text casts. These don't change semantics but break naive string
    // comparison against YAML.
    private static Expression Simplify(Expression expression)
    {
        if (expression is Expression.Nested n)
        {
            return Simplify(n.Expression);
        }
        if (expression is Expression.Cast cast && IsRedundantCast(cast))
        {
            return Simplify(cast.Expression);
        }
        if (expression is Expression.BinaryOp bin)
        {
            return new Expression.BinaryOp(Simplify(bin.Left), bin.Op, Simplify(bin.Right));
        }
        if (expression is Expression.AnyOp any)
        {
            return new Expression.AnyOp(
                Simplify(any.Left),
                any.CompareOp,
                Simplify(any.Right),
                any.IsSome
            );
        }
        if (expression is Expression.Array arr)
        {
            var simpler = new Sequence<Expression>(arr.Arr.Element.Select(Simplify));
            return new Expression.Array(new ArrayExpression(simpler, arr.Arr.Named));
        }
        return expression;
    }

    private static bool IsRedundantCast(Expression.Cast cast)
    {
        // Casts to common Postgres scalar types that pg_get_expr adds around
        // every identifier reference. These are semantically transparent in
        // the context of a CHECK predicate.
        if (cast.DataType is not DataType.Text and not DataType.Varchar and not DataType.Custom)
        {
            return false;
        }
        return true;
    }

    private static string? TryRewriteAnyArrayToIn(Expression expression)
    {
        if (
            expression is not Expression.AnyOp any
            || any.CompareOp != BinaryOperator.Eq
            || any.Right is not Expression.Array arr
        )
        {
            return null;
        }
        var literals = new List<string>();
        foreach (var element in arr.Arr.Element)
        {
            var literal = ExtractStringLiteral(element);
            if (literal is null)
            {
                return null;
            }
            literals.Add(literal);
        }
        return $"{Render(any.Left)} IN ({string.Join(", ", literals)})";
    }

    private static string? RenderLiteralValue(Value value)
    {
        if (value is Value.SingleQuotedString s)
        {
            return $"'{s.Value.Replace("'", "''", StringComparison.Ordinal)}'";
        }
        if (value is Value.Number n)
        {
            return n.Value;
        }
        if (value is Value.Boolean b)
        {
            return b.Value ? "true" : "false";
        }
        return null;
    }

    private static string? ExtractStringLiteral(Expression element)
    {
        var unwrapped = element;
        if (unwrapped is Expression.Cast cast)
        {
            unwrapped = cast.Expression;
        }
        if (unwrapped is not Expression.LiteralValue lit)
        {
            return null;
        }
        return RenderLiteralValue(lit.Value);
    }

    private static string Render(Expression expression)
    {
        if (expression is Expression.Identifier id)
        {
            return id.Ident.Value;
        }
        if (expression is Expression.CompoundIdentifier compound)
        {
            return string.Join(".", compound.Idents.Select(i => i.Value));
        }
        if (expression is Expression.LiteralValue lit)
        {
            var rendered = RenderLiteralValue(lit.Value);
            if (rendered is not null)
            {
                return rendered;
            }
        }
        if (expression is Expression.BinaryOp bin)
        {
            return $"{RenderOperand(bin.Left, bin.Op, isRight: false)} {RenderOp(bin.Op)} {RenderOperand(bin.Right, bin.Op, isRight: true)}";
        }
        if (expression is Expression.AnyOp && TryRewriteAnyArrayToIn(expression) is { } inList)
        {
            return inList;
        }
        if (expression is Expression.Nested nested)
        {
            return $"({Render(nested.Expression)})";
        }
        if (expression is Expression.Cast cast)
        {
            // Only casts PostgreSQL adds on its own are noise; any other cast
            // changes the predicate's meaning and must survive.
            return IsRedundantCast(cast)
                ? Render(cast.Expression)
                : $"{Parenthesize(cast.Expression, !IsAtomic(cast.Expression))}::{cast.DataType.ToSql()}";
        }
        // Preserve every unhandled expression rather than discarding its
        // operands. A lossy fallback makes CHECK constraints look different
        // on every rerun and can conceal meaningful predicate changes.
        return expression.ToSql();
    }

    // Simplify strips every parenthesis PostgreSQL deparses, so the grouping
    // the tree encodes is written back wherever precedence would regroup it.
    private static string RenderOperand(Expression operand, BinaryOperator parent, bool isRight) =>
        Parenthesize(operand, NeedsParentheses(operand, parent, isRight));

    private static string Parenthesize(Expression expression, bool wrap) =>
        wrap ? $"({Render(expression)})" : Render(expression);

    private static bool NeedsParentheses(Expression operand, BinaryOperator parent, bool isRight)
    {
        if (operand is not Expression.BinaryOp child)
        {
            // AND/OR bind looser than every non-binary predicate (IS NULL, IN,
            // BETWEEN, NOT); tighter operators need the operand kept whole.
            return Precedence(parent) > AndPrecedence && !IsAtomic(operand);
        }
        var (inner, outer) = (Precedence(child.Op), Precedence(parent));
        return inner == UnknownPrecedence
            || outer == UnknownPrecedence
            || inner < outer
            || (inner == outer && (isRight || inner == ComparisonPrecedence));
    }

    private static bool IsAtomic(Expression expression) =>
        expression
            is Expression.Identifier
                or Expression.CompoundIdentifier
                or Expression.LiteralValue
                or Expression.Function
                or Expression.Nested
                or Expression.Cast;

    private const int UnknownPrecedence = 0;
    private const int AndPrecedence = 2;
    private const int ComparisonPrecedence = 3;

    // PostgreSQL operator precedence, loosest first.
    private static int Precedence(BinaryOperator op) =>
        op switch
        {
            BinaryOperator.Or => 1,
            BinaryOperator.And => AndPrecedence,
            BinaryOperator.Eq
            or BinaryOperator.NotEq
            or BinaryOperator.Lt
            or BinaryOperator.LtEq
            or BinaryOperator.Gt
            or BinaryOperator.GtEq => ComparisonPrecedence,
            BinaryOperator.StringConcat
            or BinaryOperator.PGRegexMatch
            or BinaryOperator.PGRegexNotMatch
            or BinaryOperator.PGRegexIMatch
            or BinaryOperator.PGRegexNotIMatch => 4,
            BinaryOperator.Plus or BinaryOperator.Minus => 5,
            BinaryOperator.Multiply or BinaryOperator.Divide or BinaryOperator.Modulo => 6,
            _ => UnknownPrecedence,
        };

    // Operators with no canonical rewrite still have to render as valid SQL:
    // the canonical text is parsed again by PostgreSQL when it is compared.
    private static readonly Dictionary<BinaryOperator, string> OtherOperators = new()
    {
        [BinaryOperator.PGLikeMatch] = "~~",
        [BinaryOperator.PGNotLikeMatch] = "!~~",
        [BinaryOperator.PGILikeMatch] = "~~*",
        [BinaryOperator.PGNotILikeMatch] = "!~~*",
        [BinaryOperator.Arrow] = "->",
        [BinaryOperator.LongArrow] = "->>",
        [BinaryOperator.HashArrow] = "#>",
        [BinaryOperator.HashLongArrow] = "#>>",
        [BinaryOperator.AtArrow] = "@>",
        [BinaryOperator.ArrowAt] = "<@",
        [BinaryOperator.BitwiseAnd] = "&",
        [BinaryOperator.BitwiseOr] = "|",
        [BinaryOperator.PGBitwiseXor] = "#",
        [BinaryOperator.PGBitwiseShiftLeft] = "<<",
        [BinaryOperator.PGBitwiseShiftRight] = ">>",
        [BinaryOperator.PGOverlap] = "&&",
    };

    private static string RenderOp(BinaryOperator op)
    {
        if (op == BinaryOperator.Plus)
        {
            return "+";
        }
        if (op == BinaryOperator.Minus)
        {
            return "-";
        }
        if (op == BinaryOperator.Multiply)
        {
            return "*";
        }
        if (op == BinaryOperator.Divide)
        {
            return "/";
        }
        if (op == BinaryOperator.Modulo)
        {
            return "%";
        }
        if (op == BinaryOperator.StringConcat)
        {
            return "||";
        }
        if (OtherOperators.TryGetValue(op, out var symbol))
        {
            return symbol;
        }
        if (op == BinaryOperator.PGRegexMatch)
        {
            return "~";
        }
        if (op == BinaryOperator.PGRegexNotMatch)
        {
            return "!~";
        }
        if (op == BinaryOperator.PGRegexIMatch)
        {
            return "~*";
        }
        if (op == BinaryOperator.PGRegexNotIMatch)
        {
            return "!~*";
        }
        if (op == BinaryOperator.Eq)
        {
            return "=";
        }
        if (op == BinaryOperator.NotEq)
        {
            return "<>";
        }
        if (op == BinaryOperator.Lt)
        {
            return "<";
        }
        if (op == BinaryOperator.LtEq)
        {
            return "<=";
        }
        if (op == BinaryOperator.Gt)
        {
            return ">";
        }
        if (op == BinaryOperator.GtEq)
        {
            return ">=";
        }
        if (op == BinaryOperator.And)
        {
            return "AND";
        }
        if (op == BinaryOperator.Or)
        {
            return "OR";
        }
        return op.ToString();
    }
}
