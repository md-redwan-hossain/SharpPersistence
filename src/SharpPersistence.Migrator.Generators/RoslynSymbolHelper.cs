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

        var hasEntityAttr = false;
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

            if (isEntityAttr)
            {
                hasEntityAttr = true;
                if (!GetNamedBool(attr, KnownNames.AttributeProperties.ReadOnly, out _))
                {
                    return false;
                }
            }
        }

        return hasEntityAttr;
    }

    public static bool NamespaceEquals(INamespaceSymbol? ns, string expectedNamespace)
    {
        if (ns is null || ns.IsGlobalNamespace)
        {
            return expectedNamespace.Length == 0;
        }

        var end = expectedNamespace.Length;
        while (ns is not null && !ns.IsGlobalNamespace)
        {
            var seg = ns.Name;
            var segLen = seg.Length;
            var start = end - segLen;
            if (start < 0 || string.CompareOrdinal(expectedNamespace, start, seg, 0, segLen) != 0)
            {
                return false;
            }

            end = start;
            ns = ns.ContainingNamespace;
            if (ns is not null && !ns.IsGlobalNamespace)
            {
                if (end == 0 || expectedNamespace[end - 1] != '.')
                {
                    return false;
                }

                end--;
            }
        }

        return end == 0;
    }

    public static bool IsMarkedReadOnly(
        INamedTypeSymbol entitySym,
        INamedTypeSymbol groupSym)
    {
        var isDefaultGroup = groupSym.Name is "EntityAttribute" or "DefaultEntityGroup" &&
                             NamespaceEquals(groupSym.ContainingNamespace, "SharpPersistence.Abstractions.Attributes");

        foreach (var attr in entitySym.GetAttributes())
        {
            var attrClass = attr.AttributeClass;
            if (attrClass is null ||
                !string.Equals(attrClass.Name, "EntityAttribute", StringComparison.Ordinal) ||
                !NamespaceEquals(attrClass.ContainingNamespace, "SharpPersistence.Abstractions.Attributes"))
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

    public static (HashSet<string> CyclicStubs, List<List<string>> Cycles) FindCyclicReplacementStubs(
        Dictionary<string, string> stubToOwner)
    {
        var cyclicStubs = new HashSet<string>(StringComparer.Ordinal);
        var cycles = new List<List<string>>();
        if (stubToOwner.Count == 0)
        {
            return (cyclicStubs, cycles);
        }

        // 0 = unvisited, 1 = visiting, 2 = visited
        var state = new Dictionary<string, byte>(stubToOwner.Count, StringComparer.Ordinal);
        var path = new List<string>();
        var orderedKeys = stubToOwner.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToList();

        foreach (var start in orderedKeys)
        {
            if (state.ContainsKey(start))
            {
                continue;
            }

            path.Clear();
            var curr = start;
            while (true)
            {
                state[curr] = 1;
                path.Add(curr);

                if (!stubToOwner.TryGetValue(curr, out var next))
                {
                    break;
                }

                if (state.TryGetValue(next, out var nextState))
                {
                    if (nextState == 1)
                    {
                        var cycleStart = path.IndexOf(next);
                        if (cycleStart >= 0)
                        {
                            var cycle = new List<string>(path.Count - cycleStart);
                            for (var i = cycleStart; i < path.Count; i++)
                            {
                                cycle.Add(path[i]);
                                cyclicStubs.Add(path[i]);
                            }

                            cycles.Add(cycle);
                        }
                    }

                    break;
                }

                curr = next;
            }

            for (var i = 0; i < path.Count; i++)
            {
                state[path[i]] = 2;
            }
        }

        return (cyclicStubs, cycles);
    }
}
