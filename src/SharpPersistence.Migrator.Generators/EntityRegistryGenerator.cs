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
    }

    private sealed record RegistryCandidate
    {
        public required string FullTypeName { get; init; }
        public required string SimpleName { get; init; }
        public required string? Namespace { get; init; }
        public required EquatableArray<string> ContainingTypeDeclarations { get; init; }
        public required string GroupFullName { get; init; }
        public required bool IsSealed { get; init; }
        public required bool IsPartial { get; init; }
        public required bool ImplementsInterface { get; init; }
        public required bool HasPublicConfigure { get; init; }
        public required bool HasExplicitConfigure { get; init; }
        public required bool IsPubliclyAccessible { get; init; }
        public required bool IsAccessibleFromGeneratedSource { get; init; }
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
    }

    private readonly record struct ConfigCandidate
    {
        public required string ConfigFullName { get; init; }
        public required string EntityFullName { get; init; }
        public required bool IsValid { get; init; }
        public required SourceLocationInfo? Location { get; init; }
    }

    private readonly record struct ConfigEmitEntry(string EntityFullName, string ConfigFullName);

    private readonly record struct RegistryMapEntry(string EntityFullName, string? ConfigFullName);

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
        EquatableArray<string> AllRegistryFullNames);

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
            AggregatorRegistries = EquatableArray<EquatableArray<string>>.Empty
        };

        public required EquatableArray<EquatableArray<LocalDiscoveredEntity>> ManifestEntries { get; init; }
        public required EquatableArray<EquatableArray<string>> AggregatorRegistries { get; init; }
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

        var defaultRegistries = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                GeneratorConstants.EntityRegistryAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax ||
                                     (node is RecordDeclarationSyntax r && !r.IsKind(SyntaxKind.RecordStructDeclaration)),
                static (ctx, _) => AnalyzeRegistry(ctx, isGeneric: false))
            .Where(static x => x is not null)
            .Select(static (x, _) => x!)
            .Collect()
            .Select(static (arr, _) => new EquatableArray<RegistryCandidate>(
                arr.Sort(Comparer<RegistryCandidate>.Create(static (a, b) => string.CompareOrdinal(a.FullTypeName, b.FullTypeName)))));

        var genericRegistries = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                GeneratorConstants.GenericEntityRegistryAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax ||
                                     (node is RecordDeclarationSyntax r && !r.IsKind(SyntaxKind.RecordStructDeclaration)),
                static (ctx, _) => AnalyzeRegistry(ctx, isGeneric: true))
            .Where(static x => x is not null)
            .Select(static (x, _) => x!)
            .Collect()
            .Select(static (arr, _) => new EquatableArray<RegistryCandidate>(
                arr.Sort(Comparer<RegistryCandidate>.Create(static (a, b) => string.CompareOrdinal(a.FullTypeName, b.FullTypeName)))));

        var configurations = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                GeneratorConstants.EntityConfigurationAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax ||
                                     (node is RecordDeclarationSyntax r && !r.IsKind(SyntaxKind.RecordStructDeclaration)),
                static (ctx, _) => AnalyzeConfiguration(ctx))
            .Where(static x => x.HasValue)
            .Select(static (x, _) => x!.Value)
            .Collect()
            .Select(static (arr, _) => new EquatableArray<ConfigCandidate>(
                arr.Sort(Comparer<ConfigCandidate>.Create(static (a, b) => string.CompareOrdinal(a.ConfigFullName, b.ConfigFullName)))));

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

        // Location-free projections for code generation so whitespace/line shifts never bust emit caches.
        var validRegistriesEmit = defaultRegistries
            .Combine(genericRegistries)
            .Select(static (pair, _) => ExtractValidRegistriesEmit(pair.Left, pair.Right));

        var validConfigsEmit = configurations
            .Select(static (cfgs, _) => ExtractValidConfigsEmit(cfgs));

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

        var isEnabled = compilationMeta
            .Combine(isDisabled)
            .Select(static (pair, _) => !pair.Right && !pair.Left.HasDisableAttribute && pair.Left.HasMigratorReference);

        // Output 1: Diagnostics only (carries locations, never emits source files).
        var diagnosticPipeline = isEnabled
            .Combine(referencedManifests)
            .Combine(defaultRegistries.Combine(genericRegistries).Combine(configurations))
            .Combine(localDefaultEntities.Combine(localGroupedEntities));

        context.RegisterSourceOutput(diagnosticPipeline, static (spc, input) =>
        {
            if (!input.Left.Left.Left)
            {
                return;
            }

            var refManifests = input.Left.Left.Right;
            var regTuple = input.Left.Right;
            var localTuple = input.Right;

            ReportDiagnostics(
                spc,
                refManifests,
                regTuple.Left.Left,
                regTuple.Left.Right,
                regTuple.Right,
                localTuple.Left,
                localTuple.Right);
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

        // Output 4: Root extension (depends only on valid local + referenced registry names, never on entities or configs).
        var rootModel = compilationMeta
            .Combine(isDisabled)
            .Combine(isRoot)
            .Combine(validRegistriesEmit)
            .Combine(referencedAggregators)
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
                var refRegs = input.Right;
                var set = new HashSet<string>(StringComparer.Ordinal);
                foreach (var r in validRegs)
                {
                    if (r.IsAccessibleFromGeneratedSource)
                    {
                        set.Add(r.FullTypeName);
                    }
                }

                foreach (var asmRegs in refRegs)
                {
                    foreach (var r in asmRegs)
                    {
                        set.Add(r);
                    }
                }

                var ordered = set.OrderBy(static x => x, StringComparer.Ordinal).ToImmutableArray();
                return new RootEmitModel(new EquatableArray<string>(ordered));
            });

        context.RegisterSourceOutput(rootModel, static (spc, model) =>
        {
            if (model is not null)
            {
                EmitRootExtension(spc, model);
            }
        });
    }

    private static EquatableArray<RegistryEmitInfo> ExtractValidRegistriesEmit(
        EquatableArray<RegistryCandidate> defaultRegs,
        EquatableArray<RegistryCandidate> genericRegs)
    {
        var builder = ImmutableArray.CreateBuilder<RegistryEmitInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(EquatableArray<RegistryCandidate> source)
        {
            foreach (var reg in source)
            {
                if (!seen.Add(reg.FullTypeName) || !reg.IsSealed || !reg.IsPartial || !reg.ImplementsInterface)
                {
                    continue;
                }

                builder.Add(new RegistryEmitInfo
                {
                    FullTypeName = reg.FullTypeName,
                    SimpleName = reg.SimpleName,
                    Namespace = reg.Namespace,
                    ContainingTypeDeclarations = reg.ContainingTypeDeclarations,
                    GroupFullName = reg.GroupFullName,
                    HasPublicConfigure = reg.HasPublicConfigure,
                    HasExplicitConfigure = reg.HasExplicitConfigure,
                    IsPubliclyAccessible = reg.IsPubliclyAccessible,
                    IsAccessibleFromGeneratedSource = reg.IsAccessibleFromGeneratedSource
                });
            }
        }

        Add(defaultRegs);
        Add(genericRegs);
        return new EquatableArray<RegistryEmitInfo>(builder.ToImmutable());
    }

    private static EquatableArray<ConfigEmitEntry> ExtractValidConfigsEmit(EquatableArray<ConfigCandidate> candidates)
    {
        if (candidates.Length == 0)
        {
            return EquatableArray<ConfigEmitEntry>.Empty;
        }

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var firstByEntity = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var cfg in candidates)
        {
            if (!cfg.IsValid)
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

            var entriesBuilder = ImmutableArray.CreateBuilder<RegistryMapEntry>();
            if (entitiesByGroup.TryGetValue(reg.GroupFullName, out var matched) && matched.Count > 0)
            {
                foreach (var entityFullName in matched.OrderBy(static e => e, StringComparer.Ordinal))
                {
                    configByEntity.TryGetValue(entityFullName, out var configFullName);
                    entriesBuilder.Add(new RegistryMapEntry(entityFullName, configFullName));
                }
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
                Entries = new EquatableArray<RegistryMapEntry>(entriesBuilder.ToImmutable())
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
        var manifestEntries = ImmutableArray.CreateBuilder<EquatableArray<LocalDiscoveredEntity>>();
        var aggRegistries = ImmutableArray.CreateBuilder<EquatableArray<string>>();

        var manifestEntryAttr = includeManifests
            ? compilation.GetTypeByMetadataName(GeneratorConstants.EntityIndexAttributeMetadataName)
            : null;
        var aggEntryAttr = includeAggregators
            ? compilation.GetTypeByMetadataName(GeneratorConstants.EntityRegistryIndexAttributeMetadataName)
            : null;

        if (manifestEntryAttr is null && aggEntryAttr is null)
        {
            return ReferencedDiscoveryData.Empty;
        }

        var defaultEntityAttr = includeManifests
            ? compilation.GetTypeByMetadataName(GeneratorConstants.DefaultEntityAttributeMetadataName)
            : null;
        var genericEntityAttr = includeManifests
            ? compilation.GetTypeByMetadataName(GeneratorConstants.GenericEntityAttributeMetadataName)
            : null;

        foreach (var refAsm in compilation.SourceModule.ReferencedAssemblySymbols)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (GeneratorConstants.IsFrameworkAssemblyName(refAsm.Name))
            {
                continue;
            }

            if (manifestEntryAttr is not null)
            {
                var cachedEntries = ManifestDiscoveryCache.GetEntityEntries(
                    refAsm,
                    manifestEntryAttr,
                    defaultEntityAttr,
                    genericEntityAttr);
                if (cachedEntries.Length > 0)
                {
                    manifestEntries.Add(cachedEntries);
                }
            }

            if (aggEntryAttr is not null)
            {
                var cachedRegs = ManifestDiscoveryCache.GetAggregatorRegistries(refAsm, aggEntryAttr);
                if (cachedRegs.Length > 0)
                {
                    aggRegistries.Add(cachedRegs);
                }
            }
        }

        return new ReferencedDiscoveryData
        {
            ManifestEntries = new EquatableArray<EquatableArray<LocalDiscoveredEntity>>(manifestEntries.ToImmutable()),
            AggregatorRegistries = new EquatableArray<EquatableArray<string>>(aggRegistries.ToImmutable())
        };
    }

    private static EntityGroupEntry? ExtractDefaultLocalEntity(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol symbol ||
            symbol.TypeKind == TypeKind.Error ||
            symbol.IsAbstract ||
            symbol.IsGenericType)
        {
            return null;
        }

        return new EntityGroupEntry
        {
            GroupFullName = "global::" + GeneratorConstants.DefaultEntityAttributeMetadataName,
            EntityFullName = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
        };
    }

    private static EquatableArray<EntityGroupEntry> ExtractGroupedLocalEntities(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol symbol ||
            symbol.TypeKind == TypeKind.Error ||
            symbol.IsAbstract ||
            symbol.IsGenericType)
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
                builder.Add(new EntityGroupEntry
                {
                    GroupFullName = groupSym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    EntityFullName = entityFullName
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

        var compilation = ctx.SemanticModel.Compilation;
        var iRegistry = compilation.GetTypeByMetadataName(GeneratorConstants.IEntityRegistryMetadataName);
        var iBuilder = compilation.GetTypeByMetadataName(GeneratorConstants.IEntityRegistryBuilderMetadataName);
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

        var isFileLocal = SharedRoslynHelpers.HasFileLocalModifier(symbol);
        return new RegistryCandidate
        {
            FullTypeName = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            SimpleName = GeneratorConstants.EscapeIdentifier(symbol.Name),
            Namespace = GeneratorConstants.FormatNamespace(symbol.ContainingNamespace),
            ContainingTypeDeclarations = new EquatableArray<string>(RoslynSymbolHelper.FormatContainingTypeDeclarations(symbol)),
            GroupFullName = groupFullName,
            IsSealed = symbol.IsSealed && !symbol.IsAbstract && !symbol.IsGenericType && !symbol.IsRecord && !isFileLocal,
            IsPartial = RoslynSymbolHelper.AreAllDeclarationsPartial(symbol),
            ImplementsInterface = implementsInterface,
            HasPublicConfigure = hasPublicConfigure,
            HasExplicitConfigure = explicitConfigure,
            IsPubliclyAccessible = SharedRoslynHelpers.IsPubliclyAccessible(symbol),
            IsAccessibleFromGeneratedSource = SharedRoslynHelpers.IsAccessibleFromGeneratedSource(symbol),
            Location = SourceLocationInfo.From(typeDecl.Identifier.GetLocation())
        };
    }

    private static ConfigCandidate? AnalyzeConfiguration(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol symbol ||
            symbol.TypeKind == TypeKind.Error ||
            ctx.TargetNode is not TypeDeclarationSyntax typeDecl)
        {
            return null;
        }

        var attrData = ctx.Attributes.FirstOrDefault();
        if (attrData?.AttributeClass is not { IsGenericType: true, TypeArguments.Length: 1 } attrClass ||
            attrClass.TypeArguments[0] is not INamedTypeSymbol entitySymbol ||
            entitySymbol.TypeKind == TypeKind.Error)
        {
            return null;
        }

        var iConfigDef = ctx.SemanticModel.Compilation.GetTypeByMetadataName(GeneratorConstants.IEntityConfigurationMetadataName);
        var implementsExpected = iConfigDef is not null && symbol.AllInterfaces.Any(i =>
            i.IsGenericType &&
            SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, iConfigDef) &&
            i.TypeArguments.Length == 1 &&
            SymbolEqualityComparer.Default.Equals(i.TypeArguments[0], entitySymbol));

        var hasAccessibleCtor = symbol.InstanceConstructors.Any(c =>
            c.Parameters.Length == 0 && c.DeclaredAccessibility == Accessibility.Public);

        var isValid = symbol.IsSealed && !symbol.IsAbstract && !symbol.IsGenericType &&
                      implementsExpected && hasAccessibleCtor &&
                      SharedRoslynHelpers.IsAccessibleFromGeneratedSource(symbol);

        return new ConfigCandidate
        {
            ConfigFullName = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            EntityFullName = entitySymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            IsValid = isValid,
            Location = SourceLocationInfo.From(typeDecl.Identifier.GetLocation())
        };
    }

    private static void ReportDiagnostics(
        SourceProductionContext spc,
        EquatableArray<EquatableArray<LocalDiscoveredEntity>> refManifests,
        EquatableArray<RegistryCandidate> defaultRegs,
        EquatableArray<RegistryCandidate> genericRegs,
        EquatableArray<ConfigCandidate> configCandidates,
        EquatableArray<EntityGroupEntry> localDefault,
        EquatableArray<EntityGroupEntry> localGrouped)
    {
        var configsByEntity = new Dictionary<string, List<ConfigCandidate>>(StringComparer.Ordinal);
        foreach (var cfg in configCandidates)
        {
            if (!cfg.IsValid)
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    GeneratorConstants.ConfigurationInvalid,
                    cfg.Location?.ToLocation() ?? Location.None,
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
                    spc.ReportDiagnostic(Diagnostic.Create(
                        GeneratorConstants.DuplicateEntityConfiguration,
                        dup.Location?.ToLocation() ?? Location.None,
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

            if (!reg.IsSealed || !reg.IsPartial || !reg.ImplementsInterface)
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    GeneratorConstants.RegistryMustBeSealedPartialImplementingInterface,
                    reg.Location?.ToLocation() ?? Location.None,
                    GeneratorConstants.StripGlobalPrefix(reg.FullTypeName)));
                continue;
            }

            validRegistries.Add(reg);
        }

        if (validRegistries.Count == 0)
        {
            return;
        }

        var activeGroups = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reg in validRegistries)
        {
            activeGroups.Add(reg.GroupFullName);
        }

        var entitiesByGroup = BuildEntitiesByGroup(refManifests, localDefault, localGrouped, activeGroups);
        var registriesByEntity = new Dictionary<string, List<RegistryCandidate>>(StringComparer.Ordinal);
        var allMatchedEntities = new HashSet<string>(StringComparer.Ordinal);

        foreach (var reg in validRegistries)
        {
            if (!entitiesByGroup.TryGetValue(reg.GroupFullName, out var matched))
            {
                continue;
            }

            foreach (var entity in matched)
            {
                allMatchedEntities.Add(entity);
                if (!registriesByEntity.TryGetValue(entity, out var regs))
                {
                    regs = [];
                    registriesByEntity[entity] = regs;
                }

                regs.Add(reg);
            }
        }

        foreach (var kv in registriesByEntity)
        {
            if (kv.Value.Count > 1)
            {
                var regNames = string.Join(", ", kv.Value
                    .Select(r => GeneratorConstants.StripGlobalPrefix(r.FullTypeName))
                    .OrderBy(x => x, StringComparer.Ordinal));
                foreach (var reg in kv.Value)
                {
                    spc.ReportDiagnostic(Diagnostic.Create(
                        GeneratorConstants.DuplicateEntityAcrossRegistries,
                        reg.Location?.ToLocation() ?? Location.None,
                        GeneratorConstants.StripGlobalPrefix(kv.Key),
                        regNames));
                }
            }
        }

        foreach (var kv in validConfigByEntity)
        {
            if (!allMatchedEntities.Contains(kv.Key))
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    GeneratorConstants.OrphanEntityConfiguration,
                    kv.Value.Location?.ToLocation() ?? Location.None,
                    GeneratorConstants.StripGlobalPrefix(kv.Value.ConfigFullName),
                    GeneratorConstants.StripGlobalPrefix(kv.Key)));
            }
        }
    }

    private static Dictionary<string, HashSet<string>> BuildEntitiesByGroup(
        EquatableArray<EquatableArray<LocalDiscoveredEntity>> referencedEntries,
        EquatableArray<EntityGroupEntry> localDefault,
        EquatableArray<EntityGroupEntry> localGrouped,
        HashSet<string> activeGroups)
    {
        var map = new Dictionary<string, HashSet<string>>(activeGroups.Count, StringComparer.Ordinal);

        void AddLocal(EquatableArray<EntityGroupEntry> entries)
        {
            foreach (var entry in entries)
            {
                if (!activeGroups.Contains(entry.GroupFullName))
                {
                    continue;
                }

                if (!map.TryGetValue(entry.GroupFullName, out var set))
                {
                    set = new HashSet<string>(StringComparer.Ordinal);
                    map[entry.GroupFullName] = set;
                }

                set.Add(entry.EntityFullName);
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

                if (!map.TryGetValue(entry.GroupFullName, out var set))
                {
                    set = new HashSet<string>(StringComparer.Ordinal);
                    map[entry.GroupFullName] = set;
                }

                set.Add(entry.FullTypeName);
            }
        }

        return map;
    }

    private static void EmitRegistryPartial(SourceProductionContext spc, RegistryEmitModel reg)
    {
        var sb = new StringBuilder();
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
            if (entry.ConfigFullName is not null)
            {
                sb.AppendLine($"{indent}        registry.Map<{entry.EntityFullName}, {entry.ConfigFullName}>();");
            }
            else
            {
                sb.AppendLine($"{indent}        registry.Map<{entry.EntityFullName}>();");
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
        var sanitized = GeneratorConstants.SanitizeAssemblyName(model.AssemblyName);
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

        sb.AppendLine("        return builder;");
        sb.AppendLine("    }");
        sb.AppendLine("}");

        spc.AddSource("SharpPersistence.Migrator.GeneratedEntityRegistries.g.cs", sb.ToString());
    }
}