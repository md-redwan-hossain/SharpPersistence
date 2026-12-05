using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;

namespace SharpPersistence.Migrator.Generators;

/// <summary>
/// Caches decoded cross-assembly <c>EntityIndex_*</c> and <c>EntityRegistryIndex_*</c>
/// manifest attributes per <see cref="IAssemblySymbol"/> so unchanged referenced assemblies
/// are O(1) cache hits on every IDE keystroke in large solutions.
/// </summary>
internal static class ManifestDiscoveryCache
{
    private sealed class AssemblyManifestSnapshot
    {
        public ImmutableArray<LocalDiscoveredEntity> EntityEntries;
        public int HasEntityEntries;
        public ImmutableArray<string> AggregatorRegistries;
        public int HasAggregatorRegistries;
    }

    private static readonly ConditionalWeakTable<IAssemblySymbol, AssemblyManifestSnapshot> Cache = new();

    public static EquatableArray<LocalDiscoveredEntity> GetEntityEntries(
        IAssemblySymbol refAsm,
        INamedTypeSymbol manifestEntryAttr,
        INamedTypeSymbol? defaultEntityAttr,
        INamedTypeSymbol? genericEntityAttr)
    {
        _ = manifestEntryAttr;
        _ = defaultEntityAttr;
        _ = genericEntityAttr;

        var snapshot = Cache.GetOrCreateValue(refAsm);
        if (Volatile.Read(ref snapshot.HasEntityEntries) == 1)
        {
            return new EquatableArray<LocalDiscoveredEntity>(snapshot.EntityEntries);
        }

        var computed = ReadEntityEntries(refAsm);
        snapshot.EntityEntries = computed;
        Volatile.Write(ref snapshot.HasEntityEntries, 1);
        return new EquatableArray<LocalDiscoveredEntity>(computed);
    }

    public static EquatableArray<string> GetAggregatorRegistries(
        IAssemblySymbol refAsm,
        INamedTypeSymbol aggEntryAttr)
    {
        _ = aggEntryAttr;

        var snapshot = Cache.GetOrCreateValue(refAsm);
        if (Volatile.Read(ref snapshot.HasAggregatorRegistries) == 1)
        {
            return new EquatableArray<string>(snapshot.AggregatorRegistries);
        }

        var computed = ReadAggregatorRegistries(refAsm);
        snapshot.AggregatorRegistries = computed;
        Volatile.Write(ref snapshot.HasAggregatorRegistries, 1);
        return new EquatableArray<string>(computed);
    }

    private static bool IsAttributeMetadataName(INamedTypeSymbol? attrClass, string expectedName, string expectedNamespace) =>
        attrClass is not null &&
        string.Equals(attrClass.Name, expectedName, StringComparison.Ordinal) &&
        string.Equals(attrClass.ContainingNamespace?.ToDisplayString(), expectedNamespace, StringComparison.Ordinal);

    private static ImmutableArray<LocalDiscoveredEntity> ReadEntityEntries(IAssemblySymbol refAsm)
    {
        var manifestMetadataName =
            $"{GeneratorConstants.GeneratedNamespace}.{GeneratorConstants.EntityIndexPrefix}{GeneratorConstants.SanitizeAssemblyName(refAsm.Name)}";
        var manifestType = refAsm.GetTypeByMetadataName(manifestMetadataName);
        if (manifestType is null)
        {
            return ImmutableArray<LocalDiscoveredEntity>.Empty;
        }

        var builder = ImmutableArray.CreateBuilder<LocalDiscoveredEntity>();
        foreach (var entryAttr in manifestType.GetAttributes())
        {
            if (!IsAttributeMetadataName(entryAttr.AttributeClass, "EntityIndexAttribute", "SharpPersistence.Abstractions.Attributes") ||
                entryAttr.ConstructorArguments.Length < 2 ||
                entryAttr.ConstructorArguments[0].Value is not INamedTypeSymbol groupSym)
            {
                continue;
            }

            var entityArgs = entryAttr.ConstructorArguments[1];
            if (entityArgs.Kind != TypedConstantKind.Array)
            {
                continue;
            }

            var groupFullName = groupSym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            foreach (var tc in entityArgs.Values)
            {
                if (tc.Value is INamedTypeSymbol entitySym)
                {
                    builder.Add(new LocalDiscoveredEntity
                    {
                        GroupFullName = groupFullName,
                        FullTypeName = entitySym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                        SimpleName = entitySym.Name,
                        MarkedReadOnly = RoslynSymbolHelper.IsMarkedReadOnly(entitySym, groupSym)
                    });
                }
            }
        }

        return builder.ToImmutable();
    }

    private static ImmutableArray<string> ReadAggregatorRegistries(IAssemblySymbol refAsm)
    {
        var aggMetadataName =
            $"{GeneratorConstants.GeneratedNamespace}.{GeneratorConstants.EntityRegistryIndexPrefix}{GeneratorConstants.SanitizeAssemblyName(refAsm.Name)}";
        var aggType = refAsm.GetTypeByMetadataName(aggMetadataName);
        if (aggType is null)
        {
            return ImmutableArray<string>.Empty;
        }

        var builder = ImmutableArray.CreateBuilder<string>();
        foreach (var entryAttr in aggType.GetAttributes())
        {
            if (!IsAttributeMetadataName(entryAttr.AttributeClass, "EntityRegistryIndexAttribute", "SharpPersistence.Migrator.Attributes") ||
                entryAttr.ConstructorArguments.Length < 1)
            {
                continue;
            }

            var regArgs = entryAttr.ConstructorArguments[0];
            if (regArgs.Kind != TypedConstantKind.Array)
            {
                continue;
            }

            foreach (var tc in regArgs.Values)
            {
                if (tc.Value is INamedTypeSymbol regSym)
                {
                    builder.Add(regSym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
                }
            }
        }

        return builder.ToImmutable();
    }
}