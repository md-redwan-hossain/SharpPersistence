namespace SharpPersistence.Migrator.Generators;

internal sealed record PendingDiagnostic(
    string DiagnosticId,
    SourceLocationInfo? Location,
    string Arg0,
    string Arg1 = "",
    string Arg2 = "",
    string Arg3 = "");

internal readonly record struct LocalDiscoveredEntity
{
    public required string GroupFullName { get; init; }
    public required string FullTypeName { get; init; }
    public required string SimpleName { get; init; }
    public required bool MarkedReadOnly { get; init; }
}

internal readonly record struct GeneratedDbContextProperty
{
    public required string EntityFullTypeName { get; init; }
    public required string PropertyName { get; init; }
    public required bool IsReadOnly { get; init; }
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
    public required EquatableArray<PendingDiagnostic> Diagnostics { get; init; }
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

internal readonly record struct EntityReplacementPair
{
    public required string StubFullTypeName { get; init; }
    public required string OwnerFullTypeName { get; init; }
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

    public BoundDbContextSnapshot WithoutLocations()
    {
        var strippedOverrides = ItemOverrides.Length == 0
            ? ItemOverrides
            : new EquatableArray<ItemOverrideSnapshot>([.. ItemOverrides.Select(static o => o with { Location = null })]);

        return this with
        {
            TypeLocation = null,
            ItemOverrides = strippedOverrides,
            InitialDiagnostics = EquatableArray<PendingDiagnostic>.Empty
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