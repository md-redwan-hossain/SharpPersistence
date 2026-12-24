namespace EntityWarden.Constants;

internal static class DiagnosticIds
{
    internal const string RegistryMustBeSealedPartialImplementingInterface = "EW001";
    internal const string ConfigurationInvalid = "EW002";
    internal const string DuplicateEntityConfiguration = "EW003";
    internal const string DuplicateEntityAcrossRegistries = "EW005";
    internal const string EntityOrMarkerMustBePublic = "EW006";
    internal const string OrphanEntityConfiguration = "EW007";
    internal const string DbContextMustBeSealedPartial = "EW008";
    internal const string InvalidRegistryItemCombination = "EW009";
    internal const string DuplicateDbContextBindingAttribute = "EW010";
    internal const string OrphanEntityRegistryItem = "EW011";
    internal const string DbContextPropertyNameCollision = "EW012";
    internal const string DbContextMissingSchemaWiring = "EW013";
    internal const string RequiredColumnInsideOptionalOwnedNavigation = "EW014";
    internal const string InvalidEntityReplacement = "EW015";
    internal const string InvalidRegistryEntityReference = "EW016";
    internal const string DbContextMissingEfCoreProviderBridge = "EW017";
}
