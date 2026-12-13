using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;

namespace SharpPersistence.Migrator.Generators;

/// <summary>
/// Caches decoded cross-assembly <c>EntityIndex_*</c> and <c>EntityRegistryIndex_*</c>
/// manifest attributes per <see cref="IAssemblySymbol"/> so unchanged referenced assemblies
/// are O(1) cache hits on every IDE keystroke in large solutions.
/// </summary>
internal readonly record struct RegistryReplacementEntry
{
    public required string RegistryFullTypeName { get; init; }
    public required string StubFullTypeName { get; init; }
    public required string StubSimpleName { get; init; }
    public required string OwnerFullTypeName { get; init; }
    public required string OwnerSimpleName { get; init; }
    public required bool OwnerMarkedReadOnly { get; init; }
    public required bool BothAccessibleFromRoot { get; init; }
}

internal static class ManifestDiscoveryCache
{
    private sealed class AssemblyManifestSnapshot
    {
        public ImmutableArray<LocalDiscoveredEntity> EntityEntries;
        public int HasEntityEntries;
        public ImmutableArray<string> AggregatorRegistries;
        public ImmutableArray<RegistryReplacementEntry> AggregatorReplacements;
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
        public required EquatableArray<EquatableArray<RegistryReplacementEntry>> AggregatorReplacements { get; init; }
    }

    private const int SetCacheSize = 1024;
    private const int SetCacheMask = SetCacheSize - 1;
    private const int ProbeWindow = 4;

    private static readonly ConditionalWeakTable<IAssemblySymbol, AssemblyManifestSnapshot> Cache = new();
    private static readonly ReferencedSetCacheEntry?[] SetCache = new ReferencedSetCacheEntry?[SetCacheSize];
    private static int _evictCounter;

    public static (
        EquatableArray<EquatableArray<LocalDiscoveredEntity>> ManifestEntries,
        EquatableArray<EquatableArray<string>> AggregatorRegistries)
        GetReferencedDiscovery(
            Compilation compilation,
            bool includeManifests,
            bool includeAggregators,
            CancellationToken cancellationToken)
    {
        var (manifests, regs, _) = GetReferencedDiscoveryWithReplacements(compilation, includeManifests, includeAggregators, cancellationToken);
        return (manifests, regs);
    }

    public static (
        EquatableArray<EquatableArray<LocalDiscoveredEntity>> ManifestEntries,
        EquatableArray<EquatableArray<string>> AggregatorRegistries,
        EquatableArray<EquatableArray<RegistryReplacementEntry>> AggregatorReplacements)
        GetReferencedDiscoveryWithReplacements(
            Compilation compilation,
            bool includeManifests,
            bool includeAggregators,
            CancellationToken cancellationToken)
    {
        if (!includeManifests && !includeAggregators)
        {
            return (
                EquatableArray<EquatableArray<LocalDiscoveredEntity>>.Empty,
                EquatableArray<EquatableArray<string>>.Empty,
                EquatableArray<EquatableArray<RegistryReplacementEntry>>.Empty);
        }

        var refAsms = compilation.SourceModule.ReferencedAssemblySymbols;
        var refHashCode = ComputeReferenceHashCode(refAsms);
        var assemblyName = compilation.Assembly.Name;

        var baseSlot = refHashCode & SetCacheMask;
        var matchSlot = -1;
        var emptySlot = -1;
        ReferencedSetCacheEntry? existingMatch = null;

        for (var probe = 0; probe < ProbeWindow; probe++)
        {
            var idx = (baseSlot + probe) & SetCacheMask;
            var entry = Volatile.Read(ref SetCache[idx]);
            if (entry is null)
            {
                if (emptySlot < 0)
                {
                    emptySlot = idx;
                }

                continue;
            }

            if (entry.RefHashCode == refHashCode &&
                entry.Refs.Length == refAsms.Length &&
                string.Equals(entry.AssemblyName, assemblyName, StringComparison.Ordinal) &&
                RefsMatch(entry.Refs, refAsms))
            {
                if ((!includeManifests || entry.IncludeManifests) &&
                    (!includeAggregators || entry.IncludeAggregators))
                {
                    return (
                        includeManifests ? entry.ManifestEntries : EquatableArray<EquatableArray<LocalDiscoveredEntity>>.Empty,
                        includeAggregators ? entry.AggregatorRegistries : EquatableArray<EquatableArray<string>>.Empty,
                        includeAggregators ? entry.AggregatorReplacements : EquatableArray<EquatableArray<RegistryReplacementEntry>>.Empty);
                }

                matchSlot = idx;
                existingMatch = entry;
                break;
            }
        }

        var needManifests = includeManifests && (existingMatch is null || !existingMatch.IncludeManifests);
        var needAggregators = includeAggregators && (existingMatch is null || !existingMatch.IncludeAggregators);

        var manifestEntryAttr = needManifests
            ? compilation.GetTypeByMetadataName(GeneratorConstants.EntityIndexAttributeMetadataName)
            : null;
        var aggEntryAttr = needAggregators
            ? compilation.GetTypeByMetadataName(GeneratorConstants.EntityRegistryIndexAttributeMetadataName)
            : null;

        var manifestEntries = existingMatch is { IncludeManifests: true }
            ? existingMatch.ManifestEntries
            : EquatableArray<EquatableArray<LocalDiscoveredEntity>>.Empty;
        var aggRegistries = existingMatch is { IncludeAggregators: true }
            ? existingMatch.AggregatorRegistries
            : EquatableArray<EquatableArray<string>>.Empty;
        var aggReplacements = existingMatch is { IncludeAggregators: true }
            ? existingMatch.AggregatorReplacements
            : EquatableArray<EquatableArray<RegistryReplacementEntry>>.Empty;

        if (manifestEntryAttr is not null || aggEntryAttr is not null)
        {
            var defaultEntityAttr = needManifests
                ? compilation.GetTypeByMetadataName(GeneratorConstants.DefaultEntityAttributeMetadataName)
                : null;
            var genericEntityAttr = needManifests
                ? compilation.GetTypeByMetadataName(GeneratorConstants.GenericEntityAttributeMetadataName)
                : null;

            var manifestBuilder = manifestEntryAttr is not null
                ? ImmutableArray.CreateBuilder<EquatableArray<LocalDiscoveredEntity>>()
                : null;
            var aggBuilder = aggEntryAttr is not null
                ? ImmutableArray.CreateBuilder<EquatableArray<string>>()
                : null;
            var repBuilder = aggEntryAttr is not null
                ? ImmutableArray.CreateBuilder<EquatableArray<RegistryReplacementEntry>>()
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
                        genericEntityAttr,
                        cancellationToken);
                    if (cachedEntries.Length > 0)
                    {
                        manifestBuilder.Add(cachedEntries);
                    }
                }

                if (aggBuilder is not null && repBuilder is not null && aggEntryAttr is not null)
                {
                    var (cachedRegs, cachedReps) = GetAggregatorRegistriesAndReplacements(refAsm, cancellationToken);
                    if (cachedRegs.Length > 0)
                    {
                        aggBuilder.Add(cachedRegs);
                    }

                    if (cachedReps.Length > 0)
                    {
                        repBuilder.Add(cachedReps);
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

            if (repBuilder is not null)
            {
                aggReplacements = new EquatableArray<EquatableArray<RegistryReplacementEntry>>(repBuilder.ToImmutable());
            }
        }

        WeakReference<IAssemblySymbol>[] weakRefs;
        if (existingMatch is not null)
        {
            weakRefs = existingMatch.Refs;
        }
        else
        {
            weakRefs = new WeakReference<IAssemblySymbol>[refAsms.Length];
            for (var i = 0; i < refAsms.Length; i++)
            {
                weakRefs[i] = new WeakReference<IAssemblySymbol>(refAsms[i]);
            }
        }

        var mergedManifests = includeManifests || (existingMatch?.IncludeManifests ?? false);
        var mergedAggregators = includeAggregators || (existingMatch?.IncludeAggregators ?? false);

        var newEntry = new ReferencedSetCacheEntry
        {
            AssemblyName = assemblyName,
            RefHashCode = refHashCode,
            Refs = weakRefs,
            IncludeManifests = mergedManifests,
            IncludeAggregators = mergedAggregators,
            ManifestEntries = manifestEntries,
            AggregatorRegistries = aggRegistries,
            AggregatorReplacements = aggReplacements
        };

        int slot;
        if (matchSlot >= 0)
        {
            slot = matchSlot;
        }
        else if (emptySlot >= 0)
        {
            slot = emptySlot;
        }
        else
        {
            slot = (baseSlot + (Interlocked.Increment(ref _evictCounter) & (ProbeWindow - 1))) & SetCacheMask;
        }

        // Atomically merge with any concurrent update to the same reference set in this slot.
        while (true)
        {
            var current = Volatile.Read(ref SetCache[slot]);
            var candidate = newEntry;
            if (current is not null &&
                current.RefHashCode == refHashCode &&
                current.Refs.Length == refAsms.Length &&
                string.Equals(current.AssemblyName, assemblyName, StringComparison.Ordinal) &&
                RefsMatch(current.Refs, refAsms))
            {
                var nextManifests = current.IncludeManifests || newEntry.IncludeManifests;
                var nextAggregators = current.IncludeAggregators || newEntry.IncludeAggregators;
                if (nextManifests != newEntry.IncludeManifests || nextAggregators != newEntry.IncludeAggregators)
                {
                    candidate = new ReferencedSetCacheEntry
                    {
                        AssemblyName = assemblyName,
                        RefHashCode = refHashCode,
                        Refs = current.Refs,
                        IncludeManifests = nextManifests,
                        IncludeAggregators = nextAggregators,
                        ManifestEntries = newEntry.IncludeManifests ? newEntry.ManifestEntries : current.ManifestEntries,
                        AggregatorRegistries = newEntry.IncludeAggregators ? newEntry.AggregatorRegistries : current.AggregatorRegistries,
                        AggregatorReplacements = newEntry.IncludeAggregators ? newEntry.AggregatorReplacements : current.AggregatorReplacements
                    };
                }
            }

            if (ReferenceEquals(Interlocked.CompareExchange(ref SetCache[slot], candidate, current), current))
            {
                break;
            }
        }

        return (
            includeManifests ? manifestEntries : EquatableArray<EquatableArray<LocalDiscoveredEntity>>.Empty,
            includeAggregators ? aggRegistries : EquatableArray<EquatableArray<string>>.Empty,
            includeAggregators ? aggReplacements : EquatableArray<EquatableArray<RegistryReplacementEntry>>.Empty);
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
        INamedTypeSymbol? genericEntityAttr,
        CancellationToken cancellationToken = default)
    {
        _ = manifestEntryAttr;
        _ = defaultEntityAttr;
        _ = genericEntityAttr;

        var snapshot = Cache.GetOrCreateValue(refAsm);
        if (Volatile.Read(ref snapshot.HasEntityEntries) == 1)
        {
            return new EquatableArray<LocalDiscoveredEntity>(snapshot.EntityEntries);
        }

        lock (snapshot)
        {
            if (Volatile.Read(ref snapshot.HasEntityEntries) == 1)
            {
                return new EquatableArray<LocalDiscoveredEntity>(snapshot.EntityEntries);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var computed = ReadEntityEntries(refAsm, cancellationToken);
            snapshot.EntityEntries = computed;
            Volatile.Write(ref snapshot.HasEntityEntries, 1);
            return new EquatableArray<LocalDiscoveredEntity>(computed);
        }
    }

    public static (EquatableArray<string> Registries, EquatableArray<RegistryReplacementEntry> Replacements) GetAggregatorRegistriesAndReplacements(
        IAssemblySymbol refAsm,
        CancellationToken cancellationToken = default)
    {
        var snapshot = Cache.GetOrCreateValue(refAsm);
        if (Volatile.Read(ref snapshot.HasAggregatorRegistries) == 1)
        {
            return (
                new EquatableArray<string>(snapshot.AggregatorRegistries),
                new EquatableArray<RegistryReplacementEntry>(snapshot.AggregatorReplacements));
        }

        lock (snapshot)
        {
            if (Volatile.Read(ref snapshot.HasAggregatorRegistries) == 1)
            {
                return (
                    new EquatableArray<string>(snapshot.AggregatorRegistries),
                    new EquatableArray<RegistryReplacementEntry>(snapshot.AggregatorReplacements));
            }

            cancellationToken.ThrowIfCancellationRequested();
            var (regs, reps) = ReadAggregatorRegistriesAndReplacements(refAsm, cancellationToken);
            snapshot.AggregatorRegistries = regs;
            snapshot.AggregatorReplacements = reps;
            Volatile.Write(ref snapshot.HasAggregatorRegistries, 1);
            return (
                new EquatableArray<string>(regs),
                new EquatableArray<RegistryReplacementEntry>(reps));
        }
    }

    private static bool IsAttributeMetadataName(INamedTypeSymbol? attrClass, string expectedName, string expectedNamespace) =>
        attrClass is not null &&
        string.Equals(attrClass.Name, expectedName, StringComparison.Ordinal) &&
        RoslynSymbolHelper.NamespaceEquals(attrClass.ContainingNamespace, expectedNamespace);

    private static ImmutableArray<LocalDiscoveredEntity> ReadEntityEntries(
        IAssemblySymbol refAsm,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var manifestType =
            refAsm.GetTypeByMetadataName(
                $"{GeneratorConstants.GeneratedNamespace}.{GeneratorConstants.EntityIndexPrefix}{SharedRoslynHelpers.SanitizeAssemblyNameWithHash(refAsm.Name)}")
            ?? refAsm.GetTypeByMetadataName(
                $"{GeneratorConstants.GeneratedNamespace}.{GeneratorConstants.EntityIndexPrefix}{GeneratorConstants.SanitizeAssemblyName(refAsm.Name)}");
        if (manifestType is null)
        {
            return ImmutableArray<LocalDiscoveredEntity>.Empty;
        }

        var builder = ImmutableArray.CreateBuilder<LocalDiscoveredEntity>();
        foreach (var entryAttr in manifestType.GetAttributes())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsAttributeMetadataName(entryAttr.AttributeClass, "EntityIndexAttribute", "SharpPersistence.Attributes") ||
                entryAttr.ConstructorArguments.Length < 2 ||
                entryAttr.ConstructorArguments[0].Value is not INamedTypeSymbol groupSym ||
                groupSym.TypeKind == TypeKind.Error)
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
                if (tc.Value is INamedTypeSymbol entitySym && entitySym.TypeKind != TypeKind.Error)
                {
                    builder.Add(new LocalDiscoveredEntity
                    {
                        GroupFullName = groupFullName,
                        FullTypeName = entitySym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                        SimpleName = entitySym.Name,
                        MarkedReadOnly = RoslynSymbolHelper.IsMarkedReadOnly(entitySym, groupSym),
                        IsPubliclyAccessible = SharedRoslynHelpers.IsPubliclyAccessible(entitySym)
                    });
                }
            }
        }

        return builder.ToImmutable();
    }

    private static (ImmutableArray<string> Registries, ImmutableArray<RegistryReplacementEntry> Replacements) ReadAggregatorRegistriesAndReplacements(
        IAssemblySymbol refAsm,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var aggType =
            refAsm.GetTypeByMetadataName(
                $"{GeneratorConstants.GeneratedNamespace}.{GeneratorConstants.EntityRegistryIndexPrefix}{SharedRoslynHelpers.SanitizeAssemblyNameWithHash(refAsm.Name)}")
            ?? refAsm.GetTypeByMetadataName(
                $"{GeneratorConstants.GeneratedNamespace}.{GeneratorConstants.EntityRegistryIndexPrefix}{GeneratorConstants.SanitizeAssemblyName(refAsm.Name)}");
        if (aggType is null)
        {
            return (ImmutableArray<string>.Empty, ImmutableArray<RegistryReplacementEntry>.Empty);
        }

        var builder = ImmutableArray.CreateBuilder<string>();
        var repBuilder = ImmutableArray.CreateBuilder<RegistryReplacementEntry>();
        foreach (var entryAttr in aggType.GetAttributes())
        {
            cancellationToken.ThrowIfCancellationRequested();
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
                if (tc.Value is INamedTypeSymbol regSym && regSym.TypeKind != TypeKind.Error)
                {
                    var regFullName = regSym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                    builder.Add(regFullName);
                    ExtractRegistryReplacements(regSym, regFullName, crossAssemblyOnly: true, repBuilder);
                }
            }
        }

        return (builder.ToImmutable(), repBuilder.ToImmutable());
    }

    internal static void ExtractRegistryReplacements(
        INamedTypeSymbol regSym,
        string regFullName,
        bool crossAssemblyOnly,
        ImmutableArray<RegistryReplacementEntry>.Builder repBuilder)
    {
        foreach (var attr in regSym.GetAttributes())
        {
            if (attr.AttributeClass is not { IsGenericType: true, TypeArguments.Length: 2 } ac ||
                !IsAttributeMetadataName(ac, "ReplaceEntityAttribute", "SharpPersistence.Migrator.Attributes") ||
                ac.TypeArguments[0] is not INamedTypeSymbol stubSym ||
                ac.TypeArguments[1] is not INamedTypeSymbol ownerSym ||
                stubSym.TypeKind == TypeKind.Error ||
                ownerSym.TypeKind == TypeKind.Error)
            {
                continue;
            }

            var bothAccessible = crossAssemblyOnly
                ? SharedRoslynHelpers.IsPubliclyAccessible(stubSym) && SharedRoslynHelpers.IsPubliclyAccessible(ownerSym)
                : SharedRoslynHelpers.IsAccessibleFromGeneratedSource(stubSym) && SharedRoslynHelpers.IsAccessibleFromGeneratedSource(ownerSym);

            var ownerReadOnly = RoslynSymbolHelper.AreAllEntityAttributesReadOnly(ownerSym);
            repBuilder.Add(new RegistryReplacementEntry
            {
                RegistryFullTypeName = regFullName,
                StubFullTypeName = stubSym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                StubSimpleName = stubSym.Name,
                OwnerFullTypeName = ownerSym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                OwnerSimpleName = ownerSym.Name,
                OwnerMarkedReadOnly = ownerReadOnly,
                BothAccessibleFromRoot = bothAccessible
            });
        }
    }

    private static readonly ConditionalWeakTable<Compilation, CompilationWellKnownSymbols> WellKnownCache = new();

    internal static CompilationWellKnownSymbols GetWellKnownSymbols(Compilation compilation) =>
        WellKnownCache.GetValue(compilation, static c => new CompilationWellKnownSymbols(c));
}

internal sealed class CompilationWellKnownSymbols
{
    public INamedTypeSymbol? IEntityRegistry { get; }
    public INamedTypeSymbol? IEntityRegistryBuilder { get; }
    public INamedTypeSymbol? IEntityConfiguration { get; }
    public INamedTypeSymbol? DbContext { get; }
    public INamedTypeSymbol? DbContextOptions { get; }
    public INamedTypeSymbol? GenericDbContextOptions { get; }
    public INamedTypeSymbol? DbSet { get; }
    public INamedTypeSymbol? ModelBuilder { get; }
    public INamedTypeSymbol? Queryable { get; }
    public INamedTypeSymbol? DatabaseModel { get; }
    public INamedTypeSymbol? PostgresBridge { get; }
    public INamedTypeSymbol? OracleBridge { get; }
    public INamedTypeSymbol? BindEntityRegistry { get; }
    public INamedTypeSymbol? EntityRegistryItem { get; }
    public INamedTypeSymbol? EntityRegistry { get; }
    public INamedTypeSymbol? GenericEntityRegistry { get; }
    public INamedTypeSymbol? ReplaceEntity { get; }

    public CompilationWellKnownSymbols(Compilation compilation)
    {
        IEntityRegistry = compilation.GetTypeByMetadataName(GeneratorConstants.IEntityRegistryMetadataName);
        IEntityRegistryBuilder = compilation.GetTypeByMetadataName(GeneratorConstants.IEntityRegistryBuilderMetadataName);
        IEntityConfiguration = compilation.GetTypeByMetadataName(GeneratorConstants.IEntityConfigurationMetadataName);
        DbContext = compilation.GetTypeByMetadataName(GeneratorConstants.EfCoreDbContextMetadataName);
        DbContextOptions = compilation.GetTypeByMetadataName(GeneratorConstants.EfCoreDbContextOptionsMetadataName);
        GenericDbContextOptions = compilation.GetTypeByMetadataName(GeneratorConstants.EfCoreGenericDbContextOptionsMetadataName);
        DbSet = compilation.GetTypeByMetadataName(GeneratorConstants.EfCoreDbSetMetadataName);
        ModelBuilder = compilation.GetTypeByMetadataName(GeneratorConstants.EfCoreModelBuilderMetadataName);
        Queryable = compilation.GetTypeByMetadataName(GeneratorConstants.SystemQueryableMetadataName);
        DatabaseModel = compilation.GetTypeByMetadataName(GeneratorConstants.DatabaseModelMetadataName);
        PostgresBridge = compilation.GetTypeByMetadataName(GeneratorConstants.PostgresEfCoreModelBridgeMetadataName);
        OracleBridge = compilation.GetTypeByMetadataName(GeneratorConstants.OracleEfCoreModelBridgeMetadataName);
        BindEntityRegistry = compilation.GetTypeByMetadataName(GeneratorConstants.BindEntityRegistryAttributeMetadataName);
        EntityRegistryItem = compilation.GetTypeByMetadataName(GeneratorConstants.EntityRegistryItemAttributeMetadataName);
        EntityRegistry = compilation.GetTypeByMetadataName(GeneratorConstants.EntityRegistryAttributeMetadataName);
        GenericEntityRegistry = compilation.GetTypeByMetadataName(GeneratorConstants.GenericEntityRegistryAttributeMetadataName);
        ReplaceEntity = compilation.GetTypeByMetadataName(GeneratorConstants.ReplaceEntityAttributeMetadataName);
    }
}