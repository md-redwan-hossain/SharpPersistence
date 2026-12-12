using System.Collections.Frozen;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharpPersistence.Migrator.Cli.Translators;

/// <summary>
/// Translates EF Core <c>HasFilter(...)</c> string expressions that interpolate or concatenate
/// <c>nameof(...)</c>-derived column locals into type-safe <c>expr =&gt; ...</c> predicates.
/// </summary>
internal static class EfCoreFilterExpressionTranslator
{
    private const string ExprParam = "expr";
    private const string EntityParam = "x";
    private const string ColumnPlaceholderPrefix = "__SP_COL_";
    private const string ColumnPlaceholderSuffix = "__";

    private static readonly FrozenSet<string> SupportedNameTransformMethods = FrozenSet.ToFrozenSet(
        [
            "Underscore",
            "ToLowerInvariant",
            "ToLower",
            "ToUpperInvariant",
            "ToUpper",
            "ToSnakeCase",
            "ToCamelCase",
            "ToPascalCase",
            "Trim"
        ],
        StringComparer.Ordinal);

    /// <summary>
    /// Extracts the C# property name from an expression rooted in <c>nameof(Entity.Prop)</c> or
    /// <c>nameof(Prop)</c>, optionally followed by zero-argument naming/casing transform calls
    /// (such as <c>.Underscore().ToLowerInvariant()</c>).
    /// </summary>
    public static bool TryExtractNameofProperty(
        ExpressionSyntax expr,
        string? activeEntityTypeName,
        out string propertyName)
    {
        propertyName = string.Empty;
        var current = UnwrapParentheses(expr);

        // Unwind chained zero-arg string transform calls like .Underscore().ToLowerInvariant()
        while (current is InvocationExpressionSyntax inv &&
               inv.Expression is MemberAccessExpressionSyntax ma &&
               inv.ArgumentList.Arguments.Count == 0 &&
               SupportedNameTransformMethods.Contains(ma.Name.Identifier.ValueText))
        {
            current = UnwrapParentheses(ma.Expression);
        }

        if (current is not InvocationExpressionSyntax nameofInv ||
            nameofInv.Expression is not IdentifierNameSyntax { Identifier.ValueText: "nameof" } ||
            nameofInv.ArgumentList.Arguments.Count != 1)
        {
            return false;
        }

        var argExpr = UnwrapParentheses(nameofInv.ArgumentList.Arguments[0].Expression);
        if (argExpr is IdentifierNameSyntax simpleId)
        {
            propertyName = simpleId.Identifier.ValueText;
            return true;
        }

        if (argExpr is MemberAccessExpressionSyntax memberAccess)
        {
            var prop = memberAccess.Name.Identifier.ValueText;
            // Accept nameof(Entity.Prop) or nameof(Namespace.Entity.Prop).
            // Reject nested property chains when the leading identifier is clearly a different entity
            // unless activeEntityTypeName is unknown.
            if (!string.IsNullOrEmpty(activeEntityTypeName))
            {
                var ownerText = memberAccess.Expression switch
                {
                    IdentifierNameSyntax id => id.Identifier.ValueText,
                    MemberAccessExpressionSyntax outerMa => outerMa.Name.Identifier.ValueText,
                    _ => null
                };

                var shortActiveName = Services.SchemaDriftVerifier.GetShortEntityName(activeEntityTypeName);
                if (ownerText is not null &&
                    !string.Equals(ownerText, activeEntityTypeName, StringComparison.Ordinal) &&
                    !string.Equals(ownerText, shortActiveName, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            propertyName = prop;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Resolves a column reference expression to a C# property name via either a tracked
    /// <c>nameof</c>-local variable or an inline <c>nameof(...)</c> expression.
    /// </summary>
    public static bool TryResolvePropertyName(
        ExpressionSyntax expr,
        IReadOnlyDictionary<string, string> nameofColumnLocals,
        string? activeEntityTypeName,
        out string propertyName,
        out string? consumedLocalName)
    {
        consumedLocalName = null;
        var unwrapped = UnwrapParentheses(expr);

        if (unwrapped is IdentifierNameSyntax id &&
            nameofColumnLocals.TryGetValue(id.Identifier.ValueText, out var mappedProp))
        {
            propertyName = mappedProp;
            consumedLocalName = id.Identifier.ValueText;
            return true;
        }

        return TryExtractNameofProperty(unwrapped, activeEntityTypeName, out propertyName);
    }

    public static bool TryTranslate(
        ExpressionSyntax filterArg,
        IReadOnlyDictionary<string, string> nameofColumnLocals,
        string? activeEntityTypeName,
        out ExpressionSyntax? lambdaExpression,
        out HashSet<string> consumedLocals)
    {
        lambdaExpression = null;
        consumedLocals = new HashSet<string>(StringComparer.Ordinal);

        var placeholderToProperty = new Dictionary<string, string>(StringComparer.Ordinal);
        var sqlBuilder = new StringBuilder();

        if (!TryFlattenFilterExpression(
                UnwrapParentheses(filterArg),
                nameofColumnLocals,
                activeEntityTypeName,
                sqlBuilder,
                placeholderToProperty,
                consumedLocals))
        {
            return false;
        }

        // Only rewrite when at least one typed column was resolved via nameof / tracked local.
        if (placeholderToProperty.Count == 0)
        {
            return false;
        }

        if (!TryTokenize(sqlBuilder.ToString(), placeholderToProperty, out var tokens) || tokens.Count == 0)
        {
            return false;
        }

        var parser = new FilterParser(tokens);
        if (!parser.TryParse(out var predicateCode) || predicateCode is null)
        {
            return false;
        }

        lambdaExpression = SyntaxFactory.ParseExpression($"{ExprParam} => {predicateCode}");
        return true;
    }

    private static bool TryFlattenFilterExpression(
        ExpressionSyntax expr,
        IReadOnlyDictionary<string, string> nameofColumnLocals,
        string? activeEntityTypeName,
        StringBuilder sqlBuilder,
        Dictionary<string, string> placeholderToProperty,
        HashSet<string> consumedLocals)
    {
        if (expr is InterpolatedStringExpressionSyntax interpolated)
        {
            foreach (var content in interpolated.Contents)
            {
                if (content is InterpolatedStringTextSyntax text)
                {
                    sqlBuilder.Append(text.TextToken.ValueText);
                }
                else if (content is InterpolationSyntax interp)
                {
                    if (interp.AlignmentClause is not null || interp.FormatClause is not null)
                    {
                        return false;
                    }

                    if (!TryResolvePropertyName(
                            interp.Expression,
                            nameofColumnLocals,
                            activeEntityTypeName,
                            out var propName,
                            out var localName))
                    {
                        return false;
                    }

                    var placeholder = $"{ColumnPlaceholderPrefix}{placeholderToProperty.Count}{ColumnPlaceholderSuffix}";
                    placeholderToProperty[placeholder] = propName;
                    if (localName is not null)
                    {
                        consumedLocals.Add(localName);
                    }

                    sqlBuilder.Append(placeholder);
                }
                else
                {
                    return false;
                }
            }

            return true;
        }

        if (expr is BinaryExpressionSyntax binary && binary.IsKind(SyntaxKind.AddExpression))
        {
            return TryFlattenFilterExpression(
                       UnwrapParentheses(binary.Left),
                       nameofColumnLocals,
                       activeEntityTypeName,
                       sqlBuilder,
                       placeholderToProperty,
                       consumedLocals) &&
                   TryFlattenFilterExpression(
                       UnwrapParentheses(binary.Right),
                       nameofColumnLocals,
                       activeEntityTypeName,
                       sqlBuilder,
                       placeholderToProperty,
                       consumedLocals);
        }

        if (expr is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.StringLiteralExpression))
        {
            sqlBuilder.Append(lit.Token.ValueText);
            return true;
        }

        if (TryResolvePropertyName(expr, nameofColumnLocals, activeEntityTypeName, out var prop, out var local))
        {
            var placeholder = $"{ColumnPlaceholderPrefix}{placeholderToProperty.Count}{ColumnPlaceholderSuffix}";
            placeholderToProperty[placeholder] = prop;
            if (local is not null)
            {
                consumedLocals.Add(local);
            }

            sqlBuilder.Append(placeholder);
            return true;
        }

        return false;
    }

    private static ExpressionSyntax UnwrapParentheses(ExpressionSyntax expr) =>
        EfCoreCheckConstraintTranslator.UnwrapParentheses(expr);

    private enum TokenKind
    {
        Column,
        StringLiteral,
        NumberLiteral,
        BoolLiteral,
        KeywordAnd,
        KeywordOr,
        KeywordNot,
        KeywordIs,
        KeywordNull,
        KeywordIn,
        KeywordBetween,
        Operator,
        LParen,
        RParen,
        Comma
    }

    private readonly record struct Token
    {
        public required TokenKind Kind { get; init; }
        public required string Value { get; init; }
    }

    private static bool TryTokenize(
        string sql,
        Dictionary<string, string> placeholderToProperty,
        out List<Token> tokens)
    {
        tokens = [];
        var i = 0;

        while (i < sql.Length)
        {
            var ch = sql[i];
            if (char.IsWhiteSpace(ch))
            {
                i++;
                continue;
            }

            if (ch == '(')
            {
                tokens.Add(new Token { Kind = TokenKind.LParen, Value = "(" });
                i++;
                continue;
            }

            if (ch == ')')
            {
                tokens.Add(new Token { Kind = TokenKind.RParen, Value = ")" });
                i++;
                continue;
            }

            if (ch == ',')
            {
                tokens.Add(new Token { Kind = TokenKind.Comma, Value = "," });
                i++;
                continue;
            }

            // Two-character comparison operators
            if (i + 1 < sql.Length)
            {
                var two = sql.Substring(i, 2);
                if (two is "!=" or "<>" or ">=" or "<=")
                {
                    tokens.Add(new Token { Kind = TokenKind.Operator, Value = two });
                    i += 2;
                    continue;
                }
            }

            if (ch is '=' or '>' or '<')
            {
                tokens.Add(new Token { Kind = TokenKind.Operator, Value = ch.ToString() });
                i++;
                continue;
            }

            // SQL single-quoted string literal
            if (ch == '\'')
            {
                i++;
                var sb = new StringBuilder();
                var closed = false;
                while (i < sql.Length)
                {
                    if (sql[i] == '\'')
                    {
                        if (i + 1 < sql.Length && sql[i + 1] == '\'')
                        {
                            sb.Append('\'');
                            i += 2;
                            continue;
                        }

                        i++;
                        closed = true;
                        break;
                    }

                    sb.Append(sql[i]);
                    i++;
                }

                if (!closed)
                {
                    return false;
                }

                tokens.Add(new Token { Kind = TokenKind.StringLiteral, Value = sb.ToString() });
                continue;
            }

            // Numeric literal (including optional leading minus)
            if (char.IsDigit(ch) || (ch == '-' && i + 1 < sql.Length && char.IsDigit(sql[i + 1])))
            {
                var start = i;
                if (ch == '-')
                {
                    i++;
                }

                var seenDot = false;
                while (i < sql.Length && (char.IsDigit(sql[i]) || (!seenDot && sql[i] == '.')))
                {
                    if (sql[i] == '.')
                    {
                        seenDot = true;
                    }

                    i++;
                }

                tokens.Add(new Token { Kind = TokenKind.NumberLiteral, Value = sql[start..i] });
                continue;
            }

            // Quoted placeholder (e.g. "\"__SP_COL_0__\"" or "`__SP_COL_0__`")
            if (ch == '"')
            {
                var endQuote = sql.IndexOf('"', i + 1);
                if (endQuote < 0)
                {
                    return false;
                }

                var inner = sql[(i + 1)..endQuote];
                if (placeholderToProperty.TryGetValue(inner, out var quotedProp))
                {
                    tokens.Add(new Token { Kind = TokenKind.Column, Value = quotedProp });
                    i = endQuote + 1;
                    continue;
                }

                return false;
            }

            // Identifiers, placeholders, and SQL keywords
            if (char.IsLetter(ch) || ch == '_')
            {
                var start = i;
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_'))
                {
                    i++;
                }

                var word = sql[start..i];
                if (placeholderToProperty.TryGetValue(word, out var propName))
                {
                    tokens.Add(new Token { Kind = TokenKind.Column, Value = propName });
                    continue;
                }

                var upper = word.ToUpperInvariant();
                switch (upper)
                {
                    case "AND":
                        tokens.Add(new Token { Kind = TokenKind.KeywordAnd, Value = upper });
                        break;
                    case "OR":
                        tokens.Add(new Token { Kind = TokenKind.KeywordOr, Value = upper });
                        break;
                    case "NOT":
                        tokens.Add(new Token { Kind = TokenKind.KeywordNot, Value = upper });
                        break;
                    case "IS":
                        tokens.Add(new Token { Kind = TokenKind.KeywordIs, Value = upper });
                        break;
                    case "NULL":
                        tokens.Add(new Token { Kind = TokenKind.KeywordNull, Value = upper });
                        break;
                    case "IN":
                        tokens.Add(new Token { Kind = TokenKind.KeywordIn, Value = upper });
                        break;
                    case "BETWEEN":
                        tokens.Add(new Token { Kind = TokenKind.KeywordBetween, Value = upper });
                        break;
                    case "TRUE":
                        tokens.Add(new Token { Kind = TokenKind.BoolLiteral, Value = "true" });
                        break;
                    case "FALSE":
                        tokens.Add(new Token { Kind = TokenKind.BoolLiteral, Value = "false" });
                        break;
                    default:
                        return false;
                }

                continue;
            }

            return false;
        }

        return true;
    }

    private sealed class FilterParser(List<Token> tokens)
    {
        private int _pos;

        public bool TryParse(out string? result)
        {
            result = null;
            if (!TryParseOr(out var expr) || _pos != tokens.Count)
            {
                return false;
            }

            result = expr;
            return true;
        }

        private bool TryParseOr(out string? result)
        {
            result = null;
            if (!TryParseAnd(out var first) || first is null)
            {
                return false;
            }

            if (!Match(TokenKind.KeywordOr))
            {
                result = first;
                return true;
            }

            var items = new List<string> { first };
            do
            {
                if (!TryParseAnd(out var next) || next is null)
                {
                    return false;
                }

                items.Add(next);
            }
            while (Match(TokenKind.KeywordOr));

            result = $"{ExprParam}.Or({string.Join(", ", items)})";
            return true;
        }

        private bool TryParseAnd(out string? result)
        {
            result = null;
            if (!TryParseUnary(out var first) || first is null)
            {
                return false;
            }

            if (!Match(TokenKind.KeywordAnd))
            {
                result = first;
                return true;
            }

            var items = new List<string> { first };
            do
            {
                if (!TryParseUnary(out var next) || next is null)
                {
                    return false;
                }

                items.Add(next);
            }
            while (Match(TokenKind.KeywordAnd));

            result = $"{ExprParam}.And({string.Join(", ", items)})";
            return true;
        }

        private bool TryParseUnary(out string? result)
        {
            result = null;
            if (Match(TokenKind.KeywordNot))
            {
                if (!TryParseUnary(out var inner) || inner is null)
                {
                    return false;
                }

                result = $"{inner}.Not()";
                return true;
            }

            return TryParsePrimary(out result);
        }

        private bool TryParsePrimary(out string? result)
        {
            result = null;

            if (Match(TokenKind.LParen))
            {
                if (!TryParseOr(out var inner) || inner is null || !Match(TokenKind.RParen))
                {
                    return false;
                }

                result = inner;
                return true;
            }

            if (!TryConsume(TokenKind.Column, out var colToken))
            {
                return false;
            }

            var colExpr = $"{ExprParam}.Column({EntityParam} => {EntityParam}.{colToken.Value})";

            // IS [NOT] NULL / IS [NOT] TRUE|FALSE
            if (Match(TokenKind.KeywordIs))
            {
                var negated = Match(TokenKind.KeywordNot);
                if (Match(TokenKind.KeywordNull))
                {
                    result = negated ? $"{colExpr}.IsNotNull()" : $"{colExpr}.IsNull()";
                    return true;
                }

                if (TryConsume(TokenKind.BoolLiteral, out var boolTok))
                {
                    var method = negated ? "NotEqualTo" : "EqualTo";
                    result = $"{colExpr}.{method}({boolTok.Value})";
                    return true;
                }

                return false;
            }

            // [NOT] IN (...) or [NOT] BETWEEN a AND b
            var prefixNot = Match(TokenKind.KeywordNot);
            if (Match(TokenKind.KeywordIn))
            {
                if (!Match(TokenKind.LParen))
                {
                    return false;
                }

                var values = new List<string>();
                do
                {
                    if (!TryParseLiteral(out var litVal) || litVal is null)
                    {
                        return false;
                    }

                    values.Add(litVal);
                }
                while (Match(TokenKind.Comma));

                if (!Match(TokenKind.RParen) || values.Count == 0)
                {
                    return false;
                }

                var method = prefixNot ? "NotIn" : "In";
                result = $"{colExpr}.{method}({string.Join(", ", values)})";
                return true;
            }

            if (Match(TokenKind.KeywordBetween))
            {
                if (!TryParseLiteral(out var lower) || lower is null ||
                    !Match(TokenKind.KeywordAnd) ||
                    !TryParseLiteral(out var upper) || upper is null)
                {
                    return false;
                }

                var method = prefixNot ? "NotBetween" : "Between";
                result = $"{colExpr}.{method}({lower}, {upper})";
                return true;
            }

            if (prefixNot)
            {
                return false;
            }

            // Comparison operators: =, !=, <>, >, >=, <, <=
            if (TryConsume(TokenKind.Operator, out var opToken))
            {
                var method = opToken.Value switch
                {
                    "=" => "EqualTo",
                    "!=" or "<>" => "NotEqualTo",
                    ">" => "GreaterThan",
                    ">=" => "GreaterThanOrEqual",
                    "<" => "LessThan",
                    "<=" => "LessThanOrEqual",
                    _ => null
                };

                if (method is null)
                {
                    return false;
                }

                if (TryConsume(TokenKind.Column, out var rightCol))
                {
                    result = $"{colExpr}.{method}({EntityParam} => {EntityParam}.{rightCol.Value})";
                    return true;
                }

                if (TryParseLiteral(out var rightLit) && rightLit is not null)
                {
                    result = $"{colExpr}.{method}({rightLit})";
                    return true;
                }

                return false;
            }

            return false;
        }

        private bool TryParseLiteral(out string? csharpLiteral)
        {
            csharpLiteral = null;
            if (_pos >= tokens.Count)
            {
                return false;
            }

            var tok = tokens[_pos];
            switch (tok.Kind)
            {
                case TokenKind.NumberLiteral:
                case TokenKind.BoolLiteral:
                    _pos++;
                    csharpLiteral = tok.Value;
                    return true;
                case TokenKind.StringLiteral:
                    _pos++;
                    csharpLiteral = SyntaxFactory.LiteralExpression(
                        SyntaxKind.StringLiteralExpression,
                        SyntaxFactory.Literal(tok.Value)).ToFullString();
                    return true;
                default:
                    return false;
            }
        }

        private bool Match(TokenKind kind)
        {
            if (_pos < tokens.Count && tokens[_pos].Kind == kind)
            {
                _pos++;
                return true;
            }

            return false;
        }

        private bool TryConsume(TokenKind kind, out Token token)
        {
            if (_pos < tokens.Count && tokens[_pos].Kind == kind)
            {
                token = tokens[_pos++];
                return true;
            }

            token = default;
            return false;
        }
    }
}
