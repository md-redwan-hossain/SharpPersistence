using System.Collections.Concurrent;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpPersistence.Migrator.Cli.Config;

namespace SharpPersistence.Migrator.Cli.Translators;

internal static partial class EfCoreConfigTranslator
{
    private sealed partial class EfCoreConfigSyntaxRewriter(
        bool addEntityConfigurationAttribute,
        string newline,
        IReadOnlyDictionary<(string EntityName, string PropertyName), string>? entityPropertyTypes = null,
        IReadOnlyList<string>? candidateNamespaces = null) : CSharpSyntaxRewriter
    {
        private string? _activeBuilderParam;
        private string? _activeEntityTypeName;
        private BlockSyntax? _activeConfigureBody;
        private string? _activeStatementIndent;
        private readonly Dictionary<string, string> _nameofColumnLocals = new(StringComparer.Ordinal);
        private readonly HashSet<string> _checkConstraintGeneratorLocals = new(StringComparer.Ordinal);
        private readonly HashSet<string> _consumedLocals = new(StringComparer.Ordinal);
        private readonly List<List<string>> _coveredIndexKeySequences = [];
        private readonly List<List<string>> _uniqueKeyOrIndexSequences = [];

        public string? PrimaryEntityTypeName { get; private set; }
        public bool UsesAttributes { get; private set; }
        public bool UsesEnums { get; private set; }
        public bool UsesEfCoreExtensions { get; private set; }
        public bool UsesPostgresExtensions { get; private set; }
        public bool UsesSqlColumnExtensions { get; private set; }
        public List<string> Warnings { get; } = [];

        public override SyntaxNode? VisitClassDeclaration(ClassDeclarationSyntax node)
        {
            if (!TryFindEfConfigEntityName(node, out var entityTypeName))
            {
                return base.VisitClassDeclaration(node);
            }

            PrimaryEntityTypeName ??= entityTypeName;

            var updated = (ClassDeclarationSyntax)base.VisitClassDeclaration(node)!;

            // Replace IEntityTypeConfiguration<T> -> IEntityConfiguration<T>
            if (updated.BaseList is not null)
            {
                var newTypes = new List<BaseTypeSyntax>(updated.BaseList.Types.Count);
                foreach (var bt in updated.BaseList.Types)
                {
                    if (TryExtractGenericArg(bt.Type, "IEntityTypeConfiguration", out var arg))
                    {
                        var replacementType = SyntaxFactory.ParseTypeName($"IEntityConfiguration<{arg}>")
                            .WithTriviaFrom(bt.Type);
                        newTypes.Add(SyntaxFactory.SimpleBaseType(replacementType).WithTriviaFrom(bt));
                    }
                    else
                    {
                        newTypes.Add(bt);
                    }
                }

                updated = updated.WithBaseList(updated.BaseList.WithTypes(SyntaxFactory.SeparatedList(newTypes)));
            }

            // Ensure sealed modifier (if not already sealed, abstract, generic base, or declaring virtual members)
            var isGenericBase = updated.TypeParameterList is not null;
            var hasVirtualMember = updated.Members.Any(m => m.Modifiers.Any(mod => mod.IsKind(SyntaxKind.VirtualKeyword)));
            if (!isGenericBase &&
                !hasVirtualMember &&
                !updated.Modifiers.Any(m => m.IsKind(SyntaxKind.SealedKeyword) || m.IsKind(SyntaxKind.AbstractKeyword)))
            {
                var modifiers = updated.Modifiers;
                if (modifiers.Count == 0)
                {
                    var keywordLeading = updated.Keyword.LeadingTrivia;
                    var sealedToken = SyntaxFactory.Token(SyntaxKind.SealedKeyword)
                        .WithLeadingTrivia(keywordLeading)
                        .WithTrailingTrivia(SyntaxFactory.Space);
                    updated = updated
                        .WithKeyword(updated.Keyword.WithLeadingTrivia())
                        .WithModifiers(SyntaxFactory.TokenList(sealedToken));
                }
                else
                {
                    var sealedToken = SyntaxFactory.Token(SyntaxKind.SealedKeyword).WithTrailingTrivia(SyntaxFactory.Space);
                    var insertIdx = modifiers.Count;
                    for (var i = 0; i < modifiers.Count; i++)
                    {
                        if (modifiers[i].IsKind(SyntaxKind.PartialKeyword))
                        {
                            insertIdx = i;
                            break;
                        }
                    }

                    updated = updated.WithModifiers(modifiers.Insert(insertIdx, sealedToken));
                }
            }

            // Add [EntityConfiguration<TEntity>] attribute if requested
            if (addEntityConfigurationAttribute &&
                !updated.AttributeLists.SelectMany(l => l.Attributes)
                    .Any(a => a.Name.ToString().Contains("EntityConfiguration", StringComparison.Ordinal)))
            {
                UsesAttributes = true;
                var originalLeadingTrivia = updated.GetLeadingTrivia();
                var indentTrivia = GetIndentationTrivia(updated);

                if (node.Parent is FileScopedNamespaceDeclarationSyntax &&
                    !originalLeadingTrivia.Any(t => t.IsKind(SyntaxKind.EndOfLineTrivia)))
                {
                    originalLeadingTrivia = originalLeadingTrivia.Insert(0, SyntaxFactory.EndOfLine(newline));
                }

                var attrList = SyntaxFactory.AttributeList(
                    SyntaxFactory.SingletonSeparatedList(
                        SyntaxFactory.Attribute(SyntaxFactory.ParseName($"EntityConfiguration<{entityTypeName}>"))))
                    .WithLeadingTrivia(originalLeadingTrivia)
                    .WithTrailingTrivia(SyntaxFactory.EndOfLine(newline));

                updated = updated
                    .WithLeadingTrivia(indentTrivia)
                    .WithAttributeLists(updated.AttributeLists.Insert(0, attrList));
            }

            return updated;
        }

        public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
        {
            if (string.Equals(node.Identifier.ValueText, "Configure", StringComparison.Ordinal) &&
                node.ParameterList.Parameters.Count == 1 &&
                node.ParameterList.Parameters[0].Type is TypeSyntax paramType &&
                TryExtractGenericArg(paramType, "EntityTypeBuilder", out var entityArg))
            {
                var param = node.ParameterList.Parameters[0];
                _activeBuilderParam = param.Identifier.ValueText;
                _activeEntityTypeName = entityArg;

                var newParamType = SyntaxFactory.ParseTypeName($"EntityBuilder<{entityArg}>")
                    .WithTriviaFrom(paramType);
                var newParam = param.WithType(newParamType);
                var newParamList = node.ParameterList.WithParameters(SyntaxFactory.SingletonSeparatedList(newParam));
                var updatedMethod = node.WithParameterList(newParamList);
                if (updatedMethod.ExplicitInterfaceSpecifier is { } explicitIface &&
                    TryExtractGenericArg(explicitIface.Name, "IEntityTypeConfiguration", out var ifaceEntityArg))
                {
                    var newIfaceName = SyntaxFactory.ParseName($"IEntityConfiguration<{ifaceEntityArg}>")
                        .WithTriviaFrom(explicitIface.Name);
                    updatedMethod = updatedMethod.WithExplicitInterfaceSpecifier(
                        explicitIface.WithName(newIfaceName));
                }

                _activeConfigureBody = updatedMethod.Body;
                _nameofColumnLocals.Clear();
                _checkConstraintGeneratorLocals.Clear();
                _consumedLocals.Clear();

                var visited = (MethodDeclarationSyntax)base.VisitMethodDeclaration(updatedMethod)!;
                _activeBuilderParam = null;
                _activeEntityTypeName = null;
                _activeConfigureBody = null;
                _activeStatementIndent = null;
                _nameofColumnLocals.Clear();
                _checkConstraintGeneratorLocals.Clear();
                _consumedLocals.Clear();
                return visited;
            }

            return base.VisitMethodDeclaration(node);
        }

        public override SyntaxNode? VisitBlock(BlockSyntax node)
        {
            if (_activeBuilderParam is null)
            {
                return base.VisitBlock(node);
            }

            var isConfigureRoot = ReferenceEquals(node, _activeConfigureBody);
            if (isConfigureRoot)
            {
                CollectConfigureLocals(node.Statements);
                CollectCoveredIndexKeySequences(node.Statements);
            }

            var newStatements = new List<StatementSyntax>();
            foreach (var stmt in node.Statements)
            {
                var prevIndent = _activeStatementIndent;
                _activeStatementIndent = GetIndentationString(stmt);
                try
                {
                    if (stmt is ExpressionStatementSyntax exprStmt)
                    {
                        if (TryFlattenToTableCallback(exprStmt, _activeBuilderParam, out var flattened))
                        {
                            newStatements.AddRange(flattened);
                            continue;
                        }

                        if (TryRewriteHasOneChain(exprStmt, _activeBuilderParam, out var rewrittenFkStatements))
                        {
                            newStatements.AddRange(rewrittenFkStatements);
                            continue;
                        }

                        var visitedStmt = (ExpressionStatementSyntax?)Visit(exprStmt);
                        if (visitedStmt is null)
                        {
                            continue;
                        }

                        visitedStmt = FlagEfOnlyCalls(visitedStmt);
                        newStatements.Add(visitedStmt);
                    }
                    else
                    {
                        newStatements.Add((StatementSyntax)Visit(stmt));
                    }
                }
                finally
                {
                    _activeStatementIndent = prevIndent;
                }
            }

            if (isConfigureRoot && _consumedLocals.Count > 0)
            {
                RemoveUnusedConsumedLocals(newStatements);
            }

            if (isConfigureRoot)
            {
                EnsureBlankLinesBetweenStatements(newStatements, newline);
            }

            return node.WithStatements(SyntaxFactory.List(newStatements));
        }


        public override SyntaxNode? VisitExpressionStatement(ExpressionStatementSyntax node)
        {
            if (_activeBuilderParam is not null &&
                node.Expression is InvocationExpressionSyntax inv &&
                inv.Expression is MemberAccessExpressionSyntax member &&
                string.Equals(member.Name.Identifier.ValueText, "HasFilter", StringComparison.Ordinal) &&
                inv.ArgumentList.Arguments.Count == 1 &&
                IsNullOrEmptyFilterArgument(inv.ArgumentList.Arguments[0].Expression) &&
                member.Expression is not InvocationExpressionSyntax)
            {
                return null;
            }

            var result = base.VisitExpressionStatement(node);
            if (_activeBuilderParam is not null &&
                result is ExpressionStatementSyntax stmt &&
                stmt.Expression is InvocationExpressionSyntax visitedInv &&
                TryRewriteEfOnlyFluentChain(visitedInv, out var efRewritten))
            {
                return stmt.WithExpression(efRewritten);
            }

            return result;
        }

        private readonly HashSet<string> _ownedBuilderParams = new(StringComparer.Ordinal);

        public override SyntaxNode? VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node)
        {
            var isOwnsOneBody = IsOwnsOneLambda(node);
            var paramName = node.Parameter.Identifier.ValueText;
            var added = isOwnsOneBody && _ownedBuilderParams.Add(paramName);
            try
            {
                var visited = (SimpleLambdaExpressionSyntax)base.VisitSimpleLambdaExpression(node)!;
                if (isOwnsOneBody &&
                    visited.ExpressionBody is InvocationExpressionSyntax inv &&
                    TryRewriteEfOnlyFluentChain(inv, out var rewritten))
                {
                    return visited.WithExpressionBody(rewritten);
                }

                return visited;
            }
            finally
            {
                if (added)
                {
                    _ownedBuilderParams.Remove(paramName);
                }
            }
        }

        public override SyntaxNode? VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node)
        {
            var isOwnsOneBody = IsOwnsOneLambda(node) && node.ParameterList.Parameters.Count == 1;
            var paramName = isOwnsOneBody ? node.ParameterList.Parameters[0].Identifier.ValueText : string.Empty;
            var added = isOwnsOneBody && _ownedBuilderParams.Add(paramName);
            try
            {
                var visited = (ParenthesizedLambdaExpressionSyntax)base.VisitParenthesizedLambdaExpression(node)!;
                if (isOwnsOneBody &&
                    visited.ExpressionBody is InvocationExpressionSyntax inv &&
                    TryRewriteEfOnlyFluentChain(inv, out var rewritten))
                {
                    return visited.WithExpressionBody(rewritten);
                }

                return visited;
            }
            finally
            {
                if (added)
                {
                    _ownedBuilderParams.Remove(paramName);
                }
            }
        }

        private static bool IsOwnsOneLambda(LambdaExpressionSyntax node) =>
            node.Parent is ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax ma } } } &&
            string.Equals(ma.Name.Identifier.ValueText, "OwnsOne", StringComparison.Ordinal);


        public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            var visited = (InvocationExpressionSyntax)base.VisitInvocationExpression(node)!;

            if (TryRewriteHasIdentityOptions(visited, out var rewrittenIdentity))
            {
                return rewrittenIdentity;
            }

            if (visited.Expression is MemberAccessExpressionSyntax member)
            {
                var methodName = member.Name.Identifier.ValueText;

                if (string.Equals(methodName, "HasConversion", StringComparison.Ordinal) &&
                    visited.ArgumentList.Arguments.Count <= 1)
                {
                    UsesEfCoreExtensions = true;
                }

                // Rewrite <target>.Metadata.SetAnnotation(...) -> <target>.SetAnnotation(...)
                // and <target>.HasAnnotation(...) -> <target>.SetAnnotation(...)
                if (string.Equals(methodName, "SetAnnotation", StringComparison.Ordinal) &&
                    member.Expression is MemberAccessExpressionSyntax annMetaAccess &&
                    string.Equals(annMetaAccess.Name.Identifier.ValueText, "Metadata", StringComparison.Ordinal))
                {
                    var newMember = member.WithExpression(annMetaAccess.Expression);
                    return visited.WithExpression(newMember);
                }

                if (string.Equals(methodName, "HasAnnotation", StringComparison.Ordinal) &&
                    visited.ArgumentList.Arguments.Count == 2)
                {
                    var newMember = member.WithName(SyntaxFactory.IdentifierName("SetAnnotation"));
                    return visited.WithExpression(newMember);
                }

                // Rewrite builder.Metadata.HasSchema("sales") / SetSchema("sales") -> builder.HasSchema("sales")
                if (_activeBuilderParam is not null &&
                    (string.Equals(methodName, "HasSchema", StringComparison.Ordinal) ||
                     string.Equals(methodName, "SetSchema", StringComparison.Ordinal)) &&
                    member.Expression is MemberAccessExpressionSyntax metaAccess &&
                    string.Equals(metaAccess.Name.Identifier.ValueText, "Metadata", StringComparison.Ordinal) &&
                    string.Equals(metaAccess.Expression.ToString(), _activeBuilderParam, StringComparison.Ordinal))
                {
                    var newMember = member.WithExpression(SyntaxFactory.IdentifierName(_activeBuilderParam))
                        .WithName(SyntaxFactory.IdentifierName("HasSchema"));
                    return visited.WithExpression(newMember);
                }

                // Strip .Metadata on parameterless custom metadata markers (e.g. .Property(x => x.Name).Metadata.SkipAutomatedIndexCreation())
                if (_activeBuilderParam is not null &&
                    member.Expression is MemberAccessExpressionSyntax customMetaAccess &&
                    string.Equals(customMetaAccess.Name.Identifier.ValueText, "Metadata", StringComparison.Ordinal) &&
                    !methodName.StartsWith("Set", StringComparison.Ordinal) &&
                    IsBuilderRooted(customMetaAccess.Expression))
                {
                    var isColumnTarget = IsPropertyBuilderExpression(customMetaAccess.Expression);
                    CustomMetadataHints.Add(new CustomMetadataCallHint(
                        methodName,
                        isColumnTarget,
                        visited.ArgumentList.Arguments.Count));
                    var newMember = member.WithExpression(customMetaAccess.Expression);
                    return visited.WithExpression(newMember);
                }

                // Rewrite builder.ToTable("orders", "sales") or chained builder.HasKey(...).ToTable("orders", "sales") -> ...ToTable("orders").HasSchema("sales")
                if (_activeBuilderParam is not null &&
                    string.Equals(methodName, "ToTable", StringComparison.Ordinal) &&
                    IsBuilderRooted(member.Expression) &&
                    visited.ArgumentList.Arguments.Count == 2 &&
                    !visited.ArgumentList.Arguments.Any(static a => a.Expression is LambdaExpressionSyntax))
                {
                    var args = visited.ArgumentList.Arguments;
                    var tableArg = args.FirstOrDefault(static a => string.Equals(a.NameColon?.Name.Identifier.ValueText, "name", StringComparison.Ordinal)) ?? args[0];
                    var schemaArg = args.FirstOrDefault(static a => string.Equals(a.NameColon?.Name.Identifier.ValueText, "schema", StringComparison.Ordinal)) ?? args[1];
                    return SyntaxFactory.ParseExpression($"{member.Expression}.ToTable({tableArg.Expression}).HasSchema({schemaArg.Expression})")
                        .WithTriviaFrom(visited);
                }

                // Rewrite HasMethod("gin") -> HasMethod(PostgresIndexMethod.Gin)
                if (string.Equals(methodName, "HasMethod", StringComparison.Ordinal) &&
                    visited.ArgumentList.Arguments.Count == 1 &&
                    visited.ArgumentList.Arguments[0].Expression is LiteralExpressionSyntax lit &&
                    lit.IsKind(SyntaxKind.StringLiteralExpression) &&
                    PgMethodMap.TryGetValue(lit.Token.ValueText, out var pgEnumExpr))
                {
                    UsesPostgresExtensions = true;
                    var arg = SyntaxFactory.Argument(SyntaxFactory.ParseExpression(pgEnumExpr));
                    return visited.WithArgumentList(SyntaxFactory.ArgumentList(SyntaxFactory.SingletonSeparatedList(arg)));
                }

                // Detect PostgreSQL extension methods that require using SharpPersistence.Migrator.PostgreSql;
                if (string.Equals(methodName, "AreNullsDistinct", StringComparison.Ordinal) ||
                    string.Equals(methodName, "IsCreatedConcurrently", StringComparison.Ordinal) ||
                    string.Equals(methodName, "IsDroppedConcurrently", StringComparison.Ordinal) ||
                    string.Equals(methodName, "UseConcurrentIndexDropStrategy", StringComparison.Ordinal) ||
                    string.Equals(methodName, "HasStorageParameter", StringComparison.Ordinal) ||
                    string.Equals(methodName, "HasExclusionConstraint", StringComparison.Ordinal) ||
                    string.Equals(methodName, "IsUnlogged", StringComparison.Ordinal) ||
                    string.Equals(methodName, "OnAlterCastDirectly", StringComparison.Ordinal) ||
                    string.Equals(methodName, "OnAlterCastUsing", StringComparison.Ordinal))
                {
                    UsesPostgresExtensions = true;
                }

                // Rewrite Npgsql HasOperators(...) -> HasOperator(...)
                if (string.Equals(methodName, "HasOperators", StringComparison.Ordinal) &&
                    TryRewriteHasOperators(visited, member, out var rewrittenOperators))
                {
                    UsesPostgresExtensions = true;
                    return rewrittenOperators;
                }

                // Strip HasFilter(null) / HasFilter(default) / HasFilter("") - EF Core clears default unique filters with this,
                // whereas SharpPersistence.Migrator has no default index filter and rejects null predicates.
                if (_activeBuilderParam is not null &&
                    string.Equals(methodName, "HasFilter", StringComparison.Ordinal) &&
                    visited.ArgumentList.Arguments.Count == 1 &&
                    member.Expression is InvocationExpressionSyntax &&
                    IsNullOrEmptyFilterArgument(visited.ArgumentList.Arguments[0].Expression))
                {
                    return member.Expression.WithTrailingTrivia(visited.GetTrailingTrivia());
                }

                // Remaining HasFilter(...) calls are PostgreSQL-only extension methods.
                if (string.Equals(methodName, "HasFilter", StringComparison.Ordinal))
                {
                    UsesPostgresExtensions = true;
                }

                // Rewrite HasFilter($"{colLocal} IS NULL") -> HasFilter(expr => expr.Column(x => x.Prop).IsNull())
                if (_activeBuilderParam is not null &&
                    string.Equals(methodName, "HasFilter", StringComparison.Ordinal) &&
                    visited.ArgumentList.Arguments.Count == 1 &&
                    EfCoreFilterExpressionTranslator.TryTranslate(
                        visited.ArgumentList.Arguments[0].Expression,
                        _nameofColumnLocals,
                        _activeEntityTypeName,
                        out var filterLambda,
                        out var filterConsumedLocals) &&
                    filterLambda is not null)
                {
                    foreach (var local in filterConsumedLocals)
                    {
                        _consumedLocals.Add(local);
                    }

                    var origArg = visited.ArgumentList.Arguments[0];
                    var newArg = origArg.WithExpression(filterLambda.WithTriviaFrom(origArg.Expression));
                    return visited.WithArgumentList(
                        visited.ArgumentList.WithArguments(SyntaxFactory.SingletonSeparatedList(newArg)));
                }

                // Rewrite HasCheckConstraint(name, cc.Or(cc.And(...))) -> HasCheckConstraint(name, expr => ...)
                if (_activeBuilderParam is not null &&
                    string.Equals(methodName, "HasCheckConstraint", StringComparison.Ordinal) &&
                    visited.ArgumentList.Arguments.Count == 2 &&
                    EfCoreCheckConstraintTranslator.TryTranslate(
                        visited.ArgumentList.Arguments[1].Expression,
                        _checkConstraintGeneratorLocals,
                        _nameofColumnLocals,
                        _activeEntityTypeName,
                        (_activeStatementIndent ?? string.Empty) + "    ",
                        newline,
                        out var checkLambda,
                        out var checkConsumedLocals,
                        out var usesSqlColumnExt,
                        entityPropertyTypes,
                        candidateNamespaces) &&
                    checkLambda is not null)
                {
                    foreach (var local in checkConsumedLocals)
                    {
                        _consumedLocals.Add(local);
                    }

                    if (usesSqlColumnExt)
                    {
                        UsesSqlColumnExtensions = true;
                    }

                    var origArg1 = visited.ArgumentList.Arguments[1];
                    var newArg1 = origArg1.WithExpression(checkLambda.WithTriviaFrom(origArg1.Expression));
                    var updatedArgs = visited.ArgumentList.Arguments.Replace(origArg1, newArg1);
                    return visited.WithArgumentList(visited.ArgumentList.WithArguments(updatedArgs));
                }
            }

            return visited;
        }

        public List<CustomMetadataCallHint> CustomMetadataHints { get; } = [];


        public override SyntaxNode? VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
        {
            var visited = (MemberAccessExpressionSyntax)base.VisitMemberAccessExpression(node)!;
            var exprText = visited.Expression.ToString();
            if (string.Equals(exprText, "DeleteBehavior", StringComparison.Ordinal) ||
                exprText.EndsWith(".DeleteBehavior", StringComparison.Ordinal))
            {
                UsesEnums = true;
                var mapped = visited.Name.Identifier.ValueText switch
                {
                    "Cascade" or "ClientCascade" => "Cascade",
                    "SetNull" => "SetNull",
                    "Restrict" => "Restrict",
                    _ => "NoAction"
                };

                return SyntaxFactory.ParseExpression($"DbReferentialAction.{mapped}").WithTriviaFrom(visited);
            }

            return visited;
        }

    }
}
