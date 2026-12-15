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

    public override FixAllProvider GetFixAllProvider() => JsonPayloadBinderFixAllProvider.Instance;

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
            if (removesAsync && ContainsTopLevelAwait(method.ExpressionBody))
            {
                return false;
            }

            if (changesReturnToVoid &&
                method.ExpressionBody is { Expression: var expr } &&
                !IsValidVoidStatementExpression(expr))
            {
                return false;
            }

            return true;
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

    private static bool IsValidVoidStatementExpression(ExpressionSyntax expr) =>
        expr is InvocationExpressionSyntax
            or AssignmentExpressionSyntax
            or ObjectCreationExpressionSyntax
            or PostfixUnaryExpressionSyntax
            or PrefixUnaryExpressionSyntax;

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

        var contextIsNullable = contextType is not null && contextType.EndsWith("?", StringComparison.Ordinal);
        var canonicalContext = NormalizeNullableSuffix(contextType);
        foreach (var member in classSymbol.GetMembers(JsonPayloadKnownNames.BindMethodName))
        {
            if (member is not IMethodSymbol method || method.TypeParameters.Length != 1)
            {
                continue;
            }

            if (string.IsNullOrEmpty(canonicalContext))
            {
                if (method.Parameters.Length == 0)
                {
                    return true;
                }
            }
            else if (method.Parameters.Length == 1)
            {
                var paramDisplay = method.Parameters[0].Type.ToDisplayString(FullyQualifiedWithNullableFormat);
                var paramIsNullable = paramDisplay.EndsWith("?", StringComparison.Ordinal);
                if ((!contextIsNullable || paramIsNullable) &&
                    string.Equals(NormalizeNullableSuffix(paramDisplay), canonicalContext, StringComparison.Ordinal))
                {
                    return true;
                }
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

        return string.Equals(
            NormalizeNullableSuffix(paramType.ToDisplayString(FullyQualifiedWithNullableFormat)),
            NormalizeNullableSuffix(contextType),
            StringComparison.Ordinal);
    }

    private static readonly SymbolDisplayFormat FullyQualifiedWithNullableFormat =
        SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(
            SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    private static string? NormalizeNullableSuffix(string? typeName) =>
        typeName is not null && typeName.EndsWith("?", StringComparison.Ordinal)
            ? typeName.Substring(0, typeName.Length - 1)
            : typeName;

    private static MethodDeclarationSyntax BuildFixedBindMethod(MethodDeclarationSyntax methodDecl, string? contextType)
    {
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
            var nonPartialModifiers = SyntaxFactory.TokenList(
                updated.Modifiers.Where(static t => !t.IsKind(SyntaxKind.PartialKeyword)));
            updated = updated
                .WithModifiers(nonPartialModifiers)
                .WithSemicolonToken(default)
                .WithBody(SyntaxFactory.Block());
        }

        if (updated.ReturnType is not PredefinedTypeSyntax { Keyword.RawKind: (int)SyntaxKind.VoidKeyword })
        {
            updated = updated.WithReturnType(SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.VoidKeyword)));
            if (updated.ExpressionBody is { Expression: var expr } && !IsValidVoidStatementExpression(expr))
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

        return updated.WithAdditionalAnnotations(Formatter.Annotation);
    }

    private static MemberDeclarationSyntax? BuildBindStubMember(string? contextType)
    {
        var paramList = string.IsNullOrEmpty(contextType)
            ? string.Empty
            : $"{contextType} context";

        var methodSource = $$"""
            private static void {{JsonPayloadKnownNames.BindMethodName}}<T>({{paramList}})
            {
                throw new global::System.NotImplementedException();
            }
            """;

        return SyntaxFactory.ParseMemberDeclaration(methodSource)?.WithAdditionalAnnotations(
            Formatter.Annotation,
            Simplifier.Annotation);
    }

    private static ClassDeclarationSyntax AddMembersToClass(
        ClassDeclarationSyntax classDecl,
        MemberDeclarationSyntax[] members) =>
        classDecl.SemicolonToken.IsKind(SyntaxKind.SemicolonToken)
            ? classDecl
                .WithSemicolonToken(default)
                .WithOpenBraceToken(SyntaxFactory.Token(SyntaxKind.OpenBraceToken))
                .WithCloseBraceToken(SyntaxFactory.Token(SyntaxKind.CloseBraceToken))
                .AddMembers(members)
                .WithAdditionalAnnotations(Formatter.Annotation)
            : classDecl.AddMembers(members);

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

        var updated = BuildFixedBindMethod(methodDecl, contextType);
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

        var annotatedMember = BuildBindStubMember(contextType);
        if (annotatedMember is null)
        {
            return document;
        }

        var updatedClass = AddMembersToClass(classDecl, [annotatedMember]);
        return document.WithSyntaxRoot(root.ReplaceNode(classDecl, updatedClass));
    }

    private sealed class JsonPayloadBinderFixAllProvider : FixAllProvider
    {
        public static readonly JsonPayloadBinderFixAllProvider Instance = new();

        public override async Task<CodeAction?> GetFixAsync(FixAllContext fixAllContext)
        {
            var equivalenceKey = fixAllContext.CodeActionEquivalenceKey;
            if (equivalenceKey is not (AddBindMethodTitle or FixBindMethodTitle))
            {
                return null;
            }

            switch (fixAllContext.Scope)
            {
                case FixAllScope.Document:
                    if (fixAllContext.Document is null)
                    {
                        return null;
                    }

                    var docDiagnostics = await fixAllContext.GetDocumentDiagnosticsAsync(fixAllContext.Document).ConfigureAwait(false);
                    return CodeAction.Create(
                        equivalenceKey,
                        ct => FixDocumentAsync(fixAllContext.Document, docDiagnostics, equivalenceKey, ct),
                        equivalenceKey);

                case FixAllScope.Project:
                    return CodeAction.Create(
                        equivalenceKey,
                        ct => FixProjectAsync(fixAllContext, fixAllContext.Project, equivalenceKey, ct),
                        equivalenceKey);

                case FixAllScope.Solution:
                    return CodeAction.Create(
                        equivalenceKey,
                        ct => FixSolutionAsync(fixAllContext, equivalenceKey, ct),
                        equivalenceKey);

                default:
                    return null;
            }
        }

        private static async Task<Solution> FixSolutionAsync(FixAllContext context, string equivalenceKey, CancellationToken ct)
        {
            var solution = context.Solution;
            foreach (var projectId in context.Solution.ProjectIds)
            {
                var project = solution.GetProject(projectId);
                if (project is null)
                {
                    continue;
                }

                solution = await FixProjectAsync(context, project, equivalenceKey, ct).ConfigureAwait(false);
            }

            return solution;
        }

        private static async Task<Solution> FixProjectAsync(FixAllContext context, Project project, string equivalenceKey, CancellationToken ct)
        {
            var diagnostics = await context.GetAllDiagnosticsAsync(project).ConfigureAwait(false);
            var solution = project.Solution;
            foreach (var group in diagnostics.Where(static d => d.Location.IsInSource).GroupBy(static d => d.Location.SourceTree))
            {
                if (group.Key is null)
                {
                    continue;
                }

                var doc = project.GetDocument(group.Key);
                if (doc is null)
                {
                    continue;
                }

                var updatedDoc = await FixDocumentAsync(doc, [.. group], equivalenceKey, ct).ConfigureAwait(false);
                if (updatedDoc != doc)
                {
                    var newRoot = await updatedDoc.GetSyntaxRootAsync(ct).ConfigureAwait(false);
                    if (newRoot is not null)
                    {
                        solution = solution.WithDocumentSyntaxRoot(doc.Id, newRoot);
                    }
                }
            }

            return solution;
        }

        private static async Task<Document> FixDocumentAsync(
            Document document,
            ImmutableArray<Diagnostic> diagnostics,
            string equivalenceKey,
            CancellationToken ct)
        {
            var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
            if (root is null || diagnostics.IsEmpty)
            {
                return document;
            }

            var semanticModel = await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
            var methodsToFix = new Dictionary<MethodDeclarationSyntax, string?>();
            var stubsToAddByClass = new Dictionary<ClassDeclarationSyntax, List<string?>>();

            foreach (var diagnostic in diagnostics)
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
                        MatchesContextParameter(m, contextType, semanticModel, ct));

                if (equivalenceKey == FixBindMethodTitle)
                {
                    if (matchingGenericBind is not null && CanSafelyFixBindMethod(matchingGenericBind))
                    {
                        methodsToFix[matchingGenericBind] = contextType;
                    }
                }
                else if (equivalenceKey == AddBindMethodTitle)
                {
                    if (matchingGenericBind is null && !HasMatchingBindInOtherPartial(classDecl, contextType, semanticModel, ct))
                    {
                        if (!stubsToAddByClass.TryGetValue(classDecl, out var list))
                        {
                            list = [];
                            stubsToAddByClass[classDecl] = list;
                        }

                        var canonical = NormalizeNullableSuffix(contextType);
                        if (!list.Any(existing => string.Equals(NormalizeNullableSuffix(existing), canonical, StringComparison.Ordinal)))
                        {
                            list.Add(contextType);
                        }
                    }
                }
            }

            if (equivalenceKey == FixBindMethodTitle && methodsToFix.Count > 0)
            {
                var updatedRoot = root.ReplaceNodes(
                    methodsToFix.Keys,
                    (orig, _) => BuildFixedBindMethod(orig, methodsToFix[orig]));
                return document.WithSyntaxRoot(updatedRoot);
            }

            if (equivalenceKey == AddBindMethodTitle && stubsToAddByClass.Count > 0)
            {
                var updatedRoot = root.ReplaceNodes(
                    stubsToAddByClass.Keys,
                    (orig, _) =>
                    {
                        var members = stubsToAddByClass[orig]
                            .Select(BuildBindStubMember)
                            .Where(static m => m is not null)
                            .Select(static m => m!)
                            .ToArray();
                        return members.Length == 0 ? orig : AddMembersToClass(orig, members);
                    });
                return document.WithSyntaxRoot(updatedRoot);
            }

            return document;
        }
    }
}
