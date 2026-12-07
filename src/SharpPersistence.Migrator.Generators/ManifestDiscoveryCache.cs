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

    private sealed class ReferencedSetCacheEntry
    {
        public required string? AssemblyName { get; init; }
        public required int RefHashCode { get; init; }
        public required WeakReference<IAssemblySymbol>[] Refs { get; init; }
        public required bool IncludeManifests { get; init; }
        public required bool IncludeAggregators { get; init; }
        public required EquatableArray<EquatableArray<LocalDiscoveredEntity>> ManifestEntries { get; init; }
        public required EquatableArray<EquatableArray<string>> AggregatorRegistries { get; init; }
    }

    private static readonly ConditionalWeakTable<IAssemblySymbol, AssemblyManifestSnapshot> Cache = new();
    private static readonly ReferencedSetCacheEntry?[] SetCache = new ReferencedSetCacheEntry?[256];
    private static int _nextSlot;

    public static (
        EquatableArray<EquatableArray<LocalDiscoveredEntity>> ManifestEntries,
        EquatableArray<EquatableArray<string>> AggregatorRegistries)
        GetReferencedDiscovery(
            Compilation compilation,
            bool includeManifests,
            bool includeAggregators,
            CancellationToken cancellationToken)
    {
        if (!includeManifests && !includeAggregators)
        {
            return (
                EquatableArray<EquatableArray<LocalDiscoveredEntity>>.Empty,
                EquatableArray<EquatableArray<string>>.Empty);
        }

        var refAsms = compilation.SourceModule.ReferencedAssemblySymbols;
        var refHashCode = ComputeReferenceHashCode(refAsms);
        var assemblyName = compilation.Assembly.Name;

        for (var i = 0; i < SetCache.Length; i++)
        {
            var entry = Volatile.Read(ref SetCache[i]);
            if (entry is not null &&
                entry.RefHashCode == refHashCode &&
                entry.Refs.Length == refAsms.Length &&
                (!includeManifests || entry.IncludeManifests) &&
                (!includeAggregators || entry.IncludeAggregators) &&
                string.Equals(entry.AssemblyName, assemblyName, StringComparison.Ordinal) &&
                RefsMatch(entry.Refs, refAsms))
            {
                return (
                    includeManifests ? entry.ManifestEntries : EquatableArray<EquatableArray<LocalDiscoveredEntity>>.Empty,
                    includeAggregators ? entry.AggregatorRegistries : EquatableArray<EquatableArray<string>>.Empty);
            }
        }

        var manifestEntryAttr = includeManifests
            ? compilation.GetTypeByMetadataName(GeneratorConstants.EntityIndexAttributeMetadataName)
            : null;
        var aggEntryAttr = includeAggregators
            ? compilation.GetTypeByMetadataName(GeneratorConstants.EntityRegistryIndexAttributeMetadataName)
            : null;

        var manifestEntries = EquatableArray<EquatableArray<LocalDiscoveredEntity>>.Empty;
        var aggRegistries = EquatableArray<EquatableArray<string>>.Empty;

        if (manifestEntryAttr is not null || aggEntryAttr is not null)
        {
            var defaultEntityAttr = includeManifests
                ? compilation.GetTypeByMetadataName(GeneratorConstants.DefaultEntityAttributeMetadataName)
                : null;
            var genericEntityAttr = includeManifests
                ? compilation.GetTypeByMetadataName(GeneratorConstants.GenericEntityAttributeMetadataName)
                : null;

            var manifestBuilder = manifestEntryAttr is not null
                ? ImmutableArray.CreateBuilder<EquatableArray<LocalDiscoveredEntity>>()
                : null;
            var aggBuilder = aggEntryAttr is not null
                ? ImmutableArray.CreateBuilder<EquatableArray<string>>()
                : null;

            foreach (var refAsm in refAsms)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (GeneratorConstants.IsFrameworkAssemblyName(refAsm.Name))
                {
                    continue;
                }

                if (manifestBuilder is not null && manifestEntryAttr is not null)
                {
                    var cachedEntries = GetEntityEntries(
                        refAsm,
                        manifestEntryAttr,
                        defaultEntityAttr,
                        genericEntityAttr);
                    if (cachedEntries.Length > 0)
                    {
                        manifestBuilder.Add(cachedEntries);
                    }
                }

                if (aggBuilder is not null && aggEntryAttr is not null)
                {
                    var cachedRegs = GetAggregatorRegistries(refAsm, aggEntryAttr);
                    if (cachedRegs.Length > 0)
                    {
                        aggBuilder.Add(cachedRegs);
                    }
                }
            }

            if (manifestBuilder is not null)
            {
                manifestEntries = new EquatableArray<EquatableArray<LocalDiscoveredEntity>>(manifestBuilder.ToImmutable());
            }

            if (aggBuilder is not null)
            {
                aggRegistries = new EquatableArray<EquatableArray<string>>(aggBuilder.ToImmutable());
            }
        }

        var weakRefs = new WeakReference<IAssemblySymbol>[refAsms.Length];
        for (var i = 0; i < refAsms.Length; i++)
        {
            weakRefs[i] = new WeakReference<IAssemblySymbol>(refAsms[i]);
        }

        var newEntry = new ReferencedSetCacheEntry
        {
            AssemblyName = assemblyName,
            RefHashCode = refHashCode,
            Refs = weakRefs,
            IncludeManifests = includeManifests,
            IncludeAggregators = includeAggregators,
            ManifestEntries = manifestEntries,
            AggregatorRegistries = aggRegistries
        };
        var slot = (int)((uint)Interlocked.Increment(ref _nextSlot) % (uint)SetCache.Length);
        Volatile.Write(ref SetCache[slot], newEntry);

        return (manifestEntries, aggRegistries);
    }

    private static int ComputeReferenceHashCode(ImmutableArray<IAssemblySymbol> refAsms)
    {
        var hash = 17;
        unchecked
        {
            for (var i = 0; i < refAsms.Length; i++)
            {
                hash = (hash * 31) + RuntimeHelpers.GetHashCode(refAsms[i]);
            }
        }
        return hash;
    }

    private static bool RefsMatch(WeakReference<IAssemblySymbol>[] cached, ImmutableArray<IAssemblySymbol> current)
    {
        for (var i = 0; i < cached.Length; i++)
        {
            if (!cached[i].TryGetTarget(out var target) || !ReferenceEquals(target, current[i]))
            {
                return false;
            }
        }
        return true;
    }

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