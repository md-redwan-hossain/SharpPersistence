using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpPersistence.Abstractions.Generators.Constants;
using SharpPersistence.Migrator.Generators;

namespace SharpPersistence.Abstractions.Generators;

internal static class JsonPayloadValidation
{
    public static bool IsValidPayloadType(ITypeSymbol symbol)
    {
        if (symbol is IArrayTypeSymbol array)
        {
            return IsValidPayloadType(array.ElementType);
        }

        if (symbol is INamedTypeSymbol named)
        {
            return IsValidPayloadType(named);
        }

        return false;
    }

    public static bool IsValidPayloadType(INamedTypeSymbol symbol)
    {
        if (symbol.TypeKind is not (TypeKind.Class or TypeKind.Struct))
        {
            return false;
        }

        if (symbol.IsAbstract || symbol.IsStatic || symbol.IsUnboundGenericType || symbol.IsRefLikeType)
        {
            return false;
        }

        if (ContainsTypeParameter(symbol))
        {
            return false;
        }

        return SharedRoslynHelpers.IsPubliclyAccessible(symbol);
    }

    public static string FormatTypeForTypeof(ITypeSymbol symbol)
    {
        if (symbol is IArrayTypeSymbol)
        {
            var suffixes = new System.Text.StringBuilder();
            ITypeSymbol current = symbol;
            while (current is IArrayTypeSymbol array)
            {
                suffixes.Append('[');
                if (array.Rank > 1)
                {
                    suffixes.Append(',', array.Rank - 1);
                }
                suffixes.Append(']');
                current = array.ElementType;
            }

            return $"{FormatTypeForTypeof(current)}{suffixes}";
        }

        if (symbol is INamedTypeSymbol named)
        {
            if (named.IsTupleType && named.TupleUnderlyingType is { } underlying)
            {
                named = underlying;
            }

            if (ContainsTupleType(named))
            {
                return FormatNamedTypeWithoutTuples(named);
            }

            return named.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        }

        return symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
    }

    private static bool ContainsTupleType(ITypeSymbol type)
    {
        if (type is IArrayTypeSymbol arr)
        {
            return ContainsTupleType(arr.ElementType);
        }

        if (type is INamedTypeSymbol named)
        {
            if (named.IsTupleType)
            {
                return true;
            }

            for (var current = named; current is not null; current = current.ContainingType)
            {
                if (current.IsGenericType)
                {
                    foreach (var arg in current.TypeArguments)
                    {
                        if (ContainsTupleType(arg))
                        {
                            return true;
                        }
                    }
                }
            }
        }

        return false;
    }

    private static string FormatNamedTypeWithoutTuples(INamedTypeSymbol named)
    {
        if (named.IsTupleType && named.TupleUnderlyingType is { } underlying)
        {
            named = underlying;
        }

        string prefix;
        if (named.ContainingType is { } containing)
        {
            prefix = FormatNamedTypeWithoutTuples(containing) + ".";
        }
        else if (named.ContainingNamespace is { IsGlobalNamespace: false } ns)
        {
            prefix = ns.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + ".";
        }
        else
        {
            prefix = "global::";
        }

        var escapedName = EscapeIdentifier(named.Name);
        if (!named.IsGenericType || named.TypeArguments.Length == 0)
        {
            return prefix + escapedName;
        }

        var args = new string[named.TypeArguments.Length];
        for (var i = 0; i < named.TypeArguments.Length; i++)
        {
            args[i] = FormatTypeForTypeof(named.TypeArguments[i]);
        }

        return $"{prefix}{escapedName}<{string.Join(", ", args)}>";
    }

    public static string EscapeIdentifier(string identifier) =>
        string.IsNullOrEmpty(identifier) || identifier[0] == '@'
            ? identifier
            : SyntaxFacts.GetKeywordKind(identifier) != SyntaxKind.None ||
              SyntaxFacts.GetContextualKeywordKind(identifier) != SyntaxKind.None
                ? "@" + identifier
                : identifier;

    public static string? FormatNamespace(INamespaceSymbol? ns)
    {
        if (ns is null || ns.IsGlobalNamespace)
        {
            return null;
        }

        var parts = new Stack<string>();
        for (var current = ns; current is not null && !current.IsGlobalNamespace; current = current.ContainingNamespace)
        {
            parts.Push(EscapeIdentifier(current.Name));
        }

        return string.Join(".", parts);
    }

    private static bool ContainsTypeParameter(ITypeSymbol type)
    {
        if (type is ITypeParameterSymbol)
        {
            return true;
        }

        if (type is INamedTypeSymbol named)
        {
            for (var current = named; current is not null; current = current.ContainingType)
            {
                if (current.IsGenericType)
                {
                    foreach (var arg in current.TypeArguments)
                    {
                        if (ContainsTypeParameter(arg))
                        {
                            return true;
                        }
                    }
                }
            }
        }
        else if (type is IArrayTypeSymbol array)
        {
            return ContainsTypeParameter(array.ElementType);
        }

        return false;
    }

    public static bool IsValidBinderClass(INamedTypeSymbol symbol, TypeDeclarationSyntax syntax)
    {
        if (!symbol.IsStatic ||
            symbol.IsRecord ||
            symbol.IsGenericType ||
            SharedRoslynHelpers.HasGenericTypeInHierarchy(symbol) ||
            SharedRoslynHelpers.HasFileLocalModifier(symbol))
        {
            return false;
        }

        for (SyntaxNode? node = syntax; node is TypeDeclarationSyntax typeDecl; node = node.Parent)
        {
            if (!typeDecl.Modifiers.Any(SyntaxKind.PartialKeyword))
            {
                return false;
            }
        }

        return true;
    }

    public static bool HasValidBindMethod(INamedTypeSymbol binderSymbol, ITypeSymbol? contextType)
    {
        foreach (var member in binderSymbol.GetMembers(JsonPayloadKnownNames.BindMethodName))
        {
            if (member is not IMethodSymbol method)
            {
                continue;
            }

            if (!method.IsStatic || !method.ReturnsVoid || method.TypeParameters.Length != 1)
            {
                continue;
            }

            var tp = method.TypeParameters[0];
            if (tp.HasReferenceTypeConstraint ||
                tp.HasValueTypeConstraint ||
                tp.HasNotNullConstraint ||
                tp.HasConstructorConstraint ||
                tp.ConstraintTypes.Length > 0)
            {
                continue;
            }

            if (contextType is null)
            {
                if (method.Parameters.Length == 0)
                {
                    return true;
                }
            }
            else if (method.Parameters.Length == 1 &&
                     method.Parameters[0].RefKind == RefKind.None &&
                     SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, contextType) &&
                     !(contextType.NullableAnnotation == NullableAnnotation.Annotated &&
                       method.Parameters[0].NullableAnnotation == NullableAnnotation.NotAnnotated))
            {
                return true;
            }
        }

        return false;
    }
}
