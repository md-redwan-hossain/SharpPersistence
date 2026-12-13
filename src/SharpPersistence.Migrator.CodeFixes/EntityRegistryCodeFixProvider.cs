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

[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(EntityRegistryCodeFixProvider))]
[Shared]
public sealed class EntityRegistryCodeFixProvider : CodeFixProvider
{
    public override ImmutableArray<string> FixableDiagnosticIds =>
    [
        DiagnosticIds.RegistryMustBeSealedPartialImplementingInterface,
        DiagnosticIds.ConfigurationInvalid,
        DiagnosticIds.EntityOrMarkerMustBePublic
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

            if (diagnostic.Id == DiagnosticIds.EntityOrMarkerMustBePublic &&
                node.FirstAncestorOrSelf<TypeDeclarationSyntax>() is { } typeDecl)
            {
                context.RegisterCodeFix(
                    CodeAction.Create(
                        title: "Make type public",
                        createChangedDocument: ct => MakeTypePublicAsync(context.Document, typeDecl, ct),
                        equivalenceKey: $"{DiagnosticIds.EntityOrMarkerMustBePublic}_MakeTypePublic"),
                    diagnostic);
                continue;
            }

            var classDecl = node.FirstAncestorOrSelf<ClassDeclarationSyntax>();
            if (classDecl is null)
            {
                continue;
            }

            switch (diagnostic.Id)
            {
                case DiagnosticIds.RegistryMustBeSealedPartialImplementingInterface:
                    context.RegisterCodeFix(
                        CodeAction.Create(
                            title: "Make sealed partial and implement IEntityRegistry",
                            createChangedDocument: ct => FixRegistryDeclarationAsync(context.Document, classDecl, ct),
                            equivalenceKey: $"{DiagnosticIds.RegistryMustBeSealedPartialImplementingInterface}_FixRegistryDeclaration"),
                        diagnostic);
                    break;

                case DiagnosticIds.ConfigurationInvalid:
                    context.RegisterCodeFix(
                        CodeAction.Create(
                            title: "Fix [EntityConfiguration] declaration",
                            createChangedDocument: ct => FixConfigurationDeclarationAsync(context.Document, classDecl, ct),
                            equivalenceKey: $"{DiagnosticIds.ConfigurationInvalid}_FixConfigurationDeclaration"),
                        diagnostic);
                    break;
            }
        }
    }

    private static async Task<Document> FixRegistryDeclarationAsync(
        Document document,
        ClassDeclarationSyntax classDecl,
        CancellationToken cancellationToken)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return document;
        }

        var updated = CodeFixSyntaxHelpers.EnsureModifiers(classDecl, makeSealed: true, makePartial: true);
        updated = CodeFixSyntaxHelpers.EnsureBaseType(updated, KnownNames.Types.EntityRegistryInterface);
        updated = EnsurePublicParameterlessConstructor(updated);

        var newRoot = CodeFixSyntaxHelpers.ReplaceWithPartialAncestors(root, classDecl, updated);
        newRoot = CodeFixSyntaxHelpers.EnsureUsing(newRoot, KnownNames.Namespaces.MigratorAbstractions);
        return document.WithSyntaxRoot(newRoot);
    }

    private static async Task<Document> FixConfigurationDeclarationAsync(
        Document document,
        ClassDeclarationSyntax classDecl,
        CancellationToken cancellationToken)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return document;
        }

        var updated = CodeFixSyntaxHelpers.EnsureModifiers(classDecl, makeSealed: true);

        var entityType = CodeFixSyntaxHelpers.GetGenericAttributeTypeArgument(classDecl, KnownNames.Attributes.EntityConfiguration);
        if (string.IsNullOrWhiteSpace(entityType))
        {
            var semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
            if (semanticModel?.GetDeclaredSymbol(classDecl, cancellationToken) is INamedTypeSymbol classSymbol)
            {
                foreach (var attr in classSymbol.GetAttributes())
                {
                    if (attr.AttributeClass is { IsGenericType: true, TypeArguments.Length: 1 } ac &&
                        string.Equals(ac.Name, "EntityConfigurationAttribute", StringComparison.Ordinal) &&
                        ac.TypeArguments[0].TypeKind != TypeKind.Error)
                    {
                        entityType = ac.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
                        break;
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(entityType))
        {
            updated = CodeFixSyntaxHelpers.EnsureBaseType(updated, $"{KnownNames.Types.EntityConfigurationInterface}<{entityType}>");
        }

        updated = EnsurePublicParameterlessConstructor(updated);

        var newRoot = root.ReplaceNode(classDecl, updated);
        newRoot = CodeFixSyntaxHelpers.EnsureUsing(newRoot, KnownNames.Namespaces.MigratorAbstractions);
        return document.WithSyntaxRoot(newRoot);
    }

    private static ClassDeclarationSyntax EnsurePublicParameterlessConstructor(ClassDeclarationSyntax updated)
    {
        var ctors = updated.Members.OfType<ConstructorDeclarationSyntax>()
            .Where(c => !c.Modifiers.Any(SyntaxKind.StaticKeyword))
            .ToList();

        var existingParamless = ctors.FirstOrDefault(c => c.ParameterList.Parameters.Count == 0);
        if (existingParamless is not null)
        {
            if (!existingParamless.Modifiers.Any(SyntaxKind.PublicKeyword))
            {
                var hasMods = existingParamless.Modifiers.Count > 0;
                var leadingTrivia = hasMods
                    ? existingParamless.Modifiers[0].LeadingTrivia
                    : existingParamless.Identifier.LeadingTrivia;
                var newModifiers = existingParamless.Modifiers
                    .Where(m => !m.IsKind(SyntaxKind.PrivateKeyword) &&
                                !m.IsKind(SyntaxKind.ProtectedKeyword) &&
                                !m.IsKind(SyntaxKind.InternalKeyword))
                    .Select(m => SyntaxFactory.Token(m.Kind()).WithTrailingTrivia(SyntaxFactory.Space))
                    .Prepend(SyntaxFactory.Token(SyntaxKind.PublicKeyword).WithTrailingTrivia(SyntaxFactory.Space))
                    .ToList();
                newModifiers[0] = newModifiers[0].WithLeadingTrivia(leadingTrivia);
                var publicCtor = existingParamless
                    .WithModifiers(SyntaxFactory.TokenList(newModifiers))
                    .WithAdditionalAnnotations(Formatter.Annotation);
                if (!hasMods)
                {
                    publicCtor = publicCtor.WithIdentifier(publicCtor.Identifier.WithLeadingTrivia(SyntaxTriviaList.Empty));
                }

                updated = updated.ReplaceNode(existingParamless, publicCtor);
            }
        }
        else if (ctors.Count > 0 || updated.ParameterList is { Parameters.Count: > 0 })
        {
            updated = CodeFixSyntaxHelpers.EnsureBracedBody(updated);
            var ctor = SyntaxFactory.ConstructorDeclaration(updated.Identifier.WithoutTrivia())
                .AddModifiers(SyntaxFactory.Token(SyntaxKind.PublicKeyword))
                .WithBody(SyntaxFactory.Block())
                .WithAdditionalAnnotations(Formatter.Annotation);

            if (updated.ParameterList is { Parameters.Count: > 0 } primaryParams)
            {
                var hasRefOrOut = primaryParams.Parameters.Any(p =>
                    p.Modifiers.Any(m => m.IsKind(SyntaxKind.RefKeyword) || m.IsKind(SyntaxKind.OutKeyword)));
                if (!hasRefOrOut)
                {
                    var nonParamsArgs = primaryParams.Parameters
                        .Where(p => !p.Modifiers.Any(m => m.IsKind(SyntaxKind.ParamsKeyword)))
                        .Select(_ => SyntaxFactory.Argument(SyntaxFactory.ParseExpression("default!")));
                    var defaultArgs = SyntaxFactory.SeparatedList(nonParamsArgs);
                    ctor = ctor.WithInitializer(
                        SyntaxFactory.ConstructorInitializer(
                            SyntaxKind.ThisConstructorInitializer,
                            SyntaxFactory.ArgumentList(defaultArgs)));
                }
            }

            updated = updated.WithMembers(updated.Members.Insert(0, ctor));
        }

        return updated;
    }

    private static async Task<Document> MakeTypePublicAsync(
        Document document,
        TypeDeclarationSyntax typeDecl,
        CancellationToken cancellationToken)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return document;
        }

        var typesToMakePublic = typeDecl.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().ToList();
        var newRoot = root.ReplaceNodes(
            typesToMakePublic,
            (_, current) => CodeFixSyntaxHelpers.EnsurePublic(current));

        return document.WithSyntaxRoot(newRoot);
    }
}
