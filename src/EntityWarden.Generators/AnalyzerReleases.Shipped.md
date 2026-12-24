; Shipped analyzer releases
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

## Release 1.0.0

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
EWSQL001 | EntityWarden.SqlParser | Error | SQL start tag is missing a tag name or matching end tag
EWSQL002 | EntityWarden.SqlParser | Error | SQL end tag is missing a tag name, has no matching start tag, or is duplicated
EWSQL003 | EntityWarden.SqlParser | Error | SQL block between start and end tags is empty
EWSQL004 | EntityWarden.SqlParser | Error | Duplicate SQL tag found within a file or across SQL files
EWSQL005 | EntityWarden.SqlParser | Error | Multiple SQL tags map to the same generated C# extension method name
EW001 | EntityWarden | Error | EntityRegistry class must be sealed, partial, and implement IEntityRegistry
EW002 | EntityWarden | Error | EntityConfiguration class must be sealed, have an accessible parameterless constructor, and implement IEntityConfiguration<TEntity>
EW003 | EntityWarden | Error | Multiple EntityConfiguration classes found for the same entity
EW005 | EntityWarden | Error | Entity matched by more than one EntityRegistry in the same compilation
EW007 | EntityWarden | Warning | EntityConfiguration class is not matched by any EntityRegistry in this compilation
EW008 | EntityWarden | Error | DbContext class decorated with BindEntityRegistry must be sealed, partial, and inherit DbContext
EW009 | EntityWarden | Error | EntityRegistryItem with Exclude=true cannot also specify ReadOnly or Pluralize
EW010 | EntityWarden | Error | Duplicate BindEntityRegistry or EntityRegistryItem attribute on the same DbContext
EW011 | EntityWarden | Error | EntityRegistryItem requires a bound EntityRegistry containing the target entity
EW012 | EntityWarden | Error | Generated DbContext property name collides with another entity or existing member
EW013 | EntityWarden | Error | Custom DbContext constructor or OnModelCreating does not wire EntityWardenModel via ApplyDatabaseModelForPostgreSql or ApplyDatabaseModelForOracle
EW014 | EntityWarden | Error | Calling IsRequired() on a property inside an optional OwnsOne navigation is not allowed
EW015 | EntityWarden | Error | ReplaceEntityTypes cannot replace a type with itself or with a ReadOnly entity type
EW016 | EntityWarden | Error | Concrete entity type referenced in registry Configure does not belong to that registry
EW017 | EntityWarden | Error | DbContext decorated with BindEntityRegistry requires EntityWarden.EfCore.PostgreSql or EntityWarden.EfCore.Oracle to auto-generate OnModelCreating
