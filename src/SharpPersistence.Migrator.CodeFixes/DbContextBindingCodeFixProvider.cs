using System.Collections.Immutable;
using System.Composition;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;
using SharpPersistence.Migrator.Constants;

namespace SharpPersistence.Migrator.CodeFixes;

[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(DbContextBindingCodeFixProvider))]
[Shared]
public sealed class DbContextBindingCodeFixProvider : CodeFixProvider
{
    public override ImmutableArray<string> FixableDiagnosticIds =>
    [
        DiagnosticIds.DbContextMustBeSealedPartial,
        DiagnosticIds.InvalidRegistryItemCombination,
        DiagnosticIds.DuplicateDbContextBindingAttribute,
        DiagnosticIds.OrphanEntityRegistryItem,
        DiagnosticIds.DbContextMissingSchemaWiring
    ];

    public override FixAllProvider GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return;
        }

        foreach (var diagnostic in context.Diagnostics)
        {
            var node = root.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true);

            switch (diagnostic.Id)
            {
                case DiagnosticIds.DbContextMustBeSealedPartial:
                    if (node.FirstAncestorOrSelf<ClassDeclarationSyntax>() is { } dbCtxClass)
                    {
                        context.RegisterCodeFix(
                            CodeAction.Create(
                                title: "Make sealed partial and inherit DbContext",
                                createChangedDocument: ct => FixDbContextDeclarationAsync(context.Document, dbCtxClass, ct),
                                equivalenceKey: $"{DiagnosticIds.DbContextMustBeSealedPartial}_FixDbContextDeclaration"),
                            diagnostic);
                    }
                    break;

                case DiagnosticIds.InvalidRegistryItemCombination:
                    if (node.FirstAncestorOrSelf<AttributeSyntax>() is { } itemAttr)
                    {
                        context.RegisterCodeFix(
                            CodeAction.Create(
                                title: "Keep Exclude = true (remove ReadOnly/Pluralize)",
                                createChangedDocument: ct => FilterItemAttributeArgsAsync(context.Document, itemAttr, keepExclude: true, ct),
                                equivalenceKey: $"{DiagnosticIds.InvalidRegistryItemCombination}_KeepExclude"),
                            diagnostic);
                        context.RegisterCodeFix(
                            CodeAction.Create(
                                title: "Remove Exclude = true",
                                createChangedDocument: ct => FilterItemAttributeArgsAsync(context.Document, itemAttr, keepExclude: false, ct),
                                equivalenceKey: $"{DiagnosticIds.InvalidRegistryItemCombination}_RemoveExclude"),
                            diagnostic);
                    }
                    break;

                case DiagnosticIds.DuplicateDbContextBindingAttribute:
                    if (node.FirstAncestorOrSelf<AttributeSyntax>() is { } dupAttr)
                    {
                        context.RegisterCodeFix(
                            CodeAction.Create(
                                title: "Remove duplicate attribute",
                                createChangedDocument: ct => RemoveAttributeAsync(context.Document, dupAttr, ct),
                                equivalenceKey: $"{DiagnosticIds.DuplicateDbContextBindingAttribute}_RemoveDuplicateAttribute"),
                            diagnostic);
                    }
                    break;

                case DiagnosticIds.OrphanEntityRegistryItem:
                    if (node.FirstAncestorOrSelf<AttributeSyntax>() is { } orphanAttr)
                    {
                        context.RegisterCodeFix(
                            CodeAction.Create(
                                title: "Remove orphan [EntityRegistryItem] attribute",
                                createChangedDocument: ct => RemoveAttributeAsync(context.Document, orphanAttr, ct),
                                equivalenceKey: $"{DiagnosticIds.OrphanEntityRegistryItem}_RemoveOrphanItemAttribute"),
                            diagnostic);
                    }
                    break;

                case DiagnosticIds.DbContextMissingSchemaWiring:
                    if (node.FirstAncestorOrSelf<MethodDeclarationSyntax>() is { Identifier.ValueText: KnownNames.Methods.OnModelCreating } omcMethod &&
                        omcMethod.Parent is TypeDeclarationSyntax omcType)
                    {
                        var semanticModel = await context.Document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false);
                        if (HasBindEntityRegistryAttribute(semanticModel, omcType) &&
                            CanAutoGenerateOnModelCreatingAfterPartialConversion(semanticModel, omcType))
                        {
                            context.RegisterCodeFix(
                                CodeAction.Create(
                                    title: "Convert to partial void OnModelCreatingPartial",
                                    createChangedDocument: ct => ConvertToOnModelCreatingPartialAsync(context.Document, omcMethod, ct),
                                    equivalenceKey: $"{DiagnosticIds.DbContextMissingSchemaWiring}_ConvertToOnModelCreatingPartial"),
                                diagnostic);
                            break;
                        }
                    }

                    var canWireModel = diagnostic.Properties.TryGetValue("Reason", out var reason)
                        ? string.Equals(reason, "MissingModel", StringComparison.Ordinal)
                        : !diagnostic.GetMessage().Contains("binds registry", StringComparison.OrdinalIgnoreCase) &&
                          !diagnostic.GetMessage().Contains("overrides OnModelCreating", StringComparison.OrdinalIgnoreCase);

                    if (canWireModel &&
                        node.FirstAncestorOrSelf<ClassDeclarationSyntax>() is { } wiringClass)
                    {
                        context.RegisterCodeFix(
                            CodeAction.Create(
                                title: "Add DbMigratorModel parameter and field",
                                createChangedDocument: ct => AddDatabaseModelWiringAsync(context.Document, wiringClass, ct),
                                equivalenceKey: $"{DiagnosticIds.DbContextMissingSchemaWiring}_AddDatabaseModelWiring"),
                            diagnostic);
                    }
                    break;
            }
        }
    }

    private static async Task<Document> FixDbContextDeclarationAsync(
        Document document,
        ClassDeclarationSyntax classDecl,
        CancellationToken cancellationToken)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return document;
        }

        var semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        var alreadyDerivesFromDbContext = DerivesFromDbContext(semanticModel, classDecl);

        var updated = CodeFixSyntaxHelpers.EnsureModifiers(classDecl, makeSealed: true, makePartial: true);
        if (!alreadyDerivesFromDbContext)
        {
            updated = CodeFixSyntaxHelpers.EnsureBaseType(updated, KnownNames.Types.DbContext, insertFirst: true);
        }

        var newRoot = CodeFixSyntaxHelpers.ReplaceWithPartialAncestors(root, classDecl, updated);
        if (!alreadyDerivesFromDbContext)
        {
            newRoot = CodeFixSyntaxHelpers.EnsureUsing(newRoot, KnownNames.Namespaces.EntityFrameworkCore);
        }

        return document.WithSyntaxRoot(newRoot);
    }

    private static bool DerivesFromDbContext(SemanticModel? semanticModel, ClassDeclarationSyntax classDecl)
    {
        if (semanticModel?.GetDeclaredSymbol(classDecl) is not INamedTypeSymbol symbol)
        {
            return false;
        }

        for (var current = symbol.BaseType; current is not null; current = current.BaseType)
        {
            if (string.Equals(current.Name, KnownNames.Types.DbContext, StringComparison.Ordinal) &&
                string.Equals(current.ContainingNamespace?.ToDisplayString(), KnownNames.Namespaces.EntityFrameworkCore, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<Document> FilterItemAttributeArgsAsync(
        Document document,
        AttributeSyntax attribute,
        bool keepExclude,
        CancellationToken cancellationToken)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is null || attribute.ArgumentList is null)
        {
            return document;
        }

        var filtered = attribute.ArgumentList.Arguments.Where(arg =>
        {
            var name = arg.NameEquals?.Name.Identifier.ValueText;
            return keepExclude
                ? !string.Equals(name, KnownNames.AttributeProperties.ReadOnly, StringComparison.Ordinal) &&
                  !string.Equals(name, KnownNames.AttributeProperties.Pluralize, StringComparison.Ordinal)
                : !string.Equals(name, KnownNames.AttributeProperties.Exclude, StringComparison.Ordinal);
        }).ToList();

        var updatedAttr = filtered.Count == 0
            ? attribute.WithArgumentList(null)
            : attribute.WithArgumentList(SyntaxFactory.AttributeArgumentList(SyntaxFactory.SeparatedList(filtered)));

        return document.WithSyntaxRoot(root.ReplaceNode(attribute, updatedAttr.WithAdditionalAnnotations(Formatter.Annotation)));
    }

    private static async Task<Document> RemoveAttributeAsync(
        Document document,
        AttributeSyntax attribute,
        CancellationToken cancellationToken)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return document;
        }

        return document.WithSyntaxRoot(CodeFixSyntaxHelpers.RemoveAttribute(root, attribute));
    }

    private static async Task<Document> ConvertToOnModelCreatingPartialAsync(
        Document document,
        MethodDeclarationSyntax method,
        CancellationToken cancellationToken)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return document;
        }

        var hasModifiers = method.Modifiers.Count > 0;
        var modifierLeadingTrivia = hasModifiers
            ? method.Modifiers[0].LeadingTrivia
            : method.ReturnType.GetLeadingTrivia();

        var partialModifier = SyntaxFactory.Token(SyntaxKind.PartialKeyword)
            .WithLeadingTrivia(modifierLeadingTrivia)
            .WithTrailingTrivia(SyntaxFactory.Space);

        var updated = method
            .WithModifiers(SyntaxFactory.TokenList(partialModifier))
            .WithIdentifier(SyntaxFactory.Identifier(KnownNames.Methods.OnModelCreatingPartial).WithTriviaFrom(method.Identifier));

        if (!hasModifiers)
        {
            updated = updated.WithReturnType(updated.ReturnType.WithLeadingTrivia(SyntaxTriviaList.Empty));
        }

        if (updated.Body is not null)
        {
            var statements = updated.Body.Statements
                .Where(stmt => !IsBaseOnModelCreatingCall(stmt as ExpressionStatementSyntax))
                .ToList();

            updated = updated.WithBody(updated.Body.WithStatements(SyntaxFactory.List(statements)));
        }
        else if (updated.ExpressionBody is { } exprBody)
        {
            var statements = exprBody.Expression is InvocationExpressionSyntax inv && IsBaseOnModelCreatingInvocation(inv)
                ? SyntaxFactory.List<StatementSyntax>()
                : SyntaxFactory.SingletonList<StatementSyntax>(SyntaxFactory.ExpressionStatement(exprBody.Expression));

            updated = updated
                .WithExpressionBody(null)
                .WithSemicolonToken(default)
                .WithBody(SyntaxFactory.Block(statements));
        }

        return document.WithSyntaxRoot(root.ReplaceNode(method, updated.WithAdditionalAnnotations(Formatter.Annotation)));
    }

    private static bool IsBaseOnModelCreatingCall(ExpressionStatementSyntax? stmt) =>
        stmt?.Expression is InvocationExpressionSyntax inv && IsBaseOnModelCreatingInvocation(inv);

    private static bool IsBaseOnModelCreatingInvocation(InvocationExpressionSyntax invocation) =>
        invocation.Expression is MemberAccessExpressionSyntax
        {
            Expression: BaseExpressionSyntax,
            Name.Identifier.ValueText: KnownNames.Methods.OnModelCreating
        };

    private static async Task<Document> AddDatabaseModelWiringAsync(
        Document document,
        ClassDeclarationSyntax classDecl,
        CancellationToken cancellationToken)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return document;
        }

        var dbModelType = SyntaxFactory.ParseTypeName(KnownNames.Types.DbMigratorModel);
        var updated = classDecl;
        if (updated.ParameterList is { } primaryParams)
        {
            var paramName = ResolveUniqueParamName(primaryParams.Parameters, "schema");
            var param = CreateDbModelParameter(dbModelType, paramName);
            updated = CodeFixSyntaxHelpers.EnsureBracedBody(updated);
            updated = updated.WithParameterList(InsertDbModelParameter(primaryParams, param));

            var delegatingCtors = updated.Members.OfType<ConstructorDeclarationSyntax>()
                .Where(c => !c.Modifiers.Any(SyntaxKind.StaticKeyword) &&
                            c.Initializer is { ThisOrBaseKeyword: var kw } &&
                            kw.IsKind(SyntaxKind.ThisKeyword))
                .ToList();
            if (delegatingCtors.Count > 0)
            {
                var insertArgIdx = GetDbModelInsertIndex(primaryParams);
                updated = updated.ReplaceNodes(delegatingCtors, (ctor, _) =>
                {
                    var ctorParamName = ResolveUniqueParamName(ctor.ParameterList.Parameters, "schema");
                    var ctorParam = CreateDbModelParameter(dbModelType, ctorParamName);
                    var newCtor = ctor.WithParameterList(InsertDbModelParameter(ctor.ParameterList, ctorParam));
                    if (newCtor.Initializer is { ArgumentList: { } argList } init)
                    {
                        newCtor = newCtor.WithInitializer(
                            init.WithArgumentList(InsertDelegatingArgument(argList, insertArgIdx, paramName, ctorParamName)));
                    }

                    return newCtor;
                });
            }

            var field = (FieldDeclarationSyntax)SyntaxFactory.ParseMemberDeclaration(
                $"private readonly {KnownNames.Types.DbMigratorModel} {KnownNames.Fields.DbModel} = {paramName};")!;
            updated = updated.WithMembers(updated.Members.Insert(0, field));
        }
        else if (updated.Members.OfType<ConstructorDeclarationSyntax>().Where(c => !c.Modifiers.Any(SyntaxKind.StaticKeyword)).ToList() is { Count: > 0 } ctors)
        {
            var semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
            var delegatingTargets = new Dictionary<ConstructorDeclarationSyntax, ConstructorDeclarationSyntax?>();
            foreach (var ctor in ctors)
            {
                if (ctor.Initializer is { ThisOrBaseKeyword: var kw } init && kw.IsKind(SyntaxKind.ThisKeyword))
                {
                    ConstructorDeclarationSyntax? resolvedTarget = null;
                    if (semanticModel?.GetSymbolInfo(init, cancellationToken).Symbol is IMethodSymbol targetSym)
                    {
                        foreach (var candidate in ctors)
                        {
                            if (candidate != ctor &&
                                SymbolEqualityComparer.Default.Equals(semanticModel.GetDeclaredSymbol(candidate, cancellationToken), targetSym))
                            {
                                resolvedTarget = candidate;
                                break;
                            }
                        }
                    }

                    resolvedTarget ??= ctors.FirstOrDefault(c => c != ctor && c.ParameterList.Parameters.Count == init.ArgumentList.Arguments.Count);
                    delegatingTargets[ctor] = resolvedTarget;
                }
            }

            updated = updated.ReplaceNodes(ctors, (ctor, _) =>
            {
                var paramName = ResolveUniqueParamName(ctor.ParameterList.Parameters, "schema");
                var param = CreateDbModelParameter(dbModelType, paramName);
                var newCtor = ctor.WithParameterList(InsertDbModelParameter(ctor.ParameterList, param));

                if (delegatingTargets.TryGetValue(ctor, out var targetCtor))
                {
                    if (newCtor.Initializer is { ArgumentList: { } argList } init)
                    {
                        var targetInsertIdx = targetCtor is not null
                            ? GetDbModelInsertIndex(targetCtor.ParameterList)
                            : argList.Arguments.Count;
                        var targetParamName = targetCtor is not null
                            ? ResolveUniqueParamName(targetCtor.ParameterList.Parameters, "schema")
                            : "schema";
                        newCtor = newCtor.WithInitializer(
                            init.WithArgumentList(InsertDelegatingArgument(argList, targetInsertIdx, targetParamName, paramName)));
                    }

                    return newCtor;
                }

                var assign = SyntaxFactory.ParseStatement($"{KnownNames.Fields.DbModel} = {paramName};");
                if (newCtor.Body is not null)
                {
                    return newCtor.WithBody(newCtor.Body.AddStatements(assign));
                }

                if (newCtor.ExpressionBody is { } exprBody)
                {
                    return newCtor
                        .WithExpressionBody(null)
                        .WithSemicolonToken(default)
                        .WithBody(SyntaxFactory.Block(
                            SyntaxFactory.ExpressionStatement(exprBody.Expression),
                            assign));
                }

                return newCtor.WithBody(SyntaxFactory.Block(assign));
            });

            var field = (FieldDeclarationSyntax)SyntaxFactory.ParseMemberDeclaration(
                $"private readonly {KnownNames.Types.DbMigratorModel} {KnownNames.Fields.DbModel};")!;
            updated = updated.WithMembers(updated.Members.Insert(0, field));
        }
        else
        {
            var semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
            if (semanticModel?.GetDeclaredSymbol(classDecl, cancellationToken) is INamedTypeSymbol classSymbol &&
                classSymbol.InstanceConstructors.Any(static c => !c.IsImplicitlyDeclared))
            {
                return document;
            }

            var param = CreateDbModelParameter(dbModelType, "schema");
            updated = CodeFixSyntaxHelpers.EnsureBracedBody(updated);
            var field = (FieldDeclarationSyntax)SyntaxFactory.ParseMemberDeclaration(
                $"private readonly {KnownNames.Types.DbMigratorModel} {KnownNames.Fields.DbModel};")!;
            var assign = SyntaxFactory.ParseStatement($"{KnownNames.Fields.DbModel} = schema;");
            var newCtor = SyntaxFactory.ConstructorDeclaration(updated.Identifier.WithoutTrivia())
                .AddModifiers(SyntaxFactory.Token(SyntaxKind.PublicKeyword))
                .AddParameterListParameters(param)
                .WithBody(SyntaxFactory.Block(assign))
                .WithAdditionalAnnotations(Formatter.Annotation);
            updated = updated.WithMembers(updated.Members.Insert(0, newCtor).Insert(0, field));
        }

        var newRoot = root.ReplaceNode(classDecl, updated.WithAdditionalAnnotations(Formatter.Annotation));
        newRoot = CodeFixSyntaxHelpers.EnsureUsing(newRoot, KnownNames.Namespaces.MigratorModels);
        return document.WithSyntaxRoot(newRoot);
    }

    private static bool CanAutoGenerateOnModelCreatingAfterPartialConversion(
        SemanticModel? semanticModel,
        TypeDeclarationSyntax typeDecl)
    {
        if (semanticModel?.GetDeclaredSymbol(typeDecl) is not INamedTypeSymbol symbol)
        {
            return false;
        }

        var compilation = semanticModel.Compilation;

        // Auto-generating OnModelCreating requires exactly one EF Core provider bridge package.
        var hasPostgresBridge = compilation.GetTypeByMetadataName("SharpPersistence.Migrator.EfCore.PostgreSql.PostgresEfCoreModelBridgeExtensions") is not null;
        var hasOracleBridge = compilation.GetTypeByMetadataName("SharpPersistence.Migrator.EfCore.Oracle.OracleEfCoreModelBridgeExtensions") is not null;
        if (hasPostgresBridge == hasOracleBridge)
        {
            return false;
        }

        // Only safe to convert to partial void OnModelCreatingPartial if the generator will emit
        // the defining partial declaration (requires either no explicit constructor with a compatible
        // base constructor, or an accessible DbMigratorModel member / primary constructor parameter).
        var hasExplicitCtor = symbol.InstanceConstructors.Any(static c => !c.IsImplicitlyDeclared);
        if (!hasExplicitCtor)
        {
            return BaseHasCompatibleOptionsConstructor(compilation, symbol);
        }

        var dbModelSymbol = compilation.GetTypeByMetadataName(
            $"{KnownNames.Namespaces.MigratorModels}.{KnownNames.Types.DbMigratorModel}");
        if (dbModelSymbol is null)
        {
            return false;
        }

        for (var current = symbol; current is not null; current = current.BaseType)
        {
            foreach (var member in current.GetMembers())
            {
                if (member.IsImplicitlyDeclared ||
                    !compilation.IsSymbolAccessibleWithin(member, symbol))
                {
                    continue;
                }

                if (member is IFieldSymbol field && SymbolEqualityComparer.Default.Equals(field.Type, dbModelSymbol))
                {
                    return true;
                }

                if (member is IPropertySymbol { IsIndexer: false, GetMethod: not null } prop &&
                    compilation.IsSymbolAccessibleWithin(prop.GetMethod, symbol) &&
                    SymbolEqualityComparer.Default.Equals(prop.Type, dbModelSymbol))
                {
                    return true;
                }
            }
        }

        foreach (var ctor in symbol.InstanceConstructors)
        {
            if (ctor.IsImplicitlyDeclared || ctor.DeclaringSyntaxReferences.IsDefaultOrEmpty)
            {
                continue;
            }

            foreach (var syntaxRef in ctor.DeclaringSyntaxReferences)
            {
                if (syntaxRef.GetSyntax() is TypeDeclarationSyntax)
                {
                    foreach (var param in ctor.Parameters)
                    {
                        if (SymbolEqualityComparer.Default.Equals(param.Type, dbModelSymbol))
                        {
                            return true;
                        }
                    }
                }
            }
        }

        return false;
    }

    private static bool BaseHasCompatibleOptionsConstructor(Compilation compilation, INamedTypeSymbol dbContextSymbol)
    {
        var baseType = dbContextSymbol.BaseType;
        if (baseType is null)
        {
            return false;
        }

        var efDbContextSymbol = compilation.GetTypeByMetadataName("Microsoft.EntityFrameworkCore.DbContext");
        if (efDbContextSymbol is not null && SymbolEqualityComparer.Default.Equals(baseType, efDbContextSymbol))
        {
            return true;
        }

        var dbContextOptionsSymbol = compilation.GetTypeByMetadataName("Microsoft.EntityFrameworkCore.DbContextOptions");
        var genericDbContextOptionsSymbol = compilation.GetTypeByMetadataName("Microsoft.EntityFrameworkCore.DbContextOptions`1");
        if (dbContextOptionsSymbol is null)
        {
            return false;
        }

        foreach (var ctor in baseType.InstanceConstructors)
        {
            if (!compilation.IsSymbolAccessibleWithin(ctor, dbContextSymbol) ||
                ctor.Parameters.Length == 0 ||
                !ctor.Parameters.Skip(1).All(static p => p.IsOptional))
            {
                continue;
            }

            var paramType = ctor.Parameters[0].Type;
            if (SymbolEqualityComparer.Default.Equals(paramType, dbContextOptionsSymbol))
            {
                return true;
            }

            if (genericDbContextOptionsSymbol is not null &&
                paramType is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } named &&
                SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, genericDbContextOptionsSymbol) &&
                SymbolEqualityComparer.Default.Equals(named.TypeArguments[0], dbContextSymbol))
            {
                return true;
            }
        }

        return false;
    }

    private static ArgumentListSyntax InsertDelegatingArgument(
        ArgumentListSyntax argList,
        int targetInsertIndex,
        string targetParamName,
        string argIdentifier)
    {
        var argInsert = Math.Min(targetInsertIndex, argList.Arguments.Count);
        var hasNamedBefore = false;
        for (var i = 0; i < argInsert; i++)
        {
            if (argList.Arguments[i].NameColon is not null)
            {
                hasNamedBefore = true;
                break;
            }
        }

        if (hasNamedBefore)
        {
            var namedArg = SyntaxFactory.Argument(
                SyntaxFactory.NameColon(SyntaxFactory.IdentifierName(targetParamName)),
                default,
                SyntaxFactory.IdentifierName(argIdentifier));
            return argList.WithArguments(argList.Arguments.Add(namedArg));
        }

        var positionalArg = SyntaxFactory.Argument(SyntaxFactory.IdentifierName(argIdentifier));
        return argList.WithArguments(argList.Arguments.Insert(argInsert, positionalArg));
    }

    private static bool HasBindEntityRegistryAttribute(SemanticModel? semanticModel, TypeDeclarationSyntax typeDecl)
    {
        if (semanticModel?.GetDeclaredSymbol(typeDecl) is INamedTypeSymbol symbol)
        {
            foreach (var attr in symbol.GetAttributes())
            {
                if (attr.AttributeClass is { Name: "BindEntityRegistryAttribute" })
                {
                    return true;
                }
            }
        }

        return typeDecl.AttributeLists
            .SelectMany(static list => list.Attributes)
            .Any(static attr =>
            {
                var text = attr.Name.ToString();
                return text.Contains("BindEntityRegistry", StringComparison.Ordinal);
            });
    }

    private static string ResolveUniqueParamName(SeparatedSyntaxList<ParameterSyntax> existing, string baseName)
    {
        var names = new HashSet<string>(existing.Select(static p => p.Identifier.ValueText), StringComparer.Ordinal);
        if (!names.Contains(baseName))
        {
            return baseName;
        }

        if (!names.Contains("dbModel"))
        {
            return "dbModel";
        }

        for (var i = 1; ; i++)
        {
            var candidate = $"dbModel{i}";
            if (!names.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    private static ParameterSyntax CreateDbModelParameter(TypeSyntax dbModelType, string paramName) =>
        SyntaxFactory.Parameter(SyntaxFactory.Identifier(paramName)).WithType(dbModelType);

    private static ParameterListSyntax InsertDbModelParameter(ParameterListSyntax paramList, ParameterSyntax param)
    {
        var insertIndex = GetDbModelInsertIndex(paramList);
        return paramList.WithParameters(paramList.Parameters.Insert(insertIndex, param));
    }

    private static int GetDbModelInsertIndex(ParameterListSyntax paramList)
    {
        var insertIndex = paramList.Parameters.Count;
        for (var i = 0; i < paramList.Parameters.Count; i++)
        {
            var p = paramList.Parameters[i];
            if (p.Default is not null || p.Modifiers.Any(static m => m.IsKind(SyntaxKind.ParamsKeyword)))
            {
                insertIndex = i;
                break;
            }
        }

        return insertIndex;
    }
}
