using System.Collections.Immutable;

namespace SharpPersistence.Migrator.Generators;

internal sealed record PendingDiagnostic(
    string DiagnosticId,
    SourceLocationInfo? Location,
    string Arg0,
    string Arg1 = "",
    string Arg2 = "",
    string Arg3 = "",
    string? ReasonCode = null);

internal sealed record DeferredPendingDiagnostic
{
    public required string DiagnosticId { get; init; }
    public string? LocationEntityFullName { get; init; }
    public required string Arg0 { get; init; }
    public string Arg1 { get; init; } = "";
    public string Arg2 { get; init; } = "";
    public string Arg3 { get; init; } = "";
    public string? ReasonCode { get; init; }
}

internal readonly record struct LocalDiscoveredEntity
{
    public required string GroupFullName { get; init; }
    public required string FullTypeName { get; init; }
    public required string SimpleName { get; init; }
    public required bool MarkedReadOnly { get; init; }
    public bool IsPubliclyAccessible { get; init; }
}

internal readonly record struct GeneratedDbContextProperty
{
    public required string EntityFullTypeName { get; init; }
    public required string PropertyName { get; init; }
    public required bool IsReadOnly { get; init; }
    public bool IsInternal { get; init; }
}

internal enum EfCoreProviderKind
{
    None = 0,
    PostgreSql = 1,
    Oracle = 2
}

internal sealed record DbContextBindingModel
{
    public required string HintName { get; init; }
    public required string SimpleName { get; init; }
    public required string? Namespace { get; init; }
    public required EquatableArray<string> ContainingTypeDeclarations { get; init; }
    public required EquatableArray<GeneratedDbContextProperty> Properties { get; init; }
    public required EquatableArray<string> BoundEntityTypeNames { get; init; }
    public required bool GenerateConstructor { get; init; }
    public required bool GenerateOnModelCreating { get; init; }
    public required string? ExistingSchemaMemberName { get; init; }
    public required EfCoreProviderKind ProviderKind { get; init; }
    public required EquatableArray<DeferredPendingDiagnostic> DeferredDiagnostics { get; init; }
}

internal readonly record struct BoundRegistryGroupInfo
{
    public required string GroupFullName { get; init; }
    public required bool ReadOnly { get; init; }
    public required bool Pluralize { get; init; }
}

internal readonly record struct ItemOverrideSnapshot
{
    public required string EntityFullName { get; init; }
    public required string EntitySimpleName { get; init; }
    public required bool HasReadOnly { get; init; }
    public required bool ReadOnly { get; init; }
    public required bool HasPluralize { get; init; }
    public required bool Pluralize { get; init; }
    public required bool Exclude { get; init; }
    public required SourceLocationInfo? Location { get; init; }
}

internal readonly record struct ItemOverrideEmitSnapshot
{
    public required string EntityFullName { get; init; }
    public required string EntitySimpleName { get; init; }
    public required bool HasReadOnly { get; init; }
    public required bool ReadOnly { get; init; }
    public required bool HasPluralize { get; init; }
    public required bool Pluralize { get; init; }
    public required bool Exclude { get; init; }
}

internal readonly record struct ItemOverrideLocationEntry
{
    public required string EntityFullName { get; init; }
    public required SourceLocationInfo? Location { get; init; }
}

internal sealed record BoundDbContextDiagnosticLocations
{
    public required string HintName { get; init; }
    public required SourceLocationInfo? TypeLocation { get; init; }
    public required EquatableArray<ItemOverrideLocationEntry> ItemOverrideLocations { get; init; }
}

internal readonly record struct EntityReplacementPair
{
    public required string StubFullTypeName { get; init; }
    public required string OwnerFullTypeName { get; init; }
}

internal sealed record BoundDbContextEmitInput
{
    public required string HintName { get; init; }
    public required string SimpleName { get; init; }
    public required string? Namespace { get; init; }
    public required EquatableArray<string> ContainingTypeDeclarations { get; init; }
    public required EquatableArray<BoundRegistryGroupInfo> BoundGroups { get; init; }
    public required EquatableArray<EntityReplacementPair> DeclaredReplacements { get; init; }
    public required EquatableArray<ItemOverrideEmitSnapshot> ItemOverrides { get; init; }
    public required EquatableArray<string> ExistingEntityPropertyTypes { get; init; }
    public required EquatableArray<string> ExistingMemberNames { get; init; }
    public required bool GenerateConstructor { get; init; }
    public required bool GenerateOnModelCreating { get; init; }
    public required string? ExistingSchemaMemberName { get; init; }
    public required EfCoreProviderKind ProviderKind { get; init; }
    public required bool IsInvalidDeclaration { get; init; }
    public bool IsPubliclyAccessible { get; init; }
}

internal sealed record BoundDbContextSnapshot
{
    public required string HintName { get; init; }
    public required string SimpleName { get; init; }
    public required string? Namespace { get; init; }
    public required SourceLocationInfo? TypeLocation { get; init; }
    public required EquatableArray<string> ContainingTypeDeclarations { get; init; }
    public required EquatableArray<BoundRegistryGroupInfo> BoundGroups { get; init; }
    public required EquatableArray<EntityReplacementPair> DeclaredReplacements { get; init; }
    public required EquatableArray<ItemOverrideSnapshot> ItemOverrides { get; init; }
    public required EquatableArray<string> ExistingEntityPropertyTypes { get; init; }
    public required EquatableArray<string> ExistingMemberNames { get; init; }
    public required bool GenerateConstructor { get; init; }
    public required bool GenerateOnModelCreating { get; init; }
    public required string? ExistingSchemaMemberName { get; init; }
    public required EfCoreProviderKind ProviderKind { get; init; }
    public required EquatableArray<PendingDiagnostic> InitialDiagnostics { get; init; }
    public required bool IsInvalidDeclaration { get; init; }
    public bool IsPubliclyAccessible { get; init; }

    public BoundDbContextEmitInput ToEmitInput()
    {
        EquatableArray<ItemOverrideEmitSnapshot> emitOverrides;
        if (ItemOverrides.Length == 0)
        {
            emitOverrides = EquatableArray<ItemOverrideEmitSnapshot>.Empty;
        }
        else
        {
            var builder = ImmutableArray.CreateBuilder<ItemOverrideEmitSnapshot>(ItemOverrides.Length);
            foreach (var ov in ItemOverrides)
            {
                builder.Add(new ItemOverrideEmitSnapshot
                {
                    EntityFullName = ov.EntityFullName,
                    EntitySimpleName = ov.EntitySimpleName,
                    HasReadOnly = ov.HasReadOnly,
                    ReadOnly = ov.ReadOnly,
                    HasPluralize = ov.HasPluralize,
                    Pluralize = ov.Pluralize,
                    Exclude = ov.Exclude
                });
            }

            emitOverrides = new EquatableArray<ItemOverrideEmitSnapshot>(builder.MoveToImmutable());
        }

        return new BoundDbContextEmitInput
        {
            HintName = HintName,
            SimpleName = SimpleName,
            Namespace = Namespace,
            ContainingTypeDeclarations = ContainingTypeDeclarations,
            BoundGroups = BoundGroups,
            DeclaredReplacements = DeclaredReplacements,
            ItemOverrides = emitOverrides,
            ExistingEntityPropertyTypes = ExistingEntityPropertyTypes,
            ExistingMemberNames = ExistingMemberNames,
            GenerateConstructor = GenerateConstructor,
            GenerateOnModelCreating = GenerateOnModelCreating,
            ExistingSchemaMemberName = ExistingSchemaMemberName,
            ProviderKind = ProviderKind,
            IsInvalidDeclaration = IsInvalidDeclaration,
            IsPubliclyAccessible = IsPubliclyAccessible
        };
    }

    public BoundDbContextDiagnosticLocations ToDiagnosticLocations()
    {
        EquatableArray<ItemOverrideLocationEntry> overrideLocations;
        if (ItemOverrides.Length == 0)
        {
            overrideLocations = EquatableArray<ItemOverrideLocationEntry>.Empty;
        }
        else
        {
            var builder = ImmutableArray.CreateBuilder<ItemOverrideLocationEntry>(ItemOverrides.Length);
            foreach (var ov in ItemOverrides)
            {
                builder.Add(new ItemOverrideLocationEntry
                {
                    EntityFullName = ov.EntityFullName,
                    Location = ov.Location
                });
            }

            overrideLocations = new EquatableArray<ItemOverrideLocationEntry>(builder.MoveToImmutable());
        }

        return new BoundDbContextDiagnosticLocations
        {
            HintName = HintName,
            TypeLocation = TypeLocation,
            ItemOverrideLocations = overrideLocations
        };
    }
}

internal sealed record DbContextEmitModel
{
    public required string HintName { get; init; }
    public required string SimpleName { get; init; }
    public required string? Namespace { get; init; }
    public required EquatableArray<string> ContainingTypeDeclarations { get; init; }
    public required EquatableArray<GeneratedDbContextProperty> Properties { get; init; }
    public required EquatableArray<string> BoundEntityTypeNames { get; init; }
    public required bool GenerateConstructor { get; init; }
    public required bool GenerateOnModelCreating { get; init; }
    public required string? ExistingSchemaMemberName { get; init; }
    public required EfCoreProviderKind ProviderKind { get; init; }

    public static DbContextEmitModel? From(DbContextBindingModel model)
    {
        if (model.Properties.Length == 0 && !model.GenerateConstructor && !model.GenerateOnModelCreating)
        {
            return null;
        }

        return new DbContextEmitModel
        {
            HintName = model.HintName,
            SimpleName = model.SimpleName,
            Namespace = model.Namespace,
            ContainingTypeDeclarations = model.ContainingTypeDeclarations,
            Properties = model.Properties,
            BoundEntityTypeNames = model.BoundEntityTypeNames,
            GenerateConstructor = model.GenerateConstructor,
            GenerateOnModelCreating = model.GenerateOnModelCreating,
            ExistingSchemaMemberName = model.ExistingSchemaMemberName,
            ProviderKind = model.ProviderKind
        };
    }
}