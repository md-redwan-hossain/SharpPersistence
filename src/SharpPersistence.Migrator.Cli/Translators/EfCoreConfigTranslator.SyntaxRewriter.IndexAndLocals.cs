using System.Collections.Concurrent;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpPersistence.Migrator.Cli.Config;

namespace SharpPersistence.Migrator.Cli.Translators;

internal static partial class EfCoreConfigTranslator
{
    private sealed partial class EfCoreConfigSyntaxRewriter
    {
        private void CollectCoveredIndexKeySequences(SyntaxList<StatementSyntax> statements)
        {
            _coveredIndexKeySequences.Clear();
            _uniqueKeyOrIndexSequences.Clear();
            foreach (var stmt in statements)
            {
                ExpressionSyntax? expr = stmt switch
                {
                    ExpressionStatementSyntax exprStmt => exprStmt.Expression,
                    LocalDeclarationStatementSyntax localDecl when localDecl.Declaration.Variables.Count == 1
                        => localDecl.Declaration.Variables[0].Initializer?.Value,
                    _ => null
                };

                if (expr is null)
                {
                    continue;
                }

                var hasNonEmptyFilter = false;
                var isKey = false;
                var isUnique = false;
                List<string>? keyOrIndexProps = null;
                ExpressionSyntax? current = expr;
                while (current is InvocationExpressionSyntax inv && inv.Expression is MemberAccessExpressionSyntax ma)
                {
                    var methodName = ma.Name.Identifier.ValueText;
                    if (string.Equals(methodName, "HasFilter", StringComparison.Ordinal))
                    {
                        if (inv.ArgumentList.Arguments.Count >= 1 &&
                            !IsNullOrEmptyFilterArgument(inv.ArgumentList.Arguments[0].Expression))
                        {
                            hasNonEmptyFilter = true;
                        }
                    }
                    else if (string.Equals(methodName, "IsUnique", StringComparison.Ordinal))
                    {
                        isUnique = inv.ArgumentList.Arguments.Count == 0 ||
                            !string.Equals(inv.ArgumentList.Arguments[0].Expression.ToString(), "false", StringComparison.OrdinalIgnoreCase);
                    }
                    else if ((string.Equals(methodName, "HasKey", StringComparison.Ordinal) ||
                              string.Equals(methodName, "HasIndex", StringComparison.Ordinal)) &&
                             inv.ArgumentList.Arguments.Count >= 1 &&
                             TryExtractLambdaPropertyNames(inv.ArgumentList.Arguments[0].Expression, out var props))
                    {
                        keyOrIndexProps = props;
                        if (string.Equals(methodName, "HasKey", StringComparison.Ordinal))
                        {
                            isKey = true;
                        }
                    }

                    current = ma.Expression;
                }

                if (keyOrIndexProps is { Count: > 0 } && !hasNonEmptyFilter)
                {
                    _coveredIndexKeySequences.Add(keyOrIndexProps);
                    if (isKey || isUnique)
                    {
                        _uniqueKeyOrIndexSequences.Add(keyOrIndexProps);
                    }
                }
            }
        }

        private bool IsUniquelyCoveredByExistingKeyOrIndex(IReadOnlyList<string> fkProps)
        {
            foreach (var seq in _uniqueKeyOrIndexSequences)
            {
                if (seq.Count != fkProps.Count)
                {
                    continue;
                }

                var matches = true;
                for (var i = 0; i < fkProps.Count; i++)
                {
                    if (!string.Equals(seq[i], fkProps[i], StringComparison.Ordinal))
                    {
                        matches = false;
                        break;
                    }
                }

                if (matches)
                {
                    return true;
                }
            }

            return false;
        }

        private bool IsCoveredByExistingIndex(IReadOnlyList<string> fkProps)
        {
            foreach (var seq in _coveredIndexKeySequences)
            {
                if (seq.Count < fkProps.Count)
                {
                    continue;
                }

                var matches = true;
                for (var i = 0; i < fkProps.Count; i++)
                {
                    if (!string.Equals(seq[i], fkProps[i], StringComparison.Ordinal))
                    {
                        matches = false;
                        break;
                    }
                }

                if (matches)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool TryExtractLambdaPropertyNames(ExpressionSyntax expr, out List<string> propertyNames)
        {
            propertyNames = [];
            if (EfCoreCheckConstraintTranslator.UnwrapParentheses(expr) is not LambdaExpressionSyntax lambda)
            {
                return false;
            }

            var body = lambda.ExpressionBody;
            if (body is MemberAccessExpressionSyntax singleMa)
            {
                propertyNames.Add(singleMa.Name.Identifier.ValueText);
                return true;
            }

            if (body is AnonymousObjectCreationExpressionSyntax anon)
            {
                foreach (var init in anon.Initializers)
                {
                    if (init.NameEquals is not null)
                    {
                        propertyNames.Add(init.NameEquals.Name.Identifier.ValueText);
                    }
                    else if (init.Expression is MemberAccessExpressionSyntax propMa)
                    {
                        propertyNames.Add(propMa.Name.Identifier.ValueText);
                    }
                }

                return propertyNames.Count > 0;
            }

            return false;
        }

        private static void EnsureBlankLinesBetweenStatements(List<StatementSyntax> statements, string newline)
        {
            for (var i = 1; i < statements.Count; i++)
            {
                var prev = statements[i - 1];
                if (!prev.GetLastToken().IsKind(SyntaxKind.SemicolonToken))
                {
                    continue;
                }

                var prevTrailingEols = 0;
                foreach (var t in prev.GetTrailingTrivia())
                {
                    if (t.IsKind(SyntaxKind.EndOfLineTrivia))
                    {
                        prevTrailingEols++;
                    }
                }

                if (prevTrailingEols >= 2)
                {
                    continue;
                }

                var curr = statements[i];
                var leading = curr.GetLeadingTrivia();
                var hasLeadingBlankLine = false;
                foreach (var t in leading)
                {
                    if (t.IsKind(SyntaxKind.EndOfLineTrivia))
                    {
                        hasLeadingBlankLine = true;
                        break;
                    }

                    if (!t.IsKind(SyntaxKind.WhitespaceTrivia))
                    {
                        break;
                    }
                }

                if (!hasLeadingBlankLine)
                {
                    statements[i] = curr.WithLeadingTrivia(leading.Insert(0, SyntaxFactory.EndOfLine(newline)));
                }
            }
        }

        private void CollectConfigureLocals(SyntaxList<StatementSyntax> statements)
        {
            foreach (var stmt in statements)
            {
                if (stmt is not LocalDeclarationStatementSyntax localDecl)
                {
                    continue;
                }

                if (EfCoreCheckConstraintTranslator.IsGeneratorDeclaration(localDecl, out var genVar))
                {
                    _checkConstraintGeneratorLocals.Add(genVar);
                    continue;
                }

                if (localDecl.Declaration.Variables.Count == 1)
                {
                    var variable = localDecl.Declaration.Variables[0];
                    if (variable.Initializer?.Value is { } initValue &&
                        EfCoreFilterExpressionTranslator.TryExtractNameofProperty(
                            initValue,
                            _activeEntityTypeName,
                            out var propName))
                    {
                        _nameofColumnLocals[variable.Identifier.ValueText] = propName;
                    }
                }
            }
        }

        private void RemoveUnusedConsumedLocals(List<StatementSyntax> statements)
        {
            if (_consumedLocals.Count == 0 || statements.Count == 0)
            {
                return;
            }

            // Single AST pass: count references to each consumed local per statement.
            var refCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var perStmtRefs = new Dictionary<string, int>?[statements.Count];

            for (var i = 0; i < statements.Count; i++)
            {
                Dictionary<string, int>? localMap = null;
                foreach (var id in statements[i].DescendantNodes().OfType<IdentifierNameSyntax>())
                {
                    var name = id.Identifier.ValueText;
                    if (!_consumedLocals.Contains(name))
                    {
                        continue;
                    }

                    localMap ??= new Dictionary<string, int>(StringComparer.Ordinal);
                    localMap[name] = localMap.TryGetValue(name, out var lc) ? lc + 1 : 1;
                    refCounts[name] = refCounts.TryGetValue(name, out var tc) ? tc + 1 : 1;
                }

                perStmtRefs[i] = localMap;
            }

            for (var i = statements.Count - 1; i >= 0; i--)
            {
                if (statements[i] is not LocalDeclarationStatementSyntax localDecl ||
                    localDecl.Declaration.Variables.Count != 1)
                {
                    continue;
                }

                var varName = localDecl.Declaration.Variables[0].Identifier.ValueText;
                if (!_consumedLocals.Contains(varName))
                {
                    continue;
                }

                var totalRefs = refCounts.TryGetValue(varName, out var total) ? total : 0;
                var selfRefs = perStmtRefs[i] is { } selfMap && selfMap.TryGetValue(varName, out var self) ? self : 0;
                if (totalRefs - selfRefs > 0)
                {
                    continue;
                }

                if (perStmtRefs[i] is { } removedRefs)
                {
                    foreach (var (name, count) in removedRefs)
                    {
                        if (refCounts.TryGetValue(name, out var cur))
                        {
                            refCounts[name] = cur - count;
                        }
                    }
                }

                statements.RemoveAt(i);
            }
        }


        private bool TryRewriteHasOperators(
            InvocationExpressionSyntax visited,
            MemberAccessExpressionSyntax member,
            out ExpressionSyntax rewritten)
        {
            rewritten = visited;
            var opExprs = ExtractOperatorExpressions(visited.ArgumentList);
            if (opExprs is null || !TryExtractIndexPropertyNames(member.Expression, out var indexProps) || indexProps.Count == 0)
            {
                const string warning = "HasOperators(...) could not be mapped automatically; update to HasOperator(...) manually.";
                Warnings.Add(warning);
                return false;
            }

            var nonSkipped = new List<(int Index, ExpressionSyntax Expr)>();
            for (var i = 0; i < opExprs.Count && i < indexProps.Count; i++)
            {
                if (!IsSkippedOperatorExpression(opExprs[i]))
                {
                    nonSkipped.Add((i, opExprs[i]));
                }
            }

            if (nonSkipped.Count == 0)
            {
                rewritten = member.Expression.WithTrailingTrivia(visited.GetTrailingTrivia());
                return true;
            }

            if (indexProps.Count == 1)
            {
                var arg = SyntaxFactory.Argument(nonSkipped[0].Expr.WithoutTrivia());
                var newMember = member.WithName(SyntaxFactory.IdentifierName("HasOperator").WithTriviaFrom(member.Name));
                rewritten = visited
                    .WithExpression(newMember)
                    .WithArgumentList(SyntaxFactory.ArgumentList(SyntaxFactory.SingletonSeparatedList(arg)));
                return true;
            }

            ExpressionSyntax current = member.Expression;
            var firstDotTrivia = member.OperatorToken.LeadingTrivia;
            for (var n = 0; n < nonSkipped.Count; n++)
            {
                var (propIdx, opExpr) = nonSkipped[n];
                var propName = indexProps[propIdx];
                var keyArg = SyntaxFactory.Argument(SyntaxFactory.ParseExpression($"k => k.{propName}"));
                var opArg = SyntaxFactory.Argument(opExpr.WithoutTrivia());
                var args = SyntaxFactory.ArgumentList(SyntaxFactory.SeparatedList(
                [
                    keyArg,
                    opArg
                ],
                [
                    SyntaxFactory.Token(SyntaxKind.CommaToken).WithTrailingTrivia(SyntaxFactory.Space)
                ]));

                var dot = SyntaxFactory.Token(SyntaxKind.DotToken).WithLeadingTrivia(firstDotTrivia);
                var access = SyntaxFactory.MemberAccessExpression(
                    SyntaxKind.SimpleMemberAccessExpression,
                    current,
                    dot,
                    SyntaxFactory.IdentifierName("HasOperator"));
                current = SyntaxFactory.InvocationExpression(access, args);
            }

            rewritten = current.WithTrailingTrivia(visited.GetTrailingTrivia());
            return true;
        }

        private static List<ExpressionSyntax>? ExtractOperatorExpressions(ArgumentListSyntax argumentList)
        {
            var args = argumentList.Arguments;
            if (args.Count == 0)
            {
                return [];
            }

            if (args.Count == 1)
            {
                switch (args[0].Expression)
                {
                    case CollectionExpressionSyntax coll:
                        return coll.Elements.OfType<ExpressionElementSyntax>().Select(e => e.Expression).ToList();
                    case ImplicitArrayCreationExpressionSyntax impArr:
                        return [.. impArr.Initializer.Expressions];
                    case ArrayCreationExpressionSyntax arr when arr.Initializer is not null:
                        return [.. arr.Initializer.Expressions];
                }
            }

            return args.Select(a => a.Expression).ToList();
        }

        private static bool TryExtractIndexPropertyNames(ExpressionSyntax expr, out List<string> propertyNames)
        {
            propertyNames = [];
            ExpressionSyntax? current = expr;
            while (current is InvocationExpressionSyntax inv && inv.Expression is MemberAccessExpressionSyntax ma)
            {
                if (string.Equals(ma.Name.Identifier.ValueText, "HasIndex", StringComparison.Ordinal))
                {
                    if (inv.ArgumentList.Arguments.Count >= 1 &&
                        EfCoreCheckConstraintTranslator.UnwrapParentheses(inv.ArgumentList.Arguments[0].Expression) is LambdaExpressionSyntax lambda)
                    {
                        var body = lambda.ExpressionBody;
                        if (body is MemberAccessExpressionSyntax singleMa)
                        {
                            propertyNames.Add(singleMa.Name.Identifier.ValueText);
                            return true;
                        }

                        if (body is AnonymousObjectCreationExpressionSyntax anon)
                        {
                            foreach (var init in anon.Initializers)
                            {
                                if (init.NameEquals is not null)
                                {
                                    propertyNames.Add(init.NameEquals.Name.Identifier.ValueText);
                                }
                                else if (init.Expression is MemberAccessExpressionSyntax propMa)
                                {
                                    propertyNames.Add(propMa.Name.Identifier.ValueText);
                                }
                            }

                            return propertyNames.Count > 0;
                        }
                    }

                    return false;
                }

                current = ma.Expression;
            }

            return false;
        }

        private static bool IsSkippedOperatorExpression(ExpressionSyntax expr)
        {
            if (expr.IsKind(SyntaxKind.NullLiteralExpression))
            {
                return true;
            }

            if (expr is LiteralExpressionSyntax lit &&
                lit.IsKind(SyntaxKind.StringLiteralExpression) &&
                string.IsNullOrWhiteSpace(lit.Token.ValueText))
            {
                return true;
            }

            if (expr is MemberAccessExpressionSyntax ma &&
                string.Equals(ma.Name.Identifier.ValueText, "Empty", StringComparison.Ordinal))
            {
                var target = ma.Expression.ToString();
                if (string.Equals(target, "string", StringComparison.Ordinal) ||
                    string.Equals(target, "String", StringComparison.Ordinal) ||
                    string.Equals(target, "System.String", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

    }
}
