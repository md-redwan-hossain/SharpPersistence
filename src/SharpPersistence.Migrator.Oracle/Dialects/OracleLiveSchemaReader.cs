using System.Data.Common;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Models;

using System.Globalization;
using SharpPersistence.Migrator.Enums;

namespace SharpPersistence.Migrator.Dialects;

internal static class OracleLiveSchemaReader
{
    public static async Task<Dictionary<(string Schema, string Table), LiveTableObjects>> ReadLiveTableObjectsAsync(
        DbConnection conn,
        IReadOnlyList<(string RegistryName, TableSchema Table)> expectedTables,
        CancellationToken ct)
    {
        var result = new Dictionary<(string Schema, string Table), LiveTableObjects>();
        var explicitSchemas = expectedTables
            .Where(t => !string.IsNullOrWhiteSpace(t.Table.Schema))
            .Select(t => t.Table.Schema!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var hasUnqualified = expectedTables.Any(t => string.IsNullOrWhiteSpace(t.Table.Schema));

        var currentUser = hasUnqualified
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
        var constraintTableFilter = tableNames.Count is > 0 and <= 1000
            ? $"\n  AND c.TABLE_NAME IN ({string.Join(", ", tableNames.Select(t => $"'{EscapeLiteral(t)}'"))})"
            : string.Empty;
        var indexTableFilter = tableNames.Count is > 0 and <= 1000
            ? $"\n  AND i.TABLE_NAME IN ({string.Join(", ", tableNames.Select(t => $"'{EscapeLiteral(t)}'"))})"
            : string.Empty;

        var ownerFilter = $"UPPER(c.OWNER) IN ({string.Join(", ", owners.Select(o => $"'{EscapeLiteral(o.ToUpperInvariant())}'"))})";
        string NormalizeOwner(string owner) =>
            hasUnqualified && string.Equals(owner, currentUser, StringComparison.OrdinalIgnoreCase) &&
            !explicitSchemas.Contains(owner, StringComparer.OrdinalIgnoreCase)
                ? string.Empty
                : owner;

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
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT c.OWNER, c.TABLE_NAME, c.CONSTRAINT_NAME, cc.COLUMN_NAME
                FROM ALL_CONSTRAINTS c
                JOIN ALL_CONS_COLUMNS cc ON cc.OWNER = c.OWNER AND cc.CONSTRAINT_NAME = c.CONSTRAINT_NAME
                WHERE c.CONSTRAINT_TYPE = 'P'
                  AND {ownerFilter}{constraintTableFilter}
                ORDER BY c.OWNER, c.TABLE_NAME, cc.POSITION
                """;
            var pkCols = new Dictionary<(string Schema, string Table, string Name), List<string>>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var key = (NormalizeOwner(reader.GetString(0)), reader.GetString(1), reader.GetString(2));
                if (!pkCols.TryGetValue(key, out var cols))
                {
                    cols = [];
                    pkCols[key] = cols;
                }
                cols.Add(reader.GetString(3));
            }
            foreach (var ((schema, table, name), cols) in pkCols)
            {
                GetOrAdd(result, schema, table).PrimaryKey = new LivePrimaryKeyInfo(name, cols);
            }
        }

        // 2. Foreign keys
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"""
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
            var fkMap = new Dictionary<(string Schema, string Table, string Name), (List<string> DepCols, string PrinSchema, string PrinTable, List<string> PrinCols, DbReferentialAction OnDelete, bool Validated)>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var key = (NormalizeOwner(reader.GetString(0)), reader.GetString(1), reader.GetString(2));
                if (!fkMap.TryGetValue(key, out var entry))
                {
                    var delRule = reader.IsDBNull(7) ? "NO ACTION" : reader.GetString(7);
                    var onDelete = delRule.ToUpperInvariant() switch
                    {
                        "CASCADE" => DbReferentialAction.Cascade,
                        "SET NULL" => DbReferentialAction.SetNull,
                        _ => DbReferentialAction.NoAction
                    };
                    var validated = !reader.IsDBNull(8) && string.Equals(reader.GetString(8), "VALIDATED", StringComparison.OrdinalIgnoreCase);
                    entry = ([], NormalizeOwner(reader.GetString(4)), reader.GetString(5), [], onDelete, validated);
                    fkMap[key] = entry;
                }
                entry.DepCols.Add(reader.GetString(3));
                entry.PrinCols.Add(reader.GetString(6));
            }
            foreach (var ((schema, table, name), entry) in fkMap)
            {
                GetOrAdd(result, schema, table).ForeignKeys[name] = new LiveForeignKeyInfo(
                    name, entry.DepCols, entry.PrinSchema, entry.PrinTable, entry.PrinCols, entry.OnDelete, entry.Validated);
            }
        }

        // 3. Indexes (excluding primary-key and LOB indexes)
        await using (var cmd = conn.CreateCommand())
        {
            var idxOwnerFilter = $"UPPER(i.TABLE_OWNER) IN ({string.Join(", ", owners.Select(o => $"'{EscapeLiteral(o.ToUpperInvariant())}'"))})";
            cmd.CommandText = $"""
                SELECT i.TABLE_OWNER, i.TABLE_NAME, i.INDEX_NAME, i.UNIQUENESS, i.INDEX_TYPE, ic.COLUMN_NAME
                FROM ALL_INDEXES i
                JOIN ALL_IND_COLUMNS ic ON ic.INDEX_OWNER = i.OWNER AND ic.INDEX_NAME = i.INDEX_NAME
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
            var idxMap = new Dictionary<(string Schema, string Table, string Name), (bool IsUnique, bool HasExpressionKey, List<string> Cols)>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var key = (NormalizeOwner(reader.GetString(0)), reader.GetString(1), reader.GetString(2));
                if (!idxMap.TryGetValue(key, out var entry))
                {
                    var isUnique = string.Equals(reader.GetString(3), "UNIQUE", StringComparison.OrdinalIgnoreCase);
                    var hasExpressionKey = !reader.IsDBNull(4) &&
                                           reader.GetString(4).Contains("FUNCTION-BASED", StringComparison.OrdinalIgnoreCase);
                    entry = (isUnique, hasExpressionKey, []);
                    idxMap[key] = entry;
                }
                entry.Cols.Add(reader.GetString(5));
            }
            foreach (var ((schema, table, name), entry) in idxMap)
            {
                GetOrAdd(result, schema, table).Indexes[name] = new LiveIndexInfo(name, entry.Cols, entry.IsUnique, entry.HasExpressionKey);
            }
        }

        // 4. User-defined check constraints (excluding system-generated NOT NULL constraints)
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT c.OWNER, c.TABLE_NAME, c.CONSTRAINT_NAME, c.VALIDATED
                FROM ALL_CONSTRAINTS c
                WHERE c.CONSTRAINT_TYPE = 'C'
                  AND c.GENERATED = 'USER NAME'
                  AND {ownerFilter}{constraintTableFilter}
                """;
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var objs = GetOrAdd(result, NormalizeOwner(reader.GetString(0)), reader.GetString(1));
                var ckName = reader.GetString(2);
                var validated = !reader.IsDBNull(3) && string.Equals(reader.GetString(3), "VALIDATED", StringComparison.OrdinalIgnoreCase);
                objs.CheckConstraints[ckName] = new LiveCheckConstraintInfo(ckName, validated);
            }
        }

        // When both unqualified tables (defaulting to currentUser) and tables explicitly mapped to currentUser
        // exist in the same model, mirror currentUser's live objects under "" so unqualified lookups match too.
        if (hasUnqualified &&
            !string.IsNullOrWhiteSpace(currentUser) &&
            explicitSchemas.Contains(currentUser, StringComparer.OrdinalIgnoreCase))
        {
            var mirrors = result
                .Where(kv => string.Equals(kv.Key.Schema, currentUser, StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var (key, objs) in mirrors)
            {
                result.TryAdd((string.Empty, key.Table), objs);
            }
        }

        return result;
    }

    public static async Task<EfCoreHistoryReadResult> ReadEfCoreMigrationIdsAsync(
        DbConnection conn,
        string? schemaFilter,
        string? tableFilter,
        CancellationToken ct)
    {
        var historyTables = new List<(string Owner, string Table, string Column)>();
        await using (var discoverCmd = conn.CreateCommand())
        {
            var schemaPredicate = string.IsNullOrWhiteSpace(schemaFilter)
                ? "1 = 1"
                : "UPPER(t.OWNER) = UPPER(:schemaFilter)";
            var tablePredicate = string.IsNullOrWhiteSpace(tableFilter)
                ? "UPPER(t.TABLE_NAME) IN ('__EFMIGRATIONSHISTORY', '__EF_MIGRATIONS_HISTORY')"
                : "UPPER(t.TABLE_NAME) = UPPER(:tableFilter)";

            discoverCmd.CommandText = $"""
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

            if (!string.IsNullOrWhiteSpace(schemaFilter))
            {
                var pSchema = discoverCmd.CreateParameter();
                pSchema.ParameterName = "schemaFilter";
                pSchema.Value = schemaFilter.Trim();
                discoverCmd.Parameters.Add(pSchema);
            }

            if (!string.IsNullOrWhiteSpace(tableFilter))
            {
                var pTable = discoverCmd.CreateParameter();
                pTable.ParameterName = "tableFilter";
                pTable.Value = tableFilter.Trim();
                discoverCmd.Parameters.Add(pTable);
            }

            await using var discoverReader = await discoverCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await discoverReader.ReadAsync(ct).ConfigureAwait(false))
            {
                historyTables.Add((
                    discoverReader.GetString(0),
                    discoverReader.GetString(1),
                    discoverReader.GetString(2)));
            }
        }

        if (historyTables.Count == 0)
        {
            return new EfCoreHistoryReadResult([], []);
        }

        var discoveredNames = historyTables
            .Select(t => $"{t.Owner}.{t.Table}")
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (owner, table, column) in historyTables)
        {
            await using var readCmd = conn.CreateCommand();
            var quotedOwner = $"\"{owner.Replace("\"", "\"\"")}\"";
            var quotedTable = $"\"{table.Replace("\"", "\"\"")}\"";
            var quotedCol = $"\"{column.Replace("\"", "\"\"")}\"";
            readCmd.CommandText = $"SELECT {quotedCol} FROM {quotedOwner}.{quotedTable} ORDER BY {quotedCol}";
            await using var reader = await readCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (!reader.IsDBNull(0))
                {
                    ids.Add(reader.GetString(0));
                }
            }
        }

        return new EfCoreHistoryReadResult(
            discoveredNames,
            ids.OrderBy(id => id, StringComparer.Ordinal).ToList());
    }

    public static async Task<Dictionary<(string Schema, string Table), Dictionary<string, LiveColumnInfo>>> ReadLiveColumnsAsync(
        DbConnection conn,
        IReadOnlyList<(string RegistryName, TableSchema Table)> expectedTables,
        CancellationToken ct)
    {
        var result = new Dictionary<(string Schema, string Table), Dictionary<string, LiveColumnInfo>>();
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

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = unqualifiedTables.Count is > 0 and <= 1000
                ? $"SELECT TABLE_NAME, COLUMN_NAME, NULLABLE, DATA_TYPE, CHAR_LENGTH, DATA_PRECISION, DATA_SCALE, DATA_LENGTH FROM USER_TAB_COLUMNS WHERE TABLE_NAME IN ({string.Join(", ", unqualifiedTables.Select(t => $"'{EscapeLiteral(t)}'"))})"
                : "SELECT TABLE_NAME, COLUMN_NAME, NULLABLE, DATA_TYPE, CHAR_LENGTH, DATA_PRECISION, DATA_SCALE, DATA_LENGTH FROM USER_TAB_COLUMNS";
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                MigrationDialectRegistry.AddLiveColumn(
                    result,
                    string.Empty,
                    reader.GetString(0),
                    reader.GetString(1),
                    string.Equals(reader.GetString(2), "Y", StringComparison.OrdinalIgnoreCase),
                    FormatOracleLiveType(reader, 3));
            }
        }

        foreach (var owner in explicitSchemas)
        {
            var ownerTables = expectedTables
                .Where(t => string.Equals(t.Table.Schema, owner, StringComparison.Ordinal))
                .Select(t => t.Table.TableName)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            foreach (var chunk in ownerTables.Chunk(1000))
            {
                await using var cmd = conn.CreateCommand();
                OracleCommandHelper.EnableBindByName(cmd);
                var inClause = string.Join(", ", chunk.Select(t => $"'{EscapeLiteral(t)}'"));
                cmd.CommandText =
                    $"SELECT OWNER, TABLE_NAME, COLUMN_NAME, NULLABLE, DATA_TYPE, CHAR_LENGTH, DATA_PRECISION, DATA_SCALE, DATA_LENGTH FROM ALL_TAB_COLUMNS WHERE UPPER(OWNER) = UPPER(:owner) AND TABLE_NAME IN ({inClause})";
                var p = cmd.CreateParameter();
                p.ParameterName = "owner";
                p.Value = owner;
                cmd.Parameters.Add(p);

                await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    MigrationDialectRegistry.AddLiveColumn(
                        result,
                        reader.GetString(0),
                        reader.GetString(1),
                        reader.GetString(2),
                        string.Equals(reader.GetString(3), "Y", StringComparison.OrdinalIgnoreCase),
                        FormatOracleLiveType(reader, 4));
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

        if (string.Equals(dataType, "NUMBER", StringComparison.OrdinalIgnoreCase) && precision.HasValue)
        {
            return scale is > 0
                ? $"NUMBER({precision.Value},{scale.Value})"
                : $"NUMBER({precision.Value})";
        }

        return dataType;
    }


    public static async Task<string> ReadCurrentUserAsync(DbConnection conn, CancellationToken ct)
    {
        await using var userCmd = conn.CreateCommand();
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
            cmd.CommandText = "SELECT TABLE_NAME FROM USER_TABLES ORDER BY TABLE_NAME";
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                result.Add((string.Empty, reader.GetString(0)));
            }
        }

        if (explicitSchemas.Count > 0)
        {
            var inClause = string.Join(", ", explicitSchemas.Select(s => $"'{EscapeLiteral(s.ToUpperInvariant())}'"));
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT OWNER, TABLE_NAME FROM ALL_TABLES WHERE UPPER(OWNER) IN ({inClause}) ORDER BY OWNER, TABLE_NAME";
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                result.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        return result;
    }

    private static string Quote(string identifier) =>
        $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    private static string EscapeLiteral(string value) =>
        value.Replace("'", "''", StringComparison.Ordinal);
}

