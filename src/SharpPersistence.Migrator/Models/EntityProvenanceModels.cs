namespace SharpPersistence.Migrator.Models;

internal sealed record FacetProvenance(
    string Facet,
    string EffectiveValue,
    string SetBy,
    string? Overrode = null);

internal sealed record ColumnProvenance(
    string ColumnName,
    string PropertyName,
    string SetBy,
    IReadOnlyList<string> LayerChain,
    IReadOnlyList<FacetProvenance> Facets);

internal sealed record ObjectProvenance(
    string Name,
    string SetBy,
    IReadOnlyList<string> LayerChain);

internal sealed record MatchedPropertyRuleProvenance(
    string Scope,
    string PropertyTypeName,
    int ColumnCount);

internal sealed record MatchedEntityRuleProvenance(
    string Scope,
    string Phase,
    string Label,
    int ChangeCount);

internal sealed record EntityProvenanceReport(
    string RegistryName,
    string EntityName,
    string ShortEntityName,
    string QualifiedName,
    string? ConfigClassName,
    string? ConfigClassFullName,
    string TableNameSource,
    IReadOnlyList<string> TableNameChain,
    IReadOnlyList<MatchedPropertyRuleProvenance> MatchedPropertyRules,
    IReadOnlyList<MatchedEntityRuleProvenance> MatchedEntityRules,
    IReadOnlyList<string> ReplacedEntityTypes,
    ObjectProvenance? PrimaryKey,
    IReadOnlyList<ColumnProvenance> Columns,
    IReadOnlyList<ObjectProvenance> Indexes,
    IReadOnlyList<ObjectProvenance> ForeignKeys,
    IReadOnlyList<ObjectProvenance> CheckConstraints,
    IReadOnlyList<ObjectProvenance> ExclusionConstraints);
