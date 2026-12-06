using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Services;

internal static class RegistryDependencyResolver
{
    public static IReadOnlyList<(IEntityRegistry Registry, DatabaseModel Model)> SortAndScanTopologically(
        DbMigratorOptions options,
        ICollection<string>? validationErrors = null) =>
        SortAndScanTopologically(
            options.Registries,
            options.Dialect,
            options.IdentifierCase,
            options.PropertyConventions,
            options.PluralizeTableNames,
            options.EntityConventions,
            options.TableNameConventions,
            options.EntityReplacements,
            options.PostgreSql.Enums,
            options.SqlExpressionOptions,
            validationErrors);

    public static IReadOnlyList<IEntityRegistry> SortTopologically(DbMigratorOptions options) =>
        SortTopologically(
            options.Registries,
            options.Dialect,
            options.IdentifierCase,
            options.PropertyConventions,
            options.PluralizeTableNames,
            options.EntityConventions,
            options.TableNameConventions,
            options.EntityReplacements,
            options.PostgreSql.Enums,
            options.SqlExpressionOptions);

    public static IReadOnlyList<IEntityRegistry> SortTopologically(
        IReadOnlyList<IEntityRegistry> registries,
        SqlDialect dialect,
        SqlIdentifierCase identifierCase,
        IReadOnlyList<PropertyConventionRule>? propertyConventions = null,
        bool pluralizeTableNames = false,
        IReadOnlyList<EntityConventionRule>? entityConventions = null,
        IReadOnlyList<Func<TableNameContext, string>>? tableNameConventions = null,
        IReadOnlyDictionary<Type, Type>? entityReplacements = null,
        IReadOnlyList<PostgresEnumSchema>? pgEnums = null,
        SqlExpressionBuilderOptions? sqlExpressionOptions = null)
    {
        if (registries.Count <= 1)
        {
            return registries;
        }

        var sorted = SortAndScanTopologically(
            registries,
            dialect,
            identifierCase,
            propertyConventions,
            pluralizeTableNames,
            entityConventions,
            tableNameConventions,
            entityReplacements,
            pgEnums,
            sqlExpressionOptions);

        return sorted.Select(static s => s.Registry).ToList();
    }

    public static IReadOnlyList<(IEntityRegistry Registry, DatabaseModel Model)> SortAndScanTopologically(
        IReadOnlyList<IEntityRegistry> registries,
        SqlDialect dialect,
        SqlIdentifierCase identifierCase,
        IReadOnlyList<PropertyConventionRule>? propertyConventions = null,
        bool pluralizeTableNames = false,
        IReadOnlyList<EntityConventionRule>? entityConventions = null,
        IReadOnlyList<Func<TableNameContext, string>>? tableNameConventions = null,
        IReadOnlyDictionary<Type, Type>? entityReplacements = null,
        IReadOnlyList<PostgresEnumSchema>? pgEnums = null,
        SqlExpressionBuilderOptions? sqlExpressionOptions = null,
        ICollection<string>? validationErrors = null)
    {
        if (registries.Count == 0)
        {
            return [];
        }

        var registryByName = new Dictionary<string, IEntityRegistry>(registries.Count, StringComparer.Ordinal);
        foreach (var registry in registries)
        {
            var regType = registry.GetType();
            if (registryByName.TryGetValue(regType.Name, out var existing))
            {
                throw new InvalidOperationException(
                    $"Duplicate entity registry short name '{regType.Name}' found for '{existing.GetType().FullName}' and '{regType.FullName}'. " +
                    "Rename one of the registry classes so each registry has a unique short class name.");
            }

            registryByName[regType.Name] = registry;
        }

        var scannedAll = SchemaScanner.ScanAllByRegistry(
            registries,
            dialect,
            identifierCase,
            targetRegistries: registries,
            propertyConventions: propertyConventions,
            pgEnums: pgEnums,
            sqlExpressionOptions: sqlExpressionOptions,
            pluralizeTableNames: pluralizeTableNames,
            entityConventions: entityConventions,
            tableNameConventions: tableNameConventions,
            entityReplacements: entityReplacements,
            validationErrors: validationErrors);

        if (registries.Count == 1)
        {
            return scannedAll;
        }

        List<string> orderedNames;
        try
        {
            orderedNames = SortNamesByGraph(
                registryByName.Keys.ToList(),
                BuildEdgesFromScannedModels(scannedAll, dialect));
        }
        catch (InvalidOperationException ex) when (validationErrors is not null)
        {
            validationErrors.Add(ex.Message);
            return scannedAll;
        }

        var scannedSchemas = scannedAll.ToDictionary(
            static x => x.Registry.GetType().Name,
            static x => x.Model,
            StringComparer.Ordinal);

        return orderedNames.Select(name => (registryByName[name], scannedSchemas[name])).ToList();
    }

    internal static void ValidateNoCycles(
        IReadOnlyList<IEntityRegistry> registries,
        IReadOnlyDictionary<Type, (string RegistryName, Builders.TableDefinition Table)> allTables,
        IReadOnlyDictionary<Type, Type>? entityReplacements,
        SqlDialect dialect)
    {
        if (registries.Count <= 1)
        {
            return;
        }

        var registryByName = new Dictionary<string, IEntityRegistry>(registries.Count, StringComparer.Ordinal);
        foreach (var registry in registries)
        {
            var regType = registry.GetType();
            if (registryByName.TryGetValue(regType.Name, out var existing))
            {
                throw new InvalidOperationException(
                    $"Duplicate entity registry short name '{regType.Name}' found for '{existing.GetType().FullName}' and '{regType.FullName}'. " +
                    "Rename one of the registry classes so each registry has a unique short class name.");
            }

            registryByName[regType.Name] = registry;
        }

        var dialectMeta = MigrationDialectRegistry.Get(dialect);
        var tableKeyComparer = new QualifiedTableComparer(
            dialect == SqlDialect.Oracle ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var ownerByQualifiedTable = new Dictionary<(string Schema, string Table), string>(tableKeyComparer);
        foreach (var (_, (regName, table)) in allTables)
        {
            if (table.ExcludeFromMigrations)
            {
                continue;
            }

            var key = (dialectMeta.NormalizeSchemaName(table.Schema), table.TableName);
            ownerByQualifiedTable.TryAdd(key, regName);
        }

        var edges = new List<(string PrincipalName, string DependentName)>();
        foreach (var (_, (currentName, table)) in allTables)
        {
            if (table.ExcludeFromMigrations)
            {
                continue;
            }

            foreach (var fk in table.ForeignKeys)
            {
                if (fk.IsCircular)
                {
                    continue;
                }

                var principalType = SchemaFinalizer.ResolveEntityReplacement(fk.PrincipalType, entityReplacements);
                if (!allTables.TryGetValue(principalType, out var principalEntry))
                {
                    continue;
                }

                var principalName = principalEntry.Table.ExcludeFromMigrations
                    ? ownerByQualifiedTable.GetValueOrDefault((dialectMeta.NormalizeSchemaName(principalEntry.Table.Schema), principalEntry.Table.TableName))
                    : principalEntry.RegistryName;

                if (principalName is not null && !string.Equals(principalName, currentName, StringComparison.Ordinal))
                {
                    edges.Add((principalName, currentName));
                }
            }
        }

        _ = SortNamesByGraph(registryByName.Keys.ToList(), edges);
    }

    private static List<(string PrincipalName, string DependentName)> BuildEdgesFromScannedModels(
        IReadOnlyList<(IEntityRegistry Registry, DatabaseModel Model)> scannedAll,
        SqlDialect dialect)
    {
        var dialectMeta = MigrationDialectRegistry.Get(dialect);
        var ownerByEntityName = new Dictionary<string, string>(StringComparer.Ordinal);
        var tableKeyComparer = new QualifiedTableComparer(
            dialect == SqlDialect.Oracle ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var ownerByQualifiedTable = new Dictionary<(string Schema, string Table), string>(tableKeyComparer);
        var excludedEntities = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (registry, schema) in scannedAll)
        {
            var regName = registry.GetType().Name;
            foreach (var table in schema.Tables)
            {
                ownerByEntityName[table.EntityName] = regName;

                if (table.ExcludeFromMigrations)
                {
                    excludedEntities.Add(table.EntityName);
                    continue;
                }

                var key = (dialectMeta.NormalizeSchemaName(table.Schema), table.TableName);
                ownerByQualifiedTable.TryAdd(key, regName);
            }
        }

        var edges = new List<(string PrincipalName, string DependentName)>();
        foreach (var (registry, schema) in scannedAll)
        {
            var currentName = registry.GetType().Name;
            foreach (var table in schema.Tables)
            {
                if (table.ExcludeFromMigrations)
                {
                    continue;
                }

                foreach (var fk in table.ForeignKeys)
                {
                    if (fk.IsCircular || string.IsNullOrWhiteSpace(fk.PrincipalEntityName))
                    {
                        continue;
                    }

                    string? principalName;
                    if (excludedEntities.Contains(fk.PrincipalEntityName))
                    {
                        var tableKey = (dialectMeta.NormalizeSchemaName(fk.PrincipalSchema), fk.PrincipalTable);
                        ownerByQualifiedTable.TryGetValue(tableKey, out principalName);
                    }
                    else
                    {
                        ownerByEntityName.TryGetValue(fk.PrincipalEntityName, out principalName);
                    }

                    if (principalName is not null && !string.Equals(principalName, currentName, StringComparison.Ordinal))
                    {
                        edges.Add((principalName, currentName));
                    }
                }
            }
        }

        return edges;
    }

    private static List<string> SortNamesByGraph(
        IReadOnlyCollection<string> registryNames,
        IEnumerable<(string PrincipalName, string DependentName)> edges)
    {
        var dependents = registryNames.ToDictionary(
            k => k,
            _ => new HashSet<string>(StringComparer.Ordinal),
            StringComparer.Ordinal);
        var inDegree = registryNames.ToDictionary(k => k, _ => 0, StringComparer.Ordinal);

        foreach (var (principalName, currentName) in edges)
        {
            if (dependents.TryGetValue(principalName, out var deps) &&
                inDegree.ContainsKey(currentName) &&
                deps.Add(currentName))
            {
                inDegree[currentName]++;
            }
        }

        var ready = new SortedSet<string>(
            inDegree.Where(kv => kv.Value == 0).Select(kv => kv.Key),
            StringComparer.Ordinal);

        var ordered = new List<string>(registryNames.Count);

        while (ready.Count > 0)
        {
            var next = ready.Min!;
            ready.Remove(next);
            ordered.Add(next);

            foreach (var dep in dependents[next])
            {
                inDegree[dep]--;
                if (inDegree[dep] == 0)
                {
                    ready.Add(dep);
                }
            }
        }

        if (ordered.Count < registryNames.Count)
        {
            var cyclic = string.Join(", ", inDegree.Where(kv => kv.Value > 0).Select(kv => kv.Key));
            throw new InvalidOperationException(
                $"Circular foreign key dependency detected among registries: {cyclic}. " +
                "Mark one side of the cycle with .IsCircular() in its ForeignKeyBuilder configuration.");
        }

        return ordered;
    }

    private sealed class QualifiedTableComparer(StringComparer comparer) : IEqualityComparer<(string Schema, string Table)>
    {
        public bool Equals((string Schema, string Table) x, (string Schema, string Table) y) =>
            comparer.Equals(x.Schema, y.Schema) && comparer.Equals(x.Table, y.Table);

        public int GetHashCode((string Schema, string Table) obj) =>
            HashCode.Combine(comparer.GetHashCode(obj.Schema), comparer.GetHashCode(obj.Table));
    }
}
