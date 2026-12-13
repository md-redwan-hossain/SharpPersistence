using System.Collections.Immutable;
using System.Composition;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Simplification;
using SharpPersistence.Abstractions.Generators.Constants;

namespace SharpPersistence.Abstractions.CodeFixes;

[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(JsonPayloadBinderCodeFixProvider)), Shared]
public sealed class JsonPayloadBinderCodeFixProvider : CodeFixProvider
{
    private const string AddBindMethodTitle = "Generate Bind<T> method";
    private const string FixBindMethodTitle = "Fix Bind<T> method signature";

    public override ImmutableArray<string> FixableDiagnosticIds =>
        [JsonPayloadDiagnosticIds.MissingOrInvalidBindMethod];

    public override FixAllProvider GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return;
        }

        var semanticModel = await context.Document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false);

        foreach (var diagnostic in context.Diagnostics)
        {
            var token = root.FindToken(diagnostic.Location.SourceSpan.Start);
            var classDecl = token.Parent?.AncestorsAndSelf().OfType<ClassDeclarationSyntax>().FirstOrDefault();
            if (classDecl is null)
            {
                continue;
            }

            diagnostic.Properties.TryGetValue(JsonPayloadKnownNames.ContextTypePropertyKey, out var contextType);

            var matchingGenericBind = classDecl.Members
                .OfType<MethodDeclarationSyntax>()
                .FirstOrDefault(m =>
                    m.Identifier.Text == JsonPayloadKnownNames.BindMethodName &&
                    m.TypeParameterList?.Parameters.Count == 1 &&
                    MatchesContextParameter(m, contextType, semanticModel, context.CancellationToken));

            if (matchingGenericBind is not null && CanSafelyFixBindMethod(matchingGenericBind))
            {
                context.RegisterCodeFix(
                    CodeAction.Create(
                        title: FixBindMethodTitle,
                        createChangedDocument: ct => FixBindMethodAsync(context.Document, matchingGenericBind, contextType, ct),
                        equivalenceKey: FixBindMethodTitle),
                    diagnostic);
                continue;
            }

            // Avoid inserting a duplicate Bind<T> if a partial declaration in another file already declares one.
            if (matchingGenericBind is null &&
                HasMatchingBindInOtherPartial(classDecl, contextType, semanticModel, context.CancellationToken))
            {
                continue;
            }

            if (matchingGenericBind is not null)
            {
                continue;
            }

            context.RegisterCodeFix(
                CodeAction.Create(
                    title: AddBindMethodTitle,
                    createChangedDocument: ct => AddBindMethodAsync(context.Document, classDecl, contextType, ct),
                    equivalenceKey: AddBindMethodTitle),
                diagnostic);
        }
    }

    private static bool CanSafelyFixBindMethod(MethodDeclarationSyntax method)
    {
        var removesAsync = method.Modifiers.Any(SyntaxKind.AsyncKeyword);
        var changesReturnToVoid = method.ReturnType is not PredefinedTypeSyntax { Keyword.RawKind: (int)SyntaxKind.VoidKeyword };

        if (!removesAsync && !changesReturnToVoid)
        {
            return true;
        }

        if (method.Body is null)
        {
            return !removesAsync || !ContainsTopLevelAwait(method.ExpressionBody);
        }

        foreach (var node in method.Body.DescendantNodes(static n =>
                     n is not AnonymousFunctionExpressionSyntax and not LocalFunctionStatementSyntax))
        {
            if (removesAsync && node is AwaitExpressionSyntax)
            {
                return false;
            }

            if (changesReturnToVoid && node is ReturnStatementSyntax { Expression: not null })
            {
                return false;
            }
        }

        return true;
    }

    private static bool ContainsTopLevelAwait(SyntaxNode? node) =>
        node is not null &&
        node.DescendantNodes(static n =>
                n is not AnonymousFunctionExpressionSyntax and not LocalFunctionStatementSyntax)
            .OfType<AwaitExpressionSyntax>()
            .Any();

    private static bool HasMatchingBindInOtherPartial(
        ClassDeclarationSyntax classDecl,
        string? contextType,
        SemanticModel? semanticModel,
        CancellationToken cancellationToken)
    {
        if (semanticModel?.GetDeclaredSymbol(classDecl, cancellationToken) is not INamedTypeSymbol classSymbol)
        {
            return false;
        }

        var format = SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(
            SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);
        foreach (var member in classSymbol.GetMembers(JsonPayloadKnownNames.BindMethodName))
        {
            if (member is not IMethodSymbol method || method.TypeParameters.Length != 1)
            {
                continue;
            }

            if (string.IsNullOrEmpty(contextType))
            {
                if (method.Parameters.Length == 0)
                {
                    return true;
                }
            }
            else if (method.Parameters.Length == 1 &&
                     string.Equals(method.Parameters[0].Type.ToDisplayString(format), contextType, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesContextParameter(
        MethodDeclarationSyntax method,
        string? contextType,
        SemanticModel? semanticModel,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(contextType))
        {
            return method.ParameterList.Parameters.Count == 0;
        }

        if (method.ParameterList.Parameters.Count != 1 || semanticModel is null)
        {
            return false;
        }

        var paramTypeSyntax = method.ParameterList.Parameters[0].Type;
        if (paramTypeSyntax is null)
        {
            return false;
        }

        var paramType = semanticModel.GetTypeInfo(paramTypeSyntax, cancellationToken).Type;
        if (paramType is null || paramType.TypeKind == TypeKind.Error)
        {
            return false;
        }

        var format = SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(
            SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);
        return string.Equals(paramType.ToDisplayString(format), contextType, StringComparison.Ordinal);
    }

    private static async Task<Document> FixBindMethodAsync(
        Document document,
        MethodDeclarationSyntax methodDecl,
        string? contextType,
        CancellationToken cancellationToken)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return document;
        }

        var updated = methodDecl;

        var cleanedModifiers = SyntaxFactory.TokenList(
            updated.Modifiers.Where(static t =>
                !t.IsKind(SyntaxKind.AsyncKeyword) &&
                !t.IsKind(SyntaxKind.VirtualKeyword) &&
                !t.IsKind(SyntaxKind.OverrideKeyword) &&
                !t.IsKind(SyntaxKind.AbstractKeyword)));
        if (cleanedModifiers.Count != updated.Modifiers.Count)
        {
            updated = updated.WithModifiers(cleanedModifiers);
        }

        if (!updated.Modifiers.Any(SyntaxKind.StaticKeyword))
        {
            var staticToken = SyntaxFactory.Token(SyntaxKind.StaticKeyword);
            var partialIdx = -1;
            for (var i = 0; i < updated.Modifiers.Count; i++)
            {
                if (updated.Modifiers[i].IsKind(SyntaxKind.PartialKeyword))
                {
                    partialIdx = i;
                    break;
                }
            }

            updated = partialIdx >= 0
                ? updated.WithModifiers(updated.Modifiers.Insert(partialIdx, staticToken))
                : updated.AddModifiers(staticToken);
        }

        if (updated.Body is null && updated.ExpressionBody is null)
        {
            updated = updated
                .WithSemicolonToken(default)
                .WithBody(SyntaxFactory.Block());
        }

        if (updated.ReturnType is not PredefinedTypeSyntax { Keyword.RawKind: (int)SyntaxKind.VoidKeyword })
        {
            updated = updated.WithReturnType(SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.VoidKeyword)));
            if (updated.ExpressionBody is { Expression: var expr } &&
                expr is not (InvocationExpressionSyntax or AssignmentExpressionSyntax or ObjectCreationExpressionSyntax or PostfixUnaryExpressionSyntax or PrefixUnaryExpressionSyntax))
            {
                updated = updated
                    .WithExpressionBody(null)
                    .WithSemicolonToken(default)
                    .WithBody(SyntaxFactory.Block());
            }
        }

        if (updated.ConstraintClauses.Count > 0)
        {
            updated = updated.WithConstraintClauses(default);
        }

        if (!string.IsNullOrEmpty(contextType) && updated.ParameterList.Parameters.Count == 1)
        {
            var existingParam = updated.ParameterList.Parameters[0];
            var cleanModifiers = SyntaxFactory.TokenList(
                existingParam.Modifiers.Where(static t =>
                    !t.IsKind(SyntaxKind.RefKeyword) &&
                    !t.IsKind(SyntaxKind.OutKeyword) &&
                    !t.IsKind(SyntaxKind.InKeyword) &&
                    !t.IsKind(SyntaxKind.ParamsKeyword) &&
                    !t.IsKind(SyntaxKind.ReadOnlyKeyword) &&
                    !t.IsKind(SyntaxKind.ScopedKeyword)));
            var fixedParam = existingParam
                .WithModifiers(cleanModifiers)
                .WithType(SyntaxFactory.ParseTypeName(contextType!).WithAdditionalAnnotations(Simplifier.Annotation));
            updated = updated.WithParameterList(
                updated.ParameterList.WithParameters(SyntaxFactory.SingletonSeparatedList(fixedParam)));
        }

        updated = updated.WithAdditionalAnnotations(Formatter.Annotation);
        return document.WithSyntaxRoot(root.ReplaceNode(methodDecl, updated));
    }

    private static async Task<Document> AddBindMethodAsync(
        Document document,
        ClassDeclarationSyntax classDecl,
        string? contextType,
        CancellationToken cancellationToken)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return document;
        }

        var paramList = string.IsNullOrEmpty(contextType)
            ? string.Empty
            : $"{contextType} context";

        var methodSource = $$"""
            private static void {{JsonPayloadKnownNames.BindMethodName}}<T>({{paramList}})
            {
                throw new global::System.NotImplementedException();
            }
            """;

        var parsedMember = SyntaxFactory.ParseMemberDeclaration(methodSource);
        if (parsedMember is null)
        {
            return document;
        }

        var annotatedMember = parsedMember.WithAdditionalAnnotations(
            Formatter.Annotation,
            Simplifier.Annotation);

        var updatedClass = classDecl.SemicolonToken.IsKind(SyntaxKind.SemicolonToken)
            ? classDecl
                .WithSemicolonToken(default)
                .WithOpenBraceToken(SyntaxFactory.Token(SyntaxKind.OpenBraceToken))
                .WithCloseBraceToken(SyntaxFactory.Token(SyntaxKind.CloseBraceToken))
                .AddMembers(annotatedMember)
                .WithAdditionalAnnotations(Formatter.Annotation)
            : classDecl.AddMembers(annotatedMember);

        return document.WithSyntaxRoot(root.ReplaceNode(classDecl, updatedClass));
    }
}
