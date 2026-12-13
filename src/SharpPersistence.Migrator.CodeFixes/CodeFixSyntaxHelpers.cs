using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;

namespace SharpPersistence.Migrator.CodeFixes;

internal static class CodeFixSyntaxHelpers
{
    public static TType EnsureModifiers<TType>(
        TType typeDecl,
        bool makeSealed = false,
        bool makePartial = false,
        bool makePublic = false)
        where TType : TypeDeclarationSyntax
    {
        var existing = typeDecl.Modifiers.ToList();
        var hasModifiers = typeDecl.Modifiers.Count > 0;
        var leadingTrivia = hasModifiers
            ? typeDecl.Modifiers[0].LeadingTrivia
            : typeDecl.Keyword.LeadingTrivia;

        if (makePublic)
        {
            existing.RemoveAll(m =>
                m.IsKind(SyntaxKind.PrivateKeyword) ||
                m.IsKind(SyntaxKind.ProtectedKeyword) ||
                m.IsKind(SyntaxKind.InternalKeyword) ||
                m.IsKind(SyntaxKind.FileKeyword));

            if (!existing.Any(m => m.IsKind(SyntaxKind.PublicKeyword)))
            {
                existing.Insert(0, SyntaxFactory.Token(SyntaxKind.PublicKeyword));
            }
        }

        if (makeSealed)
        {
            existing.RemoveAll(m =>
                m.IsKind(SyntaxKind.AbstractKeyword) ||
                m.IsKind(SyntaxKind.StaticKeyword) ||
                m.IsKind(SyntaxKind.FileKeyword));
            if (!existing.Any(m => m.IsKind(SyntaxKind.SealedKeyword)))
            {
                var partialIdx = existing.FindIndex(m => m.IsKind(SyntaxKind.PartialKeyword));
                var token = SyntaxFactory.Token(SyntaxKind.SealedKeyword);
                if (partialIdx >= 0)
                    existing.Insert(partialIdx, token);
                else
                    existing.Add(token);
            }
        }

        if (makePartial && !existing.Any(m => m.IsKind(SyntaxKind.PartialKeyword)))
        {
            existing.Add(SyntaxFactory.Token(SyntaxKind.PartialKeyword));
        }

        var normalized = existing
            .Select(t => SyntaxFactory.Token(t.Kind()).WithTrailingTrivia(SyntaxFactory.Space))
            .ToList();

        if (normalized.Count > 0)
        {
            normalized[0] = normalized[0].WithLeadingTrivia(leadingTrivia);
        }

        var updated = (TType)typeDecl.WithModifiers(SyntaxFactory.TokenList(normalized));
        if (!hasModifiers && normalized.Count > 0)
        {
            updated = (TType)updated.WithKeyword(updated.Keyword.WithLeadingTrivia(SyntaxTriviaList.Empty));
        }

        return updated.WithAdditionalAnnotations(Formatter.Annotation);
    }

    public static TypeDeclarationSyntax EnsurePublic(TypeDeclarationSyntax typeDecl) =>
        EnsureModifiers(typeDecl, makePublic: true);

    public static ClassDeclarationSyntax EnsureBracedBody(ClassDeclarationSyntax classDecl)
    {
        if (!classDecl.SemicolonToken.IsKind(SyntaxKind.SemicolonToken))
        {
            return classDecl;
        }

        return classDecl
            .WithSemicolonToken(default)
            .WithOpenBraceToken(SyntaxFactory.Token(SyntaxKind.OpenBraceToken).WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed))
            .WithCloseBraceToken(SyntaxFactory.Token(SyntaxKind.CloseBraceToken))
            .WithAdditionalAnnotations(Formatter.Annotation);
    }

    public static ClassDeclarationSyntax EnsureBaseType(
        ClassDeclarationSyntax classDecl,
        string baseTypeName,
        bool insertFirst = false)
    {
        var baseList = classDecl.BaseList;
        var hasGenericArgs = baseTypeName.Contains('<');
        var simpleTarget = StripGenericArgs(baseTypeName);

        if (baseList is not null)
        {
            foreach (var bt in baseList.Types)
            {
                var fullExisting = StripQualifierSegments(bt.Type.ToString().Replace(" ", string.Empty));
                var existing = StripGenericArgs(fullExisting);
                if (hasGenericArgs)
                {
                    var normalizedTarget = StripQualifierSegments(baseTypeName.Replace(" ", string.Empty));
                    if (string.Equals(fullExisting, normalizedTarget, StringComparison.Ordinal))
                    {
                        return classDecl;
                    }
                }
                else if (existing == simpleTarget)
                {
                    return classDecl;
                }
            }

            var newBase = SyntaxFactory.SimpleBaseType(SyntaxFactory.ParseTypeName(baseTypeName));
            var types = insertFirst
                ? baseList.Types.Insert(0, newBase)
                : baseList.Types.Add(newBase);

            return classDecl
                .WithBaseList(baseList.WithTypes(types))
                .WithAdditionalAnnotations(Formatter.Annotation);
        }

        var createdBaseList = SyntaxFactory.BaseList(
            SyntaxFactory.SingletonSeparatedList<BaseTypeSyntax>(
                SyntaxFactory.SimpleBaseType(SyntaxFactory.ParseTypeName(baseTypeName))));

        if (classDecl.ParameterList is { } primaryParams)
        {
            var paramTrailing = primaryParams.CloseParenToken.TrailingTrivia;
            var preservedParamTrailing = paramTrailing.Any(t => !t.IsKind(SyntaxKind.WhitespaceTrivia))
                ? paramTrailing
                : SyntaxTriviaList.Empty;

            return classDecl
                .WithParameterList(primaryParams.WithCloseParenToken(
                    primaryParams.CloseParenToken.WithTrailingTrivia(SyntaxTriviaList.Empty)))
                .WithBaseList(createdBaseList
                    .WithLeadingTrivia(SyntaxFactory.Space)
                    .WithTrailingTrivia(preservedParamTrailing))
                .WithAdditionalAnnotations(Formatter.Annotation);
        }

        var trailingTrivia = classDecl.Identifier.TrailingTrivia;
        var preservedTrailing = trailingTrivia.Any(t => !t.IsKind(SyntaxKind.WhitespaceTrivia))
            ? trailingTrivia
            : SyntaxTriviaList.Empty;

        return classDecl
            .WithIdentifier(classDecl.Identifier.WithTrailingTrivia(SyntaxTriviaList.Empty))
            .WithBaseList(createdBaseList
                .WithLeadingTrivia(SyntaxFactory.Space)
                .WithTrailingTrivia(preservedTrailing))
            .WithAdditionalAnnotations(Formatter.Annotation);
    }

    public static SyntaxNode ReplaceWithPartialAncestors(
        SyntaxNode root,
        TypeDeclarationSyntax innerDecl,
        TypeDeclarationSyntax updatedInner)
    {
        var nodes = innerDecl.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().ToList();
        return root.ReplaceNodes(
            nodes,
            (original, rewritten) => ReferenceEquals(original, innerDecl)
                ? updatedInner
                : EnsureModifiers(rewritten, makePartial: true));
    }

    public static SyntaxNode EnsureUsing(SyntaxNode root, string namespaceName)
    {
        if (root is not CompilationUnitSyntax compilationUnit)
        {
            return root;
        }

        if (compilationUnit.DescendantNodes()
            .OfType<UsingDirectiveSyntax>()
            .Any(u => u.Alias is null &&
                      u.StaticKeyword.IsKind(SyntaxKind.None) &&
                      string.Equals(u.Name?.ToString(), namespaceName, StringComparison.Ordinal)))
        {
            return root;
        }

        var usingDirective = SyntaxFactory.UsingDirective(SyntaxFactory.ParseName(namespaceName))
            .WithAdditionalAnnotations(Formatter.Annotation);

        return compilationUnit.AddUsings(usingDirective);
    }

    public static SyntaxNode RemoveAttribute(SyntaxNode root, AttributeSyntax attribute)
    {
        if (attribute.Parent is not AttributeListSyntax attrList)
        {
            return root;
        }

        if (attrList.Attributes.Count == 1)
        {
            return root.RemoveNode(attrList, SyntaxRemoveOptions.KeepLeadingTrivia) ?? root;
        }

        var updatedList = attrList.WithAttributes(attrList.Attributes.Remove(attribute));
        return root.ReplaceNode(attrList, updatedList);
    }

    public static string? GetGenericAttributeTypeArgument(
        ClassDeclarationSyntax classDecl,
        string attributeSimpleName)
    {
        foreach (var list in classDecl.AttributeLists)
        {
            foreach (var attr in list.Attributes)
            {
                if (attr.Name is GenericNameSyntax g &&
                    MatchesAttributeName(g.Identifier.ValueText, attributeSimpleName) &&
                    g.TypeArgumentList.Arguments.Count == 1)
                {
                    return g.TypeArgumentList.Arguments[0].ToString();
                }

                if (attr.Name is QualifiedNameSyntax { Right: GenericNameSyntax qg } &&
                    MatchesAttributeName(qg.Identifier.ValueText, attributeSimpleName) &&
                    qg.TypeArgumentList.Arguments.Count == 1)
                {
                    return qg.TypeArgumentList.Arguments[0].ToString();
                }
            }
        }

        return null;
    }

    private static bool MatchesAttributeName(string actual, string expectedSimple) =>
        string.Equals(actual, expectedSimple, StringComparison.Ordinal) ||
        string.Equals(actual, expectedSimple + "Attribute", StringComparison.Ordinal);

    private static string StripGenericArgs(string typeName)
    {
        var idx = typeName.IndexOf('<');
        return idx >= 0 ? typeName.Substring(0, idx).Trim() : typeName.Trim();
    }

    private static string StripQualifierSegments(string typeText)
    {
        if (typeText.StartsWith("global::", StringComparison.Ordinal))
        {
            typeText = typeText.Substring("global::".Length);
        }

        var ltIdx = typeText.IndexOf('<');
        if (ltIdx < 0)
        {
            var lastDot = typeText.LastIndexOf('.');
            return lastDot >= 0 ? typeText.Substring(lastDot + 1) : typeText;
        }

        var gtIdx = typeText.LastIndexOf('>');
        if (gtIdx <= ltIdx)
        {
            return typeText;
        }

        var outerName = StripQualifierSegments(typeText.Substring(0, ltIdx));
        var argsText = typeText.Substring(ltIdx + 1, gtIdx - ltIdx - 1);
        var args = SplitTopLevelGenericArgs(argsText).Select(a => StripQualifierSegments(a.Trim()));
        return $"{outerName}<{string.Join(",", args)}>";
    }

    private static List<string> SplitTopLevelGenericArgs(string argsText)
    {
        var result = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < argsText.Length; i++)
        {
            var ch = argsText[i];
            if (ch == '<')
            {
                depth++;
            }
            else if (ch == '>')
            {
                if (depth > 0)
                {
                    depth--;
                }
            }
            else if (ch == ',' && depth == 0)
            {
                result.Add(argsText.Substring(start, i - start));
                start = i + 1;
            }
        }

        result.Add(argsText.Substring(start));
        return result;
    }
}
