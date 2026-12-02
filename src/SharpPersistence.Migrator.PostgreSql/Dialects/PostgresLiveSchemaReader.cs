using System.Data.Common;
using SharpPersistence.Migrator.Models;

using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Enums;

namespace SharpPersistence.Migrator.Dialects;

internal static class PostgresLiveSchemaReader
{
    public static async Task<Dictionary<(string Schema, string Table), LiveTableObjects>> ReadLiveTableObjectsAsync(
        DbConnection conn,
        IReadOnlyList<(string RegistryName, TableSchema Table)> expectedTables,
        CancellationToken ct)
    {
        var schemas = expectedTables
            .Select(t => NormalizeSchemaName(t.Table.Schema))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var schemaFilter = schemas.Count > 0
            ? $"AND n.nspname IN ({string.Join(", ", schemas.Select(s => $"'{EscapeLiteral(s)}'"))})"
            : "AND n.nspname NOT IN ('pg_catalog', 'information_schema')";

        var tableNames = expectedTables
            .Select(t => t.Table.TableName)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var relTableFilter = tableNames.Count is > 0 and <= 1000
            ? $"\n  AND c.relname IN ({string.Join(", ", tableNames.Select(t => $"'{EscapeLiteral(t)}'"))})"
            : string.Empty;
        var idxTableFilter = tableNames.Count is > 0 and <= 1000
            ? $"\n  AND t.relname IN ({string.Join(", ", tableNames.Select(t => $"'{EscapeLiteral(t)}'"))})"
            : string.Empty;

        var result = new Dictionary<(string Schema, string Table), LiveTableObjects>();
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
                SELECT n.nspname, c.relname, con.conname,
                       (SELECT string_agg(a.attname, ',' ORDER BY k.ord)
                        FROM unnest(con.conkey) WITH ORDINALITY AS k(attnum, ord)
                        JOIN pg_catalog.pg_attribute a ON a.attrelid = c.oid AND a.attnum = k.attnum)
                FROM pg_catalog.pg_constraint con
                JOIN pg_catalog.pg_class c ON c.oid = con.conrelid
                JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                WHERE con.contype = 'p'
                  AND c.relkind IN ('r', 'p')
                  {schemaFilter}{relTableFilter}
                """;
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var objs = GetOrAdd(result, reader.GetString(0), reader.GetString(1));
                var cols = reader.IsDBNull(3) ? [] : reader.GetString(3).Split(',');
                objs.PrimaryKey = new LivePrimaryKeyInfo(reader.GetString(2), cols);
            }
        }

        // 2. Foreign keys
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT n.nspname, c.relname, con.conname,
                       (SELECT string_agg(a.attname, ',' ORDER BY k.ord)
                        FROM unnest(con.conkey) WITH ORDINALITY AS k(attnum, ord)
                        JOIN pg_catalog.pg_attribute a ON a.attrelid = c.oid AND a.attnum = k.attnum),
                       fn.nspname, fc.relname,
                       (SELECT string_agg(fa.attname, ',' ORDER BY fk.ord)
                        FROM unnest(con.confkey) WITH ORDINALITY AS fk(attnum, ord)
                        JOIN pg_catalog.pg_attribute fa ON fa.attrelid = fc.oid AND fa.attnum = fk.attnum),
                       con.confdeltype::text,
                       con.convalidated
                FROM pg_catalog.pg_constraint con
                JOIN pg_catalog.pg_class c ON c.oid = con.conrelid
                JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                JOIN pg_catalog.pg_class fc ON fc.oid = con.confrelid
                JOIN pg_catalog.pg_namespace fn ON fn.oid = fc.relnamespace
                WHERE con.contype = 'f'
                  AND c.relkind IN ('r', 'p')
                  {schemaFilter}{relTableFilter}
                """;
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var objs = GetOrAdd(result, reader.GetString(0), reader.GetString(1));
                var fkName = reader.GetString(2);
                var depCols = reader.IsDBNull(3) ? [] : reader.GetString(3).Split(',');
                var prinSchema = reader.GetString(4);
                var prinTable = reader.GetString(5);
                var prinCols = reader.IsDBNull(6) ? [] : reader.GetString(6).Split(',');
                var delCode = reader.IsDBNull(7) ? "a" : reader.GetString(7);
                var onDelete = delCode switch
                {
                    "c" => DbReferentialAction.Cascade,
                    "n" => DbReferentialAction.SetNull,
                    "d" => DbReferentialAction.SetDefault,
                    "r" => DbReferentialAction.Restrict,
                    _ => DbReferentialAction.NoAction
                };
                var isValidated = !reader.IsDBNull(8) && reader.GetBoolean(8);
                objs.ForeignKeys[fkName] = new LiveForeignKeyInfo(
                    fkName, depCols, prinSchema, prinTable, prinCols, onDelete, isValidated);
            }
        }

        // 3. Indexes (excluding primary-key and exclusion-constraint backing indexes)
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT n.nspname, t.relname, ic.relname, i.indisunique,
                       (SELECT string_agg(COALESCE(a.attname, ''), ',' ORDER BY k.ord)
                        FROM unnest(i.indkey::int2[]) WITH ORDINALITY AS k(attnum, ord)
                        LEFT JOIN pg_catalog.pg_attribute a ON a.attrelid = t.oid AND a.attnum = k.attnum
                        WHERE k.ord <= i.indnkeyatts)
                FROM pg_catalog.pg_index i
                JOIN pg_catalog.pg_class t ON t.oid = i.indrelid
                JOIN pg_catalog.pg_class ic ON ic.oid = i.indexrelid
                JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace
                WHERE NOT i.indisprimary
                  AND t.relkind IN ('r', 'p')
                  AND NOT EXISTS (
                      SELECT 1 FROM pg_catalog.pg_constraint con
                      WHERE con.conindid = i.indexrelid AND con.contype = 'x'
                  )
                  {schemaFilter}{idxTableFilter}
                """;
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var objs = GetOrAdd(result, reader.GetString(0), reader.GetString(1));
                var idxName = reader.GetString(2);
                var isUnique = reader.GetBoolean(3);
                var rawCols = reader.IsDBNull(4) ? string.Empty : reader.GetString(4);
                var parts = string.IsNullOrEmpty(rawCols) ? [] : rawCols.Split(',');
                var hasExpr = parts.Any(string.IsNullOrEmpty);
                var keyCols = parts.Where(p => !string.IsNullOrEmpty(p)).ToArray();
                objs.Indexes[idxName] = new LiveIndexInfo(idxName, keyCols, isUnique, hasExpr);
            }
        }

        // 4. Check constraints
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT n.nspname, c.relname, con.conname, con.convalidated
                FROM pg_catalog.pg_constraint con
                JOIN pg_catalog.pg_class c ON c.oid = con.conrelid
                JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                WHERE con.contype = 'c'
                  AND c.relkind IN ('r', 'p')
                  {schemaFilter}{relTableFilter}
                """;
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var objs = GetOrAdd(result, reader.GetString(0), reader.GetString(1));
                var ckName = reader.GetString(2);
                var isValidated = !reader.IsDBNull(3) && reader.GetBoolean(3);
                objs.CheckConstraints[ckName] = new LiveCheckConstraintInfo(ckName, isValidated);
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
        var historyTables = new List<(string Schema, string Table, string Column)>();
        await using (var discoverCmd = conn.CreateCommand())
        {
            var schemaPredicate = string.IsNullOrWhiteSpace(schemaFilter)
                ? "t.table_schema NOT IN ('pg_catalog', 'information_schema')"
                : "LOWER(t.table_schema) = LOWER(@schemaFilter)";
            var tablePredicate = string.IsNullOrWhiteSpace(tableFilter)
                ? "LOWER(t.table_name) IN ('__efmigrationshistory', '__ef_migrations_history')"
                : "LOWER(t.table_name) = LOWER(@tableFilter)";

            discoverCmd.CommandText = $"""
                SELECT t.table_schema, t.table_name, c.column_name
                FROM information_schema.tables t
                INNER JOIN information_schema.columns c
                    ON c.table_schema = t.table_schema
                   AND c.table_name = t.table_name
                WHERE t.table_type = 'BASE TABLE'
                  AND {schemaPredicate}
                  AND {tablePredicate}
                  AND LOWER(c.column_name) IN ('migrationid', 'migration_id')
                ORDER BY t.table_schema, t.table_name;
                """;

            if (!string.IsNullOrWhiteSpace(schemaFilter))
            {
                var pSchema = discoverCmd.CreateParameter();
                pSchema.ParameterName = "@schemaFilter";
                pSchema.Value = schemaFilter.Trim();
                discoverCmd.Parameters.Add(pSchema);
            }

            if (!string.IsNullOrWhiteSpace(tableFilter))
            {
                var pTable = discoverCmd.CreateParameter();
                pTable.ParameterName = "@tableFilter";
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
            .Select(t => $"{t.Schema}.{t.Table}")
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (schema, table, column) in historyTables)
        {
            await using var readCmd = conn.CreateCommand();
            var quotedSchema = $"\"{schema.Replace("\"", "\"\"")}\"";
            var quotedTable = $"\"{table.Replace("\"", "\"\"")}\"";
            var quotedCol = $"\"{column.Replace("\"", "\"\"")}\"";
            readCmd.CommandText = $"SELECT {quotedCol} FROM {quotedSchema}.{quotedTable} ORDER BY {quotedCol};";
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
        var schemas = expectedTables
            .Select(t => NormalizeSchemaName(t.Table.Schema))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var schemaFilter = schemas.Count > 0
            ? $"AND n.nspname IN ({string.Join(", ", schemas.Select(s => $"'{EscapeLiteral(s)}'"))})"
            : "AND n.nspname NOT IN ('pg_catalog', 'information_schema')";

        var tableNames = expectedTables
            .Select(t => t.Table.TableName)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var relTableFilter = tableNames.Count is > 0 and <= 1000
            ? $"\n              AND c.relname IN ({string.Join(", ", tableNames.Select(t => $"'{EscapeLiteral(t)}'"))})"
            : string.Empty;

        var result = new Dictionary<(string Schema, string Table), Dictionary<string, LiveColumnInfo>>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT n.nspname, c.relname, a.attname, NOT a.attnotnull, pg_catalog.format_type(a.atttypid, a.atttypmod)
            FROM pg_catalog.pg_attribute a
            JOIN pg_catalog.pg_class c ON c.oid = a.attrelid
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE a.attnum > 0
              AND NOT a.attisdropped
              AND c.relkind IN ('r', 'p')
              {schemaFilter}{relTableFilter}
            """;

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            MigrationDialectRegistry.AddLiveColumn(
                result,
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetBoolean(3),
                reader.GetString(4));
        }

        return result;
    }


    public static async Task<IReadOnlyList<(string Schema, string Table)>> ReadLiveTableNamesAsync(
        DbConnection conn,
        IReadOnlyList<string> schemas,
        CancellationToken ct)
    {
        var normalized = schemas
            .Select(NormalizeSchemaName)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (normalized.Count == 0)
        {
            return [];
        }

        var inClause = string.Join(", ", normalized.Select(s => $"'{EscapeLiteral(s)}'"));
        var result = new List<(string Schema, string Table)>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT n.nspname, c.relname
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE c.relkind IN ('r', 'p')
              AND n.nspname IN ({inClause})
            ORDER BY n.nspname, c.relname
            """;

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add((reader.GetString(0), reader.GetString(1)));
        }

        return result;
    }

    private static string NormalizeSchemaName(string? schema) =>
        string.IsNullOrWhiteSpace(schema) ? "public" : schema.Trim();

    private static string Quote(string identifier) =>
        $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    private static string EscapeLiteral(string value) =>
        value.Replace("'", "''", StringComparison.Ordinal);
}

