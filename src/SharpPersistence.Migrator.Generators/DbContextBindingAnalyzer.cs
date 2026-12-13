using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpPersistence.Migrator.Constants;

namespace SharpPersistence.Migrator.Generators;

internal static class DbContextBindingAnalyzer
{
    private readonly record struct BoundRegistryInput
    {
        public required INamedTypeSymbol RegistrySymbol { get; init; }
        public required bool ReadOnly { get; init; }
        public required bool Pluralize { get; init; }
        public required SourceLocationInfo? Location { get; init; }
    }

    private readonly record struct ItemOverrideInput
    {
        public required INamedTypeSymbol EntitySymbol { get; init; }
        public required string EntityFullName { get; init; }
        public required bool HasReadOnly { get; init; }
        public required bool ReadOnly { get; init; }
        public required bool HasPluralize { get; init; }
        public required bool Pluralize { get; init; }
        public required bool Exclude { get; init; }
        public required SourceLocationInfo? Location { get; init; }
    }

    private readonly record struct ExistingMembersInfo
    {
        public required HashSet<string> EntityPropertyTypes { get; init; }
        public required HashSet<string> MemberNames { get; init; }
    }

    private readonly record struct WiringResult
    {
        public required bool GenerateConstructor { get; init; }
        public required bool GenerateOnModelCreating { get; init; }
        public required string? ExistingSchemaMemberName { get; init; }
        public required EfCoreProviderKind ProviderKind { get; init; }
    }

    public static EquatableArray<PendingDiagnostic> AnalyzeOrphanItemClass(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol classSymbol)
        {
            return EquatableArray<PendingDiagnostic>.Empty;
        }

        var compilation = ctx.SemanticModel.Compilation;
        var bindAttrDef = ManifestDiscoveryCache.GetWellKnownSymbols(compilation).BindEntityRegistry;
        if (bindAttrDef is not null &&
            classSymbol.GetAttributes().Any(a =>
                a.AttributeClass is { IsGenericType: true } ac &&
                SymbolEqualityComparer.Default.Equals(ac.OriginalDefinition, bindAttrDef)))
        {
            return EquatableArray<PendingDiagnostic>.Empty;
        }

        var builder = ImmutableArray.CreateBuilder<PendingDiagnostic>();
        foreach (var attr in ctx.Attributes)
        {
            if (attr.AttributeClass is not { IsGenericType: true, TypeArguments.Length: 1 } ac ||
                ac.TypeArguments[0].TypeKind == TypeKind.Error)
            {
                continue;
            }

            var entityName = ac.TypeArguments[0].Name;
            var loc = SourceLocationInfo.From(
                attr.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? classSymbol.Locations.FirstOrDefault());

            builder.Add(new PendingDiagnostic(
                DiagnosticIds.OrphanEntityRegistryItem,
                loc,
                entityName,
                classSymbol.Name,
                "requires at least one [BindEntityRegistry<TRegistry>] attribute on this class"));
        }

        return new EquatableArray<PendingDiagnostic>(builder.ToImmutable());
    }

    public static BoundDbContextSnapshot? AnalyzeBoundDbContext(
        GeneratorAttributeSyntaxContext ctx,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ctx.TargetSymbol is not INamedTypeSymbol dbContextSymbol)
        {
            return null;
        }

        var compilation = ctx.SemanticModel.Compilation;
        var wellKnown = ManifestDiscoveryCache.GetWellKnownSymbols(compilation);
        var dbContextBase = wellKnown.DbContext;
        var bindAttrDef = wellKnown.BindEntityRegistry;
        if (dbContextBase is null || bindAttrDef is null)
        {
            return null;
        }

        // Deduplicate partial declarations without blocking incrementality via .Collect():
        // process only the declaration holding the canonical first [BindEntityRegistry] attribute.
        var firstAttrRef = dbContextSymbol.GetAttributes()
            .FirstOrDefault(a => a.AttributeClass is { IsGenericType: true } ac &&
                                 SymbolEqualityComparer.Default.Equals(ac.OriginalDefinition, bindAttrDef))
            ?.ApplicationSyntaxReference;
        if (firstAttrRef is not null &&
            ctx.Attributes.Length > 0 &&
            ctx.Attributes[0].ApplicationSyntaxReference is { } currentAttrRef &&
            (firstAttrRef.SyntaxTree != currentAttrRef.SyntaxTree ||
             firstAttrRef.Span != currentAttrRef.Span))
        {
            return null;
        }

        var diagnostics = ImmutableArray.CreateBuilder<PendingDiagnostic>();
        var typeLocation = SourceLocationInfo.From(dbContextSymbol.Locations.FirstOrDefault());

        if (!ValidateDbContextDeclaration(dbContextSymbol, dbContextBase, typeLocation, diagnostics))
        {
            return CreateInvalidSnapshot(dbContextSymbol, typeLocation, diagnostics.ToImmutable());
        }

        var boundRegistries = ParseBoundRegistries(dbContextSymbol, bindAttrDef, typeLocation, diagnostics);
        var itemAttrDef = wellKnown.EntityRegistryItem;
        var itemOverrides = ParseItemOverrides(dbContextSymbol, itemAttrDef, typeLocation, diagnostics);
        var existingMembers = InspectExistingMembers(compilation, dbContextSymbol, dbContextBase);
        var wiring = AnalyzeWiring(compilation, wellKnown, dbContextSymbol, dbContextBase, typeLocation, diagnostics, cancellationToken);

        var defaultRegAttr = wellKnown.EntityRegistry;
        var genericRegAttr = wellKnown.GenericEntityRegistry;
        var replaceAttrDef = wellKnown.ReplaceEntity;
        var boundGroups = ImmutableArray.CreateBuilder<BoundRegistryGroupInfo>(boundRegistries.Count);
        var declaredReplacements = ImmutableArray.CreateBuilder<EntityReplacementPair>();
        foreach (var reg in boundRegistries)
        {
            if (replaceAttrDef is not null)
            {
                foreach (var attr in reg.RegistrySymbol.GetAttributes())
                {
                    if (attr.AttributeClass is { IsGenericType: true, TypeArguments.Length: 2 } ac &&
                        SymbolEqualityComparer.Default.Equals(ac.OriginalDefinition, replaceAttrDef) &&
                        ac.TypeArguments[0] is INamedTypeSymbol stubSym &&
                        ac.TypeArguments[1] is INamedTypeSymbol ownerSym &&
                        stubSym.TypeKind != TypeKind.Error &&
                        ownerSym.TypeKind != TypeKind.Error &&
                        !SymbolEqualityComparer.Default.Equals(stubSym, ownerSym))
                    {
                        declaredReplacements.Add(new EntityReplacementPair
                        {
                            StubFullTypeName = stubSym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                            OwnerFullTypeName = ownerSym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
                        });
                    }
                }
            }

            var groupFullName = ResolveRegistryGroupFullName(defaultRegAttr, genericRegAttr, reg.RegistrySymbol);
            if (groupFullName is null)
            {
                diagnostics.Add(new PendingDiagnostic(
                    DiagnosticIds.DbContextMissingSchemaWiring,
                    typeLocation,
                    dbContextSymbol.Name,
                    $"binds registry '{reg.RegistrySymbol.Name}' which is not decorated with [EntityRegistry] or [EntityRegistry<TGroup>]; add [EntityRegistry] to '{reg.RegistrySymbol.Name}' or remove [BindEntityRegistry<{reg.RegistrySymbol.Name}>]",
                    ReasonCode: "UnmarkedRegistry"));
                continue;
            }

            boundGroups.Add(new BoundRegistryGroupInfo
            {
                GroupFullName = groupFullName,
                ReadOnly = reg.ReadOnly,
                Pluralize = reg.Pluralize
            });
        }

        var overrideSnapshots = ImmutableArray.CreateBuilder<ItemOverrideSnapshot>(itemOverrides.Count);
        foreach (var ov in itemOverrides.Values)
        {
            overrideSnapshots.Add(new ItemOverrideSnapshot
            {
                EntityFullName = ov.EntityFullName,
                EntitySimpleName = ov.EntitySymbol.Name,
                HasReadOnly = ov.HasReadOnly,
                ReadOnly = ov.ReadOnly,
                HasPluralize = ov.HasPluralize,
                Pluralize = ov.Pluralize,
                Exclude = ov.Exclude,
                Location = ov.Location
            });
        }

        return new BoundDbContextSnapshot
        {
            HintName = BuildHintName(dbContextSymbol),
            SimpleName = dbContextSymbol.Name,
            Namespace = GeneratorConstants.FormatNamespace(dbContextSymbol.ContainingNamespace),
            TypeLocation = typeLocation,
            ContainingTypeDeclarations = new EquatableArray<string>(RoslynSymbolHelper.FormatContainingTypeDeclarations(dbContextSymbol)),
            BoundGroups = new EquatableArray<BoundRegistryGroupInfo>(boundGroups.ToImmutable()),
            DeclaredReplacements = new EquatableArray<EntityReplacementPair>(declaredReplacements.ToImmutable()),
            ItemOverrides = new EquatableArray<ItemOverrideSnapshot>(overrideSnapshots.ToImmutable()),
            ExistingEntityPropertyTypes = new EquatableArray<string>([.. existingMembers.EntityPropertyTypes.OrderBy(static x => x, StringComparer.Ordinal)]),
            ExistingMemberNames = new EquatableArray<string>([.. existingMembers.MemberNames.OrderBy(static x => x, StringComparer.Ordinal)]),
            GenerateConstructor = wiring.GenerateConstructor,
            GenerateOnModelCreating = wiring.GenerateOnModelCreating,
            ExistingSchemaMemberName = wiring.ExistingSchemaMemberName,
            ProviderKind = wiring.ProviderKind,
            InitialDiagnostics = new EquatableArray<PendingDiagnostic>(diagnostics.ToImmutable()),
            IsInvalidDeclaration = false,
            IsPubliclyAccessible = IsExposedOutsideAssembly(dbContextSymbol)
        };
    }

    private static bool IsExposedOutsideAssembly(INamedTypeSymbol typeSymbol)
    {
        for (INamedTypeSymbol? current = typeSymbol; current is not null; current = current.ContainingType)
        {
            if (current.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ValidateDbContextDeclaration(
        INamedTypeSymbol dbContextSymbol,
        INamedTypeSymbol dbContextBase,
        SourceLocationInfo? typeLocation,
        ImmutableArray<PendingDiagnostic>.Builder diagnostics)
    {
        var isPartial = RoslynSymbolHelper.AreAllDeclarationsPartial(dbContextSymbol);
        var inheritsDbContext = RoslynSymbolHelper.InheritsFrom(dbContextSymbol, dbContextBase);
        if (dbContextSymbol.IsSealed &&
            isPartial &&
            inheritsDbContext &&
            !dbContextSymbol.IsAbstract &&
            !SharedRoslynHelpers.HasGenericTypeInHierarchy(dbContextSymbol) &&
            !dbContextSymbol.IsRecord &&
            !SharedRoslynHelpers.HasFileLocalModifier(dbContextSymbol))
        {
            return true;
        }

        diagnostics.Add(new PendingDiagnostic(DiagnosticIds.DbContextMustBeSealedPartial, typeLocation, dbContextSymbol.ToDisplayString()));
        return false;
    }

    private static List<BoundRegistryInput> ParseBoundRegistries(
        INamedTypeSymbol dbContextSymbol,
        INamedTypeSymbol bindAttrDef,
        SourceLocationInfo? typeLocation,
        ImmutableArray<PendingDiagnostic>.Builder diagnostics)
    {
        var boundRegistries = new List<BoundRegistryInput>();
        var seenRegistryNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var attr in dbContextSymbol.GetAttributes())
        {
            if (attr.AttributeClass is not { IsGenericType: true, TypeArguments.Length: 1 } ac ||
                !SymbolEqualityComparer.Default.Equals(ac.OriginalDefinition, bindAttrDef) ||
                ac.TypeArguments[0] is not INamedTypeSymbol regSymbol ||
                regSymbol.TypeKind == TypeKind.Error)
            {
                continue;
            }

            var attrLoc = SourceLocationInfo.From(attr.ApplicationSyntaxReference?.GetSyntax().GetLocation()) ?? typeLocation;
            var regFullName = regSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            if (!seenRegistryNames.Add(regFullName))
            {
                diagnostics.Add(new PendingDiagnostic(DiagnosticIds.DuplicateDbContextBindingAttribute, attrLoc, KnownNames.Attributes.BindEntityRegistryDisplay, regSymbol.Name, dbContextSymbol.Name));
                continue;
            }

            var readOnly = RoslynSymbolHelper.GetNamedBool(attr, KnownNames.AttributeProperties.ReadOnly, out _);
            var pluralizeVal = RoslynSymbolHelper.GetNamedBool(attr, KnownNames.AttributeProperties.Pluralize, out var hasPluralize);
            var pluralize = !hasPluralize || pluralizeVal;
            boundRegistries.Add(new BoundRegistryInput
            {
                RegistrySymbol = regSymbol,
                ReadOnly = readOnly,
                Pluralize = pluralize,
                Location = attrLoc
            });
        }

        return boundRegistries;
    }

    private static Dictionary<string, ItemOverrideInput> ParseItemOverrides(
        INamedTypeSymbol dbContextSymbol,
        INamedTypeSymbol? itemAttrDef,
        SourceLocationInfo? typeLocation,
        ImmutableArray<PendingDiagnostic>.Builder diagnostics)
    {
        var itemOverrides = new Dictionary<string, ItemOverrideInput>(StringComparer.Ordinal);
        if (itemAttrDef is null)
        {
            return itemOverrides;
        }

        foreach (var attr in dbContextSymbol.GetAttributes())
        {
            if (attr.AttributeClass is not { IsGenericType: true, TypeArguments.Length: 1 } ac ||
                !SymbolEqualityComparer.Default.Equals(ac.OriginalDefinition, itemAttrDef) ||
                ac.TypeArguments[0] is not INamedTypeSymbol entitySymbol ||
                entitySymbol.TypeKind == TypeKind.Error)
            {
                continue;
            }

            var attrLoc = SourceLocationInfo.From(attr.ApplicationSyntaxReference?.GetSyntax().GetLocation()) ?? typeLocation;
            var entityFullName = entitySymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

            var readOnlyVal = RoslynSymbolHelper.GetNamedBool(attr, KnownNames.AttributeProperties.ReadOnly, out var hasReadOnly);
            var pluralizeVal = RoslynSymbolHelper.GetNamedBool(attr, KnownNames.AttributeProperties.Pluralize, out var hasPluralize);
            var excludeVal = RoslynSymbolHelper.GetNamedBool(attr, KnownNames.AttributeProperties.Exclude, out _);

            if (excludeVal && (hasReadOnly || hasPluralize))
            {
                diagnostics.Add(new PendingDiagnostic(DiagnosticIds.InvalidRegistryItemCombination, attrLoc, entitySymbol.Name, dbContextSymbol.Name));
                continue;
            }

            if (itemOverrides.ContainsKey(entityFullName))
            {
                diagnostics.Add(new PendingDiagnostic(DiagnosticIds.DuplicateDbContextBindingAttribute, attrLoc, KnownNames.Attributes.EntityRegistryItemDisplay, entitySymbol.Name, dbContextSymbol.Name));
                continue;
            }

            itemOverrides[entityFullName] = new ItemOverrideInput
            {
                EntitySymbol = entitySymbol,
                EntityFullName = entityFullName,
                HasReadOnly = hasReadOnly,
                ReadOnly = readOnlyVal,
                HasPluralize = hasPluralize,
                Pluralize = pluralizeVal,
                Exclude = excludeVal,
                Location = attrLoc
            };
        }

        return itemOverrides;
    }

    private static ExistingMembersInfo InspectExistingMembers(
        Compilation compilation,
        INamedTypeSymbol dbContextSymbol,
        INamedTypeSymbol dbContextBase)
    {
        var wellKnown = ManifestDiscoveryCache.GetWellKnownSymbols(compilation);
        var dbSetDef = wellKnown.DbSet;
        var queryableDef = wellKnown.Queryable;
        var existingEntityProps = new HashSet<string>(StringComparer.Ordinal);
        var existingMemberNames = new HashSet<string>(StringComparer.Ordinal)
        {
            dbContextSymbol.Name
        };

        var current = dbContextSymbol;
        var isDerived = false;
        var reachedDbContextBase = false;
        while (current is not null)
        {
            if (SymbolEqualityComparer.Default.Equals(current, dbContextBase))
            {
                reachedDbContextBase = true;
            }

            foreach (var member in current.GetMembers())
            {
                if (member.IsImplicitlyDeclared)
                {
                    continue;
                }

                if (isDerived && !compilation.IsSymbolAccessibleWithin(member, dbContextSymbol))
                {
                    continue;
                }

                existingMemberNames.Add(member.Name);

                if (!reachedDbContextBase &&
                    member is IPropertySymbol prop &&
                    !prop.IsStatic &&
                    !prop.IsIndexer &&
                    prop.Type is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } propType &&
                    ((dbSetDef is not null && SymbolEqualityComparer.Default.Equals(propType.OriginalDefinition, dbSetDef)) ||
                     (queryableDef is not null &&
                      prop.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal &&
                      SymbolEqualityComparer.Default.Equals(propType.OriginalDefinition, queryableDef))))
                {
                    existingEntityProps.Add(propType.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
                }
            }

            current = current.BaseType;
            isDerived = true;
        }

        return new ExistingMembersInfo
        {
            EntityPropertyTypes = existingEntityProps,
            MemberNames = existingMemberNames
        };
    }

    public static DbContextBindingModel FinalizeModel(
        BoundDbContextEmitInput snapshot,
        EquatableArray<LocalDiscoveredEntity> localDefault,
        EquatableArray<LocalDiscoveredEntity> localGrouped,
        EquatableArray<EquatableArray<LocalDiscoveredEntity>> crossAssemblyEntities)
    {
        if (snapshot.IsInvalidDeclaration)
        {
            return new DbContextBindingModel
            {
                HintName = snapshot.HintName,
                SimpleName = snapshot.SimpleName,
                Namespace = null,
                ContainingTypeDeclarations = EquatableArray<string>.Empty,
                Properties = EquatableArray<GeneratedDbContextProperty>.Empty,
                BoundEntityTypeNames = EquatableArray<string>.Empty,
                GenerateConstructor = false,
                GenerateOnModelCreating = false,
                ExistingSchemaMemberName = null,
                ProviderKind = EfCoreProviderKind.None,
                DeferredDiagnostics = EquatableArray<DeferredPendingDiagnostic>.Empty
            };
        }

        var diagnostics = ImmutableArray.CreateBuilder<DeferredPendingDiagnostic>();

        var boundGroupSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reg in snapshot.BoundGroups)
        {
            boundGroupSet.Add(reg.GroupFullName);
        }

        var entitiesByGroup = new Dictionary<string, Dictionary<string, LocalDiscoveredEntity>>(boundGroupSet.Count, StringComparer.Ordinal);
        void IndexEntities(EquatableArray<LocalDiscoveredEntity> items)
        {
            if (boundGroupSet.Count == 0)
            {
                return;
            }

            foreach (var item in items)
            {
                if (!boundGroupSet.Contains(item.GroupFullName))
                {
                    continue;
                }

                if (!entitiesByGroup.TryGetValue(item.GroupFullName, out var dict))
                {
                    dict = new Dictionary<string, LocalDiscoveredEntity>(StringComparer.Ordinal);
                    entitiesByGroup[item.GroupFullName] = dict;
                }

                dict[item.FullTypeName] = item;
            }
        }

        foreach (var asmEntities in crossAssemblyEntities)
        {
            IndexEntities(asmEntities);
        }
        IndexEntities(localDefault);
        IndexEntities(localGrouped);

        var itemOverrides = new Dictionary<string, ItemOverrideEmitSnapshot>(StringComparer.Ordinal);
        foreach (var ov in snapshot.ItemOverrides)
        {
            itemOverrides[ov.EntityFullName] = ov;
        }

        var existingEntityProps = new HashSet<string>(snapshot.ExistingEntityPropertyTypes, StringComparer.Ordinal);
        var existingMemberNames = new HashSet<string>(snapshot.ExistingMemberNames, StringComparer.Ordinal);
        var matchedOverrideKeys = new HashSet<string>(StringComparer.Ordinal);
        var seenEntities = new HashSet<string>(StringComparer.Ordinal);
        var usedPropertyNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var generatedProps = ImmutableArray.CreateBuilder<GeneratedDbContextProperty>();
        var boundEntityTypeNames = ImmutableArray.CreateBuilder<string>();

        var candidateEntries = new List<(BoundRegistryGroupInfo Reg, LocalDiscoveredEntity Entity, bool HasOverride, ItemOverrideEmitSnapshot ItemOverride)>();
        var includedEntities = new HashSet<string>(existingEntityProps, StringComparer.Ordinal);

        foreach (var reg in snapshot.BoundGroups)
        {
            if (!entitiesByGroup.TryGetValue(reg.GroupFullName, out var groupMap))
            {
                continue;
            }

            foreach (var entity in groupMap.Values.OrderBy(static e => e.FullTypeName, StringComparer.Ordinal))
            {
                if (!seenEntities.Add(entity.FullTypeName))
                {
                    continue;
                }

                var hasOverride = itemOverrides.TryGetValue(entity.FullTypeName, out var itemOverride);
                if (hasOverride)
                {
                    matchedOverrideKeys.Add(entity.FullTypeName);
                }

                if (hasOverride && itemOverride.Exclude)
                {
                    continue;
                }

                includedEntities.Add(entity.FullTypeName);
                candidateEntries.Add((reg, entity, hasOverride, itemOverride));
            }
        }

        Dictionary<string, string>? replacementMap = null;
        if (snapshot.DeclaredReplacements.Length > 0)
        {
            replacementMap = new Dictionary<string, string>(snapshot.DeclaredReplacements.Length, StringComparer.Ordinal);
            foreach (var pair in snapshot.DeclaredReplacements)
            {
                if (!replacementMap.TryGetValue(pair.StubFullTypeName, out var existingOwner))
                {
                    replacementMap[pair.StubFullTypeName] = pair.OwnerFullTypeName;
                }
                else if (!string.Equals(existingOwner, pair.OwnerFullTypeName, StringComparison.Ordinal))
                {
                    diagnostics.Add(new DeferredPendingDiagnostic
                    {
                        DiagnosticId = DiagnosticIds.InvalidEntityReplacement,
                        Arg0 = $"Conflicting [ReplaceEntity] mappings for '{GeneratorConstants.StripGlobalPrefix(pair.StubFullTypeName)}' on '{snapshot.SimpleName}': '{GeneratorConstants.StripGlobalPrefix(existingOwner)}' vs '{GeneratorConstants.StripGlobalPrefix(pair.OwnerFullTypeName)}'."
                    });
                }
            }

            var (cyclicStubs, cycles) = RoslynSymbolHelper.FindCyclicReplacementStubs(replacementMap);
            foreach (var cycle in cycles)
            {
                var chain = string.Join(" -> ", cycle.Select(GeneratorConstants.StripGlobalPrefix)) +
                            " -> " + GeneratorConstants.StripGlobalPrefix(cycle[0]);
                diagnostics.Add(new DeferredPendingDiagnostic
                {
                    DiagnosticId = DiagnosticIds.InvalidEntityReplacement,
                    Arg0 = $"Cyclic [ReplaceEntity] mapping detected on '{snapshot.SimpleName}': {chain}."
                });
            }

            foreach (var cyclicStub in cyclicStubs)
            {
                replacementMap.Remove(cyclicStub);
            }
        }

        bool IsReplacedByIncludedOwner(string stubFullTypeName)
        {
            if (replacementMap is null || existingEntityProps.Contains(stubFullTypeName))
            {
                return false;
            }

            var current = stubFullTypeName;
            HashSet<string>? visited = null;
            while (replacementMap.TryGetValue(current, out var owner))
            {
                visited ??= [stubFullTypeName];
                if (!visited.Add(owner))
                {
                    break;
                }

                if (includedEntities.Contains(owner) || existingEntityProps.Contains(owner))
                {
                    return true;
                }

                current = owner;
            }

            return false;
        }

        foreach (var (reg, entity, hasOverride, itemOverride) in candidateEntries)
        {
            if (IsReplacedByIncludedOwner(entity.FullTypeName))
            {
                continue;
            }

            boundEntityTypeNames.Add(entity.FullTypeName);

            if (existingEntityProps.Contains(entity.FullTypeName))
            {
                continue;
            }

            var isReadOnly = hasOverride && itemOverride.HasReadOnly
                ? itemOverride.ReadOnly
                : reg.ReadOnly || entity.MarkedReadOnly;

            var shouldPluralize = hasOverride && itemOverride.HasPluralize
                ? itemOverride.Pluralize
                : reg.Pluralize;

            var propName = shouldPluralize
                ? EnglishPluralizer.PluralizeIdentifier(entity.SimpleName)
                : entity.SimpleName;

            if (existingMemberNames.Contains(propName))
            {
                diagnostics.Add(new DeferredPendingDiagnostic
                {
                    DiagnosticId = DiagnosticIds.DbContextPropertyNameCollision,
                    Arg0 = propName,
                    Arg1 = entity.SimpleName,
                    Arg2 = snapshot.SimpleName,
                    Arg3 = $"an existing member '{propName}'"
                });
                continue;
            }

            if (usedPropertyNames.TryGetValue(propName, out var otherEntity))
            {
                diagnostics.Add(new DeferredPendingDiagnostic
                {
                    DiagnosticId = DiagnosticIds.DbContextPropertyNameCollision,
                    Arg0 = propName,
                    Arg1 = entity.SimpleName,
                    Arg2 = snapshot.SimpleName,
                    Arg3 = $"another bound entity '{otherEntity}'"
                });
                continue;
            }

            usedPropertyNames[propName] = entity.SimpleName;
            generatedProps.Add(new GeneratedDbContextProperty
            {
                EntityFullTypeName = entity.FullTypeName,
                PropertyName = propName,
                IsReadOnly = isReadOnly,
                IsInternal = snapshot.IsPubliclyAccessible && !entity.IsPubliclyAccessible
            });
        }

        // Also include manually declared DbSet<T> / IQueryable<T> entity properties on the DbContext
        // (e.g. read-only cross-module twins such as IQueryable<AcmUser> => Set<AcmUser>().AsNoTracking())
        // when T is marked with [Entity] / [Entity<TGroup>].
        var candidateManualTypes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var existingEntityType in existingEntityProps)
        {
            if (!seenEntities.Contains(existingEntityType))
            {
                candidateManualTypes.Add(existingEntityType);
            }
        }

        if (candidateManualTypes.Count > 0)
        {
            var matchedManualTypes = new HashSet<string>(StringComparer.Ordinal);
            void MatchManual(EquatableArray<LocalDiscoveredEntity> items)
            {
                foreach (var item in items)
                {
                    if (candidateManualTypes.Contains(item.FullTypeName))
                    {
                        matchedManualTypes.Add(item.FullTypeName);
                    }
                }
            }

            foreach (var asmEntities in crossAssemblyEntities)
            {
                if (matchedManualTypes.Count == candidateManualTypes.Count) break;
                MatchManual(asmEntities);
            }
            if (matchedManualTypes.Count < candidateManualTypes.Count) MatchManual(localDefault);
            if (matchedManualTypes.Count < candidateManualTypes.Count) MatchManual(localGrouped);

            foreach (var existingEntityType in existingEntityProps)
            {
                if (seenEntities.Contains(existingEntityType) || !matchedManualTypes.Contains(existingEntityType))
                {
                    continue;
                }

                if (itemOverrides.TryGetValue(existingEntityType, out var itemOverride) && itemOverride.Exclude)
                {
                    matchedOverrideKeys.Add(existingEntityType);
                    continue;
                }

                seenEntities.Add(existingEntityType);
                boundEntityTypeNames.Add(existingEntityType);
            }
        }

        foreach (var kv in itemOverrides)
        {
            if (!matchedOverrideKeys.Contains(kv.Key))
            {
                diagnostics.Add(new DeferredPendingDiagnostic
                {
                    DiagnosticId = DiagnosticIds.OrphanEntityRegistryItem,
                    LocationEntityFullName = kv.Key,
                    Arg0 = kv.Value.EntitySimpleName,
                    Arg1 = snapshot.SimpleName,
                    Arg2 = "targets an entity not found in any bound [BindEntityRegistry<TRegistry>] on this class"
                });
            }
        }

        return new DbContextBindingModel
        {
            HintName = snapshot.HintName,
            SimpleName = snapshot.SimpleName,
            Namespace = snapshot.Namespace,
            ContainingTypeDeclarations = snapshot.ContainingTypeDeclarations,
            Properties = new EquatableArray<GeneratedDbContextProperty>(
                generatedProps.OrderBy(static p => p.PropertyName, StringComparer.Ordinal).ToImmutableArray()),
            BoundEntityTypeNames = new EquatableArray<string>(
                boundEntityTypeNames.OrderBy(static t => t, StringComparer.Ordinal).ToImmutableArray()),
            GenerateConstructor = snapshot.GenerateConstructor,
            GenerateOnModelCreating = snapshot.GenerateOnModelCreating,
            ExistingSchemaMemberName = snapshot.ExistingSchemaMemberName,
            ProviderKind = snapshot.ProviderKind,
            DeferredDiagnostics = new EquatableArray<DeferredPendingDiagnostic>(diagnostics.ToImmutable())
        };
    }

    private static WiringResult AnalyzeWiring(
        Compilation compilation,
        CompilationWellKnownSymbols wellKnown,
        INamedTypeSymbol dbContextSymbol,
        INamedTypeSymbol dbContextBase,
        SourceLocationInfo? typeLocation,
        ImmutableArray<PendingDiagnostic>.Builder diagnostics,
        CancellationToken cancellationToken)
    {
        var databaseModelSymbol = wellKnown.DatabaseModel;
        if (databaseModelSymbol is null)
        {
            return new WiringResult
            {
                GenerateConstructor = false,
                GenerateOnModelCreating = false,
                ExistingSchemaMemberName = null,
                ProviderKind = EfCoreProviderKind.None
            };
        }

        var modelBuilderSymbol = wellKnown.ModelBuilder;
        var hasExplicitConstructor = dbContextSymbol.InstanceConstructors.Any(static c => !c.IsImplicitlyDeclared);
        var existingOnModelCreating = FindCustomOnModelCreating(dbContextSymbol, dbContextBase, modelBuilderSymbol);
        var existingSchemaMember = FindAccessibleDatabaseModelMember(compilation, dbContextSymbol, databaseModelSymbol);

        if (!hasExplicitConstructor && existingOnModelCreating is null)
        {
            var canGenerateCtor = HasCompatibleBaseOptionsConstructor(compilation, dbContextSymbol, dbContextBase, wellKnown);
            if (!canGenerateCtor)
            {
                if (existingSchemaMember is not null)
                {
                    var providerKindExisting = ResolveProviderBridge(compilation, dbContextSymbol.Name, typeLocation, diagnostics);
                    return new WiringResult
                    {
                        GenerateConstructor = false,
                        GenerateOnModelCreating = providerKindExisting != EfCoreProviderKind.None,
                        ExistingSchemaMemberName = existingSchemaMember,
                        ProviderKind = providerKindExisting
                    };
                }

                diagnostics.Add(new PendingDiagnostic(
                    DiagnosticIds.DbContextMissingSchemaWiring,
                    typeLocation,
                    dbContextSymbol.Name,
                    "inherits a base DbContext without an accessible 1-parameter DbContextOptions constructor, so constructor auto-wiring was skipped; declare a constructor accepting DbMigratorModel and wire OnModelCreating",
                    ReasonCode: "MissingBaseOptionsCtor"));
                return new WiringResult
                {
                    GenerateConstructor = false,
                    GenerateOnModelCreating = false,
                    ExistingSchemaMemberName = null,
                    ProviderKind = EfCoreProviderKind.None
                };
            }

            var providerKind = ResolveProviderBridge(compilation, dbContextSymbol.Name, typeLocation, diagnostics);
            var hasProvider = providerKind != EfCoreProviderKind.None;
            return new WiringResult
            {
                GenerateConstructor = hasProvider,
                GenerateOnModelCreating = hasProvider,
                ExistingSchemaMemberName = null,
                ProviderKind = providerKind
            };
        }

        if (hasExplicitConstructor && existingOnModelCreating is null)
        {
            if (existingSchemaMember is not null)
            {
                var providerKind = ResolveProviderBridge(compilation, dbContextSymbol.Name, typeLocation, diagnostics);
                return new WiringResult
                {
                    GenerateConstructor = false,
                    GenerateOnModelCreating = providerKind != EfCoreProviderKind.None,
                    ExistingSchemaMemberName = existingSchemaMember,
                    ProviderKind = providerKind
                };
            }

            diagnostics.Add(new PendingDiagnostic(
                DiagnosticIds.DbContextMissingSchemaWiring,
                typeLocation,
                dbContextSymbol.Name,
                "declares a custom constructor without a DbMigratorModel field or property, so OnModelCreating was not auto-generated; override OnModelCreating and call modelBuilder.ApplyDatabaseModelForPostgreSql(schema) or modelBuilder.ApplyDatabaseModelForOracle(schema)",
                ReasonCode: "MissingModel"));
            return new WiringResult
            {
                GenerateConstructor = false,
                GenerateOnModelCreating = false,
                ExistingSchemaMemberName = null,
                ProviderKind = EfCoreProviderKind.None
            };
        }

        if (existingOnModelCreating is not null && !CallsApplyDatabaseModel(compilation, existingOnModelCreating, dbContextBase, cancellationToken))
        {
            var methodLoc = SourceLocationInfo.From(existingOnModelCreating.Locations.FirstOrDefault()) ?? typeLocation;
            diagnostics.Add(new PendingDiagnostic(
                DiagnosticIds.DbContextMissingSchemaWiring,
                methodLoc,
                dbContextSymbol.Name,
                "overrides OnModelCreating without calling ApplyDatabaseModelForPostgreSql(...) or ApplyDatabaseModelForOracle(...); bound entity schemas may not be applied to EF Core",
                ReasonCode: "MissingApplyCall"));
        }

        return new WiringResult
        {
            GenerateConstructor = false,
            GenerateOnModelCreating = false,
            ExistingSchemaMemberName = existingSchemaMember,
            ProviderKind = EfCoreProviderKind.None
        };
    }

    private static EfCoreProviderKind ResolveProviderBridge(
        Compilation compilation,
        string dbContextName,
        SourceLocationInfo? typeLocation,
        ImmutableArray<PendingDiagnostic>.Builder diagnostics)
    {
        var wellKnown = ManifestDiscoveryCache.GetWellKnownSymbols(compilation);
        var hasPostgres = wellKnown.PostgresBridge is not null;
        var hasOracle = wellKnown.OracleBridge is not null;

        if (hasPostgres && !hasOracle)
        {
            return EfCoreProviderKind.PostgreSql;
        }

        if (hasOracle && !hasPostgres)
        {
            return EfCoreProviderKind.Oracle;
        }

        if (hasPostgres && hasOracle)
        {
            diagnostics.Add(new PendingDiagnostic(
                DiagnosticIds.DbContextMissingEfCoreProviderBridge,
                typeLocation,
                dbContextName,
                "cannot auto-select an EF Core provider bridge because both SharpPersistence.Migrator.EfCore.PostgreSql and SharpPersistence.Migrator.EfCore.Oracle are referenced; override OnModelCreating and call ApplyDatabaseModelForPostgreSql(...) or ApplyDatabaseModelForOracle(...) explicitly"));
            return EfCoreProviderKind.None;
        }

        diagnostics.Add(new PendingDiagnostic(
            DiagnosticIds.DbContextMissingEfCoreProviderBridge,
            typeLocation,
            dbContextName,
            "cannot generate OnModelCreating because no EF Core provider bridge package is referenced; install SharpPersistence.Migrator.EfCore.PostgreSql or SharpPersistence.Migrator.EfCore.Oracle"));
        return EfCoreProviderKind.None;
    }

    private static IMethodSymbol? FindCustomOnModelCreating(
        INamedTypeSymbol dbContextSymbol,
        INamedTypeSymbol dbContextBase,
        INamedTypeSymbol? modelBuilderSymbol)
    {
        if (modelBuilderSymbol is null)
        {
            return null;
        }

        // Walk derived class and any custom BaseDbContext<T> up to (but excluding) EF Core's DbContext
        var current = dbContextSymbol;
        while (current is not null && !SymbolEqualityComparer.Default.Equals(current, dbContextBase))
        {
            foreach (var member in current.GetMembers(KnownNames.Methods.OnModelCreating))
            {
                if (member is IMethodSymbol method &&
                    !method.IsImplicitlyDeclared &&
                    method.Parameters.Length == 1 &&
                    SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, modelBuilderSymbol))
                {
                    return method;
                }
            }

            current = current.BaseType;
        }

        return null;
    }

    private static bool HasCompatibleBaseOptionsConstructor(
        Compilation compilation,
        INamedTypeSymbol dbContextSymbol,
        INamedTypeSymbol dbContextBase,
        CompilationWellKnownSymbols wellKnown)
    {
        var baseType = dbContextSymbol.BaseType;
        if (baseType is null)
        {
            return false;
        }

        if (SymbolEqualityComparer.Default.Equals(baseType, dbContextBase))
        {
            return true;
        }

        var nonGenericOpts = wellKnown.DbContextOptions;
        var genericOpts = wellKnown.GenericDbContextOptions;

        foreach (var ctor in baseType.InstanceConstructors)
        {
            if (ctor.Parameters.Length == 0)
            {
                continue;
            }

            // Allow a 1-parameter options ctor or one whose trailing parameters are all optional.
            var trailingOptional = true;
            for (var i = 1; i < ctor.Parameters.Length; i++)
            {
                if (!ctor.Parameters[i].IsOptional)
                {
                    trailingOptional = false;
                    break;
                }
            }

            if (!trailingOptional || !compilation.IsSymbolAccessibleWithin(ctor, dbContextSymbol))
            {
                continue;
            }

            var paramType = ctor.Parameters[0].Type;
            if (nonGenericOpts is not null && SymbolEqualityComparer.Default.Equals(paramType, nonGenericOpts))
            {
                return true;
            }

            if (genericOpts is not null &&
                paramType is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } namedParam &&
                SymbolEqualityComparer.Default.Equals(namedParam.OriginalDefinition, genericOpts) &&
                SymbolEqualityComparer.Default.Equals(namedParam.TypeArguments[0], dbContextSymbol))
            {
                return true;
            }
        }

        return false;
    }

    private static bool CallsApplyDatabaseModel(
        Compilation compilation,
        IMethodSymbol onModelCreatingMethod,
        INamedTypeSymbol dbContextBase,
        CancellationToken cancellationToken)
    {
        var visited = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        var queue = new Queue<IMethodSymbol>();
        queue.Enqueue(onModelCreatingMethod);
        Dictionary<SyntaxTree, SemanticModel>? semanticModels = null;

        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = queue.Dequeue();
            if (SymbolEqualityComparer.Default.Equals(current.ContainingType, dbContextBase) ||
                !visited.Add(current))
            {
                continue;
            }

            // If inherited from a metadata-only referenced assembly (no syntax refs), assume base class handles wiring.
            if (current.DeclaringSyntaxReferences.IsDefaultOrEmpty)
            {
                return true;
            }

            var callsBaseOnModelCreating = false;
            foreach (var syntaxRef in current.DeclaringSyntaxReferences)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var syntax = syntaxRef.GetSyntax(cancellationToken);
                foreach (var node in syntax.DescendantNodes())
                {
                    if (node is not InvocationExpressionSyntax inv)
                    {
                        continue;
                    }

                    var invokedName = inv.Expression switch
                    {
                        MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                        MemberBindingExpressionSyntax mb => mb.Name.Identifier.ValueText,
                        IdentifierNameSyntax id => id.Identifier.ValueText,
                        _ => null
                    };
                    if (string.Equals(invokedName, KnownNames.Methods.ApplyDatabaseModelForPostgreSql, StringComparison.Ordinal) ||
                        string.Equals(invokedName, KnownNames.Methods.ApplyDatabaseModelForOracle, StringComparison.Ordinal))
                    {
                        return true;
                    }

                    if (inv.Expression is MemberAccessExpressionSyntax
                        {
                            Expression: BaseExpressionSyntax,
                            Name.Identifier.ValueText: KnownNames.Methods.OnModelCreating
                        })
                    {
                        callsBaseOnModelCreating = true;
                        continue;
                    }

                    // Trace helper methods invoked on the same DbContext hierarchy (e.g. ConfigureModel(modelBuilder) or this.ApplySchema(...))
                    if (invokedName is not null &&
                        (inv.Expression is IdentifierNameSyntax ||
                         inv.Expression is MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax }))
                    {
                        for (var owner = current.ContainingType;
                             owner is not null && !SymbolEqualityComparer.Default.Equals(owner, dbContextBase);
                             owner = owner.BaseType)
                        {
                            foreach (var member in owner.GetMembers(invokedName))
                            {
                                if (member is IMethodSymbol helper && !visited.Contains(helper))
                                {
                                    queue.Enqueue(helper);
                                }
                            }
                        }

                        continue;
                    }

                    // Also trace same-compilation static/extension helper methods (e.g. SchemaHelper.Apply(modelBuilder, _model)).
                    if (invokedName is not null &&
                        inv.Expression is MemberAccessExpressionSyntax &&
                        compilation.ContainsSyntaxTree(syntax.SyntaxTree))
                    {
                        semanticModels ??= [];
                        if (!semanticModels.TryGetValue(syntax.SyntaxTree, out var model))
                        {
                            model = compilation.GetSemanticModel(syntax.SyntaxTree);
                            semanticModels[syntax.SyntaxTree] = model;
                        }

                        var sym = model.GetSymbolInfo(inv, cancellationToken).Symbol;
                        if (sym is IMethodSymbol helper &&
                            !helper.DeclaringSyntaxReferences.IsDefaultOrEmpty &&
                            !visited.Contains(helper))
                        {
                            queue.Enqueue(helper);
                        }
                    }
                }
            }

            if (callsBaseOnModelCreating && current.OverriddenMethod is { } overridden)
            {
                queue.Enqueue(overridden);
            }
        }

        return false;
    }

    private static string? FindAccessibleDatabaseModelMember(
        Compilation compilation,
        INamedTypeSymbol dbContextSymbol,
        INamedTypeSymbol databaseModelSymbol)
    {
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        var current = dbContextSymbol;
        var isBase = false;
        while (current is not null)
        {
            var currentNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var member in current.GetMembers())
            {
                if (member.IsImplicitlyDeclared ||
                    !compilation.IsSymbolAccessibleWithin(member, dbContextSymbol))
                {
                    continue;
                }

                currentNames.Add(member.Name);

                if (member is IFieldSymbol field &&
                    SymbolEqualityComparer.Default.Equals(field.Type, databaseModelSymbol))
                {
                    if (isBase && seenNames.Contains(field.Name))
                    {
                        return field.IsStatic
                            ? $"{current.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}.{GeneratorConstants.EscapeIdentifier(field.Name)}"
                            : $"base.{field.Name}";
                    }

                    return field.Name;
                }

                if (member is IPropertySymbol prop &&
                    !prop.IsIndexer &&
                    prop.GetMethod is not null &&
                    compilation.IsSymbolAccessibleWithin(prop.GetMethod, dbContextSymbol) &&
                    SymbolEqualityComparer.Default.Equals(prop.Type, databaseModelSymbol))
                {
                    if (isBase && seenNames.Contains(prop.Name))
                    {
                        return prop.IsStatic
                            ? $"{current.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}.{GeneratorConstants.EscapeIdentifier(prop.Name)}"
                            : $"base.{prop.Name}";
                    }

                    return prop.Name;
                }
            }

            foreach (var name in currentNames)
            {
                seenNames.Add(name);
            }

            current = current.BaseType;
            isBase = true;
        }

        // Check C# 12 primary constructor parameters on the DbContext itself (captured across partial declarations).
        foreach (var ctor in dbContextSymbol.InstanceConstructors)
        {
            if (ctor.IsImplicitlyDeclared)
            {
                continue;
            }

            var isPrimaryCtor = ctor.DeclaringSyntaxReferences.Any(static r => r.GetSyntax() is TypeDeclarationSyntax);
            if (!isPrimaryCtor)
            {
                continue;
            }

            foreach (var param in ctor.Parameters)
            {
                if (SymbolEqualityComparer.Default.Equals(param.Type, databaseModelSymbol))
                {
                    return param.Name;
                }
            }
        }

        return null;
    }

    internal static LocalDiscoveredEntity? ExtractLocalDefaultEntity(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.SemanticModel.Compilation.GetTypeByMetadataName(GeneratorConstants.BindEntityRegistryAttributeMetadataName) is null)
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

        var markedReadOnly = ctx.Attributes.Any(static a =>
            RoslynSymbolHelper.GetNamedBool(a, KnownNames.AttributeProperties.ReadOnly, out _));

        return new LocalDiscoveredEntity
        {
            GroupFullName = "global::" + GeneratorConstants.DefaultEntityAttributeMetadataName,
            FullTypeName = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            SimpleName = symbol.Name,
            MarkedReadOnly = markedReadOnly,
            IsPubliclyAccessible = IsExposedOutsideAssembly(symbol)
        };
    }

    internal static EquatableArray<LocalDiscoveredEntity> ExtractLocalGroupedEntities(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.SemanticModel.Compilation.GetTypeByMetadataName(GeneratorConstants.BindEntityRegistryAttributeMetadataName) is null)
        {
            return EquatableArray<LocalDiscoveredEntity>.Empty;
        }

        if (ctx.TargetSymbol is not INamedTypeSymbol symbol ||
            symbol.TypeKind == TypeKind.Error ||
            symbol.IsAbstract ||
            SharedRoslynHelpers.HasGenericTypeInHierarchy(symbol) ||
            !SharedRoslynHelpers.IsAccessibleFromGeneratedSource(symbol))
        {
            return EquatableArray<LocalDiscoveredEntity>.Empty;
        }

        var builder = ImmutableArray.CreateBuilder<LocalDiscoveredEntity>(ctx.Attributes.Length);
        var fullName = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var isPublic = IsExposedOutsideAssembly(symbol);
        foreach (var attr in ctx.Attributes)
        {
            if (attr.AttributeClass is not { IsGenericType: true, TypeArguments.Length: 1 } ac ||
                ac.TypeArguments[0] is not INamedTypeSymbol groupSym ||
                groupSym.TypeKind == TypeKind.Error ||
                groupSym.IsUnboundGenericType)
            {
                continue;
            }

            builder.Add(new LocalDiscoveredEntity
            {
                GroupFullName = groupSym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                FullTypeName = fullName,
                SimpleName = symbol.Name,
                MarkedReadOnly = RoslynSymbolHelper.GetNamedBool(attr, KnownNames.AttributeProperties.ReadOnly, out _),
                IsPubliclyAccessible = isPublic
            });
        }

        return new EquatableArray<LocalDiscoveredEntity>(builder.ToImmutable());
    }

    internal static EquatableArray<EquatableArray<LocalDiscoveredEntity>> ExtractCrossAssemblyManifestEntities(
        Compilation compilation,
        CancellationToken cancellationToken)
    {
        var (manifestEntries, _) = ManifestDiscoveryCache.GetReferencedDiscovery(
            compilation,
            includeManifests: true,
            includeAggregators: false,
            cancellationToken);
        return manifestEntries;
    }

    private static string? ResolveRegistryGroupFullName(
        INamedTypeSymbol? defaultRegAttr,
        INamedTypeSymbol? genericRegAttr,
        INamedTypeSymbol registrySymbol)
    {
        string? resolved = null;
        var matchCount = 0;

        foreach (var attr in registrySymbol.GetAttributes())
        {
            var ac = attr.AttributeClass;
            if (ac is null)
            {
                continue;
            }

            if (genericRegAttr is not null &&
                ac.IsGenericType &&
                SymbolEqualityComparer.Default.Equals(ac.OriginalDefinition, genericRegAttr))
            {
                matchCount++;
                if (matchCount > 1)
                {
                    return null;
                }

                if (ac.TypeArguments.Length == 1 &&
                    ac.TypeArguments[0] is INamedTypeSymbol groupSym &&
                    groupSym.TypeKind != TypeKind.Error)
                {
                    resolved = groupSym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                }

                continue;
            }

            if (defaultRegAttr is not null && SymbolEqualityComparer.Default.Equals(ac, defaultRegAttr))
            {
                matchCount++;
                if (matchCount > 1)
                {
                    return null;
                }

                resolved = "global::" + GeneratorConstants.DefaultEntityAttributeMetadataName;
            }
        }

        return resolved;
    }

    private static string BuildHintName(INamedTypeSymbol symbol)
    {
        var fullName = GeneratorConstants.StripGlobalPrefix(
            symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
        var sanitized = GeneratorConstants.SanitizeAssemblyName(fullName);
        if (fullName.IndexOf('_') >= 0 || fullName.IndexOf('<') >= 0 || fullName.IndexOf(':') >= 0)
        {
            return $"{sanitized}_{GeneratorConstants.ComputeStableHashHex(fullName)}.DbContextBinding.g.cs";
        }

        return $"{sanitized}.DbContextBinding.g.cs";
    }

    private static BoundDbContextSnapshot CreateInvalidSnapshot(
        INamedTypeSymbol symbol,
        SourceLocationInfo? typeLocation,
        ImmutableArray<PendingDiagnostic> diagnostics) =>
        new()
        {
            HintName = BuildHintName(symbol),
            SimpleName = symbol.Name,
            Namespace = null,
            TypeLocation = typeLocation,
            ContainingTypeDeclarations = EquatableArray<string>.Empty,
            BoundGroups = EquatableArray<BoundRegistryGroupInfo>.Empty,
            DeclaredReplacements = EquatableArray<EntityReplacementPair>.Empty,
            ItemOverrides = EquatableArray<ItemOverrideSnapshot>.Empty,
            ExistingEntityPropertyTypes = EquatableArray<string>.Empty,
            ExistingMemberNames = EquatableArray<string>.Empty,
            GenerateConstructor = false,
            GenerateOnModelCreating = false,
            ExistingSchemaMemberName = null,
            ProviderKind = EfCoreProviderKind.None,
            InitialDiagnostics = new EquatableArray<PendingDiagnostic>(diagnostics),
            IsInvalidDeclaration = true,
            IsPubliclyAccessible = false
        };
}
