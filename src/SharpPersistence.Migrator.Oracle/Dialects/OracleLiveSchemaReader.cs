using System.Data.Common;
using System.Globalization;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;
using static SharpPersistence.Migrator.Dialects.SqlFormatHelper;

namespace SharpPersistence.Migrator.Dialects;

internal static class OracleLiveSchemaReader
{
    internal const int OracleInChunkSize = 900;
    internal const int OracleInChunksPerQuery = 10;
    internal const int CatalogCommandTimeoutSeconds = 120;

    internal static void ApplyCatalogCommandTimeout(DbCommand cmd)
    {
        if (cmd.CommandTimeout > 0 && cmd.CommandTimeout < CatalogCommandTimeoutSeconds)
        {
            cmd.CommandTimeout = CatalogCommandTimeoutSeconds;
        }
    }

    internal static IReadOnlyList<string> BuildIndexedInClauses(
        IReadOnlyList<string> values,
        string columnExpr,
        int chunksPerQuery = OracleInChunksPerQuery)
    {
        if (values.Count == 0)
        {
            return [string.Empty];
        }

        // Preserve exact and upper-cased identifiers without wrapping the dictionary column in UPPER(...),
        // keeping Oracle B-tree catalog indexes usable across 30k+ tables.
        var expanded = new HashSet<string>(values.Count * 2, StringComparer.Ordinal);
        foreach (var v in values)
        {
            if (string.IsNullOrWhiteSpace(v))
            {
                continue;
            }

            expanded.Add(v);
            expanded.Add(v.ToUpperInvariant());
        }

        if (expanded.Count == 0)
        {
            return [string.Empty];
        }

        var singleClauses = new List<string>((expanded.Count + OracleInChunkSize - 1) / OracleInChunkSize);
        foreach (var chunk in expanded.Chunk(OracleInChunkSize))
        {
            singleClauses.Add($"{columnExpr} IN ({string.Join(", ", chunk.Select(t => $"'{EscapeLiteral(t)}'"))})");
        }

        var batched = new List<string>((singleClauses.Count + chunksPerQuery - 1) / chunksPerQuery);
        foreach (var batch in singleClauses.Chunk(chunksPerQuery))
        {
            batched.Add(batch.Length == 1
                ? $"\n  AND {batch[0]}"
                : $"\n  AND ({string.Join(" OR ", batch)})");
        }

        return batched;
    }

    internal static string BuildSingleBatchInPredicate(IEnumerable<string> values, string columnExpr)
    {
        var expanded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var v in values)
        {
            if (string.IsNullOrWhiteSpace(v))
            {
                continue;
            }

            expanded.Add(v);
            expanded.Add(v.ToUpperInvariant());
        }

        return BuildExactInPredicate(expanded, columnExpr);
    }

    internal static string BuildExactInPredicate(IEnumerable<string> values, string columnExpr)
    {
        var list = values.Where(static v => !string.IsNullOrWhiteSpace(v)).Distinct(StringComparer.Ordinal).ToList();
        var clauses = new List<string>();
        foreach (var chunk in list.Chunk(OracleInChunkSize))
        {
            clauses.Add($"{columnExpr} IN ({string.Join(", ", chunk.Select(static o => $"'{EscapeLiteral(o)}'"))})");
        }

        return clauses.Count switch
        {
            0 => "1 = 0",
            1 => clauses[0],
            _ => $"({string.Join(" OR ", clauses)})"
        };
    }

    internal static bool TryUnwrapOracleSimpleColumn(string expression, out string columnName)
    {
        columnName = string.Empty;
        var trimmed = expression.Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
        {
            var inner = trimmed[1..^1];
            for (var i = 0; i < inner.Length; i++)
            {
                if (inner[i] == '"')
                {
                    if (i + 1 >= inner.Length || inner[i + 1] != '"')
                    {
                        return false;
                    }

                    i++;
                }
            }

            columnName = inner.Replace("\"\"", "\"", StringComparison.Ordinal);
            return !string.IsNullOrWhiteSpace(columnName);
        }

        if (!char.IsLetter(trimmed[0]))
        {
            return false;
        }

        for (var i = 1; i < trimmed.Length; i++)
        {
            var ch = trimmed[i];
            if (!char.IsLetterOrDigit(ch) && ch is not ('_' or '$' or '#'))
            {
                return false;
            }
        }

        columnName = trimmed.ToUpperInvariant();
        return true;
    }

    public static async Task<Dictionary<(string Schema, string Table), LiveTableObjects>> ReadLiveTableObjectsAsync(
        DbConnection conn,
        IReadOnlyList<(string RegistryName, TableSchema Table)> expectedTables,
        CancellationToken ct)
    {
        var result = new Dictionary<(string Schema, string Table), LiveTableObjects>(
            SchemaAdaptationAnalyzer.SchemaTableKeyComparer.Instance);
        var explicitSchemas = expectedTables
            .Where(t => !string.IsNullOrWhiteSpace(t.Table.Schema))
            .Select(t => t.Table.Schema!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var explicitTableSet = expectedTables
            .Where(t => !string.IsNullOrWhiteSpace(t.Table.Schema))
            .Select(t => (t.Table.Schema!, t.Table.TableName))
            .ToHashSet(SchemaAdaptationAnalyzer.SchemaTableKeyComparer.Instance);
        var unqualifiedTableSet = expectedTables
            .Where(t => string.IsNullOrWhiteSpace(t.Table.Schema))
            .Select(t => t.Table.TableName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hasUnqualified = unqualifiedTableSet.Count > 0;

        var currentUser = (hasUnqualified || explicitSchemas.Count <= 1)
            ? await ReadCurrentUserAsync(conn, ct).ConfigureAwait(false)
            : string.Empty;

        var owners = new List<string>(explicitSchemas);
        if (hasUnqualified && !string.IsNullOrWhiteSpace(currentUser) && !owners.Contains(currentUser, StringComparer.OrdinalIgnoreCase))
        {
            owners.Add(currentUser);
        }

        if (owners.Count == 0)
        {
            return result;
        }

        var tableNames = expectedTables
            .Select(t => t.Table.TableName)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var useTableFilter = tableNames.Count <= OracleInChunkSize * OracleInChunksPerQuery;
        var constraintTableFilters = useTableFilter
            ? BuildIndexedInClauses(tableNames, "c.TABLE_NAME")
            : [string.Empty];
        var indexTableFilters = useTableFilter
            ? BuildIndexedInClauses(tableNames, "i.TABLE_NAME")
            : [string.Empty];

        var isCurrentUserOnly = owners.Count == 1 &&
                                !string.IsNullOrWhiteSpace(currentUser) &&
                                string.Equals(owners[0], currentUser, StringComparison.OrdinalIgnoreCase);

        var ownerFilter = isCurrentUserOnly ? "1 = 1" : BuildSingleBatchInPredicate(owners, "c.OWNER");

        bool IsExpectedTable(string owner, string tableName) =>
            explicitTableSet.Contains((owner, tableName)) ||
            (hasUnqualified &&
             string.Equals(owner, currentUser, StringComparison.OrdinalIgnoreCase) &&
             unqualifiedTableSet.Contains(tableName));

        IEnumerable<string> ResolveTargetSchemas(string owner, string tableName)
        {
            if (explicitTableSet.Contains((owner, tableName)))
            {
                yield return owner;
            }

            if (hasUnqualified &&
                string.Equals(owner, currentUser, StringComparison.OrdinalIgnoreCase) &&
                unqualifiedTableSet.Contains(tableName))
            {
                yield return string.Empty;
            }
        }

        static LiveTableObjects GetOrAdd(Dictionary<(string, string), LiveTableObjects> map, string schema, string table)
        {
            var key = (schema, table);
            if (!map.TryGetValue(key, out var objs))
            {
                objs = new LiveTableObjects();
                map[key] = objs;
            }
            return objs;
        }

        // 1. Primary keys
        var pkCols = new Dictionary<(string Schema, string Table, string Name), List<string>>();
        foreach (var constraintTableFilter in constraintTableFilters)
        {
            await using var cmd = conn.CreateCommand();
            ApplyCatalogCommandTimeout(cmd);
            cmd.CommandText = isCurrentUserOnly
                ? $"""
                    SELECT USER, c.TABLE_NAME, c.CONSTRAINT_NAME, cc.COLUMN_NAME
                    FROM USER_CONSTRAINTS c
                    JOIN USER_CONS_COLUMNS cc ON cc.CONSTRAINT_NAME = c.CONSTRAINT_NAME
                    WHERE c.CONSTRAINT_TYPE = 'P'{constraintTableFilter}
                    ORDER BY c.TABLE_NAME, cc.POSITION
                    """
                : $"""
                    SELECT c.OWNER, c.TABLE_NAME, c.CONSTRAINT_NAME, cc.COLUMN_NAME
                    FROM ALL_CONSTRAINTS c
                    JOIN ALL_CONS_COLUMNS cc ON cc.OWNER = c.OWNER AND cc.CONSTRAINT_NAME = c.CONSTRAINT_NAME
                    WHERE c.CONSTRAINT_TYPE = 'P'
                      AND {ownerFilter}{constraintTableFilter}
                    ORDER BY c.OWNER, c.TABLE_NAME, cc.POSITION
                    """;
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var owner = reader.GetString(0);
                var tableName = reader.GetString(1);
                if (!useTableFilter && !IsExpectedTable(owner, tableName))
                {
                    continue;
                }

                var constraintName = reader.GetString(2);
                var colName = reader.GetString(3);
                foreach (var targetSchema in ResolveTargetSchemas(owner, tableName))
                {
                    var key = (targetSchema, tableName, constraintName);
                    if (!pkCols.TryGetValue(key, out var cols))
                    {
                        cols = [];
                        pkCols[key] = cols;
                    }
                    cols.Add(colName);
                }
            }
        }
        foreach (var ((schema, table, name), cols) in pkCols)
        {
            GetOrAdd(result, schema, table).PrimaryKey = new LivePrimaryKeyInfo(name, cols);
        }

        // 2. Foreign keys
        var fkMap = new Dictionary<(string Schema, string Table, string Name), (List<string> DepCols, string PrinSchema, string PrinTable, List<string> PrinCols, DbReferentialAction OnDelete, bool Validated)>();
        foreach (var constraintTableFilter in constraintTableFilters)
        {
            await using var cmd = conn.CreateCommand();
            ApplyCatalogCommandTimeout(cmd);
            cmd.CommandText = isCurrentUserOnly
                ? $"""
                    SELECT USER, c.TABLE_NAME, c.CONSTRAINT_NAME, cc.COLUMN_NAME,
                           r.OWNER, r.TABLE_NAME, rcc.COLUMN_NAME,
                           c.DELETE_RULE, c.VALIDATED
                    FROM USER_CONSTRAINTS c
                    JOIN USER_CONS_COLUMNS cc ON cc.CONSTRAINT_NAME = c.CONSTRAINT_NAME
                    JOIN ALL_CONSTRAINTS r ON r.OWNER = c.R_OWNER AND r.CONSTRAINT_NAME = c.R_CONSTRAINT_NAME
                    JOIN ALL_CONS_COLUMNS rcc ON rcc.OWNER = r.OWNER AND rcc.CONSTRAINT_NAME = r.CONSTRAINT_NAME AND rcc.POSITION = cc.POSITION
                    WHERE c.CONSTRAINT_TYPE = 'R'{constraintTableFilter}
                    ORDER BY c.TABLE_NAME, c.CONSTRAINT_NAME, cc.POSITION
                    """
                : $"""
                    SELECT c.OWNER, c.TABLE_NAME, c.CONSTRAINT_NAME, cc.COLUMN_NAME,
                           r.OWNER, r.TABLE_NAME, rcc.COLUMN_NAME,
                           c.DELETE_RULE, c.VALIDATED
                    FROM ALL_CONSTRAINTS c
                    JOIN ALL_CONS_COLUMNS cc ON cc.OWNER = c.OWNER AND cc.CONSTRAINT_NAME = c.CONSTRAINT_NAME
                    JOIN ALL_CONSTRAINTS r ON r.OWNER = c.R_OWNER AND r.CONSTRAINT_NAME = c.R_CONSTRAINT_NAME
                    JOIN ALL_CONS_COLUMNS rcc ON rcc.OWNER = r.OWNER AND rcc.CONSTRAINT_NAME = r.CONSTRAINT_NAME AND rcc.POSITION = cc.POSITION
                    WHERE c.CONSTRAINT_TYPE = 'R'
                      AND {ownerFilter}{constraintTableFilter}
                    ORDER BY c.OWNER, c.TABLE_NAME, c.CONSTRAINT_NAME, cc.POSITION
                    """;
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var owner = reader.GetString(0);
                var tableName = reader.GetString(1);
                if (!useTableFilter && !IsExpectedTable(owner, tableName))
                {
                    continue;
                }

                var constraintName = reader.GetString(2);
                var depCol = reader.GetString(3);
                var prinOwner = reader.GetString(4);
                var prinTable = reader.GetString(5);
                var prinCol = reader.GetString(6);
                var delRule = reader.IsDBNull(7) ? "NO ACTION" : reader.GetString(7);
                var validated = !reader.IsDBNull(8) && string.Equals(reader.GetString(8), "VALIDATED", StringComparison.OrdinalIgnoreCase);

                foreach (var targetSchema in ResolveTargetSchemas(owner, tableName))
                {
                    var key = (targetSchema, tableName, constraintName);
                    if (!fkMap.TryGetValue(key, out var entry))
                    {
                        var onDelete = delRule.ToUpperInvariant() switch
                        {
                            "CASCADE" => DbReferentialAction.Cascade,
                            "SET NULL" => DbReferentialAction.SetNull,
                            _ => DbReferentialAction.NoAction
                        };
                        var resolvedPrinSchema = ResolveTargetSchemas(prinOwner, prinTable).FirstOrDefault() ?? prinOwner;
                        entry = ([], resolvedPrinSchema, prinTable, [], onDelete, validated);
                        fkMap[key] = entry;
                    }
                    entry.DepCols.Add(depCol);
                    entry.PrinCols.Add(prinCol);
                }
            }
        }
        foreach (var ((schema, table, name), entry) in fkMap)
        {
            GetOrAdd(result, schema, table).ForeignKeys[name] = new LiveForeignKeyInfo(
                name, entry.DepCols, entry.PrinSchema, entry.PrinTable, entry.PrinCols, entry.OnDelete, entry.Validated);
        }

        // 3. Indexes (excluding primary-key and LOB indexes)
        var idxOwnerFilter = isCurrentUserOnly ? "1 = 1" : BuildSingleBatchInPredicate(owners, "i.TABLE_OWNER");
        var idxMap = new Dictionary<(string Schema, string Table, string Name), (bool IsUnique, bool HasExpressionKey, List<string> Cols)>();
        foreach (var indexTableFilter in indexTableFilters)
        {
            await using var cmd = conn.CreateCommand();
            ApplyCatalogCommandTimeout(cmd);
            OracleCommandHelper.EnableLongFetch(cmd, 1024);
            cmd.CommandText = isCurrentUserOnly
                ? $"""
                    SELECT USER, i.TABLE_NAME, i.INDEX_NAME, i.UNIQUENESS, i.INDEX_TYPE, ic.COLUMN_NAME, ic.DESCEND, ie.COLUMN_EXPRESSION
                    FROM USER_INDEXES i
                    JOIN USER_IND_COLUMNS ic ON ic.INDEX_NAME = i.INDEX_NAME
                    LEFT JOIN USER_IND_EXPRESSIONS ie
                      ON ie.INDEX_NAME = ic.INDEX_NAME
                     AND ie.COLUMN_POSITION = ic.COLUMN_POSITION
                    WHERE i.INDEX_TYPE <> 'LOB'
                      AND i.TABLE_OWNER = USER{indexTableFilter}
                      AND NOT EXISTS (
                          SELECT 1 FROM USER_CONSTRAINTS pk
                          WHERE pk.TABLE_NAME = i.TABLE_NAME
                            AND pk.CONSTRAINT_TYPE = 'P'
                            AND pk.INDEX_NAME = i.INDEX_NAME
                      )
                    ORDER BY i.TABLE_NAME, i.INDEX_NAME, ic.COLUMN_POSITION
                    """
                : $"""
                    SELECT i.TABLE_OWNER, i.TABLE_NAME, i.INDEX_NAME, i.UNIQUENESS, i.INDEX_TYPE, ic.COLUMN_NAME, ic.DESCEND, ie.COLUMN_EXPRESSION
                    FROM ALL_INDEXES i
                    JOIN ALL_IND_COLUMNS ic ON ic.INDEX_OWNER = i.OWNER AND ic.INDEX_NAME = i.INDEX_NAME
                    LEFT JOIN ALL_IND_EXPRESSIONS ie
                      ON ie.INDEX_OWNER = ic.INDEX_OWNER
                     AND ie.INDEX_NAME = ic.INDEX_NAME
                     AND ie.COLUMN_POSITION = ic.COLUMN_POSITION
                    WHERE i.INDEX_TYPE <> 'LOB'
                      AND {idxOwnerFilter}{indexTableFilter}
                      AND NOT EXISTS (
                          SELECT 1 FROM ALL_CONSTRAINTS pk
                          WHERE pk.OWNER = i.TABLE_OWNER
                            AND pk.TABLE_NAME = i.TABLE_NAME
                            AND pk.CONSTRAINT_TYPE = 'P'
                            AND pk.INDEX_NAME = i.INDEX_NAME
                      )
                    ORDER BY i.TABLE_OWNER, i.TABLE_NAME, i.INDEX_NAME, ic.COLUMN_POSITION
                    """;
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var owner = reader.GetString(0);
                var tableName = reader.GetString(1);
                if (!useTableFilter && !IsExpectedTable(owner, tableName))
                {
                    continue;
                }

                var indexName = reader.GetString(2);
                var colName = reader.GetString(5);
                var isDescendingSysCol =
                    reader.FieldCount > 7 &&
                    !reader.IsDBNull(6) &&
                    string.Equals(reader.GetString(6), "DESC", StringComparison.OrdinalIgnoreCase) &&
                    colName.StartsWith("SYS_NC", StringComparison.OrdinalIgnoreCase);

                var resolvedDescSimpleCol = false;
                if (isDescendingSysCol && !reader.IsDBNull(7) &&
                    TryUnwrapOracleSimpleColumn(reader.GetString(7), out var unwrapped))
                {
                    colName = unwrapped;
                    resolvedDescSimpleCol = true;
                }

                var isFunctionBased = !reader.IsDBNull(4) &&
                                      reader.GetString(4).Contains("FUNCTION-BASED", StringComparison.OrdinalIgnoreCase);
                var keyIsExpression = isFunctionBased && !resolvedDescSimpleCol &&
                                      (colName.StartsWith("SYS_NC", StringComparison.OrdinalIgnoreCase) ||
                                       (reader.FieldCount > 7 && !reader.IsDBNull(7)));

                foreach (var targetSchema in ResolveTargetSchemas(owner, tableName))
                {
                    var key = (targetSchema, tableName, indexName);
                    if (!idxMap.TryGetValue(key, out var entry))
                    {
                        var isUnique = string.Equals(reader.GetString(3), "UNIQUE", StringComparison.OrdinalIgnoreCase);
                        entry = (isUnique, keyIsExpression, []);
                    }
                    else if (keyIsExpression && !entry.HasExpressionKey)
                    {
                        entry.HasExpressionKey = true;
                    }

                    entry.Cols.Add(colName);
                    idxMap[key] = entry;
                }
            }
        }
        foreach (var ((schema, table, name), entry) in idxMap)
        {
            GetOrAdd(result, schema, table).Indexes[name] = new LiveIndexInfo(name, entry.Cols, entry.IsUnique, entry.HasExpressionKey);
        }

        // 4. User-defined check constraints (excluding system-generated and NN_* ENABLE NOVALIDATE NOT NULL constraints)
        foreach (var constraintTableFilter in constraintTableFilters)
        {
            await using var cmd = conn.CreateCommand();
            ApplyCatalogCommandTimeout(cmd);
            OracleCommandHelper.EnableLongFetch(cmd, 512);
            cmd.CommandText = isCurrentUserOnly
                ? $"""
                    SELECT USER, c.TABLE_NAME, c.CONSTRAINT_NAME, c.VALIDATED, c.SEARCH_CONDITION
                    FROM USER_CONSTRAINTS c
                    WHERE c.CONSTRAINT_TYPE = 'C'
                      AND c.GENERATED = 'USER NAME'{constraintTableFilter}
                    """
                : $"""
                    SELECT c.OWNER, c.TABLE_NAME, c.CONSTRAINT_NAME, c.VALIDATED, c.SEARCH_CONDITION
                    FROM ALL_CONSTRAINTS c
                    WHERE c.CONSTRAINT_TYPE = 'C'
                      AND c.GENERATED = 'USER NAME'
                      AND {ownerFilter}{constraintTableFilter}
                    """;
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var owner = reader.GetString(0);
                var tableName = reader.GetString(1);
                if (!useTableFilter && !IsExpectedTable(owner, tableName))
                {
                    continue;
                }

                var ckName = reader.GetString(2);
                if (ckName.StartsWith("NN_", StringComparison.Ordinal) &&
                    reader.FieldCount > 4 &&
                    !reader.IsDBNull(4) &&
                    reader.GetString(4).Trim().EndsWith("IS NOT NULL", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var validated = !reader.IsDBNull(3) && string.Equals(reader.GetString(3), "VALIDATED", StringComparison.OrdinalIgnoreCase);
                foreach (var targetSchema in ResolveTargetSchemas(owner, tableName))
                {
                    var objs = GetOrAdd(result, targetSchema, tableName);
                    objs.CheckConstraints[ckName] = new LiveCheckConstraintInfo(ckName, validated);
                }
            }
        }

        return result;
    }

    public static Task<EfCoreHistoryReadResult> ReadEfCoreMigrationIdsAsync(
        DbConnection conn,
        string? schemaFilter,
        string? tableFilter,
        CancellationToken ct)
    {
        var schemaPredicate = string.IsNullOrWhiteSpace(schemaFilter)
            ? "1 = 1"
            : "UPPER(t.OWNER) = UPPER(:schemaFilter)";
        var tablePredicate = string.IsNullOrWhiteSpace(tableFilter)
            ? "UPPER(t.TABLE_NAME) IN ('__EFMIGRATIONSHISTORY', '__EF_MIGRATIONS_HISTORY')"
            : "UPPER(t.TABLE_NAME) = UPPER(:tableFilter)";

        var discoverSql = $"""
            SELECT t.OWNER, t.TABLE_NAME, c.COLUMN_NAME
            FROM ALL_TABLES t
            INNER JOIN ALL_TAB_COLUMNS c
                ON c.OWNER = t.OWNER
               AND c.TABLE_NAME = t.TABLE_NAME
            WHERE {schemaPredicate}
              AND {tablePredicate}
              AND UPPER(c.COLUMN_NAME) IN ('MIGRATIONID', 'MIGRATION_ID')
            ORDER BY t.OWNER, t.TABLE_NAME
            """;

        return ReadEfCoreMigrationIdsCoreAsync(
            conn,
            discoverSql,
            schemaFilter,
            tableFilter,
            string.Empty,
            ct,
            OracleCommandHelper.EnableBindByName);
    }

    public static async Task<Dictionary<(string Schema, string Table), Dictionary<string, LiveColumnInfo>>> ReadLiveColumnsAsync(
        DbConnection conn,
        IReadOnlyList<(string RegistryName, TableSchema Table)> expectedTables,
        CancellationToken ct)
    {
        var result = new Dictionary<(string Schema, string Table), Dictionary<string, LiveColumnInfo>>(
            SchemaAdaptationAnalyzer.SchemaTableKeyComparer.Instance);
        var hasUnqualified = expectedTables.Any(t => string.IsNullOrWhiteSpace(t.Table.Schema));
        var explicitSchemas = expectedTables
            .Where(t => !string.IsNullOrWhiteSpace(t.Table.Schema))
            .Select(t => t.Table.Schema!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (hasUnqualified)
        {
            var unqualifiedTables = expectedTables
                .Where(t => string.IsNullOrWhiteSpace(t.Table.Schema))
                .Select(t => t.Table.TableName)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var useFilter = unqualifiedTables.Count <= OracleInChunkSize;
            var unqualifiedSet = useFilter ? null : unqualifiedTables.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var tableFilters = useFilter
                ? BuildIndexedInClauses(unqualifiedTables, "c.TABLE_NAME")
                : [string.Empty];

            foreach (var tableFilter in tableFilters)
            {
                await using var cmd = conn.CreateCommand();
                ApplyCatalogCommandTimeout(cmd);
                cmd.CommandText = string.IsNullOrEmpty(tableFilter)
                    ? "SELECT c.TABLE_NAME, c.COLUMN_NAME, c.NULLABLE, c.DATA_TYPE, c.CHAR_LENGTH, c.DATA_PRECISION, c.DATA_SCALE, c.DATA_LENGTH FROM USER_TAB_COLUMNS c INNER JOIN USER_TABLES t ON t.TABLE_NAME = c.TABLE_NAME"
                    : $"SELECT c.TABLE_NAME, c.COLUMN_NAME, c.NULLABLE, c.DATA_TYPE, c.CHAR_LENGTH, c.DATA_PRECISION, c.DATA_SCALE, c.DATA_LENGTH FROM USER_TAB_COLUMNS c INNER JOIN USER_TABLES t ON t.TABLE_NAME = c.TABLE_NAME WHERE 1 = 1{tableFilter}";
                await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var tableName = reader.GetString(0);
                    if (unqualifiedSet is not null && !unqualifiedSet.Contains(tableName))
                    {
                        continue;
                    }

                    MigrationDialectRegistry.AddLiveColumn(
                        result,
                        string.Empty,
                        tableName,
                        reader.GetString(1),
                        string.Equals(reader.GetString(2), "Y", StringComparison.OrdinalIgnoreCase),
                        FormatOracleLiveType(reader, 3));
                }
            }
        }

        if (explicitSchemas.Count > 0)
        {
            foreach (var ownerGroup in expectedTables
                         .Where(t => !string.IsNullOrWhiteSpace(t.Table.Schema))
                         .GroupBy(t => t.Table.Schema!, StringComparer.Ordinal))
            {
                var owner = ownerGroup.Key;
                var ownerTables = ownerGroup
                    .Select(t => t.Table.TableName)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                var useFilter = ownerTables.Count <= OracleInChunkSize;
                var ownerTableSet = useFilter ? null : ownerTables.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var ownerPredicate = BuildSingleBatchInPredicate([owner], "c.OWNER");
                var tableFilters = useFilter
                    ? BuildIndexedInClauses(ownerTables, "c.TABLE_NAME")
                    : [string.Empty];

                foreach (var tableFilter in tableFilters)
                {
                    await using var cmd = conn.CreateCommand();
                    ApplyCatalogCommandTimeout(cmd);
                    cmd.CommandText =
                        $"SELECT c.OWNER, c.TABLE_NAME, c.COLUMN_NAME, c.NULLABLE, c.DATA_TYPE, c.CHAR_LENGTH, c.DATA_PRECISION, c.DATA_SCALE, c.DATA_LENGTH FROM ALL_TAB_COLUMNS c INNER JOIN ALL_TABLES t ON t.OWNER = c.OWNER AND t.TABLE_NAME = c.TABLE_NAME WHERE {ownerPredicate}{tableFilter}";

                    await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        var tableName = reader.GetString(1);
                        if (ownerTableSet is not null && !ownerTableSet.Contains(tableName))
                        {
                            continue;
                        }

                        MigrationDialectRegistry.AddLiveColumn(
                            result,
                            reader.GetString(0),
                            tableName,
                            reader.GetString(2),
                            string.Equals(reader.GetString(3), "Y", StringComparison.OrdinalIgnoreCase),
                            FormatOracleLiveType(reader, 4));
                    }
                }
            }
        }

        return result;
    }

    private static string FormatOracleLiveType(DbDataReader reader, int dataTypeOrdinal)
    {
        var dataType = reader.GetString(dataTypeOrdinal);
        var charLen = reader.IsDBNull(dataTypeOrdinal + 1) ? (int?)null : Convert.ToInt32(reader.GetValue(dataTypeOrdinal + 1));
        var precision = reader.IsDBNull(dataTypeOrdinal + 2) ? (int?)null : Convert.ToInt32(reader.GetValue(dataTypeOrdinal + 2));
        var scale = reader.IsDBNull(dataTypeOrdinal + 3) ? (int?)null : Convert.ToInt32(reader.GetValue(dataTypeOrdinal + 3));
        var dataLen = reader.IsDBNull(dataTypeOrdinal + 4) ? (int?)null : Convert.ToInt32(reader.GetValue(dataTypeOrdinal + 4));

        if (dataType is "VARCHAR2" or "NVARCHAR2" or "CHAR" or "NCHAR" && charLen is > 0)
        {
            return $"{dataType}({charLen.Value})";
        }

        if (string.Equals(dataType, "RAW", StringComparison.OrdinalIgnoreCase) && dataLen is > 0)
        {
            return $"RAW({dataLen.Value})";
        }

        if (string.Equals(dataType, "FLOAT", StringComparison.OrdinalIgnoreCase) && precision is > 0 and < 126)
        {
            return $"FLOAT({precision.Value})";
        }

        if (string.Equals(dataType, "NUMBER", StringComparison.OrdinalIgnoreCase))
        {
            if (precision.HasValue)
            {
                return scale.HasValue && scale.Value != 0
                    ? $"NUMBER({precision.Value},{scale.Value})"
                    : $"NUMBER({precision.Value})";
            }

            if (scale == 0)
            {
                return "NUMBER(38)";
            }

            if (scale.HasValue)
            {
                return $"NUMBER(*,{scale.Value})";
            }
        }

        return dataType;
    }


    public static async Task<string> ReadCurrentUserAsync(DbConnection conn, CancellationToken ct)
    {
        await using var userCmd = conn.CreateCommand();
        ApplyCatalogCommandTimeout(userCmd);
        userCmd.CommandText = "SELECT USER FROM DUAL";
        return Convert.ToString(await userCmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture) ?? string.Empty;
    }

    public static async Task<IReadOnlyList<(string Schema, string Table)>> ReadLiveTableNamesAsync(
        DbConnection conn,
        IReadOnlyList<string> schemas,
        CancellationToken ct)
    {
        var result = new List<(string Schema, string Table)>();
        var hasUnqualified = schemas.Any(string.IsNullOrWhiteSpace);
        var explicitSchemas = schemas
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (hasUnqualified && explicitSchemas.Count > 0)
        {
            var currentUser = await ReadCurrentUserAsync(conn, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(currentUser) &&
                explicitSchemas.Contains(currentUser, StringComparer.OrdinalIgnoreCase))
            {
                hasUnqualified = false;
            }
        }

        if (hasUnqualified)
        {
            await using var cmd = conn.CreateCommand();
            ApplyCatalogCommandTimeout(cmd);
            cmd.CommandText = "SELECT TABLE_NAME FROM USER_TABLES ORDER BY TABLE_NAME";
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                result.Add((string.Empty, reader.GetString(0)));
            }
        }

        if (explicitSchemas.Count > 0)
        {
            var ownerPredicate = BuildSingleBatchInPredicate(explicitSchemas, "OWNER");
            await using var cmd = conn.CreateCommand();
            ApplyCatalogCommandTimeout(cmd);
            cmd.CommandText = $"SELECT OWNER, TABLE_NAME FROM ALL_TABLES WHERE {ownerPredicate} ORDER BY OWNER, TABLE_NAME";
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                result.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        return result;
    }
}

