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
    private const string MethodNot = "Not";
    private const string MethodCase = "Case";
    private const string MethodWhen = "When";
    private const string MethodEndWithElse = "EndWithElse";
    private const string MethodEnd = "End";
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
        out bool usesSqlColumnExtensions,
        IReadOnlyDictionary<(string EntityName, string PropertyName), string>? entityPropertyTypes = null,
        IReadOnlyList<string>? candidateNamespaces = null)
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
            consumedLocals,
            entityPropertyTypes,
            candidateNamespaces);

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
            inv.Expression is not MemberAccessExpressionSyntax ma)
        {
            return false;
        }

        var methodName = ma.Name.Identifier.ValueText;
        if (string.Equals(methodName, MethodEndWithElse, StringComparison.Ordinal) ||
            string.Equals(methodName, MethodEnd, StringComparison.Ordinal))
        {
            return TryTranslateCaseChain(inv, ctx, currentIndent, out translated);
        }

        if (UnwrapParentheses(ma.Expression) is not IdentifierNameSyntax receiverId ||
            !ctx.GeneratorLocals.Contains(receiverId.Identifier.ValueText))
        {
            return false;
        }

        ctx.ConsumedLocals.Add(receiverId.Identifier.ValueText);
        var args = inv.ArgumentList.Arguments;

        if (string.Equals(methodName, MethodAnd, StringComparison.Ordinal) ||
            string.Equals(methodName, MethodOr, StringComparison.Ordinal))
        {
            return TryTranslateCombinator(methodName, args, ctx, currentIndent, out translated);
        }

        if (string.Equals(methodName, MethodNot, StringComparison.Ordinal))
        {
            if (args.Count != 1 ||
                !TryTranslateExpression(UnwrapParentheses(args[0].Expression), ctx, currentIndent, out var inner) ||
                inner is null)
            {
                return false;
            }

            translated = $"{ExprParam}.Not({inner})";
            return true;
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

            var stripToString = IsNonStringProperty(colProp, ctx);
            var lowerExpr = stripToString ? StripRedundantToString(args[1].Expression) : args[1].Expression;
            var upperExpr = stripToString ? StripRedundantToString(args[2].Expression) : args[2].Expression;
            var lower = lowerExpr.WithoutTrivia().ToFullString();
            var upper = upperExpr.WithoutTrivia().ToFullString();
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

            var valuesExpr = IsNonStringProperty(colProp, ctx)
                ? StripRedundantToString(args[1].Expression)
                : args[1].Expression;
            var values = valuesExpr.WithoutTrivia().ToFullString();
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

    private static bool TryTranslateCaseChain(
        InvocationExpressionSyntax terminalInv,
        TranslationContext ctx,
        string currentIndent,
        out string? translated)
    {
        translated = null;
        if (terminalInv.Expression is not MemberAccessExpressionSyntax terminalMa)
        {
            return false;
        }

        var terminalName = terminalMa.Name.Identifier.ValueText;
        ExpressionSyntax? elseArg = null;
        if (string.Equals(terminalName, MethodEndWithElse, StringComparison.Ordinal))
        {
            if (terminalInv.ArgumentList.Arguments.Count != 1)
            {
                return false;
            }

            elseArg = UnwrapParentheses(terminalInv.ArgumentList.Arguments[0].Expression);
        }
        else if (string.Equals(terminalName, MethodEnd, StringComparison.Ordinal))
        {
            if (terminalInv.ArgumentList.Arguments.Count != 0)
            {
                return false;
            }
        }
        else
        {
            return false;
        }

        var branchesStack = new Stack<(ExpressionSyntax Condition, ExpressionSyntax Then)>();
        var current = UnwrapParentheses(terminalMa.Expression);
        string? rootLocal = null;

        while (current is InvocationExpressionSyntax curInv &&
               curInv.Expression is MemberAccessExpressionSyntax curMa)
        {
            var curMethod = curMa.Name.Identifier.ValueText;
            if (string.Equals(curMethod, MethodWhen, StringComparison.Ordinal))
            {
                if (!TryExtractWhenArguments(curInv.ArgumentList.Arguments, out var condExpr, out var thenExpr))
                {
                    return false;
                }

                branchesStack.Push((condExpr, thenExpr));
                current = UnwrapParentheses(curMa.Expression);
                continue;
            }

            if (string.Equals(curMethod, MethodCase, StringComparison.Ordinal) &&
                curInv.ArgumentList.Arguments.Count == 0 &&
                UnwrapParentheses(curMa.Expression) is IdentifierNameSyntax id &&
                ctx.GeneratorLocals.Contains(id.Identifier.ValueText))
            {
                rootLocal = id.Identifier.ValueText;
                break;
            }

            return false;
        }

        if (rootLocal is null || branchesStack.Count == 0)
        {
            return false;
        }

        ctx.ConsumedLocals.Add(rootLocal);

        var rawBranches = branchesStack.ToArray();
        var isElseTrue = elseArg is null || elseArg.IsKind(SyntaxKind.TrueLiteralExpression);
        var isElseFalse = elseArg is not null && elseArg.IsKind(SyntaxKind.FalseLiteralExpression);
        var mutuallyExclusive = rawBranches.Length <= 1 || AreMutuallyExclusiveEqualityBranches(rawBranches, ctx);

        var branchIndent = rawBranches.Length == 1 && (isElseTrue || isElseFalse)
            ? currentIndent
            : currentIndent + IndentStep;
        var innerIndent = branchIndent + IndentStep;

        var translatedBranches = new List<(string Condition, string Then)>(rawBranches.Length);
        foreach (var (condExpr, thenExpr) in rawBranches)
        {
            if (!TryTranslateExpression(condExpr, ctx, innerIndent, out var condCode) || condCode is null ||
                !TryTranslateExpression(thenExpr, ctx, innerIndent, out var thenCode) || thenCode is null)
            {
                return false;
            }

            translatedBranches.Add((condCode, thenCode));
        }

        if (isElseTrue)
        {
            if (translatedBranches.Count == 1)
            {
                var (c, t) = translatedBranches[0];
                translated = $"{ExprParam}.If({c}){ctx.Newline}{branchIndent}{IndentStep}.Then({t})";
                return true;
            }

            var clauses = BuildImplicationClauses(translatedBranches, mutuallyExclusive, branchIndent, ctx.Newline);
            translated = FormatCombinator(MethodAnd, clauses, branchIndent, ctx.Newline);
            return true;
        }

        if (isElseFalse)
        {
            if (translatedBranches.Count == 1)
            {
                var (c, t) = translatedBranches[0];
                translated = FormatCombinator(MethodAnd, [c, t], currentIndent + IndentStep, ctx.Newline);
                return true;
            }

            var clauses = new List<string>(translatedBranches.Count);
            for (var i = 0; i < translatedBranches.Count; i++)
            {
                var (c, t) = translatedBranches[i];
                var andArgs = new List<string>();
                if (!mutuallyExclusive)
                {
                    for (var prev = 0; prev < i; prev++)
                    {
                        andArgs.Add($"{ExprParam}.Not({translatedBranches[prev].Condition})");
                    }
                }

                andArgs.Add(c);
                andArgs.Add(t);
                clauses.Add(FormatCombinator(MethodAnd, andArgs, innerIndent, ctx.Newline));
            }

            translated = FormatCombinator(MethodOr, clauses, branchIndent, ctx.Newline);
            return true;
        }

        // General predicate in EndWithElse(elsePred)
        if (!TryTranslateExpression(elseArg!, ctx, innerIndent, out var elseCode) || elseCode is null)
        {
            return false;
        }

        var allClauses = BuildImplicationClauses(translatedBranches, mutuallyExclusive, branchIndent, ctx.Newline);
        var elseGuard = translatedBranches.Count == 1
            ? $"{ExprParam}.Not({translatedBranches[0].Condition})"
            : FormatCombinator(
                MethodAnd,
                translatedBranches.Select(b => $"{ExprParam}.Not({b.Condition})").ToList(),
                innerIndent,
                ctx.Newline);
        allClauses.Add($"{ExprParam}.If({elseGuard}){ctx.Newline}{innerIndent}.Then({elseCode})");

        translated = FormatCombinator(MethodAnd, allClauses, branchIndent, ctx.Newline);
        return true;
    }

    private static List<string> BuildImplicationClauses(
        List<(string Condition, string Then)> branches,
        bool mutuallyExclusive,
        string branchIndent,
        string newline)
    {
        var thenIndent = branchIndent + IndentStep;
        var clauses = new List<string>(branches.Count);
        for (var i = 0; i < branches.Count; i++)
        {
            var (c, t) = branches[i];
            string guard;
            if (mutuallyExclusive || i == 0)
            {
                guard = c;
            }
            else
            {
                var guardArgs = new List<string>(i + 1);
                for (var prev = 0; prev < i; prev++)
                {
                    guardArgs.Add($"{ExprParam}.Not({branches[prev].Condition})");
                }

                guardArgs.Add(c);
                guard = FormatCombinator(MethodAnd, guardArgs, thenIndent, newline);
            }

            clauses.Add($"{ExprParam}.If({guard}){newline}{thenIndent}.Then({t})");
        }

        return clauses;
    }

    private static string FormatCombinator(
        string methodName,
        IReadOnlyList<string> children,
        string childIndent,
        string newline)
    {
        var sb = new StringBuilder();
        sb.Append(ExprParam).Append('.').Append(methodName).Append('(');
        for (var i = 0; i < children.Count; i++)
        {
            sb.Append(newline).Append(childIndent).Append(children[i]);
            if (i < children.Count - 1)
            {
                sb.Append(',');
            }
        }

        sb.Append(')');
        return sb.ToString();
    }

    private static bool TryExtractWhenArguments(
        SeparatedSyntaxList<ArgumentSyntax> args,
        out ExpressionSyntax conditionExpr,
        out ExpressionSyntax thenExpr)
    {
        conditionExpr = null!;
        thenExpr = null!;
        if (args.Count != 2)
        {
            return false;
        }

        ExpressionSyntax? cond = null;
        ExpressionSyntax? then = null;

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg.NameColon is not null)
            {
                var name = arg.NameColon.Name.Identifier.ValueText;
                if (string.Equals(name, "condition", StringComparison.Ordinal))
                {
                    cond = UnwrapParentheses(arg.Expression);
                }
                else if (string.Equals(name, "then", StringComparison.Ordinal))
                {
                    then = UnwrapParentheses(arg.Expression);
                }
                else
                {
                    return false;
                }
            }
            else if (i == 0)
            {
                cond = UnwrapParentheses(arg.Expression);
            }
            else
            {
                then = UnwrapParentheses(arg.Expression);
            }
        }

        if (cond is null || then is null)
        {
            return false;
        }

        conditionExpr = cond;
        thenExpr = then;
        return true;
    }

    private static bool AreMutuallyExclusiveEqualityBranches(
        (ExpressionSyntax Condition, ExpressionSyntax Then)[] branches,
        TranslationContext ctx)
    {
        string? sharedProperty = null;
        var seenValues = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (condExpr, _) in branches)
        {
            if (condExpr is not InvocationExpressionSyntax inv ||
                inv.Expression is not MemberAccessExpressionSyntax ma ||
                !string.Equals(ma.Name.Identifier.ValueText, "EqualTo", StringComparison.Ordinal) ||
                UnwrapParentheses(ma.Expression) is not IdentifierNameSyntax receiverId ||
                !ctx.GeneratorLocals.Contains(receiverId.Identifier.ValueText) ||
                inv.ArgumentList.Arguments.Count < 2)
            {
                return false;
            }

            if (!EfCoreFilterExpressionTranslator.TryResolvePropertyName(
                    inv.ArgumentList.Arguments[0].Expression,
                    ctx.NameofColumnLocals,
                    ctx.ActiveEntityTypeName,
                    out var prop,
                    out _))
            {
                return false;
            }

            if (sharedProperty is null)
            {
                sharedProperty = prop;
            }
            else if (!string.Equals(sharedProperty, prop, StringComparison.Ordinal))
            {
                return false;
            }

            var valueText = UnwrapParentheses(inv.ArgumentList.Arguments[1].Expression).WithoutTrivia().ToFullString();
            if (!seenValues.Add(valueText))
            {
                return false;
            }
        }

        return sharedProperty is not null;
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
                var cleanedRight = IsNonStringProperty(leftProp, ctx)
                    ? StripRedundantToString(rightExpr)
                    : rightExpr;
                var rightText = cleanedRight.WithoutTrivia().ToFullString();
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

        var cleanedValueExpr = !useLength && IsNonStringProperty(leftProp, ctx)
            ? StripRedundantToString(rightExpr)
            : rightExpr;
        var rightValueText = cleanedValueExpr.WithoutTrivia().ToFullString();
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

    private static bool IsNonStringProperty(string propertyName, TranslationContext ctx)
    {
        if (ctx.EntityPropertyTypes is null || string.IsNullOrWhiteSpace(ctx.ActiveEntityTypeName))
        {
            return false;
        }

        string? declaredType = null;
        var activeName = ctx.ActiveEntityTypeName;
        var dotIdx = activeName.LastIndexOf('.');
        var shortEntity = dotIdx >= 0 ? activeName[(dotIdx + 1)..] : activeName;

        // 1. Exact qualified name if the config already wrote Namespace.Entity
        if (dotIdx >= 0 && ctx.EntityPropertyTypes.TryGetValue((activeName, propertyName), out declaredType))
        {
            return IsNonStringDeclaredType(declaredType);
        }

        // 2. Namespace-qualified match using the config file's usings and enclosing namespace
        if (ctx.CandidateNamespaces is { Count: > 0 })
        {
            foreach (var ns in ctx.CandidateNamespaces)
            {
                if (ctx.EntityPropertyTypes.TryGetValue(($"{ns}.{shortEntity}", propertyName), out declaredType))
                {
                    return IsNonStringDeclaredType(declaredType);
                }
            }
        }

        // 3. Fallback to short entity name
        if (!ctx.EntityPropertyTypes.TryGetValue((shortEntity, propertyName), out declaredType))
        {
            return false;
        }

        return IsNonStringDeclaredType(declaredType);
    }

    private static bool IsNonStringDeclaredType(string declaredType) =>
        !string.Equals(declaredType, "string", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(declaredType, "System.String", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(declaredType, "object", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(declaredType, "System.Object", StringComparison.OrdinalIgnoreCase);

    private static ExpressionSyntax StripRedundantToString(ExpressionSyntax expr)
    {
        if (expr is CollectionExpressionSyntax colExpr)
        {
            var changed = false;
            var newElements = new List<CollectionElementSyntax>(colExpr.Elements.Count);
            foreach (var elem in colExpr.Elements)
            {
                if (elem is ExpressionElementSyntax exprElem)
                {
                    var stripped = StripSingleToString(exprElem.Expression);
                    if (!ReferenceEquals(stripped, exprElem.Expression))
                    {
                        changed = true;
                        newElements.Add(exprElem.WithExpression(stripped.WithTriviaFrom(exprElem.Expression)));
                        continue;
                    }
                }

                newElements.Add(elem);
            }

            return changed
                ? colExpr.WithElements(SyntaxFactory.SeparatedList(newElements, colExpr.Elements.GetSeparators()))
                : colExpr;
        }

        if (expr is ImplicitArrayCreationExpressionSyntax implicitArr && implicitArr.Initializer is not null)
        {
            var newInit = StripInitializerToString(implicitArr.Initializer, out var changed);
            return changed ? implicitArr.WithInitializer(newInit) : implicitArr;
        }

        if (expr is ArrayCreationExpressionSyntax arrCreate && arrCreate.Initializer is not null)
        {
            var newInit = StripInitializerToString(arrCreate.Initializer, out var changed);
            if (!changed)
            {
                return arrCreate;
            }

            // If original was `new string[] { a.ToString(), ... }`, rewrite to `new[] { a, ... }`
            var elemTypeText = arrCreate.Type.ElementType.WithoutTrivia().ToFullString();
            if (string.Equals(elemTypeText, "string", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(elemTypeText, "System.String", StringComparison.OrdinalIgnoreCase))
            {
                return SyntaxFactory.ImplicitArrayCreationExpression(newInit).WithTriviaFrom(arrCreate);
            }

            return arrCreate.WithInitializer(newInit);
        }

        return StripSingleToString(expr);
    }

    private static InitializerExpressionSyntax StripInitializerToString(
        InitializerExpressionSyntax initializer,
        out bool changed)
    {
        changed = false;
        var newExprs = new List<ExpressionSyntax>(initializer.Expressions.Count);
        foreach (var item in initializer.Expressions)
        {
            var stripped = StripSingleToString(item);
            if (!ReferenceEquals(stripped, item))
            {
                changed = true;
                newExprs.Add(stripped.WithTriviaFrom(item));
            }
            else
            {
                newExprs.Add(item);
            }
        }

        return changed
            ? initializer.WithExpressions(SyntaxFactory.SeparatedList(newExprs, initializer.Expressions.GetSeparators()))
            : initializer;
    }

    private static ExpressionSyntax StripSingleToString(ExpressionSyntax expr)
    {
        var unwrapped = UnwrapParentheses(expr);
        if (unwrapped is InvocationExpressionSyntax inv &&
            inv.ArgumentList.Arguments.Count == 0 &&
            inv.Expression is MemberAccessExpressionSyntax ma &&
            string.Equals(ma.Name.Identifier.ValueText, "ToString", StringComparison.Ordinal))
        {
            return ma.Expression;
        }

        return expr;
    }

    private sealed class TranslationContext(
        IReadOnlySet<string> generatorLocals,
        IReadOnlyDictionary<string, string> nameofColumnLocals,
        string? activeEntityTypeName,
        string newline,
        HashSet<string> consumedLocals,
        IReadOnlyDictionary<(string EntityName, string PropertyName), string>? entityPropertyTypes,
        IReadOnlyList<string>? candidateNamespaces)
    {
        public IReadOnlySet<string> GeneratorLocals { get; } = generatorLocals;
        public IReadOnlyDictionary<string, string> NameofColumnLocals { get; } = nameofColumnLocals;
        public string? ActiveEntityTypeName { get; } = activeEntityTypeName;
        public string Newline { get; } = newline;
        public HashSet<string> ConsumedLocals { get; } = consumedLocals;
        public IReadOnlyDictionary<(string EntityName, string PropertyName), string>? EntityPropertyTypes { get; } = entityPropertyTypes;
        public IReadOnlyList<string>? CandidateNamespaces { get; } = candidateNamespaces;
        public bool UsesSqlColumnExtensions { get; set; }
    }
}
