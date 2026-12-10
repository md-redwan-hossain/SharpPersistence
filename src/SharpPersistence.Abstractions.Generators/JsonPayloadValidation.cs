using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpPersistence.Abstractions.Generators.Constants;
using SharpPersistence.Migrator.Generators;

namespace SharpPersistence.Abstractions.Generators;

internal static class JsonPayloadValidation
{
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

    public static bool IsValidBinderClass(INamedTypeSymbol symbol, ClassDeclarationSyntax syntax)
    {
        if (!symbol.IsStatic ||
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
                     SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, contextType))
            {
                return true;
            }
        }

        return false;
    }
}
