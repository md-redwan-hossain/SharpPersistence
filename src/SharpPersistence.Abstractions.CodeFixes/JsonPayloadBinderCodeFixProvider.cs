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

        var diagnostic = context.Diagnostics.First();
        var token = root.FindToken(diagnostic.Location.SourceSpan.Start);
        var classDecl = token.Parent?.AncestorsAndSelf().OfType<ClassDeclarationSyntax>().FirstOrDefault();
        if (classDecl is null)
        {
            return;
        }

        diagnostic.Properties.TryGetValue(JsonPayloadKnownNames.ContextTypePropertyKey, out var contextType);

        var expectedParamCount = string.IsNullOrEmpty(contextType) ? 0 : 1;
        var matchingGenericBind = classDecl.Members
            .OfType<MethodDeclarationSyntax>()
            .FirstOrDefault(m =>
                m.Identifier.Text == JsonPayloadKnownNames.BindMethodName &&
                m.TypeParameterList?.Parameters.Count == 1 &&
                m.ParameterList.Parameters.Count == expectedParamCount);

        if (matchingGenericBind is not null)
        {
            context.RegisterCodeFix(
                CodeAction.Create(
                    title: FixBindMethodTitle,
                    createChangedDocument: ct => FixBindMethodAsync(context.Document, matchingGenericBind, contextType, ct),
                    equivalenceKey: FixBindMethodTitle),
                diagnostic);
            return;
        }

        context.RegisterCodeFix(
            CodeAction.Create(
                title: AddBindMethodTitle,
                createChangedDocument: ct => AddBindMethodAsync(context.Document, classDecl, contextType, ct),
                equivalenceKey: AddBindMethodTitle),
            diagnostic);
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

        if (!updated.Modifiers.Any(SyntaxKind.StaticKeyword))
        {
            updated = updated.AddModifiers(SyntaxFactory.Token(SyntaxKind.StaticKeyword));
        }

        if (updated.ReturnType is not PredefinedTypeSyntax { Keyword.RawKind: (int)SyntaxKind.VoidKeyword })
        {
            updated = updated.WithReturnType(SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.VoidKeyword)));
            if (updated.ExpressionBody is { Expression: var expr } &&
                expr is not (InvocationExpressionSyntax or AssignmentExpressionSyntax or ObjectCreationExpressionSyntax or PostfixUnaryExpressionSyntax or PrefixUnaryExpressionSyntax or AwaitExpressionSyntax))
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
