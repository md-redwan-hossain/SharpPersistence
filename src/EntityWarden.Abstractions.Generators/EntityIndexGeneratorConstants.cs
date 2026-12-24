using Microsoft.CodeAnalysis;

namespace EntityWarden.Abstractions.Generators;

internal static class EntityIndexGeneratorConstants
{
    public const string DisablePropertyName = "build_property.DisableEntityDiscovery";

    public const string GeneratedNamespace = "EntityWarden.Generated";
    public const string EntityIndexPrefix = "EntityIndex_";

    public const string DefaultEntityAttributeMetadataName = "EntityWarden.Attributes.EntityAttribute";
    public const string GenericEntityAttributeMetadataName = "EntityWarden.Attributes.EntityAttribute`1";
    public const string DisableEntityDiscoveryAttributeMetadataName = "EntityWarden.Attributes.DisableEntityDiscoveryAttribute";
    public const string EntityIndexAttributeMetadataName = "EntityWarden.Attributes.EntityIndexAttribute";

    public const string DiagnosticCategory = "EntityWarden";

    public static readonly DiagnosticDescriptor EntityOrMarkerMustBePublic = new(
        id: "EW006",
        title: "Discovered entity or marker attribute must be public",
        messageFormat: "Type '{0}' marked with '{1}' must be publicly accessible for compile-time entity index generation",
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);
}