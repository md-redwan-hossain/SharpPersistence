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

[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(MigratorUsageCodeFixProvider))]
[Shared]
public sealed class MigratorUsageCodeFixProvider : CodeFixProvider
{
    public override ImmutableArray<string> FixableDiagnosticIds =>
    [
        DiagnosticIds.RequiredColumnInsideOptionalOwnedNavigation,
        DiagnosticIds.InvalidEntityReplacement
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
            if (node.FirstAncestorOrSelf<InvocationExpressionSyntax>() is not { } invocation ||
                !CanSafelyRemoveInvocation(invocation))
            {
                continue;
            }

            var (title, key) = diagnostic.Id == DiagnosticIds.RequiredColumnInsideOptionalOwnedNavigation
                ? ("Remove .IsRequired() call", $"{DiagnosticIds.RequiredColumnInsideOptionalOwnedNavigation}_RemoveIsRequired")
                : ("Remove invalid entity type replacement", $"{DiagnosticIds.InvalidEntityReplacement}_RemoveInvalidEntityReplacement");

            context.RegisterCodeFix(
                CodeAction.Create(
                    title: title,
                    createChangedDocument: ct => RemoveChainedInvocationAsync(context.Document, invocation, ct),
                    equivalenceKey: key),
                diagnostic);
        }
    }

    private static async Task<Document> RemoveChainedInvocationAsync(
        Document document,
        InvocationExpressionSyntax invocation,
        CancellationToken cancellationToken)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return document;
        }

        if (invocation.Expression is MemberBindingExpressionSyntax)
        {
            if (invocation.Parent is ConditionalAccessExpressionSyntax condAccess)
            {
                if (condAccess.Expression == invocation)
                {
                    var chainReplacement = condAccess.WhenNotNull
                        .WithLeadingTrivia(condAccess.GetLeadingTrivia())
                        .WithTrailingTrivia(condAccess.GetTrailingTrivia())
                        .WithAdditionalAnnotations(Formatter.Annotation);
                    return document.WithSyntaxRoot(root.ReplaceNode(condAccess, chainReplacement));
                }

                if (condAccess.Parent is ExpressionStatementSyntax condStmt &&
                    condAccess.Expression is not (InvocationExpressionSyntax or ConditionalAccessExpressionSyntax))
                {
                    return document.WithSyntaxRoot(RemoveOrEmptyStatement(root, condStmt));
                }

                if (condAccess.Parent is LambdaExpressionSyntax condLambda &&
                    condAccess.Expression is not (InvocationExpressionSyntax or ConditionalAccessExpressionSyntax))
                {
                    var updatedLambda = condLambda.WithBody(SyntaxFactory.Block()).WithAdditionalAnnotations(Formatter.Annotation);
                    return document.WithSyntaxRoot(root.ReplaceNode(condLambda, updatedLambda));
                }

                var condReplacement = condAccess.Expression
                    .WithTrailingTrivia(condAccess.GetTrailingTrivia())
                    .WithAdditionalAnnotations(Formatter.Annotation);
                return document.WithSyntaxRoot(root.ReplaceNode(condAccess, condReplacement));
            }

            if (invocation.Parent is MemberAccessExpressionSyntax outerMemberAccess &&
                outerMemberAccess.Expression == invocation)
            {
                var binding = SyntaxFactory.MemberBindingExpression(outerMemberAccess.Name.WithoutTrivia())
                    .WithOperatorToken(SyntaxFactory.Token(SyntaxKind.DotToken))
                    .WithAdditionalAnnotations(Formatter.Annotation);
                return document.WithSyntaxRoot(root.ReplaceNode(outerMemberAccess, binding));
            }
        }

        if (invocation.Expression is not MemberAccessExpressionSyntax memberAccess)
        {
            return document;
        }

        if (memberAccess.Expression is not InvocationExpressionSyntax)
        {
            if (invocation.Parent is ExpressionStatementSyntax stmt)
            {
                return document.WithSyntaxRoot(RemoveOrEmptyStatement(root, stmt));
            }

            if (invocation.Parent is LambdaExpressionSyntax lambda)
            {
                var updatedLambda = lambda.WithBody(SyntaxFactory.Block()).WithAdditionalAnnotations(Formatter.Annotation);
                return document.WithSyntaxRoot(root.ReplaceNode(lambda, updatedLambda));
            }
        }

        var replacement = memberAccess.Expression
            .WithTrailingTrivia(invocation.GetTrailingTrivia())
            .WithAdditionalAnnotations(Formatter.Annotation);

        return document.WithSyntaxRoot(root.ReplaceNode(invocation, replacement));
    }

    private static SyntaxNode RemoveOrEmptyStatement(SyntaxNode root, ExpressionStatementSyntax stmt)
    {
        if (stmt.Parent is not (BlockSyntax or SwitchSectionSyntax))
        {
            var emptyBlock = SyntaxFactory.Block()
                .WithLeadingTrivia(stmt.GetLeadingTrivia())
                .WithTrailingTrivia(stmt.GetTrailingTrivia())
                .WithAdditionalAnnotations(Formatter.Annotation);
            return root.ReplaceNode(stmt, emptyBlock);
        }

        return root.RemoveNode(stmt, SyntaxRemoveOptions.KeepLeadingTrivia) ?? root;
    }

    private static bool CanSafelyRemoveInvocation(InvocationExpressionSyntax invocation)
    {
        if (invocation.Expression is MemberBindingExpressionSyntax)
        {
            return true;
        }

        if (invocation.Expression is not MemberAccessExpressionSyntax memberAccess)
        {
            return false;
        }

        // Chained on another invocation (e.g., b.Property(x => x.Name).IsRequired()) is safe to unwrap.
        if (memberAccess.Expression is InvocationExpressionSyntax)
        {
            return true;
        }

        // Standalone statement, lambda body, or fluent receiver for another member access is safe.
        return invocation.Parent is
            ExpressionStatementSyntax or
            LambdaExpressionSyntax or
            MemberAccessExpressionSyntax or
            ConditionalAccessExpressionSyntax;
    }
}
