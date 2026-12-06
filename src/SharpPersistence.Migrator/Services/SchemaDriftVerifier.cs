using System.Data.Common;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Enums;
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

    internal async Task<(bool TableExists, IReadOnlyList<SchemaDriftItem> Items)> VerifySingleTableAsync(
        DbConnection conn,
        string registryName,
        TableSchema table,
        CancellationToken ct)
    {
        var single = new List<(string RegistryName, TableSchema Table)>(1) { (registryName, table) };
        var liveTables = SchemaAdaptationAnalyzer.ToCaseInsensitiveLookup(
            await _dialect.ReadLiveColumnsAsync(conn, single, ct).ConfigureAwait(false));
        var liveObjectsByTable = SchemaAdaptationAnalyzer.ToCaseInsensitiveLookup(
            await _dialect.ReadLiveTableObjectsAsync(conn, single, ct).ConfigureAwait(false));
        var drift = new List<SchemaDriftItem>();

        var tableExists = VerifyTable(registryName, table, liveTables, liveObjectsByTable, drift);
        return (tableExists, drift);
    }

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
        var liveObjectsByTable = await _dialect.ReadLiveTableObjectsAsync(conn, expectedTables, ct).ConfigureAwait(false);

        return VerifyCore(expectedTables, liveTables, liveObjectsByTable);
    }

    internal IReadOnlyList<SchemaDriftItem> VerifyCore(
        IReadOnlyList<(string RegistryName, TableSchema Table)> expectedTables,
        IReadOnlyDictionary<(string Schema, string TableName), Dictionary<string, LiveColumnInfo>> liveTables,
        IReadOnlyDictionary<(string Schema, string TableName), LiveTableObjects> liveObjectsByTable)
    {
        var liveColsLookup = SchemaAdaptationAnalyzer.ToCaseInsensitiveLookup(liveTables);
        var liveObjectsLookup = SchemaAdaptationAnalyzer.ToCaseInsensitiveLookup(liveObjectsByTable);
        var drift = new List<SchemaDriftItem>();
        foreach (var (registryName, table) in expectedTables)
        {
            VerifyTable(registryName, table, liveColsLookup, liveObjectsLookup, drift);
        }

        return drift;
    }

    private bool VerifyTable(
        string registryName,
        TableSchema table,
        IReadOnlyDictionary<(string Schema, string TableName), Dictionary<string, LiveColumnInfo>> liveTables,
        IReadOnlyDictionary<(string Schema, string TableName), LiveTableObjects> liveObjectsByTable,
        List<SchemaDriftItem> drift)
    {
        var shortEntityName = GetShortEntityName(table.EntityName);
        var lookupSchema = _dialect.NormalizeSchemaName(table.Schema);
        if (!liveTables.TryGetValue((lookupSchema, table.TableName), out var liveCols))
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
            return false;
        }

        VerifyColumns(registryName, table, shortEntityName, liveCols, drift);

        if (liveObjectsByTable.Count > 0 || HasExpectedTableObjects(table))
        {
            var liveObjects = liveObjectsByTable.GetValueOrDefault((lookupSchema, table.TableName)) ?? new LiveTableObjects();
            VerifyPrimaryKey(registryName, table, shortEntityName, liveObjects, drift);
            VerifyForeignKeys(registryName, table, shortEntityName, liveObjects, drift);
            VerifyIndexes(registryName, table, shortEntityName, liveObjects, drift);
            VerifyCheckConstraints(registryName, table, shortEntityName, liveObjects, drift);
        }

        return true;
    }

    private static bool HasExpectedTableObjects(TableSchema table) =>
        table.PrimaryKey is { ColumnNames.Count: > 0 } ||
        table.ForeignKeys.Count > 0 ||
        table.Indexes.Count > 0 ||
        table.CheckConstraints.Count > 0;

    private void VerifyColumns(
        string registryName,
        TableSchema table,
        string shortEntityName,
        Dictionary<string, LiveColumnInfo> liveCols,
        List<SchemaDriftItem> drift)
    {
        var expectedCols = table.Columns
            .Where(c => !c.IsSystemColumn)
            .ToDictionary(c => c.ColumnName, StringComparer.OrdinalIgnoreCase);
        var liveLookup = liveCols.Comparer.Equals(StringComparer.OrdinalIgnoreCase)
            ? liveCols
            : new Dictionary<string, LiveColumnInfo>(liveCols, StringComparer.OrdinalIgnoreCase);

        foreach (var col in expectedCols.Values)
        {
            if (!liveLookup.TryGetValue(col.ColumnName, out var liveCol))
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

            var isOracleVirtualComputed = _options.Dialect == SqlDialect.Oracle &&
                                          !string.IsNullOrWhiteSpace(col.ComputedColumnSql);
            if (!isOracleVirtualComputed && liveCol.IsNullable != col.IsNullable)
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

    private static void VerifyPrimaryKey(
        string registryName,
        TableSchema table,
        string shortEntityName,
        LiveTableObjects liveObjects,
        List<SchemaDriftItem> drift)
    {
        var expectedPk = table.PrimaryKey;
        var livePk = liveObjects.PrimaryKey;

        if (expectedPk is null || expectedPk.ColumnNames.Count == 0)
        {
            if (livePk is not null)
            {
                drift.Add(new SchemaDriftItem(
                    registryName,
                    table.QualifiedName,
                    $"PK: {livePk.Name}",
                    "ExtraPrimaryKey",
                    $"Primary key '{livePk.Name}' ({string.Join(", ", livePk.Columns)}) exists in database but is not mapped in C# schema.",
                    EntityName: shortEntityName,
                    Expected: "Not mapped",
                    Actual: $"({string.Join(", ", livePk.Columns)})"));
            }

            return;
        }

        var pkLabel = $"PK: {expectedPk.Name}";
        var expectedText = $"({string.Join(", ", expectedPk.ColumnNames)})";

        if (livePk is null)
        {
            drift.Add(new SchemaDriftItem(
                registryName,
                table.QualifiedName,
                pkLabel,
                "MissingPrimaryKey",
                $"Primary key '{expectedPk.Name}' ({string.Join(", ", expectedPk.ColumnNames)}) is missing in database.",
                EntityName: shortEntityName,
                Expected: expectedText,
                Actual: "Missing"));
            return;
        }

        if (!expectedPk.ColumnNames.SequenceEqual(livePk.Columns, StringComparer.OrdinalIgnoreCase))
        {
            var liveText = $"({string.Join(", ", livePk.Columns)})";
            drift.Add(new SchemaDriftItem(
                registryName,
                table.QualifiedName,
                pkLabel,
                "PrimaryKeyMismatch",
                $"Primary key columns differ: expected {expectedText}, found {liveText}.",
                EntityName: shortEntityName,
                Expected: expectedText,
                Actual: liveText));
        }
    }

    private void VerifyForeignKeys(
        string registryName,
        TableSchema table,
        string shortEntityName,
        LiveTableObjects liveObjects,
        List<SchemaDriftItem> drift)
    {
        var matchedLiveNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var fk in table.ForeignKeys)
        {
            var fkLabel = $"FK: {fk.Name}";
            var expectedPrincipalSchema = _dialect.NormalizeSchemaName(fk.PrincipalSchema);
            var expectedDesc = FormatFkDescription(fk.DependentColumns, expectedPrincipalSchema, fk.PrincipalTable, fk.PrincipalColumns, fk.OnDelete);

            if (!liveObjects.ForeignKeys.TryGetValue(fk.Name, out var liveFk))
            {
                drift.Add(new SchemaDriftItem(
                    registryName,
                    table.QualifiedName,
                    fkLabel,
                    "MissingForeignKey",
                    $"Foreign key '{fk.Name}' is missing in database.",
                    EntityName: shortEntityName,
                    Expected: expectedDesc,
                    Actual: "Missing"));
                continue;
            }

            matchedLiveNames.Add(liveFk.Name);

            var liveDesc = FormatFkDescription(liveFk.DependentColumns, liveFk.PrincipalSchema, liveFk.PrincipalTable, liveFk.PrincipalColumns, liveFk.OnDelete);
            var colsMatch = fk.DependentColumns.SequenceEqual(liveFk.DependentColumns, StringComparer.OrdinalIgnoreCase);
            var principalMatch =
                string.Equals(expectedPrincipalSchema, liveFk.PrincipalSchema, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(fk.PrincipalTable, liveFk.PrincipalTable, StringComparison.OrdinalIgnoreCase) &&
                fk.PrincipalColumns.SequenceEqual(liveFk.PrincipalColumns, StringComparer.OrdinalIgnoreCase);
            var deleteMatch = AreReferentialActionsEquivalent(fk.OnDelete, liveFk.OnDelete);

            if (!colsMatch || !principalMatch || !deleteMatch)
            {
                drift.Add(new SchemaDriftItem(
                    registryName,
                    table.QualifiedName,
                    fkLabel,
                    "ForeignKeyMismatch",
                    $"Foreign key '{fk.Name}' definition differs from database.",
                    EntityName: shortEntityName,
                    Expected: expectedDesc,
                    Actual: liveDesc));
            }
            else if (!fk.IsNotValid && !liveFk.IsValidated)
            {
                drift.Add(new SchemaDriftItem(
                    registryName,
                    table.QualifiedName,
                    fkLabel,
                    "ForeignKeyNotValidated",
                    $"Foreign key '{fk.Name}' exists in database as NOT VALID.",
                    EntityName: shortEntityName,
                    Expected: "VALIDATED",
                    Actual: "NOT VALID"));
            }
        }

        foreach (var liveFk in liveObjects.ForeignKeys.Values.OrderBy(f => f.Name, StringComparer.Ordinal))
        {
            if (matchedLiveNames.Contains(liveFk.Name))
            {
                continue;
            }

            var liveDesc = FormatFkDescription(liveFk.DependentColumns, liveFk.PrincipalSchema, liveFk.PrincipalTable, liveFk.PrincipalColumns, liveFk.OnDelete);
            drift.Add(new SchemaDriftItem(
                registryName,
                table.QualifiedName,
                $"FK: {liveFk.Name}",
                "ExtraForeignKey",
                $"Foreign key '{liveFk.Name}' exists in database but is not mapped in C# schema.",
                EntityName: shortEntityName,
                Expected: "Not mapped",
                Actual: liveDesc));
        }
    }

    private static void VerifyIndexes(
        string registryName,
        TableSchema table,
        string shortEntityName,
        LiveTableObjects liveObjects,
        List<SchemaDriftItem> drift)
    {
        var matchedLiveNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var expectedIndexNames = table.Indexes
            .Select(static i => i.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var idx in table.Indexes)
        {
            var idxLabel = $"INDEX: {idx.Name}";
            var expectedKeyDisplay = idx.Keys.Select(static k => k.DisplayText).ToList();
            var expectedDesc = FormatIndexDescription(idx.IsUnique, expectedKeyDisplay);

            if (!liveObjects.Indexes.TryGetValue(idx.Name, out var liveIdx))
            {
                LiveIndexInfo? sameColumnsLiveIdx = null;
                if (!idx.HasExpressionKeys)
                {
                    foreach (var candidate in liveObjects.Indexes.Values)
                    {
                        if (!candidate.HasExpressionKey &&
                            !matchedLiveNames.Contains(candidate.Name) &&
                            !expectedIndexNames.Contains(candidate.Name) &&
                            expectedKeyDisplay.SequenceEqual(candidate.KeyColumns, StringComparer.OrdinalIgnoreCase))
                        {
                            sameColumnsLiveIdx = candidate;
                            break;
                        }
                    }
                }

                if (sameColumnsLiveIdx is not null)
                {
                    matchedLiveNames.Add(sameColumnsLiveIdx.Name);
                    var liveDesc = FormatIndexDescription(sameColumnsLiveIdx.IsUnique, sameColumnsLiveIdx.KeyColumns);
                    var msg = sameColumnsLiveIdx.IsUnique == idx.IsUnique
                        ? $"Index '{idx.Name}' does not exist in database, but '{sameColumnsLiveIdx.Name}' already indexes the same column(s). Add .HasDatabaseName(\"{sameColumnsLiveIdx.Name}\") to match the database and avoid duplicate-index creation errors."
                        : $"Index '{idx.Name}' does not exist in database, and '{sameColumnsLiveIdx.Name}' already indexes the same column(s) with different uniqueness ({liveDesc}).";
                    drift.Add(new SchemaDriftItem(
                        registryName,
                        table.QualifiedName,
                        idxLabel,
                        "IndexNameMismatch",
                        msg,
                        EntityName: shortEntityName,
                        Expected: $"{idx.Name} ({expectedDesc})",
                        Actual: $"{sameColumnsLiveIdx.Name} ({liveDesc})"));
                    continue;
                }

                drift.Add(new SchemaDriftItem(
                    registryName,
                    table.QualifiedName,
                    idxLabel,
                    "MissingIndex",
                    $"Index '{idx.Name}' is missing in database.",
                    EntityName: shortEntityName,
                    Expected: expectedDesc,
                    Actual: "Missing"));
                continue;
            }

            matchedLiveNames.Add(liveIdx.Name);

            var uniquenessMatches = idx.IsUnique == liveIdx.IsUnique;
            var columnsMatch = (idx.HasExpressionKeys && liveIdx.HasExpressionKey) ||
                expectedKeyDisplay.SequenceEqual(liveIdx.KeyColumns, StringComparer.OrdinalIgnoreCase);

            if (!uniquenessMatches || !columnsMatch)
            {
                var liveDesc = FormatIndexDescription(liveIdx.IsUnique, liveIdx.KeyColumns);
                drift.Add(new SchemaDriftItem(
                    registryName,
                    table.QualifiedName,
                    idxLabel,
                    "IndexMismatch",
                    $"Index '{idx.Name}' definition differs from database.",
                    EntityName: shortEntityName,
                    Expected: expectedDesc,
                    Actual: liveDesc));
            }
        }

        foreach (var liveIdx in liveObjects.Indexes.Values.OrderBy(i => i.Name, StringComparer.Ordinal))
        {
            if (matchedLiveNames.Contains(liveIdx.Name))
            {
                continue;
            }

            var liveDesc = FormatIndexDescription(liveIdx.IsUnique, liveIdx.KeyColumns);
            drift.Add(new SchemaDriftItem(
                registryName,
                table.QualifiedName,
                $"INDEX: {liveIdx.Name}",
                "ExtraIndex",
                $"Index '{liveIdx.Name}' exists in database but is not mapped in C# schema.",
                EntityName: shortEntityName,
                Expected: "Not mapped",
                Actual: liveDesc));
        }
    }

    private static void VerifyCheckConstraints(
        string registryName,
        TableSchema table,
        string shortEntityName,
        LiveTableObjects liveObjects,
        List<SchemaDriftItem> drift)
    {
        var matchedLiveNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var ck in table.CheckConstraints)
        {
            var ckLabel = $"CHECK: {ck.Name}";

            if (!liveObjects.CheckConstraints.TryGetValue(ck.Name, out var liveCk))
            {
                drift.Add(new SchemaDriftItem(
                    registryName,
                    table.QualifiedName,
                    ckLabel,
                    "MissingCheckConstraint",
                    $"Check constraint '{ck.Name}' is missing in database.",
                    EntityName: shortEntityName,
                    Expected: $"CHECK ({ck.Sql})",
                    Actual: "Missing"));
                continue;
            }

            matchedLiveNames.Add(liveCk.Name);

            if (!ck.IsNotValid && !liveCk.IsValidated)
            {
                drift.Add(new SchemaDriftItem(
                    registryName,
                    table.QualifiedName,
                    ckLabel,
                    "CheckConstraintNotValidated",
                    $"Check constraint '{ck.Name}' exists in database as NOT VALID.",
                    EntityName: shortEntityName,
                    Expected: "VALIDATED",
                    Actual: "NOT VALID"));
            }
        }

        foreach (var liveCk in liveObjects.CheckConstraints.Values.OrderBy(c => c.Name, StringComparer.Ordinal))
        {
            if (matchedLiveNames.Contains(liveCk.Name))
            {
                continue;
            }

            drift.Add(new SchemaDriftItem(
                registryName,
                table.QualifiedName,
                $"CHECK: {liveCk.Name}",
                "ExtraCheckConstraint",
                $"Check constraint '{liveCk.Name}' exists in database but is not mapped in C# schema.",
                EntityName: shortEntityName,
                Expected: "Not mapped",
                Actual: "CHECK constraint in DB"));
        }
    }

    private bool AreReferentialActionsEquivalent(DbReferentialAction expected, DbReferentialAction actual)
    {
        if (expected == actual)
        {
            return true;
        }

        // Oracle does not distinguish RESTRICT from NO ACTION in DDL
        if (_dialect.Dialect == SqlDialect.Oracle &&
            (expected is DbReferentialAction.Restrict or DbReferentialAction.NoAction) &&
            (actual is DbReferentialAction.Restrict or DbReferentialAction.NoAction))
        {
            return true;
        }

        return false;
    }

    private static string FormatFkDescription(
        IReadOnlyList<string> depCols,
        string principalSchema,
        string principalTable,
        IReadOnlyList<string> principalCols,
        DbReferentialAction onDelete)
    {
        var target = string.IsNullOrWhiteSpace(principalSchema)
            ? principalTable
            : $"{principalSchema}.{principalTable}";
        var action = onDelete switch
        {
            DbReferentialAction.Cascade => "CASCADE",
            DbReferentialAction.SetNull => "SET NULL",
            DbReferentialAction.SetDefault => "SET DEFAULT",
            DbReferentialAction.Restrict => "RESTRICT",
            _ => "NO ACTION"
        };
        return $"({string.Join(", ", depCols)}) -> {target}({string.Join(", ", principalCols)}) ON DELETE {action}";
    }

    private static string FormatIndexDescription(bool isUnique, IReadOnlyList<string> columns)
    {
        var prefix = isUnique ? "UNIQUE" : "INDEX";
        return columns.Count > 0 ? $"{prefix} ({string.Join(", ", columns)})" : prefix;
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