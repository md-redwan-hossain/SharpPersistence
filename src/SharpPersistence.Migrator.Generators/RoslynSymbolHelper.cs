using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpPersistence.Migrator.Constants;

namespace SharpPersistence.Migrator.Generators;

internal static class RoslynSymbolHelper
{
    public static bool InheritsFrom(INamedTypeSymbol type, INamedTypeSymbol targetBase)
    {
        var current = type.BaseType;
        while (current is not null)
        {
            if (SymbolEqualityComparer.Default.Equals(current, targetBase))
            {
                return true;
            }

            current = current.BaseType;
        }

        return false;
    }

    public static bool InheritsGenericDefinition(INamedTypeSymbol? type, INamedTypeSymbol genericDef)
    {
        var current = type;
        while (current is not null)
        {
            if (current.IsGenericType && SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, genericDef))
            {
                return true;
            }

            current = current.BaseType;
        }

        return false;
    }

    public static bool IsMarkedReadOnly(
        INamedTypeSymbol entitySym,
        INamedTypeSymbol? defaultEntityAttr,
        INamedTypeSymbol? genericEntityAttr)
    {
        if (defaultEntityAttr is null && genericEntityAttr is null)
        {
            return false;
        }

        foreach (var attr in entitySym.GetAttributes())
        {
            var attrClass = attr.AttributeClass;
            if (attrClass is null)
            {
                continue;
            }

            var isEntityAttr =
                (defaultEntityAttr is not null && SymbolEqualityComparer.Default.Equals(attrClass, defaultEntityAttr)) ||
                (genericEntityAttr is not null && attrClass.IsGenericType &&
                 SymbolEqualityComparer.Default.Equals(attrClass.OriginalDefinition, genericEntityAttr));

            if (isEntityAttr && GetNamedBool(attr, KnownNames.AttributeProperties.ReadOnly, out _))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsMarkedReadOnly(
        INamedTypeSymbol entitySym,
        INamedTypeSymbol groupSym)
    {
        var isDefaultGroup = groupSym.Name is "EntityAttribute" or "DefaultEntityGroup" &&
                             string.Equals(
                                 groupSym.ContainingNamespace?.ToDisplayString(),
                                 "SharpPersistence.Abstractions.Attributes",
                                 StringComparison.Ordinal);

        foreach (var attr in entitySym.GetAttributes())
        {
            var attrClass = attr.AttributeClass;
            if (attrClass is null ||
                !string.Equals(attrClass.Name, "EntityAttribute", StringComparison.Ordinal) ||
                !string.Equals(attrClass.ContainingNamespace?.ToDisplayString(), "SharpPersistence.Abstractions.Attributes", StringComparison.Ordinal))
            {
                continue;
            }

            var matchesGroup = isDefaultGroup
                ? !attrClass.IsGenericType
                : attrClass.IsGenericType &&
                  attrClass.TypeArguments.Length == 1 &&
                  SymbolEqualityComparer.Default.Equals(attrClass.TypeArguments[0], groupSym);

            if (matchesGroup && GetNamedBool(attr, KnownNames.AttributeProperties.ReadOnly, out _))
            {
                return true;
            }
        }

        return false;
    }

    public static bool GetNamedBool(AttributeData attr, string name, out bool isExplicitlySet)
    {
        foreach (var kv in attr.NamedArguments)
        {
            if (string.Equals(kv.Key, name, StringComparison.Ordinal))
            {
                isExplicitlySet = true;
                return kv.Value.Value is true;
            }
        }

        isExplicitlySet = false;
        return false;
    }

    public static bool IsDeclaredPartial(INamedTypeSymbol symbol)
    {
        foreach (var syntaxRef in symbol.DeclaringSyntaxReferences)
        {
            if (syntaxRef.GetSyntax() is TypeDeclarationSyntax tds &&
                tds.Modifiers.Any(static m => m.IsKind(SyntaxKind.PartialKeyword)))
            {
                return true;
            }
        }

        return false;
    }

    public static bool AreAllDeclarationsPartial(INamedTypeSymbol symbol)
    {
        for (var current = symbol; current is not null; current = current.ContainingType)
        {
            if (!IsDeclaredPartial(current))
            {
                return false;
            }
        }

        return true;
    }

    public static ImmutableArray<string> FormatContainingTypeDeclarations(INamedTypeSymbol symbol)
    {
        var stack = new Stack<string>();
        var current = symbol.ContainingType;
        while (current is not null)
        {
            var kind = current.IsRecord
                ? (current.TypeKind == TypeKind.Struct ? "partial record struct" : "partial record")
                : current.TypeKind switch
                {
                    TypeKind.Struct => "partial struct",
                    TypeKind.Interface => "partial interface",
                    _ => "partial class"
                };
            var typeParams = current.TypeParameters.Length > 0
                ? $"<{string.Join(", ", current.TypeParameters.Select(tp => GeneratorConstants.EscapeIdentifier(tp.Name)))}>"
                : string.Empty;
            stack.Push($"{kind} {GeneratorConstants.EscapeIdentifier(current.Name)}{typeParams}");
            current = current.ContainingType;
        }

        return [.. stack];
    }
}
