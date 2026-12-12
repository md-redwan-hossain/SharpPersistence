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
        private bool TryRewriteEfOnlyFluentChain(
            InvocationExpressionSyntax invocation,
            out InvocationExpressionSyntax rewritten)
        {
            rewritten = invocation;

            var steps = new List<(MemberAccessExpressionSyntax Member, ArgumentListSyntax Args)>();
            ExpressionSyntax current = invocation;
            while (current is InvocationExpressionSyntax inv &&
                   inv.Expression is MemberAccessExpressionSyntax ma &&
                   ma.IsKind(SyntaxKind.SimpleMemberAccessExpression))
            {
                if (ma.Expression is MemberAccessExpressionSyntax prevMa &&
                    string.Equals(prevMa.Name.Identifier.ValueText, "Ef", StringComparison.Ordinal))
                {
                    return false;
                }

                steps.Add((ma, inv.ArgumentList));
                current = ma.Expression;
            }

            if (steps.Count == 0 || !IsKnownBuilderRoot(current))
            {
                return false;
            }

            steps.Reverse();

            var hasEfColumnCall = false;
            var hasEfEntityCall = false;
            for (var i = 0; i < steps.Count; i++)
            {
                var name = steps[i].Member.Name.Identifier.ValueText;
                var argc = steps[i].Args.Arguments.Count;
                if (IsEfOnlyColumnMethod(name, argc))
                {
                    hasEfColumnCall = true;
                }
                else if (IsEfOnlyEntityMethod(name, argc))
                {
                    hasEfEntityCall = true;
                }
            }

            if (!hasEfColumnCall && !hasEfEntityCall)
            {
                return false;
            }

            // Never mix entity-level HasQueryFilter with a chain that transitions to a child builder (e.g. .Property(...)).
            if (hasEfEntityCall && (hasEfColumnCall || steps.Any(s => TransitionsOffEntityBuilder(s.Member.Name.Identifier.ValueText))))
            {
                return false;
            }

            var normalSteps = new List<(MemberAccessExpressionSyntax Member, ArgumentListSyntax Args)>(steps.Count);
            var efSteps = new List<(MemberAccessExpressionSyntax Member, ArgumentListSyntax Args)>(steps.Count);
            foreach (var step in steps)
            {
                if (IsEfOnlyColumnMethod(step.Member.Name.Identifier.ValueText, step.Args.Arguments.Count) ||
                    IsEfOnlyEntityMethod(step.Member.Name.Identifier.ValueText, step.Args.Arguments.Count))
                {
                    efSteps.Add(step);
                }
                else
                {
                    normalSteps.Add(step);
                }
            }

            ExpressionSyntax expr = current;
            foreach (var (member, args) in normalSteps)
            {
                expr = SyntaxFactory.InvocationExpression(member.WithExpression(expr), args);
            }

            expr = SyntaxFactory.MemberAccessExpression(
                SyntaxKind.SimpleMemberAccessExpression,
                expr,
                SyntaxFactory.IdentifierName("Ef"));

            foreach (var (member, args) in efSteps)
            {
                expr = SyntaxFactory.InvocationExpression(member.WithExpression(expr), args);
            }

            UsesEfCoreExtensions = true;
            rewritten = (InvocationExpressionSyntax)expr;
            return true;
        }

        private bool IsKnownBuilderRoot(ExpressionSyntax expr) =>
            expr is IdentifierNameSyntax id &&
            ((_activeBuilderParam is not null && string.Equals(id.Identifier.ValueText, _activeBuilderParam, StringComparison.Ordinal)) ||
             _ownedBuilderParams.Contains(id.Identifier.ValueText));

        private static bool IsEfOnlyColumnMethod(string methodName, int argCount) =>
            (string.Equals(methodName, "IsConcurrencyToken", StringComparison.Ordinal) && argCount <= 1) ||
            (string.Equals(methodName, "HasSentinel", StringComparison.Ordinal) && argCount == 1);

        private static bool IsEfOnlyEntityMethod(string methodName, int argCount) =>
            string.Equals(methodName, "HasQueryFilter", StringComparison.Ordinal) && argCount is 1 or 2;

        private static bool TransitionsOffEntityBuilder(string methodName) =>
            methodName is "Property" or "HasKey" or "HasIndex" or "HasFunctionalIndex" or "HasForeignKey" or "HasCheckConstraint" or "OwnsOne";


        private bool IsBuilderRooted(ExpressionSyntax expr)
        {
            if (_activeBuilderParam is null)
            {
                return false;
            }

            ExpressionSyntax current = expr;
            while (true)
            {
                if (current is IdentifierNameSyntax id)
                {
                    return string.Equals(id.Identifier.ValueText, _activeBuilderParam, StringComparison.Ordinal);
                }

                if (current is InvocationExpressionSyntax inv)
                {
                    current = inv.Expression;
                    continue;
                }

                if (current is MemberAccessExpressionSyntax ma)
                {
                    current = ma.Expression;
                    continue;
                }

                return false;
            }
        }

        private static bool IsPropertyBuilderExpression(ExpressionSyntax expr)
        {
            ExpressionSyntax? current = expr;
            while (current is InvocationExpressionSyntax inv && inv.Expression is MemberAccessExpressionSyntax ma)
            {
                if (string.Equals(ma.Name.Identifier.ValueText, "Property", StringComparison.Ordinal))
                {
                    return true;
                }

                current = ma.Expression;
            }

            return false;
        }


        private bool TryFlattenToTableCallback(
            ExpressionStatementSyntax stmt,
            string builderParam,
            out List<StatementSyntax> output)
        {
            output = [];
            if (stmt.Expression is not InvocationExpressionSyntax inv ||
                inv.Expression is not MemberAccessExpressionSyntax ma ||
                !string.Equals(ma.Expression.ToString(), builderParam, StringComparison.Ordinal) ||
                !string.Equals(ma.Name.Identifier.ValueText, "ToTable", StringComparison.Ordinal))
            {
                return false;
            }

            var args = inv.ArgumentList.Arguments;
            if (args.Count == 0 || args[^1].Expression is not LambdaExpressionSyntax lambda)
            {
                return false;
            }

            var tableParam = lambda switch
            {
                SimpleLambdaExpressionSyntax sl => sl.Parameter.Identifier.ValueText,
                ParenthesizedLambdaExpressionSyntax pl when pl.ParameterList.Parameters.Count == 1
                    => pl.ParameterList.Parameters[0].Identifier.ValueText,
                _ => null
            };
            if (tableParam is null)
            {
                return false;
            }

            var indent = GetIndentationString(stmt);
            var nonLambdaArgs = args.Take(args.Count - 1).ToList();
            if (nonLambdaArgs.Count == 1)
            {
                var arg0 = nonLambdaArgs[0];
                var stmtSql = string.Equals(arg0.NameColon?.Name.Identifier.ValueText, "schema", StringComparison.Ordinal)
                    ? $"{builderParam}.HasSchema({arg0.Expression});{newline}"
                    : $"{builderParam}.ToTable({arg0.Expression});{newline}";
                output.Add(SyntaxFactory.ParseStatement(stmtSql)
                    .WithLeadingTrivia(stmt.GetLeadingTrivia()));
            }
            else if (nonLambdaArgs.Count == 2)
            {
                var tableArg = nonLambdaArgs.FirstOrDefault(static a => string.Equals(a.NameColon?.Name.Identifier.ValueText, "name", StringComparison.Ordinal)) ?? nonLambdaArgs[0];
                var schemaArg = nonLambdaArgs.FirstOrDefault(static a => string.Equals(a.NameColon?.Name.Identifier.ValueText, "schema", StringComparison.Ordinal)) ?? nonLambdaArgs[1];
                output.Add(SyntaxFactory.ParseStatement($"{builderParam}.ToTable({tableArg.Expression}).HasSchema({schemaArg.Expression});{newline}")
                    .WithLeadingTrivia(stmt.GetLeadingTrivia()));
            }
            else if (nonLambdaArgs.Count > 2)
            {
                var argsText = string.Join(", ", nonLambdaArgs.Select(a => a.Expression.ToString()));
                output.Add(SyntaxFactory.ParseStatement($"{builderParam}.ToTable({argsText});{newline}")
                    .WithLeadingTrivia(stmt.GetLeadingTrivia()));
            }

            var innerStatements = lambda.Block is not null
                ? lambda.Block.Statements.ToList()
                : (lambda.ExpressionBody is ExpressionSyntax bodyExpr
                    ? [SyntaxFactory.ExpressionStatement(bodyExpr)]
                    : new List<StatementSyntax>());

            foreach (var inner in innerStatements)
            {
                if (inner is ExpressionStatementSyntax innerExprStmt)
                {
                    if (Visit(innerExprStmt) is not ExpressionStatementSyntax visitedInner)
                    {
                        continue;
                    }

                    var innerText = ReplaceLeadingIdentifier(visitedInner.Expression.ToString(), tableParam, builderParam);
                    var parsed = (ExpressionStatementSyntax)SyntaxFactory.ParseStatement($"{indent}{innerText};{newline}");
                    output.Add(FlagEfOnlyCalls(parsed));
                }
                else
                {
                    if (Visit(inner) is not StatementSyntax visitedOther)
                    {
                        continue;
                    }

                    var tableIds = visitedOther.DescendantNodes()
                        .OfType<IdentifierNameSyntax>()
                        .Where(id => string.Equals(id.Identifier.ValueText, tableParam, StringComparison.Ordinal) &&
                                     !(id.Parent is MemberAccessExpressionSyntax ma && ma.Name == id))
                        .ToList();
                    if (tableIds.Count > 0)
                    {
                        visitedOther = visitedOther.ReplaceNodes(tableIds, (orig, _) =>
                            SyntaxFactory.IdentifierName(builderParam).WithTriviaFrom(orig));
                    }
                    output.Add(visitedOther);
                }
            }

            return true;
        }

        private bool TryRewriteHasOneChain(
            ExpressionStatementSyntax stmt,
            string builderParam,
            out List<StatementSyntax> rewrittenStatements)
        {
            rewrittenStatements = [];
            if (stmt.Expression is not InvocationExpressionSyntax rootInv)
            {
                return false;
            }

            // Unwind fluent chain from root back to builderParam
            var calls = new List<(string Name, TypeArgumentListSyntax? TypeArgs, ArgumentListSyntax Args)>();
            ExpressionSyntax current = rootInv;
            while (current is InvocationExpressionSyntax inv && inv.Expression is MemberAccessExpressionSyntax ma)
            {
                var typeArgs = ma.Name is GenericNameSyntax gn ? gn.TypeArgumentList : null;
                calls.Add((ma.Name.Identifier.ValueText, typeArgs, inv.ArgumentList));
                current = ma.Expression;
            }

            if (!string.Equals(current.ToString(), builderParam, StringComparison.Ordinal))
            {
                return false;
            }

            calls.Reverse();
            if (calls.Count == 0 || !string.Equals(calls[0].Name, "HasOne", StringComparison.Ordinal))
            {
                return false;
            }

            string? principalType = calls[0].TypeArgs?.Arguments.FirstOrDefault()?.ToString();
            string? fkDependentType = null;
            ExpressionSyntax? fkExprSyntax = null;
            string? fkExpr = null;
            var fkArgCount = 0;
            string? principalKeyExpr = null;
            var principalKeyArgCount = 0;
            string? constraintNameExpr = null;
            string? onDeleteExpr = null;
            bool? fkIsRequired = null;
            var isOneToOne = false;

            foreach (var (name, typeArgs, args) in calls.Skip(1))
            {
                switch (name)
                {
                    case "WithOne":
                        isOneToOne = true;
                        break;
                    case "HasForeignKey":
                        fkDependentType = typeArgs?.Arguments.FirstOrDefault()?.ToString();
                        fkArgCount = args.Arguments.Count;
                        fkExprSyntax = args.Arguments.FirstOrDefault()?.Expression;
                        fkExpr = args.Arguments.Count > 1
                            ? string.Join(", ", args.Arguments.Select(static a => a.Expression.ToString()))
                            : fkExprSyntax?.ToString();
                        break;
                    case "HasPrincipalKey":
                        principalKeyArgCount = args.Arguments.Count;
                        principalKeyExpr = args.Arguments.Count > 1
                            ? string.Join(", ", args.Arguments.Select(static a => a.Expression.ToString()))
                            : args.Arguments.FirstOrDefault()?.ToString();
                        break;
                    case "HasConstraintName":
                        constraintNameExpr = args.Arguments.FirstOrDefault()?.ToString();
                        break;
                    case "IsRequired":
                        fkIsRequired = args.Arguments.Count == 0 ||
                                       !string.Equals(args.Arguments[0].Expression.ToString(), "false", StringComparison.OrdinalIgnoreCase);
                        break;
                    case "OnDelete":
                        if (args.Arguments.Count == 1)
                        {
                            var visitedArg = Visit(args.Arguments[0].Expression);
                            onDeleteExpr = visitedArg?.ToString();
                        }
                        break;
                }
            }

            if (string.IsNullOrWhiteSpace(fkExpr))
            {
                return false;
            }

            var indent = GetIndentationString(stmt);
            var sb = new StringBuilder();
            List<string>? todoComments = null;
            static string SimpleTypeName(string t)
            {
                var dot = t.LastIndexOf('.');
                return dot >= 0 ? t[(dot + 1)..] : t;
            }
            var targetsAnotherEntity = !string.IsNullOrWhiteSpace(fkDependentType) &&
                !string.IsNullOrWhiteSpace(_activeEntityTypeName) &&
                !string.Equals(SimpleTypeName(fkDependentType), SimpleTypeName(_activeEntityTypeName), StringComparison.Ordinal);

            if (targetsAnotherEntity)
            {
                var fkWarning = $"HasForeignKey<{fkDependentType}> targets another entity; move this foreign key configuration into '{fkDependentType}'.";
                Warnings.Add(fkWarning);
                todoComments ??= [];
                todoComments.Add($"// TODO(SharpPersistence.Migrator): {fkWarning}");
            }

            if (string.IsNullOrWhiteSpace(principalType))
            {
                const string warning = "HasOne(...) did not specify an explicit generic type; update References<TPrincipal>(...) manually.";
                Warnings.Add(warning);
                todoComments ??= [];
                todoComments.Add($"// TODO(SharpPersistence.Migrator): {warning}");
                principalType = "/* TPrincipal */ object";
            }

            if (fkArgCount > 1)
            {
                const string warning = "Multi-column string-based HasForeignKey(...) requires manual conversion to a composite lambda (e.g. x => new { x.Col1, x.Col2 }).";
                Warnings.Add(warning);
                todoComments ??= [];
                todoComments.Add($"// TODO(SharpPersistence.Migrator): {warning}");
            }

            if (principalKeyArgCount > 1)
            {
                const string warning = "Multi-column string-based HasPrincipalKey(...) requires manual conversion to a composite lambda (e.g. p => new { p.Col1, p.Col2 }).";
                Warnings.Add(warning);
                todoComments ??= [];
                todoComments.Add($"// TODO(SharpPersistence.Migrator): {warning}");
            }

            var refExpr = string.IsNullOrWhiteSpace(principalKeyExpr) ? "p => p.Id" : principalKeyExpr;
            sb.Append($"{builderParam}.HasForeignKey({fkExpr}){newline}");
            sb.Append($"{indent}    .References<{principalType}>({refExpr})");

            if (!string.IsNullOrWhiteSpace(constraintNameExpr))
            {
                sb.Append(newline);
                sb.Append($"{indent}    .HasConstraintName({constraintNameExpr})");
            }

            if (!string.IsNullOrWhiteSpace(onDeleteExpr))
            {
                sb.Append(newline);
                sb.Append($"{indent}    .OnDelete({onDeleteExpr})");
            }

            if (isOneToOne)
            {
                var alreadyUniquelyCovered =
                    !targetsAnotherEntity &&
                    fkExprSyntax is not null &&
                    TryExtractLambdaPropertyNames(fkExprSyntax, out var oneToOneProps) &&
                    IsUniquelyCoveredByExistingKeyOrIndex(oneToOneProps);

                if (!alreadyUniquelyCovered)
                {
                    sb.Append(newline);
                    sb.Append($"{indent}    .HasUniqueIndex()");
                }
            }

            sb.Append($";{newline}");
            var leadingTrivia = stmt.GetLeadingTrivia();
            if (todoComments is not null)
            {
                foreach (var todoComment in todoComments)
                {
                    leadingTrivia = leadingTrivia.AddRange(
                    [
                        SyntaxFactory.Comment(todoComment),
                        SyntaxFactory.EndOfLine(newline),
                        SyntaxFactory.Whitespace(indent)
                    ]);
                }
            }

            var fkStmt = SyntaxFactory.ParseStatement(sb.ToString())
                .WithLeadingTrivia(leadingTrivia);
            rewrittenStatements.Add(fkStmt);

            var isCompositeFk = fkArgCount > 1 ||
                (fkExprSyntax is not null &&
                 fkExprSyntax.DescendantNodesAndSelf().OfType<AnonymousObjectCreationExpressionSyntax>().Any());

            if (fkIsRequired.HasValue && !targetsAnotherEntity && !isCompositeFk)
            {
                var reqArg = fkIsRequired.Value ? string.Empty : "false";
                var reqStmt = SyntaxFactory.ParseStatement($"{builderParam}.Property({fkExpr}).IsRequired({reqArg});{newline}")
                    .WithLeadingTrivia(SyntaxFactory.Whitespace(indent));
                rewrittenStatements.Add(reqStmt);
            }

            if (!isOneToOne &&
                !targetsAnotherEntity &&
                fkExprSyntax is not null &&
                TryExtractLambdaPropertyNames(fkExprSyntax, out var fkProps) &&
                !IsCoveredByExistingIndex(fkProps))
            {
                _coveredIndexKeySequences.Add(fkProps);
                var indexStmt = SyntaxFactory.ParseStatement($"{builderParam}.HasIndex({fkExpr});{newline}")
                    .WithLeadingTrivia(SyntaxFactory.Whitespace(indent));
                rewrittenStatements.Add(indexStmt);
            }

            return true;
        }

        private ExpressionStatementSyntax FlagEfOnlyCalls(ExpressionStatementSyntax stmt)
        {
            var matched = stmt.DescendantNodes()
                .OfType<MemberAccessExpressionSyntax>()
                .Select(m => m.Name.Identifier.ValueText)
                .FirstOrDefault(EfOnlyMethods.Contains);

            if (matched is null)
            {
                return stmt;
            }

            var warning = $"EF Core-specific call '{matched}' requires manual review.";
            Warnings.Add(warning);
            var indent = GetIndentationTrivia(stmt);
            var comment = SyntaxFactory.Comment($"// TODO(SharpPersistence.Migrator): {warning}");
            var newLeading = stmt.GetLeadingTrivia()
                .Insert(0, SyntaxFactory.EndOfLine(newline))
                .Insert(0, comment)
                .Insert(0, indent);

            return stmt.WithLeadingTrivia(newLeading);
        }

        private static bool TryRewriteHasIdentityOptions(
            InvocationExpressionSyntax inv,
            out InvocationExpressionSyntax rewritten)
        {
            rewritten = inv;
            if (inv.Expression is not MemberAccessExpressionSyntax ma ||
                !string.Equals(ma.Name.Identifier.ValueText, "HasIdentityOptions", StringComparison.Ordinal))
            {
                return false;
            }

            var args = inv.ArgumentList.Arguments;
            if (args.Count == 1 && args[0].NameColon is null &&
                args[0].Expression is ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax)
            {
                return false;
            }

            string? startValue = null;
            string? incrementBy = null;
            string? minValue = null;
            string? maxValue = null;
            string? cyclic = null;
            string? numbersToCache = null;

            for (var i = 0; i < args.Count; i++)
            {
                var arg = args[i];
                var exprText = arg.Expression.ToString();
                if (string.Equals(exprText, "null", StringComparison.Ordinal))
                {
                    continue;
                }

                var paramName = arg.NameColon?.Name.Identifier.ValueText;
                if (paramName is not null)
                {
                    switch (paramName)
                    {
                        case "startValue": startValue = exprText; break;
                        case "incrementBy": incrementBy = exprText; break;
                        case "minValue": minValue = exprText; break;
                        case "maxValue": maxValue = exprText; break;
                        case "cyclic": cyclic = exprText; break;
                        case "numbersToCache": numbersToCache = exprText; break;
                    }
                }
                else
                {
                    switch (i)
                    {
                        case 0: startValue = exprText; break;
                        case 1: incrementBy = exprText; break;
                        case 2: minValue = exprText; break;
                        case 3: maxValue = exprText; break;
                        case 4: cyclic = exprText; break;
                        case 5: numbersToCache = exprText; break;
                    }
                }
            }

            var assignments = new List<string>(6)
            {
                $"StartValue = {startValue ?? "1"}",
                $"IncrementBy = {incrementBy ?? "1"}"
            };

            if (minValue is not null) assignments.Add($"MinValue = {minValue}");
            if (maxValue is not null) assignments.Add($"MaxValue = {maxValue}");
            if (cyclic is not null) assignments.Add($"Cyclic = {cyclic}");
            if (numbersToCache is not null) assignments.Add($"NumbersToCache = {numbersToCache}");

            var dtoExpr = SyntaxFactory.ParseExpression(
                $"new IdentityColumnOptions {{ {string.Join(", ", assignments)} }}");
            var newArgList = SyntaxFactory.ArgumentList(
                SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Argument(dtoExpr)));

            rewritten = inv.WithArgumentList(newArgList).WithTriviaFrom(inv);
            return true;
        }

        private static string ReplaceLeadingIdentifier(string expr, string oldIdent, string newIdent)
        {
            if (expr.StartsWith(oldIdent + ".", StringComparison.Ordinal))
            {
                return newIdent + expr[oldIdent.Length..];
            }

            return expr;
        }

        private static SyntaxTrivia GetIndentationTrivia(SyntaxNode node)
        {
            var ws = node.GetLeadingTrivia()
                .Reverse()
                .FirstOrDefault(t => t.IsKind(SyntaxKind.WhitespaceTrivia));
            return ws == default ? SyntaxFactory.Whitespace(string.Empty) : ws;
        }

        private static bool IsNullOrEmptyFilterArgument(ExpressionSyntax expr) =>
            expr switch
            {
                LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.NullLiteralExpression) => true,
                LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.DefaultLiteralExpression) => true,
                DefaultExpressionSyntax => true,
                LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.StringLiteralExpression)
                    && string.IsNullOrWhiteSpace(lit.Token.ValueText) => true,
                _ => false
            };

        private static string GetIndentationString(SyntaxNode node) =>
            GetIndentationTrivia(node).ToString();
    }
}
