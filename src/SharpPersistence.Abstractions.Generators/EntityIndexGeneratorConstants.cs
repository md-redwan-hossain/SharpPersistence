using Microsoft.CodeAnalysis;
using SharpPersistence.Migrator.Generators;

namespace SharpPersistence.Abstractions.Generators;

internal static class EntityIndexGeneratorConstants
{
    public const string DisablePropertyName = "build_property.DisableEntityDiscovery";

    public const string GeneratedNamespace = "SharpPersistence.Migrator.Generated";
    public const string EntityIndexPrefix = "EntityIndex_";

    public const string DefaultEntityAttributeMetadataName = "SharpPersistence.Abstractions.Attributes.EntityAttribute";
    public const string GenericEntityAttributeMetadataName = "SharpPersistence.Abstractions.Attributes.EntityAttribute`1";
    public const string DisableEntityDiscoveryAttributeMetadataName = "SharpPersistence.Abstractions.Attributes.DisableEntityDiscoveryAttribute";
    public const string EntityIndexAttributeMetadataName = "SharpPersistence.Abstractions.Attributes.EntityIndexAttribute";

    public const string DiagnosticCategory = "SharpPersistence.Migrator";

    public static readonly DiagnosticDescriptor EntityOrMarkerMustBePublic = new(
        id: "SPM006",
        title: "Discovered entity or marker attribute must be public",
        messageFormat: "Type '{0}' marked with '{1}' must be publicly accessible for compile-time entity index generation",
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static string StripGlobalPrefix(string typeName) => SharedRoslynHelpers.StripGlobalPrefix(typeName);
    public static bool HasAssemblyAttribute(Compilation compilation, string attributeMetadataName) => SharedRoslynHelpers.HasAssemblyAttribute(compilation, attributeMetadataName);
    public static bool IsPubliclyAccessible(INamedTypeSymbol symbol) => SharedRoslynHelpers.IsPubliclyAccessible(symbol);
    public static string SanitizeAssemblyName(string? assemblyName) => SharedRoslynHelpers.SanitizeAssemblyName(assemblyName);
}