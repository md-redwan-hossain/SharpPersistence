using Microsoft.CodeAnalysis;
using EntityWarden.Constants;

namespace EntityWarden.Generators;

internal static class GeneratorConstants
{
    public const string DisablePropertyName = "build_property.DisableEntityDiscovery";
    public const string RootPropertyName = "build_property.EntityRegistryRoot";

    public const string GeneratedNamespace = "EntityWarden.Generated";
    public const string EntityIndexPrefix = "EntityIndex_";
    public const string EntityRegistryIndexPrefix = "EntityRegistryIndex_";

    public const string DefaultEntityAttributeMetadataName = "EntityWarden.Attributes.EntityAttribute";
    public const string GenericEntityAttributeMetadataName = "EntityWarden.Attributes.EntityAttribute`1";
    public const string DisableEntityDiscoveryAttributeMetadataName = "EntityWarden.Attributes.DisableEntityDiscoveryAttribute";
    public const string EntityIndexAttributeMetadataName = "EntityWarden.Attributes.EntityIndexAttribute";

    public const string EntityRegistryAttributeMetadataName = "EntityWarden.Attributes.EntityRegistryAttribute";
    public const string GenericEntityRegistryAttributeMetadataName = "EntityWarden.Attributes.EntityRegistryAttribute`1";
    public const string EntityConfigurationAttributeMetadataName = "EntityWarden.Attributes.EntityConfigurationAttribute`1";
    public const string EntityRegistryRootAttributeMetadataName = "EntityWarden.Attributes.EntityRegistryRootAttribute";
    public const string ReplaceEntityAttributeMetadataName = "EntityWarden.Attributes.ReplaceEntityAttribute`2";
    public const string EntityRegistryIndexAttributeMetadataName = "EntityWarden.Attributes.EntityRegistryIndexAttribute";

    public const string IEntityRegistryMetadataName = "EntityWarden.Abstractions.IEntityRegistry";
    public const string IEntityRegistryBuilderMetadataName = "EntityWarden.Abstractions.IEntityRegistryBuilder";
    public const string IEntityConfigurationMetadataName = "EntityWarden.Abstractions.IEntityConfiguration`1";

    public const string BindEntityRegistryAttributeMetadataName = "EntityWarden.EfCore.Attributes.BindEntityRegistryAttribute`1";
    public const string EntityRegistryItemAttributeMetadataName = "EntityWarden.EfCore.Attributes.EntityRegistryItemAttribute`1";
    public const string PostgresEfCoreModelBridgeMetadataName = "EntityWarden.EfCore.PostgreSql.PostgresEfCoreModelBridgeExtensions";
    public const string OracleEfCoreModelBridgeMetadataName = "EntityWarden.EfCore.Oracle.OracleEfCoreModelBridgeExtensions";
    public const string DatabaseModelMetadataName = "EntityWarden.Models.DbMigratorModel";
    public const string EfCoreDbContextMetadataName = "Microsoft.EntityFrameworkCore.DbContext";
    public const string EfCoreDbContextOptionsMetadataName = "Microsoft.EntityFrameworkCore.DbContextOptions";
    public const string EfCoreGenericDbContextOptionsMetadataName = "Microsoft.EntityFrameworkCore.DbContextOptions`1";
    public const string EfCoreDbSetMetadataName = "Microsoft.EntityFrameworkCore.DbSet`1";
    public const string EfCoreModelBuilderMetadataName = "Microsoft.EntityFrameworkCore.ModelBuilder";
    public const string SystemQueryableMetadataName = "System.Linq.IQueryable`1";
    public const string EntityTypeReplacementBuilderMetadataName = "EntityWarden.Configuration.EntityTypeReplacementBuilder";
    public const string NonGenericEntityBuilderMetadataName = "EntityWarden.Builders.EntityBuilder";
    public const string EntityBuilderMetadataName = "EntityWarden.Builders.EntityBuilder`1";
    public const string OwnedEntityBuilderMetadataName = "EntityWarden.Builders.OwnedEntityBuilder`2";
    public const string ColumnBuilderBaseMetadataName = "EntityWarden.Builders.ColumnBuilderBase`1";

    public const string DiagnosticCategory = "EntityWarden";

    public static readonly DiagnosticDescriptor RegistryMustBeSealedPartialImplementingInterface = new(
        id: DiagnosticIds.RegistryMustBeSealedPartialImplementingInterface,
        title: "Invalid [EntityRegistry] class declaration",
        messageFormat: "Type '{0}' decorated with [EntityRegistry] must be a sealed, partial class (not a record), have a public parameterless constructor, and implement IEntityRegistry",
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor ConfigurationInvalid = new(
        id: DiagnosticIds.ConfigurationInvalid,
        title: "Invalid [EntityConfiguration<TEntity>] class declaration",
        messageFormat: "Type '{0}' decorated with [EntityConfiguration<{1}>] must be sealed, have a public parameterless constructor, and implement IEntityConfiguration<{1}>",
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor DuplicateEntityConfiguration = new(
        id: DiagnosticIds.DuplicateEntityConfiguration,
        title: "Duplicate [EntityConfiguration<TEntity>] detected",
        messageFormat: "Multiple [EntityConfiguration] classes found for entity '{0}': {1}",
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor DuplicateEntityAcrossRegistries = new(
        id: DiagnosticIds.DuplicateEntityAcrossRegistries,
        title: "Entity matched by multiple registries",
        messageFormat: "Entity '{0}' is matched by multiple [EntityRegistry] classes in this compilation: {1}",
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor OrphanEntityConfiguration = new(
        id: DiagnosticIds.OrphanEntityConfiguration,
        title: "Unpaired [EntityConfiguration<TEntity>]",
        messageFormat: "Configuration '{0}' targets entity '{1}', which is not matched by any [EntityRegistry] in this compilation",
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor DbContextMustBeSealedPartial = new(
        id: DiagnosticIds.DbContextMustBeSealedPartial,
        title: "Invalid [BindEntityRegistry<TRegistry>] class declaration",
        messageFormat: "Type '{0}' decorated with [BindEntityRegistry] must be a sealed, partial class (not a record) and inherit Microsoft.EntityFrameworkCore.DbContext",
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor InvalidRegistryItemCombination = new(
        id: DiagnosticIds.InvalidRegistryItemCombination,
        title: "Invalid [EntityRegistryItem<TEntity>] property combination",
        messageFormat: "[EntityRegistryItem<{0}>] on '{1}' cannot set Exclude = true together with ReadOnly or Pluralize",
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor DuplicateDbContextBindingAttribute = new(
        id: DiagnosticIds.DuplicateDbContextBindingAttribute,
        title: "Duplicate DbContext registry binding attribute",
        messageFormat: "Duplicate {0} for '{1}' on '{2}'",
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor OrphanEntityRegistryItem = new(
        id: DiagnosticIds.OrphanEntityRegistryItem,
        title: "Unmatched [EntityRegistryItem<TEntity>]",
        messageFormat: "[EntityRegistryItem<{0}>] on '{1}' {2}",
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor DbContextPropertyNameCollision = new(
        id: DiagnosticIds.DbContextPropertyNameCollision,
        title: "Generated DbContext property name collision",
        messageFormat: "Generated property '{0}' for entity '{1}' on '{2}' collides with {3}",
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor DbContextSchemaNotWired = new(
        id: DiagnosticIds.DbContextMissingSchemaWiring,
        title: "DbMigratorModel schema is not wired into EF Core",
        messageFormat: "DbContext '{0}' {1}",
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor RequiredColumnInsideOptionalOwnedNavigation = new(
        id: DiagnosticIds.RequiredColumnInsideOptionalOwnedNavigation,
        title: "IsRequired() cannot be used inside an optional OwnsOne navigation",
        messageFormat: "Cannot call IsRequired() inside optional OwnsOne navigation '{0}'; columns under a nullable owned navigation must remain nullable in the database",
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor InvalidEntityReplacement = new(
        id: DiagnosticIds.InvalidEntityReplacement,
        title: "Invalid ReplaceEntityTypes mapping",
        messageFormat: "{0}",
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor InvalidRegistryEntityReference = new(
        id: DiagnosticIds.InvalidRegistryEntityReference,
        title: "Entity type does not belong to this registry",
        messageFormat: "{0}",
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor DbContextMissingEfCoreProviderBridge = new(
        id: DiagnosticIds.DbContextMissingEfCoreProviderBridge,
        title: "Missing or ambiguous EF Core provider bridge package",
        messageFormat: "DbContext '{0}' {1}",
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static bool HasAssemblyAttribute(Compilation compilation, string attributeMetadataName) =>
        SharedRoslynHelpers.HasAssemblyAttribute(compilation, attributeMetadataName);

    public static string StripGlobalPrefix(string fullTypeName) =>
        SharedRoslynHelpers.StripGlobalPrefix(fullTypeName);

    public static string EscapeIdentifier(string identifier)
    {
        if (string.IsNullOrEmpty(identifier) || identifier[0] == '@')
        {
            return identifier;
        }

        return Microsoft.CodeAnalysis.CSharp.SyntaxFacts.GetKeywordKind(identifier) != Microsoft.CodeAnalysis.CSharp.SyntaxKind.None ||
               Microsoft.CodeAnalysis.CSharp.SyntaxFacts.GetContextualKeywordKind(identifier) != Microsoft.CodeAnalysis.CSharp.SyntaxKind.None
            ? "@" + identifier
            : identifier;
    }

    public static string? FormatNamespace(INamespaceSymbol ns) =>
        ns.IsGlobalNamespace
            ? null
            : StripGlobalPrefix(ns.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));

    public static string ComputeStableHashHex(string text)
    {
        unchecked
        {
            const uint offsetBasis = 2166136261u;
            const uint fnvPrime = 16777619u;
            var hash = offsetBasis;
            foreach (var c in text)
            {
                hash ^= c;
                hash *= fnvPrime;
            }

            return hash.ToString("x8", System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    public static bool IsFrameworkAssemblyName(string? name) =>
        SharedRoslynHelpers.IsFrameworkAssemblyName(name);

    public static bool IsPubliclyAccessible(INamedTypeSymbol symbol) =>
        SharedRoslynHelpers.IsPubliclyAccessible(symbol);

    public static string SanitizeAssemblyName(string? assemblyName) =>
        SharedRoslynHelpers.SanitizeAssemblyName(assemblyName);
}