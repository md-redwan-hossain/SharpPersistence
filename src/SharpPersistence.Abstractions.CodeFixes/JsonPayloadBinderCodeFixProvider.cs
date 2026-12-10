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
        var hasExistingBind = classDecl.Members
            .OfType<MethodDeclarationSyntax>()
            .Any(m =>
                m.Identifier.Text == JsonPayloadKnownNames.BindMethodName &&
                m.ParameterList.Parameters.Count == expectedParamCount);

        if (hasExistingBind)
        {
            return;
        }

        context.RegisterCodeFix(
            CodeAction.Create(
                title: AddBindMethodTitle,
                createChangedDocument: ct => AddBindMethodAsync(context.Document, classDecl, contextType, ct),
                equivalenceKey: AddBindMethodTitle),
            diagnostic);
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
