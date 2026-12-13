using System.Data.Common;

using SharpPersistence.Migrator.Models;

using SharpPersistence.Migrator.Enums;

using SharpPersistence.Migrator.Services;

using static SharpPersistence.Migrator.Dialects.SqlFormatHelper;



namespace SharpPersistence.Migrator.Dialects;



internal static class PostgresLiveSchemaReader

{

    private const int TableBatchSize = 2000;

    private const int CatalogCommandTimeoutSeconds = 120;



    private static void ApplyCatalogCommandTimeout(DbCommand cmd)

    {

        if (cmd.CommandTimeout > 0 && cmd.CommandTimeout < CatalogCommandTimeoutSeconds)

        {

            cmd.CommandTimeout = CatalogCommandTimeoutSeconds;

        }

    }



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

            .ToArray();

        var tableBatches = tableNames.Length > 0

            ? tableNames.Chunk(TableBatchSize).ToArray()

            : [Array.Empty<string>()];

        var relTableFilter = tableNames.Length > 0

            ? "\n  AND c.relname = ANY(@tables)"

            : string.Empty;

        var idxTableFilter = tableNames.Length > 0

            ? "\n  AND t.relname = ANY(@tables)"

            : string.Empty;



        static void AddTablesParam(DbCommand cmd, string[] tables)

        {

            if (tables.Length == 0) return;

            var p = cmd.CreateParameter();

            p.ParameterName = "@tables";

            p.Value = tables;

            cmd.Parameters.Add(p);

        }



        var result = new Dictionary<(string Schema, string Table), LiveTableObjects>(

            SchemaAdaptationAnalyzer.SchemaTableKeyComparer.Instance);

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



        var expectedTableSet = expectedTables.Count > 0

            ? expectedTables

                .Select(t => (NormalizeSchemaName(t.Table.Schema), t.Table.TableName))

                .ToHashSet(SchemaAdaptationAnalyzer.SchemaTableKeyComparer.Instance)

            : null;



        foreach (var tableBatch in tableBatches)

        {

            // 1. Primary keys

            await using (var cmd = conn.CreateCommand())

            {

                ApplyCatalogCommandTimeout(cmd);

                AddTablesParam(cmd, tableBatch);

                cmd.CommandText = $"""

                    SELECT n.nspname, c.relname, con.conname,

                           (SELECT string_agg(a.attname, chr(31) ORDER BY k.ord)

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

                    var schemaName = reader.GetString(0);

                    var tableName = reader.GetString(1);

                    if (expectedTableSet is not null && !expectedTableSet.Contains((schemaName, tableName)))

                    {

                        continue;

                    }



                    var objs = GetOrAdd(result, schemaName, tableName);

                    var cols = reader.IsDBNull(3) ? [] : SplitAggregatedColumnNames(reader.GetString(3));

                    objs.PrimaryKey = new LivePrimaryKeyInfo(reader.GetString(2), cols);

                }

            }



            // 2. Foreign keys

            await using (var cmd = conn.CreateCommand())

            {

                ApplyCatalogCommandTimeout(cmd);

                AddTablesParam(cmd, tableBatch);

                cmd.CommandText = $"""

                    SELECT n.nspname, c.relname, con.conname,

                           (SELECT string_agg(a.attname, chr(31) ORDER BY k.ord)

                            FROM unnest(con.conkey) WITH ORDINALITY AS k(attnum, ord)

                            JOIN pg_catalog.pg_attribute a ON a.attrelid = c.oid AND a.attnum = k.attnum),

                           fn.nspname, fc.relname,

                           (SELECT string_agg(fa.attname, chr(31) ORDER BY fk.ord)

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

                    var schemaName = reader.GetString(0);

                    var tableName = reader.GetString(1);

                    if (expectedTableSet is not null && !expectedTableSet.Contains((schemaName, tableName)))

                    {

                        continue;

                    }



                    var objs = GetOrAdd(result, schemaName, tableName);

                    var fkName = reader.GetString(2);

                    var depCols = reader.IsDBNull(3) ? [] : SplitAggregatedColumnNames(reader.GetString(3));

                    var prinSchema = reader.GetString(4);

                    var prinTable = reader.GetString(5);

                    var prinCols = reader.IsDBNull(6) ? [] : SplitAggregatedColumnNames(reader.GetString(6));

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



            // 3. Indexes (excluding primary-key, invalid concurrent, and exclusion-constraint backing indexes)

            await using (var cmd = conn.CreateCommand())

            {

                ApplyCatalogCommandTimeout(cmd);

                AddTablesParam(cmd, tableBatch);

                cmd.CommandText = $"""

                    SELECT n.nspname, t.relname, ic.relname, i.indisunique,

                           (SELECT string_agg(COALESCE(a.attname, pg_catalog.pg_get_indexdef(i.indexrelid, k.ord::int, true), ''), chr(31) ORDER BY k.ord)

                            FROM unnest(i.indkey::int2[]) WITH ORDINALITY AS k(attnum, ord)

                            LEFT JOIN pg_catalog.pg_attribute a ON a.attrelid = t.oid AND a.attnum = k.attnum

                            WHERE k.ord <= i.indnkeyatts),

                           (i.indexprs IS NOT NULL)

                    FROM pg_catalog.pg_index i

                    JOIN pg_catalog.pg_class t ON t.oid = i.indrelid

                    JOIN pg_catalog.pg_class ic ON ic.oid = i.indexrelid

                    JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace

                    WHERE NOT i.indisprimary

                      AND i.indisvalid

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

                    var schemaName = reader.GetString(0);

                    var tableName = reader.GetString(1);

                    if (expectedTableSet is not null && !expectedTableSet.Contains((schemaName, tableName)))

                    {

                        continue;

                    }



                    var objs = GetOrAdd(result, schemaName, tableName);

                    var idxName = reader.GetString(2);

                    var isUnique = reader.GetBoolean(3);

                    var rawCols = reader.IsDBNull(4) ? string.Empty : reader.GetString(4);

                    var hasExpr = !reader.IsDBNull(5) && reader.GetBoolean(5);

                    var keyCols = string.IsNullOrEmpty(rawCols)

                        ? (hasExpr ? [string.Empty] : [])

                        : SplitAggregatedColumnNames(rawCols, hasExpr);

                    objs.Indexes[idxName] = new LiveIndexInfo(idxName, keyCols, isUnique, hasExpr);

                }

            }



            // 4. Check constraints

            await using (var cmd = conn.CreateCommand())

            {

                ApplyCatalogCommandTimeout(cmd);

                AddTablesParam(cmd, tableBatch);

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

                    var schemaName = reader.GetString(0);

                    var tableName = reader.GetString(1);

                    if (expectedTableSet is not null && !expectedTableSet.Contains((schemaName, tableName)))

                    {

                        continue;

                    }



                    var objs = GetOrAdd(result, schemaName, tableName);

                    var ckName = reader.GetString(2);

                    var isValidated = !reader.IsDBNull(3) && reader.GetBoolean(3);

                    objs.CheckConstraints[ckName] = new LiveCheckConstraintInfo(ckName, isValidated);

                }

            }

        }



        // Split on ASCII unit separator from chr(31) when present, falling back to comma for legacy/mock values.

        return result;



        static string[] SplitAggregatedColumnNames(string raw, bool hasExpr = false) =>

            raw.Contains('\x1f') ? raw.Split('\x1f') : (hasExpr ? [raw] : raw.Split(','));

    }



    public static Task<EfCoreHistoryReadResult> ReadEfCoreMigrationIdsAsync(

        DbConnection conn,

        string? schemaFilter,

        string? tableFilter,

        CancellationToken ct)

    {

        var schemaPredicate = string.IsNullOrWhiteSpace(schemaFilter)

            ? "n.nspname NOT IN ('pg_catalog', 'information_schema')"

            : "LOWER(n.nspname) = LOWER(@schemaFilter)";

        var tablePredicate = string.IsNullOrWhiteSpace(tableFilter)

            ? "LOWER(c.relname) IN ('__efmigrationshistory', '__ef_migrations_history')"

            : "LOWER(c.relname) = LOWER(@tableFilter)";



        var discoverSql = $"""

            SELECT n.nspname, c.relname, a.attname

            FROM pg_catalog.pg_class c

            INNER JOIN pg_catalog.pg_namespace n

                ON n.oid = c.relnamespace

            INNER JOIN pg_catalog.pg_attribute a

                ON a.attrelid = c.oid

               AND a.attnum > 0

               AND NOT a.attisdropped

            WHERE c.relkind IN ('r', 'p')

              AND {schemaPredicate}

              AND {tablePredicate}

              AND LOWER(a.attname) IN ('migrationid', 'migration_id')

            ORDER BY n.nspname, c.relname;

            """;



        return ReadEfCoreMigrationIdsCoreAsync(conn, discoverSql, schemaFilter, tableFilter, "@", ct);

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

            .ToArray();

        var tableBatches = tableNames.Length > 0

            ? tableNames.Chunk(TableBatchSize).ToArray()

            : [Array.Empty<string>()];

        var relTableFilter = tableNames.Length > 0

            ? "\n              AND c.relname = ANY(@tables)"

            : string.Empty;



        var result = new Dictionary<(string Schema, string Table), Dictionary<string, LiveColumnInfo>>(

            SchemaAdaptationAnalyzer.SchemaTableKeyComparer.Instance);

        var expectedTableSet = expectedTables.Count > 0

            ? expectedTables

                .Select(t => (NormalizeSchemaName(t.Table.Schema), t.Table.TableName))

                .ToHashSet(SchemaAdaptationAnalyzer.SchemaTableKeyComparer.Instance)

            : null;



        foreach (var tableBatch in tableBatches)

        {

            await using var cmd = conn.CreateCommand();

            ApplyCatalogCommandTimeout(cmd);

            if (tableBatch.Length > 0)

            {

                var p = cmd.CreateParameter();

                p.ParameterName = "@tables";

                p.Value = tableBatch;

                cmd.Parameters.Add(p);

            }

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

                var schemaName = reader.GetString(0);

                var tableName = reader.GetString(1);

                if (expectedTableSet is not null && !expectedTableSet.Contains((schemaName, tableName)))

                {

                    continue;

                }



                MigrationDialectRegistry.AddLiveColumn(

                    result,

                    schemaName,

                    tableName,

                    reader.GetString(2),

                    reader.GetBoolean(3),

                    reader.GetString(4));

            }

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

        ApplyCatalogCommandTimeout(cmd);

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

        PostgresMigrationDialect.NormalizeSchema(schema);

}



