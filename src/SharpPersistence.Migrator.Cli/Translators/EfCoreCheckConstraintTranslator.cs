using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharpPersistence.Migrator.Cli.Translators;

/// <summary>
/// Translates legacy <c>SqlCheckConstraintGenerator</c> invocation trees (e.g. <c>cc.Or(cc.And(...))</c>)
/// inside <c>HasCheckConstraint(name, ...)</c> into type-safe <c>expr =&gt; ...</c> predicates.
/// </summary>
internal static class EfCoreCheckConstraintTranslator
{
    private const string ExprParam = "expr";
    private const string EntityParam = "x";
    private const string GeneratorTypeName = "SqlCheckConstraintGenerator";
    private const string IndentStep = "    ";

    private const string MethodAnd = "And";
    private const string MethodOr = "Or";
    private const string MethodIsNull = "IsNull";
    private const string MethodIsNotNull = "IsNotNull";
    private const string MethodBetween = "Between";
    private const string MethodNotBetween = "NotBetween";
    private const string MethodIn = "In";
    private const string MethodNotIn = "NotIn";

    private static readonly HashSet<string> ComparisonMethods = new(StringComparer.Ordinal)
    {
        "EqualTo",
        "NotEqualTo",
        "GreaterThan",
        "GreaterThanOrEqual",
        "LessThan",
        "LessThanOrEqual"
    };

    private static readonly HashSet<string> StringLengthDataTypes = new(StringComparer.Ordinal)
    {
        "VarChar",
        "Text"
    };

    /// <summary>
    /// Detects whether a local variable declaration initializes a <c>SqlCheckConstraintGenerator</c>
    /// instance (e.g. <c>var cc = new SqlCheckConstraintGenerator(...);</c> or
    /// <c>SqlCheckConstraintGenerator cc = new(...);</c>).
    /// </summary>
    public static bool IsGeneratorDeclaration(
        LocalDeclarationStatementSyntax localDecl,
        out string variableName)
    {
        variableName = string.Empty;
        if (localDecl.Declaration.Variables.Count != 1)
        {
            return false;
        }

        var variable = localDecl.Declaration.Variables[0];
        var initExpr = variable.Initializer?.Value;
        if (initExpr is null)
        {
            return false;
        }

        if (initExpr is ObjectCreationExpressionSyntax objCreate &&
            IsGeneratorTypeName(objCreate.Type))
        {
            variableName = variable.Identifier.ValueText;
            return true;
        }

        if (initExpr is ImplicitObjectCreationExpressionSyntax &&
            IsGeneratorTypeName(localDecl.Declaration.Type))
        {
            variableName = variable.Identifier.ValueText;
            return true;
        }

        return false;
    }

    public static bool TryTranslate(
        ExpressionSyntax constraintArg,
        IReadOnlySet<string> generatorLocals,
        IReadOnlyDictionary<string, string> nameofColumnLocals,
        string? activeEntityTypeName,
        string baseIndent,
        string newline,
        out ExpressionSyntax? lambdaExpression,
        out HashSet<string> consumedLocals,
        out bool usesSqlColumnExtensions)
    {
        lambdaExpression = null;
        consumedLocals = new HashSet<string>(StringComparer.Ordinal);
        usesSqlColumnExtensions = false;

        if (generatorLocals.Count == 0)
        {
            return false;
        }

        var context = new TranslationContext(
            generatorLocals,
            nameofColumnLocals,
            activeEntityTypeName,
            newline,
            consumedLocals);

        if (!TryTranslateExpression(UnwrapParentheses(constraintArg), context, baseIndent, out var bodyCode) ||
            bodyCode is null)
        {
            return false;
        }

        usesSqlColumnExtensions = context.UsesSqlColumnExtensions;
        lambdaExpression = SyntaxFactory.ParseExpression($"{ExprParam} => {bodyCode}");
        return true;
    }

    private static bool TryTranslateExpression(
        ExpressionSyntax expr,
        TranslationContext ctx,
        string currentIndent,
        out string? translated)
    {
        translated = null;

        if (expr is not InvocationExpressionSyntax inv ||
            inv.Expression is not MemberAccessExpressionSyntax ma ||
            UnwrapParentheses(ma.Expression) is not IdentifierNameSyntax receiverId ||
            !ctx.GeneratorLocals.Contains(receiverId.Identifier.ValueText))
        {
            return false;
        }

        ctx.ConsumedLocals.Add(receiverId.Identifier.ValueText);
        var methodName = ma.Name.Identifier.ValueText;
        var args = inv.ArgumentList.Arguments;

        if (string.Equals(methodName, MethodAnd, StringComparison.Ordinal) ||
            string.Equals(methodName, MethodOr, StringComparison.Ordinal))
        {
            return TryTranslateCombinator(methodName, args, ctx, currentIndent, out translated);
        }

        if (string.Equals(methodName, MethodIsNull, StringComparison.Ordinal) ||
            string.Equals(methodName, MethodIsNotNull, StringComparison.Ordinal))
        {
            if (args.Count < 1 || !TryResolveColumn(args[0].Expression, ctx, out var colProp))
            {
                return false;
            }

            translated = $"{ExprParam}.Column({EntityParam} => {EntityParam}.{colProp}).{methodName}()";
            return true;
        }

        if (ComparisonMethods.Contains(methodName))
        {
            return TryTranslateComparison(methodName, args, ctx, out translated);
        }

        if (string.Equals(methodName, MethodBetween, StringComparison.Ordinal) ||
            string.Equals(methodName, MethodNotBetween, StringComparison.Ordinal))
        {
            if (args.Count < 3 || !TryResolveColumn(args[0].Expression, ctx, out var colProp))
            {
                return false;
            }

            var lower = args[1].Expression.WithoutTrivia().ToFullString();
            var upper = args[2].Expression.WithoutTrivia().ToFullString();
            translated = $"{ExprParam}.Column({EntityParam} => {EntityParam}.{colProp}).{methodName}({lower}, {upper})";
            return true;
        }

        if (string.Equals(methodName, MethodIn, StringComparison.Ordinal) ||
            string.Equals(methodName, MethodNotIn, StringComparison.Ordinal))
        {
            if (args.Count < 2 || !TryResolveColumn(args[0].Expression, ctx, out var colProp))
            {
                return false;
            }

            var values = args[1].Expression.WithoutTrivia().ToFullString();
            translated = $"{ExprParam}.Column({EntityParam} => {EntityParam}.{colProp}).{methodName}({values})";
            return true;
        }

        return false;
    }

    private static bool TryTranslateCombinator(
        string methodName,
        SeparatedSyntaxList<ArgumentSyntax> args,
        TranslationContext ctx,
        string currentIndent,
        out string? translated)
    {
        translated = null;
        if (args.Count < 2)
        {
            return false;
        }

        var childIndent = currentIndent + IndentStep;
        var children = new List<string>(args.Count);
        foreach (var arg in args)
        {
            if (!TryTranslateExpression(UnwrapParentheses(arg.Expression), ctx, childIndent, out var childCode) ||
                childCode is null)
            {
                return false;
            }

            children.Add(childCode);
        }

        var sb = new StringBuilder();
        sb.Append(ExprParam).Append('.').Append(methodName).Append('(');
        for (var i = 0; i < children.Count; i++)
        {
            sb.Append(ctx.Newline).Append(childIndent).Append(children[i]);
            if (i < children.Count - 1)
            {
                sb.Append(',');
            }
        }

        sb.Append(')');
        translated = sb.ToString();
        return true;
    }

    private static bool TryTranslateComparison(
        string methodName,
        SeparatedSyntaxList<ArgumentSyntax> args,
        TranslationContext ctx,
        out string? translated)
    {
        translated = null;
        if (args.Count < 2 || !TryResolveColumn(args[0].Expression, ctx, out var leftProp))
        {
            return false;
        }

        var rightExpr = UnwrapParentheses(args[1].Expression);
        var thirdExpr = args.Count >= 3 && IsPositionalOrTypeArg(args[2])
            ? UnwrapParentheses(args[2].Expression)
            : null;

        // Check SqlOperandType.Column vs SqlOperandType.Value
        if (thirdExpr is not null && TryGetEnumMember(thirdExpr, "SqlOperandType", out var operandKind))
        {
            if (string.Equals(operandKind, "Column", StringComparison.Ordinal))
            {
                if (!TryResolveColumn(rightExpr, ctx, out var rightProp))
                {
                    return false;
                }

                translated = $"{ExprParam}.Column({EntityParam} => {EntityParam}.{leftProp}).{methodName}({EntityParam} => {EntityParam}.{rightProp})";
                return true;
            }

            if (string.Equals(operandKind, "Value", StringComparison.Ordinal))
            {
                var rightText = rightExpr.WithoutTrivia().ToFullString();
                translated = $"{ExprParam}.Column({EntityParam} => {EntityParam}.{leftProp}).{methodName}({rightText})";
                return true;
            }

            return false;
        }

        // Check SqlDataType.VarChar / SqlDataType.Text -> .Length()
        var useLength = false;
        if (thirdExpr is not null && TryGetEnumMember(thirdExpr, "SqlDataType", out var dataTypeKind))
        {
            if (StringLengthDataTypes.Contains(dataTypeKind))
            {
                useLength = true;
                ctx.UsesSqlColumnExtensions = true;
            }
        }

        var rightValueText = rightExpr.WithoutTrivia().ToFullString();
        var colTarget = $"{ExprParam}.Column({EntityParam} => {EntityParam}.{leftProp})";
        translated = useLength
            ? $"{colTarget}.Length().{methodName}({rightValueText})"
            : $"{colTarget}.{methodName}({rightValueText})";
        return true;
    }

    private static bool IsPositionalOrTypeArg(ArgumentSyntax arg)
    {
        if (arg.NameColon is null)
        {
            return true;
        }

        var paramName = arg.NameColon.Name.Identifier.ValueText;
        return string.Equals(paramName, "rightOperandType", StringComparison.Ordinal) ||
               string.Equals(paramName, "leftOperandSqlDataType", StringComparison.Ordinal);
    }

    private static bool TryResolveColumn(
        ExpressionSyntax expr,
        TranslationContext ctx,
        out string propertyName)
    {
        if (EfCoreFilterExpressionTranslator.TryResolvePropertyName(
                expr,
                ctx.NameofColumnLocals,
                ctx.ActiveEntityTypeName,
                out propertyName,
                out var consumedLocal))
        {
            if (consumedLocal is not null)
            {
                ctx.ConsumedLocals.Add(consumedLocal);
            }

            return true;
        }

        return false;
    }

    private static bool TryGetEnumMember(ExpressionSyntax expr, string enumTypeName, out string memberName)
    {
        memberName = string.Empty;
        if (expr is MemberAccessExpressionSyntax ma)
        {
            var leftSimpleName = ma.Expression switch
            {
                IdentifierNameSyntax id => id.Identifier.ValueText,
                MemberAccessExpressionSyntax outer => outer.Name.Identifier.ValueText,
                _ => null
            };

            if (string.Equals(leftSimpleName, enumTypeName, StringComparison.Ordinal))
            {
                memberName = ma.Name.Identifier.ValueText;
                return true;
            }
        }

        return false;
    }

    private static bool IsGeneratorTypeName(TypeSyntax typeSyntax)
    {
        return typeSyntax switch
        {
            IdentifierNameSyntax id => string.Equals(id.Identifier.ValueText, GeneratorTypeName, StringComparison.Ordinal),
            QualifiedNameSyntax q => string.Equals(q.Right.Identifier.ValueText, GeneratorTypeName, StringComparison.Ordinal),
            _ => false
        };
    }

    private static ExpressionSyntax UnwrapParentheses(ExpressionSyntax expr)
    {
        while (expr is ParenthesizedExpressionSyntax paren)
        {
            expr = paren.Expression;
        }

        return expr;
    }

    private sealed class TranslationContext(
        IReadOnlySet<string> generatorLocals,
        IReadOnlyDictionary<string, string> nameofColumnLocals,
        string? activeEntityTypeName,
        string newline,
        HashSet<string> consumedLocals)
    {
        public IReadOnlySet<string> GeneratorLocals { get; } = generatorLocals;
        public IReadOnlyDictionary<string, string> NameofColumnLocals { get; } = nameofColumnLocals;
        public string? ActiveEntityTypeName { get; } = activeEntityTypeName;
        public string Newline { get; } = newline;
        public HashSet<string> ConsumedLocals { get; } = consumedLocals;
        public bool UsesSqlColumnExtensions { get; set; }
    }
}
