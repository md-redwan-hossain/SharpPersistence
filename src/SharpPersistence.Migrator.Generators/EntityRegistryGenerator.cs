using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpPersistence.Migrator.Constants;

namespace SharpPersistence.Migrator.Generators;

[Generator]
public sealed class EntityRegistryGenerator : IIncrementalGenerator
{
    private readonly record struct EntityGroupEntry
    {
        public required string GroupFullName { get; init; }
        public required string EntityFullName { get; init; }
        public required bool IsReadOnly { get; init; }
    }

    private sealed record RegistryCandidate
    {
        public required string FullTypeName { get; init; }
        public required string SimpleName { get; init; }
        public required string? Namespace { get; init; }
        public required EquatableArray<string> ContainingTypeDeclarations { get; init; }
        public required string GroupFullName { get; init; }
        public required bool IsSealed { get; init; }
        public required bool HasPublicParameterlessCtor { get; init; }
        public required bool IsPartial { get; init; }
        public required bool ImplementsInterface { get; init; }
        public required bool HasPublicConfigure { get; init; }
        public required bool HasExplicitConfigure { get; init; }
        public required bool IsPubliclyAccessible { get; init; }
        public required bool IsAccessibleFromGeneratedSource { get; init; }
        public required bool HasDuplicateRegistryAttribute { get; init; }
        public required EquatableArray<RegistryReplacementEntry> Replacements { get; init; }
        public required SourceLocationInfo? Location { get; init; }
    }

    private sealed record RegistryEmitInfo
    {
        public required string FullTypeName { get; init; }
        public required string SimpleName { get; init; }
        public required string? Namespace { get; init; }
        public required EquatableArray<string> ContainingTypeDeclarations { get; init; }
        public required string GroupFullName { get; init; }
        public required bool HasPublicConfigure { get; init; }
        public required bool HasExplicitConfigure { get; init; }
        public required bool IsPubliclyAccessible { get; init; }
        public required bool IsAccessibleFromGeneratedSource { get; init; }
        public required EquatableArray<RegistryReplacementEntry> Replacements { get; init; }
    }

    private readonly record struct ConfigCandidate
    {
        public required string ConfigFullName { get; init; }
        public required string EntityFullName { get; init; }
        public required bool IsValid { get; init; }
        public required SourceLocationInfo? Location { get; init; }
    }

    private readonly record struct ConfigEmitEntry(string EntityFullName, string ConfigFullName);

    private readonly record struct RegistryMapEntry(string EntityFullName, string? ConfigFullName, bool IsReadOnly);

    private sealed record RegistryEmitModel
    {
        public required string HintName { get; init; }
        public required string SimpleName { get; init; }
        public required string? Namespace { get; init; }
        public required EquatableArray<string> ContainingTypeDeclarations { get; init; }
        public required bool HasPublicConfigure { get; init; }
        public required bool HasExplicitConfigure { get; init; }
        public required EquatableArray<RegistryMapEntry> Entries { get; init; }
    }

    private sealed record AggregatorEmitModel(
        string? AssemblyName,
        EquatableArray<string> ValidRegistryFullNames);

    private sealed record RootEmitModel(
        EquatableArray<string> AllRegistryFullNames,
        EquatableArray<EntityReplacementPair> Replacements,
        EquatableArray<string> DiagnosticMessages);

    private sealed record CompilationRegistryMeta
    {
        public required string? AssemblyName { get; init; }
        public required bool HasMigratorReference { get; init; }
        public required bool HasDisableAttribute { get; init; }
        public required bool HasRootAttribute { get; init; }
    }

    private sealed record ReferencedDiscoveryData
    {
        public static readonly ReferencedDiscoveryData Empty = new()
        {
            ManifestEntries = EquatableArray<EquatableArray<LocalDiscoveredEntity>>.Empty,
            AggregatorRegistries = EquatableArray<EquatableArray<string>>.Empty,
            AggregatorReplacements = EquatableArray<EquatableArray<RegistryReplacementEntry>>.Empty
        };

        public required EquatableArray<EquatableArray<LocalDiscoveredEntity>> ManifestEntries { get; init; }
        public required EquatableArray<EquatableArray<string>> AggregatorRegistries { get; init; }
        public required EquatableArray<EquatableArray<RegistryReplacementEntry>> AggregatorReplacements { get; init; }
    }

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var isDisabled = context.AnalyzerConfigOptionsProvider
            .Select(static (provider, _) =>
                provider.GlobalOptions.TryGetValue(GeneratorConstants.DisablePropertyName, out var value) &&
                string.Equals(value, "true", StringComparison.OrdinalIgnoreCase));

        var isRoot = context.AnalyzerConfigOptionsProvider
            .Select(static (provider, _) =>
                provider.GlobalOptions.TryGetValue(GeneratorConstants.RootPropertyName, out var value) &&
                string.Equals(value, "true", StringComparison.OrdinalIgnoreCase));

        var compilationMeta = context.CompilationProvider
            .Select(static (compilation, ct) => ExtractCompilationMeta(compilation, ct));

        var rawDefaultRegistries = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                GeneratorConstants.EntityRegistryAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax ||
                                     (node is RecordDeclarationSyntax r && !r.IsKind(SyntaxKind.RecordStructDeclaration)),
                static (ctx, _) => AnalyzeRegistry(ctx, isGeneric: false))
            .Where(static x => x is not null)
            .Select(static (x, _) => x!);

        var rawGenericRegistries = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                GeneratorConstants.GenericEntityRegistryAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax ||
                                     (node is RecordDeclarationSyntax r && !r.IsKind(SyntaxKind.RecordStructDeclaration)),
                static (ctx, _) => AnalyzeRegistry(ctx, isGeneric: true))
            .Where(static x => x is not null)
            .Select(static (x, _) => x!);

        var rawConfigurations = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                GeneratorConstants.EntityConfigurationAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax ||
                                     (node is RecordDeclarationSyntax r && !r.IsKind(SyntaxKind.RecordStructDeclaration)),
                static (ctx, _) => AnalyzeConfiguration(ctx))
            .Where(static arr => arr.Length > 0)
            .SelectMany(static (arr, _) => arr);

        // Location-free diagnostic projections before .Collect() so whitespace/line shifts never bust
        // diagnostic caches or re-run BuildEntitiesByGroup across 30k-40k entities.
        var defaultRegistries = rawDefaultRegistries
            .Select(static (reg, _) => reg with { Location = null })
            .Collect()
            .Select(static (arr, _) => new EquatableArray<RegistryCandidate>(
                arr.Sort(Comparer<RegistryCandidate>.Create(static (a, b) => string.CompareOrdinal(a.FullTypeName, b.FullTypeName)))));

        var genericRegistries = rawGenericRegistries
            .Select(static (reg, _) => reg with { Location = null })
            .Collect()
            .Select(static (arr, _) => new EquatableArray<RegistryCandidate>(
                arr.Sort(Comparer<RegistryCandidate>.Create(static (a, b) => string.CompareOrdinal(a.FullTypeName, b.FullTypeName)))));

        var configurations = rawConfigurations
            .Select(static (cfg, _) => cfg with { Location = null })
            .Collect()
            .Select(static (arr, _) => new EquatableArray<ConfigCandidate>(
                arr.Sort(Comparer<ConfigCandidate>.Create(static (a, b) =>
                {
                    var cmp = string.CompareOrdinal(a.ConfigFullName, b.ConfigFullName);
                    return cmp != 0 ? cmp : string.CompareOrdinal(a.EntityFullName, b.EntityFullName);
                }))));

        var registryLocations = rawDefaultRegistries
            .Select(static (reg, _) => new NamedLocationEntry(reg.FullTypeName, reg.Location))
            .Collect()
            .Combine(rawGenericRegistries
                .Select(static (reg, _) => new NamedLocationEntry(reg.FullTypeName, reg.Location))
                .Collect())
            .Select(static (pair, _) => new EquatableArray<NamedLocationEntry>(pair.Left.AddRange(pair.Right)));

        var configLocations = rawConfigurations
            .Select(static (cfg, _) => new NamedLocationEntry($"{cfg.ConfigFullName}|{cfg.EntityFullName}", cfg.Location))
            .Collect()
            .Select(static (arr, _) => new EquatableArray<NamedLocationEntry>(arr));

        var localDefaultEntities = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                GeneratorConstants.DefaultEntityAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax ||
                                     (node is RecordDeclarationSyntax r && !r.IsKind(SyntaxKind.RecordStructDeclaration)),
                static (ctx, _) => ExtractDefaultLocalEntity(ctx))
            .Where(static x => x.HasValue)
            .Select(static (x, _) => x!.Value)
            .Collect()
            .Select(static (arr, _) => new EquatableArray<EntityGroupEntry>(
                arr.Sort(Comparer<EntityGroupEntry>.Create(static (a, b) =>
                {
                    var cmp = string.CompareOrdinal(a.GroupFullName, b.GroupFullName);
                    return cmp != 0 ? cmp : string.CompareOrdinal(a.EntityFullName, b.EntityFullName);
                }))));

        var localGroupedEntities = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                GeneratorConstants.GenericEntityAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax ||
                                     (node is RecordDeclarationSyntax r && !r.IsKind(SyntaxKind.RecordStructDeclaration)),
                static (ctx, _) => ExtractGroupedLocalEntities(ctx))
            .Where(static arr => arr.Length > 0)
            .SelectMany(static (arr, _) => arr)
            .Collect()
            .Select(static (arr, _) => new EquatableArray<EntityGroupEntry>(
                arr.Sort(Comparer<EntityGroupEntry>.Create(static (a, b) =>
                {
                    var cmp = string.CompareOrdinal(a.GroupFullName, b.GroupFullName);
                    return cmp != 0 ? cmp : string.CompareOrdinal(a.EntityFullName, b.EntityFullName);
                }))));

        // Location-free projections before .Collect() so whitespace/line shifts never bust emit caches.
        var defaultRegistriesEmit = rawDefaultRegistries
            .Where(static reg => IsValidRegistryCandidate(reg))
            .Select(static (reg, _) => ToRegistryEmitInfo(reg))
            .Collect()
            .Select(static (arr, _) => new EquatableArray<RegistryEmitInfo>(
                arr.Sort(Comparer<RegistryEmitInfo>.Create(static (a, b) => string.CompareOrdinal(a.FullTypeName, b.FullTypeName)))));

        var genericRegistriesEmit = rawGenericRegistries
            .Where(static reg => IsValidRegistryCandidate(reg))
            .Select(static (reg, _) => ToRegistryEmitInfo(reg))
            .Collect()
            .Select(static (arr, _) => new EquatableArray<RegistryEmitInfo>(
                arr.Sort(Comparer<RegistryEmitInfo>.Create(static (a, b) => string.CompareOrdinal(a.FullTypeName, b.FullTypeName)))));

        var validRegistriesEmit = defaultRegistriesEmit
            .Combine(genericRegistriesEmit)
            .Select(static (pair, _) => DeduplicateRegistriesEmit(pair.Left, pair.Right));

        var validConfigsEmit = rawConfigurations
            .Where(static cfg => cfg.IsValid)
            .Select(static (cfg, _) => new ConfigEmitEntry(cfg.EntityFullName, cfg.ConfigFullName))
            .Collect()
            .Select(static (arr, _) => ExtractValidConfigsEmit(arr));

        var needsManifests = validRegistriesEmit
            .Select(static (regs, _) => regs.Length > 0);

        var needsAggregators = isRoot
            .Combine(compilationMeta)
            .Select(static (pair, _) => pair.Left || pair.Right.HasRootAttribute);

        var referencedDiscovery = context.CompilationProvider
            .Combine(compilationMeta)
            .Combine(needsManifests.Combine(needsAggregators))
            .Combine(isDisabled)
            .Select(static (tuple, ct) =>
            {
                var (((compilation, meta), (wantManifests, wantAggregators)), disabled) = tuple;
                if (disabled || meta.HasDisableAttribute || !meta.HasMigratorReference || (!wantManifests && !wantAggregators))
                {
                    return ReferencedDiscoveryData.Empty;
                }

                return ExtractReferencedDiscovery(compilation, wantManifests, wantAggregators, ct);
            });

        var referencedManifests = referencedDiscovery
            .Select(static (d, _) => d.ManifestEntries);

        var referencedAggregators = referencedDiscovery
            .Select(static (d, _) => d.AggregatorRegistries);

        var referencedReplacements = referencedDiscovery
            .Select(static (d, _) => d.AggregatorReplacements);

        var isEnabled = compilationMeta
            .Combine(isDisabled)
            .Select(static (pair, _) => !pair.Right && !pair.Left.HasDisableAttribute && pair.Left.HasMigratorReference);

        // Output 1: Diagnostics only (computed location-free, joined with locations only when diagnostics exist).
        var deferredDiagnostics = isEnabled
            .Combine(referencedManifests)
            .Combine(defaultRegistries.Combine(genericRegistries).Combine(configurations))
            .Combine(localDefaultEntities.Combine(localGroupedEntities))
            .Select(static (input, _) =>
            {
                if (!input.Left.Left.Left)
                {
                    return EquatableArray<DeferredRegistryDiagnostic>.Empty;
                }

                var refManifests = input.Left.Left.Right;
                var regTuple = input.Left.Right;
                var localTuple = input.Right;

                return ComputeDiagnostics(
                    refManifests,
                    regTuple.Left.Left,
                    regTuple.Left.Right,
                    regTuple.Right,
                    localTuple.Left,
                    localTuple.Right);
            });

        var resolvedDiagnostics = deferredDiagnostics
            .Combine(registryLocations.Combine(configLocations));

        context.RegisterSourceOutput(resolvedDiagnostics, static (spc, input) =>
        {
            if (input.Left.Length == 0)
            {
                return;
            }

            EmitResolvedDiagnostics(spc, input.Left, input.Right.Left, input.Right.Right);
        });

        // Output 2: Per-registry partial class files (independent value-equatable models per registry).
        var perRegistryModels = isEnabled
            .Combine(validRegistriesEmit)
            .Combine(validConfigsEmit)
            .Combine(localDefaultEntities.Combine(localGroupedEntities))
            .Combine(referencedManifests)
            .SelectMany(static (input, _) =>
            {
                var enabled = input.Left.Left.Left.Left;
                var validRegs = input.Left.Left.Left.Right;
                if (!enabled || validRegs.Length == 0)
                {
                    return ImmutableArray<RegistryEmitModel>.Empty;
                }

                var validConfigs = input.Left.Left.Right;
                var localDefault = input.Left.Right.Left;
                var localGrouped = input.Left.Right.Right;
                var refManifests = input.Right;

                return BuildRegistryEmitModels(validRegs, validConfigs, localDefault, localGrouped, refManifests);
            });

        context.RegisterSourceOutput(perRegistryModels, static (spc, model) => EmitRegistryPartial(spc, model));

        // Output 3: Project aggregator (depends only on valid registry names, never on entities or configs).
        var aggregatorModel = compilationMeta
            .Combine(isDisabled)
            .Combine(validRegistriesEmit)
            .Select(static (input, _) =>
            {
                var meta = input.Left.Left;
                var disabled = input.Left.Right;
                var validRegs = input.Right;
                if (disabled || meta.HasDisableAttribute || !meta.HasMigratorReference || validRegs.Length == 0)
                {
                    return null;
                }

                var ordered = validRegs
                    .Where(static r => r.IsPubliclyAccessible)
                    .Select(static r => r.FullTypeName)
                    .OrderBy(static x => x, StringComparer.Ordinal)
                    .ToImmutableArray();
                if (ordered.Length == 0)
                {
                    return null;
                }

                return new AggregatorEmitModel(meta.AssemblyName, new EquatableArray<string>(ordered));
            });

        context.RegisterSourceOutput(aggregatorModel, static (spc, model) =>
        {
            if (model is not null)
            {
                EmitProjectAggregator(spc, model);
            }
        });

        // Output 4: Root extension (depends only on valid local + referenced registry names & replacements, never on entities or configs).
        var rootModel = compilationMeta
            .Combine(isDisabled)
            .Combine(isRoot)
            .Combine(validRegistriesEmit)
            .Combine(referencedAggregators.Combine(referencedReplacements))
            .Select(static (input, _) =>
            {
                var meta = input.Left.Left.Left.Left;
                var disabled = input.Left.Left.Left.Right;
                var rootFlag = input.Left.Left.Right || meta.HasRootAttribute;
                if (disabled || meta.HasDisableAttribute || !meta.HasMigratorReference || !rootFlag)
                {
                    return null;
                }

                var validRegs = input.Left.Right;
                var refRegs = input.Right.Left;
                var refReps = input.Right.Right;
                var set = new HashSet<string>(StringComparer.Ordinal);
                var repOwnerByStub = new Dictionary<string, (string OwnerFullTypeName, string RegistryFullTypeName, bool IsReferenced)>(StringComparer.Ordinal);
                var rootDiagnostics = ImmutableArray.CreateBuilder<string>();

                void CollectReplacement(RegistryReplacementEntry rep, bool isReferenced)
                {
                    if (rep.OwnerMarkedReadOnly ||
                        string.Equals(rep.StubFullTypeName, rep.OwnerFullTypeName, StringComparison.Ordinal))
                    {
                        return;
                    }

                    if (!rep.BothAccessibleFromRoot)
                    {
                        if (isReferenced)
                        {
                            rootDiagnostics.Add(
                                $"ReplaceEntity<{rep.StubSimpleName}, {rep.OwnerSimpleName}> on '{GeneratorConstants.StripGlobalPrefix(rep.RegistryFullTypeName)}' requires both '{rep.StubSimpleName}' and '{rep.OwnerSimpleName}' to be public so generated root code can reference them.");
                        }
                        return;
                    }

                    if (!repOwnerByStub.TryGetValue(rep.StubFullTypeName, out var existing))
                    {
                        repOwnerByStub[rep.StubFullTypeName] = (rep.OwnerFullTypeName, rep.RegistryFullTypeName, isReferenced);
                    }
                    else if (!string.Equals(existing.OwnerFullTypeName, rep.OwnerFullTypeName, StringComparison.Ordinal))
                    {
                        if (isReferenced || existing.IsReferenced)
                        {
                            rootDiagnostics.Add(
                                $"Conflicting [ReplaceEntity] mappings for '{rep.StubSimpleName}': '{GeneratorConstants.StripGlobalPrefix(existing.OwnerFullTypeName)}' (on '{GeneratorConstants.StripGlobalPrefix(existing.RegistryFullTypeName)}') vs '{GeneratorConstants.StripGlobalPrefix(rep.OwnerFullTypeName)}' (on '{GeneratorConstants.StripGlobalPrefix(rep.RegistryFullTypeName)}').");
                        }
                    }
                }

                foreach (var r in validRegs)
                {
                    if (r.IsAccessibleFromGeneratedSource)
                    {
                        set.Add(r.FullTypeName);
                        foreach (var rep in r.Replacements)
                        {
                            CollectReplacement(rep, isReferenced: false);
                        }
                    }
                }

                foreach (var asmRegs in refRegs)
                {
                    foreach (var r in asmRegs)
                    {
                        set.Add(r);
                    }
                }

                foreach (var asmReps in refReps)
                {
                    foreach (var rep in asmReps)
                    {
                        CollectReplacement(rep, isReferenced: true);
                    }
                }

                if (repOwnerByStub.Count > 0)
                {
                    var stubToOwner = new Dictionary<string, string>(repOwnerByStub.Count, StringComparer.Ordinal);
                    foreach (var kv in repOwnerByStub)
                    {
                        stubToOwner[kv.Key] = kv.Value.OwnerFullTypeName;
                    }

                    var (cyclicStubs, cycles) = RoslynSymbolHelper.FindCyclicReplacementStubs(stubToOwner);
                    foreach (var cycle in cycles)
                    {
                        var hasReferencedEdge = false;
                        for (var i = 0; i < cycle.Count; i++)
                        {
                            if (repOwnerByStub.TryGetValue(cycle[i], out var info) && info.IsReferenced)
                            {
                                hasReferencedEdge = true;
                                break;
                            }
                        }

                        if (hasReferencedEdge)
                        {
                            var chain = string.Join(" -> ", cycle.Select(GeneratorConstants.StripGlobalPrefix)) +
                                        " -> " + GeneratorConstants.StripGlobalPrefix(cycle[0]);
                            rootDiagnostics.Add($"Cyclic [ReplaceEntity] mapping detected: {chain}.");
                        }
                    }

                    foreach (var cyclicStub in cyclicStubs)
                    {
                        repOwnerByStub.Remove(cyclicStub);
                    }
                }

                var ordered = set.OrderBy(static x => x, StringComparer.Ordinal).ToImmutableArray();
                var orderedReps = repOwnerByStub
                    .OrderBy(static kv => kv.Key, StringComparer.Ordinal)
                    .Select(static kv => new EntityReplacementPair
                    {
                        StubFullTypeName = kv.Key,
                        OwnerFullTypeName = kv.Value.OwnerFullTypeName
                    })
                    .ToImmutableArray();
                return new RootEmitModel(
                    new EquatableArray<string>(ordered),
                    new EquatableArray<EntityReplacementPair>(orderedReps),
                    new EquatableArray<string>(rootDiagnostics.ToImmutable()));
            });

        context.RegisterSourceOutput(rootModel, static (spc, model) =>
        {
            if (model is not null)
            {
                EmitRootExtension(spc, model);
            }
        });
    }

    private static bool IsValidRegistryCandidate(RegistryCandidate reg) =>
        !reg.HasDuplicateRegistryAttribute &&
        reg.IsSealed &&
        reg.HasPublicParameterlessCtor &&
        reg.IsPartial &&
        reg.ImplementsInterface;

    private static RegistryEmitInfo ToRegistryEmitInfo(RegistryCandidate reg) =>
        new()
        {
            FullTypeName = reg.FullTypeName,
            SimpleName = reg.SimpleName,
            Namespace = reg.Namespace,
            ContainingTypeDeclarations = reg.ContainingTypeDeclarations,
            GroupFullName = reg.GroupFullName,
            HasPublicConfigure = reg.HasPublicConfigure,
            HasExplicitConfigure = reg.HasExplicitConfigure,
            IsPubliclyAccessible = reg.IsPubliclyAccessible,
            IsAccessibleFromGeneratedSource = reg.IsAccessibleFromGeneratedSource,
            Replacements = reg.Replacements
        };

    private static EquatableArray<RegistryEmitInfo> DeduplicateRegistriesEmit(
        EquatableArray<RegistryEmitInfo> defaultRegs,
        EquatableArray<RegistryEmitInfo> genericRegs)
    {
        var builder = ImmutableArray.CreateBuilder<RegistryEmitInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(EquatableArray<RegistryEmitInfo> source)
        {
            foreach (var reg in source)
            {
                if (seen.Add(reg.FullTypeName))
                {
                    builder.Add(reg);
                }
            }
        }

        Add(defaultRegs);
        Add(genericRegs);
        return new EquatableArray<RegistryEmitInfo>(builder.ToImmutable());
    }

    private static EquatableArray<ConfigEmitEntry> ExtractValidConfigsEmit(ImmutableArray<ConfigEmitEntry> candidates)
    {
        if (candidates.Length == 0)
        {
            return EquatableArray<ConfigEmitEntry>.Empty;
        }

        var seenPairs = new HashSet<(string ConfigFullName, string EntityFullName)>();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var firstByEntity = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var cfg in candidates)
        {
            if (!seenPairs.Add((cfg.ConfigFullName, cfg.EntityFullName)))
            {
                continue;
            }

            counts.TryGetValue(cfg.EntityFullName, out var count);
            counts[cfg.EntityFullName] = count + 1;
            if (count == 0)
            {
                firstByEntity[cfg.EntityFullName] = cfg.ConfigFullName;
            }
        }

        var builder = ImmutableArray.CreateBuilder<ConfigEmitEntry>();
        foreach (var kv in firstByEntity.OrderBy(static x => x.Key, StringComparer.Ordinal))
        {
            if (counts[kv.Key] == 1)
            {
                builder.Add(new ConfigEmitEntry(kv.Key, kv.Value));
            }
        }

        return new EquatableArray<ConfigEmitEntry>(builder.ToImmutable());
    }

    private static ImmutableArray<RegistryEmitModel> BuildRegistryEmitModels(
        EquatableArray<RegistryEmitInfo> validRegistries,
        EquatableArray<ConfigEmitEntry> validConfigs,
        EquatableArray<EntityGroupEntry> localDefault,
        EquatableArray<EntityGroupEntry> localGrouped,
        EquatableArray<EquatableArray<LocalDiscoveredEntity>> refManifests)
    {
        var configByEntity = new Dictionary<string, string>(validConfigs.Length, StringComparer.Ordinal);
        foreach (var cfg in validConfigs)
        {
            configByEntity[cfg.EntityFullName] = cfg.ConfigFullName;
        }

        var activeGroups = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reg in validRegistries)
        {
            activeGroups.Add(reg.GroupFullName);
        }

        var entitiesByGroup = BuildEntitiesByGroup(refManifests, localDefault, localGrouped, activeGroups);
        var usedHintNames = new HashSet<string>(StringComparer.Ordinal);
        var models = ImmutableArray.CreateBuilder<RegistryEmitModel>(validRegistries.Length);

        foreach (var reg in validRegistries)
        {
            if (reg.HasExplicitConfigure)
            {
                continue;
            }

            ImmutableArray<RegistryMapEntry> entries;
            if (entitiesByGroup.TryGetValue(reg.GroupFullName, out var matched) && matched.Count > 0)
            {
                var entriesBuilder = ImmutableArray.CreateBuilder<RegistryMapEntry>(matched.Count);
                foreach (var kv in matched.OrderBy(static e => e.Key, StringComparer.Ordinal))
                {
                    configByEntity.TryGetValue(kv.Key, out var configFullName);
                    entriesBuilder.Add(new RegistryMapEntry(kv.Key, configFullName, kv.Value));
                }

                entries = entriesBuilder.MoveToImmutable();
            }
            else
            {
                entries = ImmutableArray<RegistryMapEntry>.Empty;
            }

            var cleanName = GeneratorConstants.StripGlobalPrefix(reg.FullTypeName);
            var baseHint = GeneratorConstants.SanitizeAssemblyName(cleanName);
            var needsStableHash = cleanName.IndexOf('_') >= 0 || cleanName.IndexOf('<') >= 0 || cleanName.IndexOf(':') >= 0;
            var hintName = needsStableHash
                ? $"{baseHint}_{GeneratorConstants.ComputeStableHashHex(cleanName)}.g.cs"
                : $"{baseHint}.g.cs";
            if (!usedHintNames.Add(hintName))
            {
                hintName = $"{baseHint}_{GeneratorConstants.ComputeStableHashHex(cleanName)}.g.cs";
                usedHintNames.Add(hintName);
            }

            models.Add(new RegistryEmitModel
            {
                HintName = hintName,
                SimpleName = reg.SimpleName,
                Namespace = reg.Namespace,
                ContainingTypeDeclarations = reg.ContainingTypeDeclarations,
                HasPublicConfigure = reg.HasPublicConfigure,
                HasExplicitConfigure = reg.HasExplicitConfigure,
                Entries = new EquatableArray<RegistryMapEntry>(entries)
            });
        }

        return models.ToImmutable();
    }

    private static CompilationRegistryMeta ExtractCompilationMeta(Compilation compilation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var hasMigrator = compilation.GetTypeByMetadataName(GeneratorConstants.IEntityRegistryMetadataName) is not null;
        var hasDisable = GeneratorConstants.HasAssemblyAttribute(compilation, GeneratorConstants.DisableEntityDiscoveryAttributeMetadataName);
        var hasRoot = hasMigrator && !hasDisable &&
            GeneratorConstants.HasAssemblyAttribute(compilation, GeneratorConstants.EntityRegistryRootAttributeMetadataName);

        return new CompilationRegistryMeta
        {
            AssemblyName = compilation.AssemblyName,
            HasMigratorReference = hasMigrator,
            HasDisableAttribute = hasDisable,
            HasRootAttribute = hasRoot
        };
    }

    private static ReferencedDiscoveryData ExtractReferencedDiscovery(
        Compilation compilation,
        bool includeManifests,
        bool includeAggregators,
        CancellationToken cancellationToken)
    {
        var (manifestEntries, aggRegistries, aggReplacements) = ManifestDiscoveryCache.GetReferencedDiscoveryWithReplacements(
            compilation,
            includeManifests,
            includeAggregators,
            cancellationToken);

        return new ReferencedDiscoveryData
        {
            ManifestEntries = manifestEntries,
            AggregatorRegistries = aggRegistries,
            AggregatorReplacements = aggReplacements
        };
    }

    private static EntityGroupEntry? ExtractDefaultLocalEntity(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.SemanticModel.Compilation.GetTypeByMetadataName(GeneratorConstants.IEntityRegistryMetadataName) is null)
        {
            return null;
        }

        if (ctx.TargetSymbol is not INamedTypeSymbol symbol ||
            symbol.TypeKind == TypeKind.Error ||
            symbol.IsAbstract ||
            SharedRoslynHelpers.HasGenericTypeInHierarchy(symbol) ||
            !SharedRoslynHelpers.IsAccessibleFromGeneratedSource(symbol))
        {
            return null;
        }

        var isReadOnly = ctx.Attributes.Length > 0;
        foreach (var attr in ctx.Attributes)
        {
            if (!RoslynSymbolHelper.GetNamedBool(attr, KnownNames.AttributeProperties.ReadOnly, out _))
            {
                isReadOnly = false;
                break;
            }
        }

        return new EntityGroupEntry
        {
            GroupFullName = "global::" + GeneratorConstants.DefaultEntityAttributeMetadataName,
            EntityFullName = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            IsReadOnly = isReadOnly
        };
    }

    private static EquatableArray<EntityGroupEntry> ExtractGroupedLocalEntities(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.SemanticModel.Compilation.GetTypeByMetadataName(GeneratorConstants.IEntityRegistryMetadataName) is null)
        {
            return EquatableArray<EntityGroupEntry>.Empty;
        }

        if (ctx.TargetSymbol is not INamedTypeSymbol symbol ||
            symbol.TypeKind == TypeKind.Error ||
            symbol.IsAbstract ||
            SharedRoslynHelpers.HasGenericTypeInHierarchy(symbol) ||
            !SharedRoslynHelpers.IsAccessibleFromGeneratedSource(symbol))
        {
            return EquatableArray<EntityGroupEntry>.Empty;
        }

        var builder = ImmutableArray.CreateBuilder<EntityGroupEntry>(ctx.Attributes.Length);
        var entityFullName = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        foreach (var attr in ctx.Attributes)
        {
            if (attr.AttributeClass is { IsGenericType: true, TypeArguments.Length: 1 } ac &&
                ac.TypeArguments[0] is INamedTypeSymbol groupSym &&
                groupSym.TypeKind != TypeKind.Error &&
                !groupSym.IsUnboundGenericType)
            {
                var isReadOnly = RoslynSymbolHelper.GetNamedBool(attr, KnownNames.AttributeProperties.ReadOnly, out _);
                builder.Add(new EntityGroupEntry
                {
                    GroupFullName = groupSym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    EntityFullName = entityFullName,
                    IsReadOnly = isReadOnly
                });
            }
        }

        return new EquatableArray<EntityGroupEntry>(builder.ToImmutable());
    }

    private static RegistryCandidate? AnalyzeRegistry(GeneratorAttributeSyntaxContext ctx, bool isGeneric)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol symbol ||
            symbol.TypeKind == TypeKind.Error ||
            ctx.TargetNode is not TypeDeclarationSyntax typeDecl)
        {
            return null;
        }

        string groupFullName;
        if (isGeneric)
        {
            var attrData = ctx.Attributes.FirstOrDefault();
            if (attrData?.AttributeClass is not { IsGenericType: true, TypeArguments.Length: 1 } ac ||
                ac.TypeArguments[0] is not INamedTypeSymbol groupSymbol ||
                groupSymbol.TypeKind == TypeKind.Error ||
                groupSymbol.IsUnboundGenericType)
            {
                return null;
            }

            groupFullName = groupSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        }
        else
        {
            groupFullName = "global::" + GeneratorConstants.DefaultEntityAttributeMetadataName;
        }

        var wellKnown = ManifestDiscoveryCache.GetWellKnownSymbols(ctx.SemanticModel.Compilation);
        var iRegistry = wellKnown.IEntityRegistry;
        var iBuilder = wellKnown.IEntityRegistryBuilder;
        var implementsInterface = iRegistry is not null &&
            symbol.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, iRegistry));

        var explicitConfigure = false;
        var hasPublicConfigure = false;
        if (iBuilder is not null)
        {
            foreach (var m in symbol.GetMembers().OfType<IMethodSymbol>())
            {
                if (m.IsStatic || m.IsAbstract || m.TypeParameters.Length != 0 || !m.ReturnsVoid ||
                    m.Parameters.Length != 1 || m.Parameters[0].RefKind != RefKind.None ||
                    !SymbolEqualityComparer.Default.Equals(m.Parameters[0].Type, iBuilder))
                {
                    continue;
                }

                if (!m.ExplicitInterfaceImplementations.IsEmpty &&
                    m.ExplicitInterfaceImplementations.Any(ei =>
                        ei.Name == KnownNames.Methods.Configure &&
                        iRegistry is not null &&
                        SymbolEqualityComparer.Default.Equals(ei.ContainingType, iRegistry)))
                {
                    explicitConfigure = true;
                }
                else if (m.ExplicitInterfaceImplementations.IsEmpty &&
                         m.Name == KnownNames.Methods.Configure)
                {
                    hasPublicConfigure = true;
                }
            }
        }

        var registryAttrCount = 0;
        foreach (var attr in symbol.GetAttributes())
        {
            var ac = attr.AttributeClass;
            if (ac is not null &&
                string.Equals(ac.Name, "EntityRegistryAttribute", StringComparison.Ordinal) &&
                RoslynSymbolHelper.NamespaceEquals(ac.ContainingNamespace, "SharpPersistence.Migrator.Attributes"))
            {
                registryAttrCount++;
            }
        }

        var isFileLocal = SharedRoslynHelpers.HasFileLocalModifier(symbol);
        var isPubliclyAccessible = SharedRoslynHelpers.IsPubliclyAccessible(symbol);
        var fullTypeName = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var replacementsBuilder = ImmutableArray.CreateBuilder<RegistryReplacementEntry>();
        ManifestDiscoveryCache.ExtractRegistryReplacements(symbol, fullTypeName, crossAssemblyOnly: isPubliclyAccessible, replacementsBuilder);
        return new RegistryCandidate
        {
            FullTypeName = fullTypeName,
            SimpleName = GeneratorConstants.EscapeIdentifier(symbol.Name),
            Namespace = GeneratorConstants.FormatNamespace(symbol.ContainingNamespace),
            ContainingTypeDeclarations = new EquatableArray<string>(RoslynSymbolHelper.FormatContainingTypeDeclarations(symbol)),
            GroupFullName = groupFullName,
            IsSealed = symbol.IsSealed && !symbol.IsAbstract && !SharedRoslynHelpers.HasGenericTypeInHierarchy(symbol) && !symbol.IsRecord && !isFileLocal,
            HasPublicParameterlessCtor = HasUsablePublicParameterlessCtor(symbol),
            IsPartial = RoslynSymbolHelper.AreAllDeclarationsPartial(symbol),
            ImplementsInterface = implementsInterface,
            HasPublicConfigure = hasPublicConfigure,
            HasExplicitConfigure = explicitConfigure,
            IsPubliclyAccessible = isPubliclyAccessible,
            IsAccessibleFromGeneratedSource = SharedRoslynHelpers.IsAccessibleFromGeneratedSource(symbol),
            HasDuplicateRegistryAttribute = registryAttrCount > 1,
            Replacements = new EquatableArray<RegistryReplacementEntry>(replacementsBuilder.ToImmutable()),
            Location = SourceLocationInfo.From(typeDecl.Identifier.GetLocation())
        };
    }

    private static bool HasUsablePublicParameterlessCtor(INamedTypeSymbol symbol)
    {
        IMethodSymbol? publicParamlessCtor = null;
        foreach (var ctor in symbol.InstanceConstructors)
        {
            if (ctor.Parameters.Length == 0 && ctor.DeclaredAccessibility == Accessibility.Public)
            {
                publicParamlessCtor = ctor;
                break;
            }
        }

        if (publicParamlessCtor is null)
        {
            return false;
        }

        foreach (var attr in publicParamlessCtor.GetAttributes())
        {
            var ac = attr.AttributeClass;
            if (ac is not null &&
                string.Equals(ac.Name, "SetsRequiredMembersAttribute", StringComparison.Ordinal) &&
                RoslynSymbolHelper.NamespaceEquals(ac.ContainingNamespace, "System.Diagnostics.CodeAnalysis"))
            {
                return true;
            }
        }

        for (var current = symbol; current is not null; current = current.BaseType)
        {
            foreach (var member in current.GetMembers())
            {
                if (member is IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true })
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static EquatableArray<ConfigCandidate> AnalyzeConfiguration(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol symbol ||
            symbol.TypeKind == TypeKind.Error ||
            ctx.TargetNode is not TypeDeclarationSyntax typeDecl)
        {
            return EquatableArray<ConfigCandidate>.Empty;
        }

        var iConfigDef = ManifestDiscoveryCache.GetWellKnownSymbols(ctx.SemanticModel.Compilation).IEntityConfiguration;
        var hasAccessibleCtor = HasUsablePublicParameterlessCtor(symbol);
        var baseValid = symbol.IsSealed &&
                        !symbol.IsAbstract &&
                        !SharedRoslynHelpers.HasGenericTypeInHierarchy(symbol) &&
                        hasAccessibleCtor &&
                        SharedRoslynHelpers.IsAccessibleFromGeneratedSource(symbol);
        var configFullName = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var location = SourceLocationInfo.From(typeDecl.Identifier.GetLocation());

        var builder = ImmutableArray.CreateBuilder<ConfigCandidate>(ctx.Attributes.Length);
        foreach (var attrData in ctx.Attributes)
        {
            if (attrData.AttributeClass is not { IsGenericType: true, TypeArguments.Length: 1 } attrClass ||
                attrClass.TypeArguments[0] is not INamedTypeSymbol entitySymbol ||
                entitySymbol.TypeKind == TypeKind.Error)
            {
                continue;
            }

            var implementsExpected = iConfigDef is not null && symbol.AllInterfaces.Any(i =>
                i.IsGenericType &&
                SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, iConfigDef) &&
                i.TypeArguments.Length == 1 &&
                SymbolEqualityComparer.Default.Equals(i.TypeArguments[0], entitySymbol));

            builder.Add(new ConfigCandidate
            {
                ConfigFullName = configFullName,
                EntityFullName = entitySymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                IsValid = baseValid && implementsExpected,
                Location = location
            });
        }

        return new EquatableArray<ConfigCandidate>(builder.ToImmutable());
    }

    private enum DeferredRegistryDiagnosticKind
    {
        ConfigurationInvalid,
        DuplicateEntityConfiguration,
        RegistryInvalid,
        OrphanEntityConfiguration,
        DuplicateEntityAcrossRegistries,
        InvalidEntityReplacement
    }

    private readonly record struct NamedLocationEntry(string Key, SourceLocationInfo? Location);

    private readonly record struct DeferredRegistryDiagnostic(
        DeferredRegistryDiagnosticKind Kind,
        bool IsConfigLocation,
        string LocationKey,
        string Arg1,
        string? Arg2 = null);

    private static void EmitResolvedDiagnostics(
        SourceProductionContext spc,
        EquatableArray<DeferredRegistryDiagnostic> diagnostics,
        EquatableArray<NamedLocationEntry> registryLocations,
        EquatableArray<NamedLocationEntry> configLocations)
    {
        var regLocMap = new Dictionary<string, SourceLocationInfo?>(registryLocations.Length, StringComparer.Ordinal);
        foreach (var entry in registryLocations)
        {
            if (!regLocMap.ContainsKey(entry.Key))
            {
                regLocMap[entry.Key] = entry.Location;
            }
        }

        var cfgLocMap = new Dictionary<string, SourceLocationInfo?>(configLocations.Length, StringComparer.Ordinal);
        foreach (var entry in configLocations)
        {
            if (!cfgLocMap.ContainsKey(entry.Key))
            {
                cfgLocMap[entry.Key] = entry.Location;
            }
        }

        foreach (var diag in diagnostics)
        {
            var locInfo = diag.IsConfigLocation
                ? (cfgLocMap.TryGetValue(diag.LocationKey, out var cl) ? cl : null)
                : (regLocMap.TryGetValue(diag.LocationKey, out var rl) ? rl : null);
            var location = locInfo?.ToLocation() ?? Location.None;

            switch (diag.Kind)
            {
                case DeferredRegistryDiagnosticKind.ConfigurationInvalid:
                    spc.ReportDiagnostic(Diagnostic.Create(GeneratorConstants.ConfigurationInvalid, location, diag.Arg1, diag.Arg2!));
                    break;
                case DeferredRegistryDiagnosticKind.DuplicateEntityConfiguration:
                    spc.ReportDiagnostic(Diagnostic.Create(GeneratorConstants.DuplicateEntityConfiguration, location, diag.Arg1, diag.Arg2!));
                    break;
                case DeferredRegistryDiagnosticKind.RegistryInvalid:
                    spc.ReportDiagnostic(Diagnostic.Create(GeneratorConstants.RegistryMustBeSealedPartialImplementingInterface, location, diag.Arg1));
                    break;
                case DeferredRegistryDiagnosticKind.OrphanEntityConfiguration:
                    spc.ReportDiagnostic(Diagnostic.Create(GeneratorConstants.OrphanEntityConfiguration, location, diag.Arg1, diag.Arg2!));
                    break;
                case DeferredRegistryDiagnosticKind.DuplicateEntityAcrossRegistries:
                    spc.ReportDiagnostic(Diagnostic.Create(GeneratorConstants.DuplicateEntityAcrossRegistries, location, diag.Arg1, diag.Arg2!));
                    break;
                case DeferredRegistryDiagnosticKind.InvalidEntityReplacement:
                    spc.ReportDiagnostic(Diagnostic.Create(GeneratorConstants.InvalidEntityReplacement, location, diag.Arg1));
                    break;
            }
        }
    }

    private static EquatableArray<DeferredRegistryDiagnostic> ComputeDiagnostics(
        EquatableArray<EquatableArray<LocalDiscoveredEntity>> refManifests,
        EquatableArray<RegistryCandidate> defaultRegs,
        EquatableArray<RegistryCandidate> genericRegs,
        EquatableArray<ConfigCandidate> configCandidates,
        EquatableArray<EntityGroupEntry> localDefault,
        EquatableArray<EntityGroupEntry> localGrouped)
    {
        var result = ImmutableArray.CreateBuilder<DeferredRegistryDiagnostic>();

        var seenConfigPairs = new HashSet<(string ConfigFullName, string EntityFullName)>();
        var configsByEntity = new Dictionary<string, List<ConfigCandidate>>(StringComparer.Ordinal);
        foreach (var cfg in configCandidates)
        {
            if (!seenConfigPairs.Add((cfg.ConfigFullName, cfg.EntityFullName)))
            {
                continue;
            }

            if (!cfg.IsValid)
            {
                result.Add(new DeferredRegistryDiagnostic(
                    DeferredRegistryDiagnosticKind.ConfigurationInvalid,
                    IsConfigLocation: true,
                    $"{cfg.ConfigFullName}|{cfg.EntityFullName}",
                    GeneratorConstants.StripGlobalPrefix(cfg.ConfigFullName),
                    GeneratorConstants.StripGlobalPrefix(cfg.EntityFullName)));
                continue;
            }

            if (!configsByEntity.TryGetValue(cfg.EntityFullName, out var list))
            {
                list = [];
                configsByEntity[cfg.EntityFullName] = list;
            }

            list.Add(cfg);
        }

        var validConfigByEntity = new Dictionary<string, ConfigCandidate>(StringComparer.Ordinal);
        foreach (var kv in configsByEntity)
        {
            if (kv.Value.Count > 1)
            {
                var names = string.Join(", ", kv.Value
                    .Select(c => GeneratorConstants.StripGlobalPrefix(c.ConfigFullName))
                    .OrderBy(x => x, StringComparer.Ordinal));
                foreach (var dup in kv.Value)
                {
                    result.Add(new DeferredRegistryDiagnostic(
                        DeferredRegistryDiagnosticKind.DuplicateEntityConfiguration,
                        IsConfigLocation: true,
                        $"{dup.ConfigFullName}|{dup.EntityFullName}",
                        GeneratorConstants.StripGlobalPrefix(kv.Key),
                        names));
                }
            }
            else
            {
                validConfigByEntity[kv.Key] = kv.Value[0];
            }
        }

        var validRegistries = new List<RegistryCandidate>();
        var seenRegistryTypes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reg in defaultRegs.Concat(genericRegs))
        {
            if (!seenRegistryTypes.Add(reg.FullTypeName))
            {
                continue;
            }

            if (reg.HasDuplicateRegistryAttribute || !reg.IsSealed || !reg.HasPublicParameterlessCtor || !reg.IsPartial || !reg.ImplementsInterface)
            {
                result.Add(new DeferredRegistryDiagnostic(
                    DeferredRegistryDiagnosticKind.RegistryInvalid,
                    IsConfigLocation: false,
                    reg.FullTypeName,
                    GeneratorConstants.StripGlobalPrefix(reg.FullTypeName)));
                continue;
            }

            validRegistries.Add(reg);
        }

        if (validRegistries.Count == 0)
        {
            foreach (var kv in validConfigByEntity)
            {
                result.Add(new DeferredRegistryDiagnostic(
                    DeferredRegistryDiagnosticKind.OrphanEntityConfiguration,
                    IsConfigLocation: true,
                    $"{kv.Value.ConfigFullName}|{kv.Value.EntityFullName}",
                    GeneratorConstants.StripGlobalPrefix(kv.Value.ConfigFullName),
                    GeneratorConstants.StripGlobalPrefix(kv.Key)));
            }

            return new EquatableArray<DeferredRegistryDiagnostic>(result.ToImmutable());
        }

        var activeGroups = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reg in validRegistries)
        {
            activeGroups.Add(reg.GroupFullName);
        }

        var entitiesByGroup = BuildEntitiesByGroup(refManifests, localDefault, localGrouped, activeGroups);
        var firstRegistryByEntity = new Dictionary<string, RegistryCandidate>(StringComparer.Ordinal);
        Dictionary<string, List<RegistryCandidate>>? duplicateRegistriesByEntity = null;
        var allMatchedEntities = new HashSet<string>(StringComparer.Ordinal);

        foreach (var reg in validRegistries)
        {
            if (!entitiesByGroup.TryGetValue(reg.GroupFullName, out var matched))
            {
                continue;
            }

            foreach (var entity in matched.Keys)
            {
                allMatchedEntities.Add(entity);
                if (!firstRegistryByEntity.TryGetValue(entity, out var firstReg))
                {
                    firstRegistryByEntity[entity] = reg;
                }
                else
                {
                    duplicateRegistriesByEntity ??= new Dictionary<string, List<RegistryCandidate>>(StringComparer.Ordinal);
                    if (!duplicateRegistriesByEntity.TryGetValue(entity, out var dups))
                    {
                        dups = [firstReg];
                        duplicateRegistriesByEntity[entity] = dups;
                    }

                    dups.Add(reg);
                }
            }
        }

        if (duplicateRegistriesByEntity is not null)
        {
            foreach (var kv in duplicateRegistriesByEntity)
            {
                var regNames = string.Join(", ", kv.Value
                    .Select(r => GeneratorConstants.StripGlobalPrefix(r.FullTypeName))
                    .OrderBy(x => x, StringComparer.Ordinal));
                foreach (var reg in kv.Value)
                {
                    result.Add(new DeferredRegistryDiagnostic(
                        DeferredRegistryDiagnosticKind.DuplicateEntityAcrossRegistries,
                        IsConfigLocation: false,
                        reg.FullTypeName,
                        GeneratorConstants.StripGlobalPrefix(kv.Key),
                        regNames));
                }
            }
        }

        foreach (var kv in validConfigByEntity)
        {
            if (!allMatchedEntities.Contains(kv.Key))
            {
                result.Add(new DeferredRegistryDiagnostic(
                    DeferredRegistryDiagnosticKind.OrphanEntityConfiguration,
                    IsConfigLocation: true,
                    $"{kv.Value.ConfigFullName}|{kv.Value.EntityFullName}",
                    GeneratorConstants.StripGlobalPrefix(kv.Value.ConfigFullName),
                    GeneratorConstants.StripGlobalPrefix(kv.Key)));
            }
        }

        var localOwnerByStub = new Dictionary<string, (string OwnerFullTypeName, RegistryCandidate Registry)>(StringComparer.Ordinal);
        foreach (var reg in validRegistries)
        {
            foreach (var rep in reg.Replacements)
            {
                if (string.Equals(rep.StubFullTypeName, rep.OwnerFullTypeName, StringComparison.Ordinal))
                {
                    result.Add(new DeferredRegistryDiagnostic(
                        DeferredRegistryDiagnosticKind.InvalidEntityReplacement,
                        IsConfigLocation: false,
                        reg.FullTypeName,
                        $"ReplaceEntity<{rep.StubSimpleName}, {rep.OwnerSimpleName}> on '{reg.SimpleName}' cannot replace '{rep.StubSimpleName}' with itself."));
                    continue;
                }

                if (rep.OwnerMarkedReadOnly)
                {
                    result.Add(new DeferredRegistryDiagnostic(
                        DeferredRegistryDiagnosticKind.InvalidEntityReplacement,
                        IsConfigLocation: false,
                        reg.FullTypeName,
                        $"ReplaceEntity<{rep.StubSimpleName}, {rep.OwnerSimpleName}> on '{reg.SimpleName}' cannot replace '{rep.StubSimpleName}' with ReadOnly entity '{rep.OwnerSimpleName}'."));
                    continue;
                }

                if (!rep.BothAccessibleFromRoot)
                {
                    result.Add(new DeferredRegistryDiagnostic(
                        DeferredRegistryDiagnosticKind.InvalidEntityReplacement,
                        IsConfigLocation: false,
                        reg.FullTypeName,
                        $"ReplaceEntity<{rep.StubSimpleName}, {rep.OwnerSimpleName}> on '{reg.SimpleName}' requires both '{rep.StubSimpleName}' and '{rep.OwnerSimpleName}' to be accessible from generated root code."));
                    continue;
                }

                if (!entitiesByGroup.TryGetValue(reg.GroupFullName, out var regEntities) ||
                    !regEntities.ContainsKey(rep.OwnerFullTypeName))
                {
                    result.Add(new DeferredRegistryDiagnostic(
                        DeferredRegistryDiagnosticKind.InvalidEntityReplacement,
                        IsConfigLocation: false,
                        reg.FullTypeName,
                        $"ReplaceEntity<{rep.StubSimpleName}, {rep.OwnerSimpleName}> on '{reg.SimpleName}' requires owner entity '{rep.OwnerSimpleName}' to belong to '{reg.SimpleName}'."));
                    continue;
                }

                if (localOwnerByStub.TryGetValue(rep.StubFullTypeName, out var existing) &&
                    !string.Equals(existing.OwnerFullTypeName, rep.OwnerFullTypeName, StringComparison.Ordinal))
                {
                    result.Add(new DeferredRegistryDiagnostic(
                        DeferredRegistryDiagnosticKind.InvalidEntityReplacement,
                        IsConfigLocation: false,
                        reg.FullTypeName,
                        $"Conflicting [ReplaceEntity] mappings for '{rep.StubSimpleName}': '{GeneratorConstants.StripGlobalPrefix(existing.OwnerFullTypeName)}' (on '{existing.Registry.SimpleName}') vs '{GeneratorConstants.StripGlobalPrefix(rep.OwnerFullTypeName)}' (on '{reg.SimpleName}')."));
                    continue;
                }

                localOwnerByStub[rep.StubFullTypeName] = (rep.OwnerFullTypeName, reg);
            }
        }

        if (localOwnerByStub.Count > 0)
        {
            var stubToOwner = new Dictionary<string, string>(localOwnerByStub.Count, StringComparer.Ordinal);
            foreach (var kv in localOwnerByStub)
            {
                stubToOwner[kv.Key] = kv.Value.OwnerFullTypeName;
            }

            var (_, cycles) = RoslynSymbolHelper.FindCyclicReplacementStubs(stubToOwner);
            foreach (var cycle in cycles)
            {
                var chain = string.Join(" -> ", cycle.Select(GeneratorConstants.StripGlobalPrefix)) +
                            " -> " + GeneratorConstants.StripGlobalPrefix(cycle[0]);
                var reportedRegistries = new HashSet<string>(StringComparer.Ordinal);
                foreach (var stub in cycle)
                {
                    if (localOwnerByStub.TryGetValue(stub, out var info) && reportedRegistries.Add(info.Registry.FullTypeName))
                    {
                        result.Add(new DeferredRegistryDiagnostic(
                            DeferredRegistryDiagnosticKind.InvalidEntityReplacement,
                            IsConfigLocation: false,
                            info.Registry.FullTypeName,
                            $"Cyclic [ReplaceEntity] mapping detected: {chain}."));
                    }
                }
            }
        }

        return new EquatableArray<DeferredRegistryDiagnostic>(result.ToImmutable());
    }

    private static Dictionary<string, Dictionary<string, bool>> BuildEntitiesByGroup(
        EquatableArray<EquatableArray<LocalDiscoveredEntity>> referencedEntries,
        EquatableArray<EntityGroupEntry> localDefault,
        EquatableArray<EntityGroupEntry> localGrouped,
        HashSet<string> activeGroups)
    {
        var map = new Dictionary<string, Dictionary<string, bool>>(activeGroups.Count, StringComparer.Ordinal);

        void AddLocal(EquatableArray<EntityGroupEntry> entries)
        {
            foreach (var entry in entries)
            {
                if (!activeGroups.Contains(entry.GroupFullName))
                {
                    continue;
                }

                if (!map.TryGetValue(entry.GroupFullName, out var dict))
                {
                    dict = new Dictionary<string, bool>(StringComparer.Ordinal);
                    map[entry.GroupFullName] = dict;
                }

                if (dict.TryGetValue(entry.EntityFullName, out var existing))
                {
                    dict[entry.EntityFullName] = existing && entry.IsReadOnly;
                }
                else
                {
                    dict[entry.EntityFullName] = entry.IsReadOnly;
                }
            }
        }

        AddLocal(localDefault);
        AddLocal(localGrouped);

        foreach (var asmEntries in referencedEntries)
        {
            foreach (var entry in asmEntries)
            {
                if (!activeGroups.Contains(entry.GroupFullName))
                {
                    continue;
                }

                if (!map.TryGetValue(entry.GroupFullName, out var dict))
                {
                    dict = new Dictionary<string, bool>(StringComparer.Ordinal);
                    map[entry.GroupFullName] = dict;
                }

                if (dict.TryGetValue(entry.FullTypeName, out var existing))
                {
                    dict[entry.FullTypeName] = existing && entry.MarkedReadOnly;
                }
                else
                {
                    dict[entry.FullTypeName] = entry.MarkedReadOnly;
                }
            }
        }

        return map;
    }

    private static void EmitRegistryPartial(SourceProductionContext spc, RegistryEmitModel reg)
    {
        var sb = new StringBuilder(Math.Max(256, reg.Entries.Length * 128));
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();

        var indent = string.Empty;
        if (!string.IsNullOrWhiteSpace(reg.Namespace))
        {
            sb.AppendLine($"namespace {reg.Namespace};");
            sb.AppendLine();
        }

        foreach (var outer in reg.ContainingTypeDeclarations)
        {
            sb.AppendLine($"{indent}{outer}");
            sb.AppendLine($"{indent}{{");
            indent += "    ";
        }

        sb.AppendLine($"{indent}partial class {reg.SimpleName}");
        sb.AppendLine($"{indent}{{");
        sb.AppendLine($"{indent}    void global::{GeneratorConstants.IEntityRegistryMetadataName}.Configure(");
        sb.AppendLine($"{indent}        global::{GeneratorConstants.IEntityRegistryBuilderMetadataName} registry)");
        sb.AppendLine($"{indent}    {{");

        foreach (var entry in reg.Entries)
        {
            var isReadOnlyLiteral = entry.IsReadOnly ? "true" : "false";
            if (entry.ConfigFullName is not null)
            {
                sb.AppendLine($"{indent}        registry.Map<{entry.EntityFullName}>(configClass: new {entry.ConfigFullName}(), isReadOnly: {isReadOnlyLiteral});");
            }
            else
            {
                sb.AppendLine($"{indent}        registry.Map<{entry.EntityFullName}>(isReadOnly: {isReadOnlyLiteral});");
            }
        }

        if (reg.HasPublicConfigure)
        {
            sb.AppendLine($"{indent}        Configure(registry);");
        }

        sb.AppendLine($"{indent}    }}");
        sb.AppendLine($"{indent}}}");

        for (var i = reg.ContainingTypeDeclarations.Length - 1; i >= 0; i--)
        {
            indent = indent.Substring(0, indent.Length - 4);
            sb.AppendLine($"{indent}}}");
        }

        spc.AddSource(reg.HintName, sb.ToString());
    }

    private static void EmitProjectAggregator(SourceProductionContext spc, AggregatorEmitModel model)
    {
        var sanitized = SharedRoslynHelpers.SanitizeAssemblyNameWithHash(model.AssemblyName);
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine($"namespace {GeneratorConstants.GeneratedNamespace};");
        sb.AppendLine();

        sb.AppendLine($"[global::{GeneratorConstants.EntityRegistryIndexAttributeMetadataName}(");
        for (var i = 0; i < model.ValidRegistryFullNames.Length; i++)
        {
            var suffix = i < model.ValidRegistryFullNames.Length - 1 ? "," : ")]";
            sb.AppendLine($"    typeof({model.ValidRegistryFullNames[i]}){suffix}");
        }

        sb.AppendLine($"public static class {GeneratorConstants.EntityRegistryIndexPrefix}{sanitized}");
        sb.AppendLine("{");
        sb.AppendLine("}");

        spc.AddSource("SharpPersistence.Migrator.EntityRegistryIndex.g.cs", sb.ToString());
    }

    private static void EmitRootExtension(SourceProductionContext spc, RootEmitModel model)
    {
        foreach (var message in model.DiagnosticMessages)
        {
            spc.ReportDiagnostic(Diagnostic.Create(
                GeneratorConstants.InvalidEntityReplacement,
                Location.None,
                message));
        }

        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine($"namespace {GeneratorConstants.GeneratedNamespace};");
        sb.AppendLine();
        sb.AppendLine("public static class GeneratedEntityRegistryExtensions");
        sb.AppendLine("{");
        sb.AppendLine("    public static global::SharpPersistence.Migrator.Configuration.DbMigratorOptionsBuilder AddGeneratedEntityRegistries(");
        sb.AppendLine("        this global::SharpPersistence.Migrator.Configuration.DbMigratorOptionsBuilder builder)");
        sb.AppendLine("    {");

        foreach (var regFullName in model.AllRegistryFullNames)
        {
            sb.AppendLine($"        builder.AddRegistry<{regFullName}>();");
        }

        if (model.Replacements.Length > 0)
        {
            sb.AppendLine("        builder.ReplaceEntityTypes(r =>");
            sb.AppendLine("        {");
            foreach (var rep in model.Replacements)
            {
                sb.AppendLine($"            r.Replace<{rep.StubFullTypeName}, {rep.OwnerFullTypeName}>();");
            }
            sb.AppendLine("        });");
        }

        sb.AppendLine("        return builder;");
        sb.AppendLine("    }");
        sb.AppendLine("}");

        spc.AddSource("SharpPersistence.Migrator.GeneratedEntityRegistries.g.cs", sb.ToString());
    }
}