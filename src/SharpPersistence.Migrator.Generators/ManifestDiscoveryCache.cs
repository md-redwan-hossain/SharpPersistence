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
        // Non-nullable ImmutableArray<T> wraps a single T[] reference, making
        // ImmutableInterlocked.InterlockedInitialize atomic and free of torn-struct reads.
        public ImmutableArray<LocalDiscoveredEntity> EntityEntries;
        public ImmutableArray<string> AggregatorRegistries;
    }

    private static readonly ConditionalWeakTable<IAssemblySymbol, AssemblyManifestSnapshot> Cache = new();

    public static EquatableArray<LocalDiscoveredEntity> GetEntityEntries(
        IAssemblySymbol refAsm,
        INamedTypeSymbol manifestEntryAttr,
        INamedTypeSymbol? defaultEntityAttr,
        INamedTypeSymbol? genericEntityAttr)
    {
        var snapshot = Cache.GetOrCreateValue(refAsm);
        var existing = snapshot.EntityEntries;
        if (!existing.IsDefault)
        {
            return new EquatableArray<LocalDiscoveredEntity>(existing);
        }

        var computed = ReadEntityEntries(refAsm, manifestEntryAttr, defaultEntityAttr, genericEntityAttr);
        var published = ImmutableInterlocked.InterlockedInitialize(ref snapshot.EntityEntries, computed)
            ? computed
            : snapshot.EntityEntries;
        return new EquatableArray<LocalDiscoveredEntity>(published);
    }

    public static EquatableArray<string> GetAggregatorRegistries(
        IAssemblySymbol refAsm,
        INamedTypeSymbol aggEntryAttr)
    {
        var snapshot = Cache.GetOrCreateValue(refAsm);
        var existing = snapshot.AggregatorRegistries;
        if (!existing.IsDefault)
        {
            return new EquatableArray<string>(existing);
        }

        var computed = ReadAggregatorRegistries(refAsm, aggEntryAttr);
        var published = ImmutableInterlocked.InterlockedInitialize(ref snapshot.AggregatorRegistries, computed)
            ? computed
            : snapshot.AggregatorRegistries;
        return new EquatableArray<string>(published);
    }

    private static ImmutableArray<LocalDiscoveredEntity> ReadEntityEntries(
        IAssemblySymbol refAsm,
        INamedTypeSymbol manifestEntryAttr,
        INamedTypeSymbol? defaultEntityAttr,
        INamedTypeSymbol? genericEntityAttr)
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
            if (!SymbolEqualityComparer.Default.Equals(entryAttr.AttributeClass, manifestEntryAttr) ||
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
                        MarkedReadOnly = RoslynSymbolHelper.IsMarkedReadOnly(entitySym, defaultEntityAttr, genericEntityAttr)
                    });
                }
            }
        }

        return builder.ToImmutable();
    }

    private static ImmutableArray<string> ReadAggregatorRegistries(
        IAssemblySymbol refAsm,
        INamedTypeSymbol aggEntryAttr)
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
            if (!SymbolEqualityComparer.Default.Equals(entryAttr.AttributeClass, aggEntryAttr) ||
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