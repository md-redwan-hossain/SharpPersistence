using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Services;

internal static class RegistryDependencyResolver
{
    public static IReadOnlyList<(IEntityRegistry Registry, DbMigratorModel Model)> SortAndScanTopologically(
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

    public static IReadOnlyList<(IEntityRegistry Registry, DbMigratorModel Model)> SortAndScanTopologically(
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

        var duplicateSimpleNames = MigrationScriptGenerator.FindDuplicateSimpleRegistryNames(registries);
        var registryByName = BuildRegistryMap(registries, duplicateSimpleNames);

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
                BuildEdgesFromScannedModels(scannedAll, dialect, duplicateSimpleNames));
        }
        catch (InvalidOperationException ex) when (validationErrors is not null)
        {
            validationErrors.Add(ex.Message);
            return scannedAll;
        }

        var scannedSchemas = scannedAll.ToDictionary(
            x => MigrationScriptGenerator.GetRegistryStorageName(x.Registry.GetType(), duplicateSimpleNames),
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

        var duplicateSimpleNames = MigrationScriptGenerator.FindDuplicateSimpleRegistryNames(registries);
        var registryByName = BuildRegistryMap(registries, duplicateSimpleNames);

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

        var edges = new HashSet<(string PrincipalName, string DependentName)>();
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

    private static Dictionary<string, IEntityRegistry> BuildRegistryMap(
        IReadOnlyList<IEntityRegistry> registries,
        HashSet<string> duplicateSimpleNames)
    {
        var registryByName = new Dictionary<string, IEntityRegistry>(registries.Count, StringComparer.Ordinal);
        foreach (var registry in registries)
        {
            var regType = registry.GetType();
            var storageName = MigrationScriptGenerator.GetRegistryStorageName(regType, duplicateSimpleNames);
            if (registryByName.TryGetValue(storageName, out var existing))
            {
                throw new InvalidOperationException(
                    $"Duplicate entity registry name '{storageName}' found for '{existing.GetType().FullName}' and '{regType.FullName}'.");
            }

            registryByName[storageName] = registry;
        }

        return registryByName;
    }

    private static HashSet<(string PrincipalName, string DependentName)> BuildEdgesFromScannedModels(
        IReadOnlyList<(IEntityRegistry Registry, DbMigratorModel Model)> scannedAll,
        SqlDialect dialect,
        HashSet<string> duplicateSimpleNames)
    {
        var dialectMeta = MigrationDialectRegistry.Get(dialect);
        var ownerByEntityName = new Dictionary<string, string>(StringComparer.Ordinal);
        var tableKeyComparer = new QualifiedTableComparer(
            dialect == SqlDialect.Oracle ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var ownerByQualifiedTable = new Dictionary<(string Schema, string Table), string>(tableKeyComparer);

        foreach (var (registry, schema) in scannedAll)
        {
            var regName = MigrationScriptGenerator.GetRegistryStorageName(registry.GetType(), duplicateSimpleNames);
            foreach (var table in schema.Tables)
            {
                if (table.ExcludeFromMigrations)
                {
                    continue;
                }

                ownerByEntityName.TryAdd(table.EntityName, regName);
                var key = (dialectMeta.NormalizeSchemaName(table.Schema), table.TableName);
                ownerByQualifiedTable.TryAdd(key, regName);
            }
        }

        var edges = new HashSet<(string PrincipalName, string DependentName)>();
        foreach (var (registry, schema) in scannedAll)
        {
            var currentName = MigrationScriptGenerator.GetRegistryStorageName(registry.GetType(), duplicateSimpleNames);
            foreach (var table in schema.Tables)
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

                    string? principalName = null;
                    if (!string.IsNullOrWhiteSpace(fk.PrincipalTable))
                    {
                        var tableKey = (dialectMeta.NormalizeSchemaName(fk.PrincipalSchema), fk.PrincipalTable);
                        ownerByQualifiedTable.TryGetValue(tableKey, out principalName);
                    }

                    if (principalName is null && !string.IsNullOrWhiteSpace(fk.PrincipalEntityName))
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
            var remaining = inDegree
                .Where(kv => kv.Value > 0)
                .Select(kv => kv.Key)
                .ToHashSet(StringComparer.Ordinal);
            var cyclePath = ExtractCyclePath(remaining, dependents);
            var cyclic = string.Join(" -> ", cyclePath);
            throw new InvalidOperationException(
                $"Circular foreign key dependency detected among registries: {cyclic}. " +
                "Mark one side of the cycle with .IsCircular() in its ForeignKeyBuilder configuration.");
        }

        return ordered;
    }

    private static List<string> ExtractCyclePath(
        HashSet<string> remaining,
        Dictionary<string, HashSet<string>> dependents)
    {
        var state = new Dictionary<string, int>(remaining.Count, StringComparer.Ordinal);
        var stack = new List<string>();
        var indexInStack = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var start in remaining.OrderBy(static n => n, StringComparer.Ordinal))
        {
            if (state.GetValueOrDefault(start) != 0)
            {
                continue;
            }

            var cycle = DfsFindCycle(start, remaining, dependents, state, stack, indexInStack);
            if (cycle is not null)
            {
                return cycle;
            }
        }

        return remaining.OrderBy(static n => n, StringComparer.Ordinal).ToList();
    }

    private static List<string>? DfsFindCycle(
        string node,
        HashSet<string> remaining,
        Dictionary<string, HashSet<string>> dependents,
        Dictionary<string, int> state,
        List<string> stack,
        Dictionary<string, int> indexInStack)
    {
        state[node] = 1;
        indexInStack[node] = stack.Count;
        stack.Add(node);

        if (dependents.TryGetValue(node, out var neighbors))
        {
            foreach (var next in neighbors.Where(remaining.Contains).OrderBy(static n => n, StringComparer.Ordinal))
            {
                var nextState = state.GetValueOrDefault(next);
                if (nextState == 1)
                {
                    var cycleStart = indexInStack[next];
                    var cycle = new List<string>(stack.Count - cycleStart + 1);
                    for (var i = cycleStart; i < stack.Count; i++)
                    {
                        cycle.Add(stack[i]);
                    }

                    cycle.Add(next);
                    return cycle;
                }

                if (nextState == 0)
                {
                    var found = DfsFindCycle(next, remaining, dependents, state, stack, indexInStack);
                    if (found is not null)
                    {
                        return found;
                    }
                }
            }
        }

        stack.RemoveAt(stack.Count - 1);
        indexInStack.Remove(node);
        state[node] = 2;
        return null;
    }

    private sealed class QualifiedTableComparer(StringComparer comparer) : IEqualityComparer<(string Schema, string Table)>
    {
        public bool Equals((string Schema, string Table) x, (string Schema, string Table) y) =>
            comparer.Equals(x.Schema, y.Schema) && comparer.Equals(x.Table, y.Table);

        public int GetHashCode((string Schema, string Table) obj) =>
            HashCode.Combine(comparer.GetHashCode(obj.Schema), comparer.GetHashCode(obj.Table));
    }
}
