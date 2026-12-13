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

    private bool UseCaseSensitiveIdentifiers =>
        _options.Dialect == SqlDialect.PostgreSql &&
        _options.IdentifierCase is SqlIdentifierCase.PascalCase or SqlIdentifierCase.CamelCase;

    private StringComparer IdentifierComparer =>
        UseCaseSensitiveIdentifiers
            ? StringComparer.Ordinal
            : StringComparer.OrdinalIgnoreCase;

    private StringComparison IdentifierComparison =>
        UseCaseSensitiveIdentifiers
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;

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
        var rawLiveTables = await _dialect.ReadLiveColumnsAsync(conn, single, ct).ConfigureAwait(false);
        var rawLiveObjects = await _dialect.ReadLiveTableObjectsAsync(conn, single, ct).ConfigureAwait(false);
        await ReadMissingCaseMismatchedTablesAsync(conn, single, rawLiveTables, rawLiveObjects, ct).ConfigureAwait(false);

        var liveTables = ToTableLookup(rawLiveTables);
        var liveTableNames = UseCaseSensitiveIdentifiers ? null : ToLiveTableNameLookup(rawLiveTables);
        var liveObjectsByTable = ToTableLookup(rawLiveObjects);
        var drift = new List<SchemaDriftItem>();

        var tableExists = VerifyTable(registryName, table, liveTables, liveTableNames, liveObjectsByTable, drift);
        return (tableExists, drift);
    }

    internal async Task<IReadOnlyList<SchemaDriftItem>> VerifyAsync(
        DbConnection conn,
        IReadOnlyList<(IEntityRegistry Registry, DbMigratorModel Model)>? preScannedRegistries,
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
        await ReadMissingCaseMismatchedTablesAsync(conn, expectedTables, liveTables, liveObjectsByTable, ct).ConfigureAwait(false);

        return VerifyCore(expectedTables, liveTables, liveObjectsByTable);
    }

    private async Task ReadMissingCaseMismatchedTablesAsync(
        DbConnection conn,
        IReadOnlyList<(string RegistryName, TableSchema Table)> expectedTables,
        Dictionary<(string Schema, string TableName), Dictionary<string, LiveColumnInfo>> liveTables,
        Dictionary<(string Schema, string TableName), LiveTableObjects> liveObjectsByTable,
        CancellationToken ct)
    {
        if (UseCaseSensitiveIdentifiers)
        {
            return;
        }

        var existingLookup = SchemaAdaptationAnalyzer.ToCaseInsensitiveLookup(liveTables);
        List<(string RegistryName, TableSchema Table)>? missing = null;
        foreach (var entry in expectedTables)
        {
            var lookupSchema = _dialect.NormalizeSchemaName(entry.Table.Schema);
            if (!existingLookup.ContainsKey((lookupSchema, entry.Table.TableName)))
            {
                missing ??= [];
                missing.Add(entry);
            }
        }

        if (missing is null)
        {
            return;
        }

        var hasUnqualified = missing.Any(m => string.IsNullOrWhiteSpace(m.Table.Schema));
        var hasExplicit = missing.Any(m => !string.IsNullOrWhiteSpace(m.Table.Schema));
        var defaultSchema = hasUnqualified && hasExplicit
            ? await _dialect.ResolveDefaultSchemaAsync(conn, ct).ConfigureAwait(false)
            : null;
        string ResolveEffectiveSchema(string? schema)
        {
            var normalized = _dialect.NormalizeSchemaName(schema);
            return string.IsNullOrWhiteSpace(normalized) && !string.IsNullOrWhiteSpace(defaultSchema)
                ? defaultSchema
                : normalized;
        }

        var missingSchemas = missing
            .Select(m => ResolveEffectiveSchema(m.Table.Schema))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var liveTableNames = await _dialect.ReadLiveTableNamesAsync(conn, missingSchemas, ct).ConfigureAwait(false);
        if (liveTableNames.Count == 0)
        {
            return;
        }

        var resolved = SchemaAdaptationAnalyzer.ResolveLiveQueryTables(missing, liveTableNames, ResolveEffectiveSchema);
        var caseMismatched = new List<(string RegistryName, TableSchema Table)>();
        for (var i = 0; i < missing.Count; i++)
        {
            if (!string.Equals(missing[i].Table.TableName, resolved[i].Table.TableName, StringComparison.Ordinal))
            {
                caseMismatched.Add(resolved[i]);
            }
        }

        if (caseMismatched.Count == 0)
        {
            return;
        }

        var extraCols = await _dialect.ReadLiveColumnsAsync(conn, caseMismatched, ct).ConfigureAwait(false);
        foreach (var (key, cols) in extraCols)
        {
            liveTables.TryAdd(key, cols);
        }

        var extraObjs = await _dialect.ReadLiveTableObjectsAsync(conn, caseMismatched, ct).ConfigureAwait(false);
        foreach (var (key, obj) in extraObjs)
        {
            liveObjectsByTable.TryAdd(key, obj);
        }
    }

    internal IReadOnlyList<SchemaDriftItem> VerifyCore(
        IReadOnlyList<(string RegistryName, TableSchema Table)> expectedTables,
        IReadOnlyDictionary<(string Schema, string TableName), Dictionary<string, LiveColumnInfo>> liveTables,
        IReadOnlyDictionary<(string Schema, string TableName), LiveTableObjects> liveObjectsByTable)
    {
        var liveColsLookup = ToTableLookup(liveTables);
        var liveTableNames = UseCaseSensitiveIdentifiers ? null : ToLiveTableNameLookup(liveTables);
        var liveObjectsLookup = ToTableLookup(liveObjectsByTable);
        var drift = new List<SchemaDriftItem>();
        foreach (var (registryName, table) in expectedTables)
        {
            VerifyTable(registryName, table, liveColsLookup, liveTableNames, liveObjectsLookup, drift);
        }

        return drift;
    }

    private static Dictionary<(string Schema, string TableName), string> ToLiveTableNameLookup<TValue>(
        IReadOnlyDictionary<(string Schema, string TableName), TValue> source)
    {
        var result = new Dictionary<(string Schema, string TableName), string>(
            source.Count,
            SchemaAdaptationAnalyzer.SchemaTableKeyComparer.Instance);
        foreach (var key in source.Keys)
        {
            result.TryAdd(key, key.TableName);
        }

        return result;
    }

    private IReadOnlyDictionary<(string Schema, string TableName), TValue> ToTableLookup<TValue>(
        IReadOnlyDictionary<(string Schema, string TableName), TValue> source)
    {
        if (!UseCaseSensitiveIdentifiers)
        {
            return SchemaAdaptationAnalyzer.ToCaseInsensitiveLookup(source);
        }

        var result = new Dictionary<(string Schema, string TableName), TValue>(
            source.Count,
            QualifiedTableKeyComparer.Ordinal);
        foreach (var (key, value) in source)
        {
            result.TryAdd(key, value);
        }

        return result;
    }

    private static Dictionary<string, TValue> ToSafeDictionary<TValue>(
        Dictionary<string, TValue> source,
        StringComparer comparer)
    {
        if (source.Comparer.Equals(comparer))
        {
            return source;
        }

        var result = new Dictionary<string, TValue>(source.Count, comparer);
        foreach (var (key, value) in source)
        {
            result.TryAdd(key, value);
        }

        return result;
    }

    private bool VerifyTable(
        string registryName,
        TableSchema table,
        IReadOnlyDictionary<(string Schema, string TableName), Dictionary<string, LiveColumnInfo>> liveTables,
        Dictionary<(string Schema, string TableName), string>? liveTableNames,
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

        if (liveTableNames is not null &&
            liveTableNames.TryGetValue((lookupSchema, table.TableName), out var liveTableName) &&
            !string.Equals(table.TableName, liveTableName, StringComparison.Ordinal))
        {
            var errCode = _options.Dialect == SqlDialect.Oracle ? "ORA-00942" : "42P01";
            drift.Add(new SchemaDriftItem(
                registryName,
                table.QualifiedName,
                null,
                "TableNameCaseMismatch",
                $"Table name casing differs: C# expects '{table.TableName}', live database has \"{liveTableName}\" (can cause {errCode} on queries).",
                EntityName: shortEntityName,
                Expected: table.TableName,
                Actual: liveTableName));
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
        var comparer = IdentifierComparer;
        var expectedCols = new Dictionary<string, ColumnSchema>(comparer);
        foreach (var c in table.Columns)
        {
            if (!c.IsSystemColumn)
            {
                expectedCols.TryAdd(c.ColumnName, c);
            }
        }

        var liveLookup = ToSafeDictionary(liveCols, comparer);
        Dictionary<string, string>? liveNameLookup = null;
        if (!UseCaseSensitiveIdentifiers)
        {
            liveNameLookup = new Dictionary<string, string>(liveCols.Count, comparer);
            foreach (var liveColName in liveCols.Keys)
            {
                liveNameLookup.TryAdd(liveColName, liveColName);
            }
        }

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

            if (liveNameLookup is not null &&
                liveNameLookup.TryGetValue(col.ColumnName, out var liveColName) &&
                !string.Equals(col.ColumnName, liveColName, StringComparison.Ordinal))
            {
                var errCode = _options.Dialect == SqlDialect.Oracle ? "ORA-00904" : "42703";
                drift.Add(new SchemaDriftItem(
                    registryName,
                    table.QualifiedName,
                    col.ColumnName,
                    "ColumnNameCaseMismatch",
                    $"Column name casing differs: C# expects '{col.ColumnName}', live database has \"{liveColName}\" (can cause {errCode} on queries).",
                    EntityName: shortEntityName,
                    Expected: col.ColumnName,
                    Actual: liveColName));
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

    private void VerifyPrimaryKey(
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

        if (!expectedPk.ColumnNames.SequenceEqual(livePk.Columns, IdentifierComparer))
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
        else if (!string.IsNullOrWhiteSpace(expectedPk.Name) &&
                 !string.IsNullOrWhiteSpace(livePk.Name) &&
                 !IdentifierComparer.Equals(expectedPk.Name, livePk.Name))
        {
            drift.Add(new SchemaDriftItem(
                registryName,
                table.QualifiedName,
                pkLabel,
                "PrimaryKeyNameMismatch",
                $"Primary key name differs: expected '{expectedPk.Name}', found '{livePk.Name}' in database.",
                EntityName: shortEntityName,
                Expected: expectedPk.Name,
                Actual: livePk.Name));
        }
    }

    private void VerifyForeignKeys(
        string registryName,
        TableSchema table,
        string shortEntityName,
        LiveTableObjects liveObjects,
        List<SchemaDriftItem> drift)
    {
        var comparer = IdentifierComparer;
        var comparison = IdentifierComparison;
        var liveFks = ToSafeDictionary(liveObjects.ForeignKeys, comparer);
        var matchedLiveNames = new HashSet<string>(comparer);

        foreach (var fk in table.ForeignKeys)
        {
            var fkLabel = $"FK: {fk.Name}";
            var expectedPrincipalSchema = _dialect.NormalizeSchemaName(fk.PrincipalSchema);
            var expectedDesc = FormatFkDescription(fk.DependentColumns, expectedPrincipalSchema, fk.PrincipalTable, fk.PrincipalColumns, fk.OnDelete);

            if (!liveFks.TryGetValue(fk.Name, out var liveFk))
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

            var livePrincipalSchema = _dialect.NormalizeSchemaName(liveFk.PrincipalSchema);
            var liveDesc = FormatFkDescription(liveFk.DependentColumns, livePrincipalSchema, liveFk.PrincipalTable, liveFk.PrincipalColumns, liveFk.OnDelete);
            var colsMatch = fk.DependentColumns.SequenceEqual(liveFk.DependentColumns, comparer);
            var principalMatch =
                string.Equals(expectedPrincipalSchema, livePrincipalSchema, comparison) &&
                string.Equals(fk.PrincipalTable, liveFk.PrincipalTable, comparison) &&
                fk.PrincipalColumns.SequenceEqual(liveFk.PrincipalColumns, comparer);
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

    private void VerifyIndexes(
        string registryName,
        TableSchema table,
        string shortEntityName,
        LiveTableObjects liveObjects,
        List<SchemaDriftItem> drift)
    {
        var comparer = IdentifierComparer;
        var liveIndexes = ToSafeDictionary(liveObjects.Indexes, comparer);
        var matchedLiveNames = new HashSet<string>(comparer);
        var expectedIndexNames = table.Indexes
            .Select(static i => i.Name)
            .ToHashSet(comparer);

        foreach (var idx in table.Indexes)
        {
            var idxLabel = $"INDEX: {idx.Name}";
            var expectedKeyDisplay = idx.Keys.Select(static k => k.DisplayText).ToList();
            var expectedDesc = FormatIndexDescription(idx.IsUnique, expectedKeyDisplay);

            if (!liveIndexes.TryGetValue(idx.Name, out var liveIdx))
            {
                LiveIndexInfo? sameColumnsLiveIdx = null;
                if (!idx.HasExpressionKeys)
                {
                    foreach (var candidate in liveObjects.Indexes.Values)
                    {
                        if (!candidate.HasExpressionKey &&
                            !matchedLiveNames.Contains(candidate.Name) &&
                            !expectedIndexNames.Contains(candidate.Name) &&
                            expectedKeyDisplay.SequenceEqual(candidate.KeyColumns, comparer))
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
            var columnsMatch = idx.HasExpressionKeys || liveIdx.HasExpressionKey
                ? AreIndexExpressionsEqual(expectedKeyDisplay, liveIdx.KeyColumns, idx.HasExpressionKeys, liveIdx.HasExpressionKey)
                : expectedKeyDisplay.SequenceEqual(liveIdx.KeyColumns, comparer);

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

    private void VerifyCheckConstraints(
        string registryName,
        TableSchema table,
        string shortEntityName,
        LiveTableObjects liveObjects,
        List<SchemaDriftItem> drift)
    {
        var comparer = IdentifierComparer;
        var liveChecks = ToSafeDictionary(liveObjects.CheckConstraints, comparer);
        var matchedLiveNames = new HashSet<string>(comparer);

        foreach (var ck in table.CheckConstraints)
        {
            var ckLabel = $"CHECK: {ck.Name}";

            if (!liveChecks.TryGetValue(ck.Name, out var liveCk))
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

    private bool AreReferentialActionsEquivalent(DbReferentialAction expected, DbReferentialAction actual) =>
        AreReferentialActionsEquivalent(_dialect.Dialect, expected, actual);

    internal static bool AreReferentialActionsEquivalent(
        SqlDialect dialect,
        DbReferentialAction expected,
        DbReferentialAction actual)
    {
        if (expected == actual)
        {
            return true;
        }

        // Oracle does not distinguish RESTRICT from NO ACTION in DDL
        if (dialect == SqlDialect.Oracle &&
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

    internal static bool AreIndexExpressionsEqual(
        IReadOnlyList<string> expectedKeys,
        IReadOnlyList<string> liveKeys,
        bool expectedHasExpr,
        bool liveHasExpr)
    {
        if (expectedHasExpr != liveHasExpr || expectedKeys.Count != liveKeys.Count)
        {
            return false;
        }

        for (var i = 0; i < expectedKeys.Count; i++)
        {
            var liveKey = liveKeys[i];
            if (IsOpaqueLiveExpressionPlaceholder(liveKey))
            {
                continue;
            }

            if (!string.Equals(
                    NormalizeSqlExpression(expectedKeys[i]),
                    NormalizeSqlExpression(liveKey),
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsOpaqueLiveExpressionPlaceholder(string liveKey) =>
        string.IsNullOrWhiteSpace(liveKey) ||
        liveKey.StartsWith("SYS_NC", StringComparison.OrdinalIgnoreCase) ||
        liveKey.Equals("<expr>", StringComparison.OrdinalIgnoreCase) ||
        liveKey.Equals("(expression)", StringComparison.OrdinalIgnoreCase);

    internal static string NormalizeSqlExpression(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return string.Empty;
        }

        var trimmed = sql.Trim();
        while (trimmed.Length >= 2 && trimmed[0] == '(' && trimmed[^1] == ')' && HasMatchingOuterParens(trimmed))
        {
            trimmed = trimmed[1..^1].Trim();
        }

        var sb = new System.Text.StringBuilder(trimmed.Length);
        var prevSpace = false;
        var inSingleQuote = false;
        for (var i = 0; i < trimmed.Length; i++)
        {
            var ch = trimmed[i];
            if (inSingleQuote)
            {
                sb.Append(ch);
                if (ch == '\'')
                {
                    if (i + 1 < trimmed.Length && trimmed[i + 1] == '\'')
                    {
                        sb.Append('\'');
                        i++;
                    }
                    else
                    {
                        inSingleQuote = false;
                    }
                }

                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                prevSpace = true;
                continue;
            }

            if (prevSpace && sb.Length > 0 && sb[^1] != '(' && ch is not ')' and not ',')
            {
                sb.Append(' ');
            }

            sb.Append(ch);
            prevSpace = false;
            if (ch == '\'')
            {
                inSingleQuote = true;
            }
        }

        return sb.ToString();
    }

    private static bool HasMatchingOuterParens(string text)
    {
        var depth = 0;
        var inSingleQuote = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (inSingleQuote)
            {
                if (ch == '\'')
                {
                    if (i + 1 < text.Length && text[i + 1] == '\'')
                    {
                        i++;
                    }
                    else
                    {
                        inSingleQuote = false;
                    }
                }

                continue;
            }

            if (ch == '\'')
            {
                inSingleQuote = true;
            }
            else if (ch == '(')
            {
                depth++;
            }
            else if (ch == ')')
            {
                depth--;
                if (depth == 0 && i < text.Length - 1)
                {
                    return false;
                }
            }
        }

        return depth == 0;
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

    private sealed class QualifiedTableKeyComparer(StringComparer comparer) : IEqualityComparer<(string Schema, string TableName)>
    {
        public static readonly QualifiedTableKeyComparer Ordinal = new(StringComparer.Ordinal);

        public bool Equals((string Schema, string TableName) x, (string Schema, string TableName) y) =>
            comparer.Equals(x.Schema, y.Schema) && comparer.Equals(x.TableName, y.TableName);

        public int GetHashCode((string Schema, string TableName) obj) =>
            HashCode.Combine(comparer.GetHashCode(obj.Schema), comparer.GetHashCode(obj.TableName));
    }
}