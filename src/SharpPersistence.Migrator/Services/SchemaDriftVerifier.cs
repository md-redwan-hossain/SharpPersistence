using System.Data.Common;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Services;

internal sealed class SchemaDriftVerifier
{
    private readonly DbMigratorOptions _options;
    private readonly IMigrationDialect _dialect;

    public SchemaDriftVerifier(DbMigratorOptions options)
    {
        _options = options;
        _dialect = MigrationDialectRegistry.Get(options);
    }

    public Task<IReadOnlyList<SchemaDriftItem>> VerifyAsync(DbConnection conn, CancellationToken ct) =>
        VerifyAsync(conn, preScannedRegistries: null, ct);

    internal async Task<IReadOnlyList<SchemaDriftItem>> VerifyAsync(
        DbConnection conn,
        IReadOnlyList<(IEntityRegistry Registry, DatabaseModel Model)>? preScannedRegistries,
        CancellationToken ct)
    {
        var scannedRegistries = preScannedRegistries ?? RegistryDependencyResolver.SortAndScanTopologically(_options);

        var expectedTables = new List<(string RegistryName, TableSchema Table)>();
        foreach (var (registry, schema) in scannedRegistries)
        {
            var registryName = registry.GetType().Name;
            foreach (var table in schema.Tables)
            {
                if (!table.ExcludeFromMigrations)
                {
                    expectedTables.Add((registryName, table));
                }
            }
        }

        if (expectedTables.Count == 0)
        {
            return [];
        }

        var liveTables = await _dialect.ReadLiveColumnsAsync(conn, expectedTables, ct).ConfigureAwait(false);
        var drift = new List<SchemaDriftItem>();

        foreach (var (registryName, table) in expectedTables)
        {
            var shortEntityName = GetShortEntityName(table.EntityName);
            var lookupSchema = _dialect.NormalizeSchemaName(table.Schema);
            var key = (lookupSchema, table.TableName);
            if (!liveTables.TryGetValue(key, out var liveCols))
            {
                drift.Add(new SchemaDriftItem(
                    registryName,
                    table.QualifiedName,
                    null,
                    "MissingTable",
                    $"Table '{table.QualifiedName}' does not exist in the target database.",
                    EntityName: shortEntityName,
                    Expected: $"Table '{table.QualifiedName}'",
                    Actual: "Missing"));
                continue;
            }

            var expectedCols = table.Columns
                .Where(c => !c.IsSystemColumn)
                .ToDictionary(c => c.ColumnName, StringComparer.Ordinal);

            foreach (var col in expectedCols.Values)
            {
                if (!liveCols.TryGetValue(col.ColumnName, out var liveCol))
                {
                    drift.Add(new SchemaDriftItem(
                        registryName,
                        table.QualifiedName,
                        col.ColumnName,
                        "MissingColumn",
                        $"Column '{col.ColumnName}' ({col.SqlType}) is missing in database.",
                        EntityName: shortEntityName,
                        Expected: col.SqlType,
                        Actual: "Missing"));
                    continue;
                }

                if (liveCol.IsNullable != col.IsNullable)
                {
                    var expectedNullText = col.IsNullable ? "NULL" : "NOT NULL";
                    var liveNullText = liveCol.IsNullable ? "NULL" : "NOT NULL";
                    drift.Add(new SchemaDriftItem(
                        registryName,
                        table.QualifiedName,
                        col.ColumnName,
                        "NullabilityMismatch",
                        $"Expected {expectedNullText}, found {liveNullText} in database.",
                        EntityName: shortEntityName,
                        Expected: expectedNullText,
                        Actual: liveNullText));
                }

                if (!_dialect.AreSqlTypesCompatible(col.SqlType, liveCol.SqlType))
                {
                    drift.Add(new SchemaDriftItem(
                        registryName,
                        table.QualifiedName,
                        col.ColumnName,
                        "TypeMismatch",
                        $"Expected SQL type '{col.SqlType}', found '{liveCol.SqlType}' in database.",
                        EntityName: shortEntityName,
                        Expected: col.SqlType,
                        Actual: liveCol.SqlType));
                }
            }

            foreach (var liveColName in liveCols.Keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                if (!expectedCols.ContainsKey(liveColName))
                {
                    drift.Add(new SchemaDriftItem(
                        registryName,
                        table.QualifiedName,
                        liveColName,
                        "ExtraColumn",
                        $"Column '{liveColName}' exists in database but is not mapped in C# schema.",
                        EntityName: shortEntityName,
                        Expected: "Not mapped",
                        Actual: liveCols[liveColName].SqlType));
                }
            }
        }

        return drift;
    }

    internal static string GetShortEntityName(string entityName)
    {
        var plusIdx = entityName.LastIndexOf('+');
        if (plusIdx >= 0 && plusIdx + 1 < entityName.Length)
        {
            return entityName[(plusIdx + 1)..];
        }

        var lastDot = entityName.LastIndexOf('.');
        return lastDot >= 0 && lastDot < entityName.Length - 1
            ? entityName[(lastDot + 1)..]
            : entityName;
    }
}
