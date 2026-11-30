using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Services;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Models;
using static SharpPersistence.Migrator.Dialects.SqlFormatHelper;

namespace SharpPersistence.Migrator.Dialects;

internal sealed class PostgresMigrationDialect : IMigrationDialect
{
    public SqlDialect Dialect => SqlDialect.PostgreSql;
    public string PingSql => "SELECT 1";
    public bool SupportsGlobalExtensionsAndEnums => true;
    public bool SupportsComputedStorageMode => true;
    public bool SupportsTransactionalDdl => true;

    public ISqlDialectGenerator CreateDdlGenerator() => new PostgresDialectGenerator();

    public string NormalizeSchemaName(string? schema) =>
        string.IsNullOrWhiteSpace(schema) ? "public" : schema.Trim();

    public async Task<Dictionary<(string Schema, string Table), LiveTableObjects>> ReadLiveTableObjectsAsync(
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
                  {schemaFilter}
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
                  {schemaFilter}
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
                  {schemaFilter}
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
                  {schemaFilter}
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
    public bool AreSqlTypesCompatible(string depSqlType, string prinSqlType) =>
        string.Equals(depSqlType, prinSqlType, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(NormalizeTypeName(depSqlType), NormalizeTypeName(prinSqlType), StringComparison.OrdinalIgnoreCase);

    public string ResolveSequenceSqlType(Type clrType)
    {
        var t = Nullable.GetUnderlyingType(clrType) ?? clrType;
        return t == typeof(short) ? "smallint" : t == typeof(int) ? "integer" : "bigint";
    }

    public IEnumerable<string> SplitScriptStatements(string sql)
    {
        if (!DbMigrator.ContainsConcurrentlyToken(SqlDdlPatterns.StripCommentsAndLiterals(sql)))
        {
            yield return sql;
            yield break;
        }

        // PostgreSQL rejects CONCURRENTLY inside multi-statement implicit transaction batches;
        // split into individual top-level statements respecting comments, strings, and dollar-quoted blocks.
        var start = 0;
        var inSingleQuote = false;
        var inDoubleQuote = false;
        var inLineComment = false;
        var blockCommentDepth = 0;
        string? dollarTag = null;

        for (var i = 0; i < sql.Length; i++)
        {
            var c = sql[i];

            if (inLineComment)
            {
                if (c == '\n') inLineComment = false;
                continue;
            }

            if (blockCommentDepth > 0)
            {
                if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
                {
                    blockCommentDepth++;
                    i++;
                }
                else if (c == '*' && i + 1 < sql.Length && sql[i + 1] == '/')
                {
                    blockCommentDepth--;
                    i++;
                }

                continue;
            }

            if (dollarTag is not null)
            {
                if (c == '$' && sql.AsSpan(i).StartsWith(dollarTag.AsSpan(), StringComparison.Ordinal))
                {
                    i += dollarTag.Length - 1;
                    dollarTag = null;
                }

                continue;
            }

            if (inSingleQuote)
            {
                if (c == '\'')
                {
                    if (i + 1 < sql.Length && sql[i + 1] == '\'') i++;
                    else inSingleQuote = false;
                }

                continue;
            }

            if (inDoubleQuote)
            {
                if (c == '"')
                {
                    if (i + 1 < sql.Length && sql[i + 1] == '"') i++;
                    else inDoubleQuote = false;
                }

                continue;
            }

            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                inLineComment = true;
                i++;
                continue;
            }

            if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                blockCommentDepth = 1;
                i++;
                continue;
            }

            if (c == '\'') { inSingleQuote = true; continue; }
            if (c == '"') { inDoubleQuote = true; continue; }

            if (c == '$' && TryReadDollarTag(sql, i, out var tag))
            {
                dollarTag = tag;
                i += tag.Length - 1;
                continue;
            }

            if (c == ';')
            {
                var stmt = sql[start..(i + 1)].Trim();
                if (!string.IsNullOrWhiteSpace(stmt))
                {
                    yield return stmt;
                }

                start = i + 1;
            }
        }

        if (start < sql.Length)
        {
            var trailing = sql[start..].Trim();
            if (!string.IsNullOrWhiteSpace(trailing))
            {
                yield return trailing;
            }
        }
    }

    private static bool TryReadDollarTag(string sql, int start, out string tag)
    {
        tag = string.Empty;
        if (start >= sql.Length || sql[start] != '$') return false;
        var end = start + 1;
        while (end < sql.Length && (char.IsLetterOrDigit(sql[end]) || sql[end] == '_'))
        {
            if (end == start + 1 && char.IsDigit(sql[end])) return false;
            end++;
        }

        if (end < sql.Length && sql[end] == '$')
        {
            tag = sql[start..(end + 1)];
            return true;
        }

        return false;
    }

    public string FormatEmptyMigration(string migrationName) =>
        $"-- Empty migration: {migrationName}{Environment.NewLine}BEGIN;{Environment.NewLine}{Environment.NewLine}-- Add custom SQL here{Environment.NewLine}{Environment.NewLine}COMMIT;{Environment.NewLine}";

    public bool TryStripOuterTransaction(string sql, out string innerSql)
    {
        var span = sql.AsSpan();
        var pos = 0;
        var firstEnd = -1;
        var hasBegin = false;
        var inBlockComment = false;

        while (pos < span.Length)
        {
            var lineStart = pos;
            var nlRel = span[pos..].IndexOfAny('\r', '\n');
            var lineEnd = nlRel < 0 ? span.Length : pos + nlRel;
            var nextPos = lineEnd;
            if (nextPos < span.Length && span[nextPos] == '\r')
            {
                nextPos++;
            }

            if (nextPos < span.Length && span[nextPos] == '\n')
            {
                nextPos++;
            }

            var trimmed = StripLeadingBlockComments(span[lineStart..lineEnd], ref inBlockComment).Trim();
            if (!inBlockComment && trimmed.Length > 0 && !trimmed.StartsWith("--", StringComparison.Ordinal))
            {
                hasBegin = trimmed.Equals("BEGIN;", StringComparison.OrdinalIgnoreCase);
                firstEnd = nextPos;
                break;
            }

            pos = nextPos;
        }

        if (!hasBegin || firstEnd < 0)
        {
            innerSql = sql;
            return false;
        }

        var endPos = span.Length;
        var lastStart = -1;
        var hasCommit = false;
        inBlockComment = false;

        while (endPos > firstEnd)
        {
            var lineEnd = endPos;
            if (lineEnd > firstEnd && span[lineEnd - 1] == '\n')
            {
                lineEnd--;
            }

            if (lineEnd > firstEnd && span[lineEnd - 1] == '\r')
            {
                lineEnd--;
            }

            var prevNl = span[..lineEnd].LastIndexOfAny('\r', '\n');
            var lineStart = prevNl < 0 ? 0 : prevNl + 1;
            var trimmed = StripTrailingBlockComments(span[lineStart..lineEnd], ref inBlockComment).Trim();
            if (!inBlockComment && trimmed.Length > 0 && !trimmed.StartsWith("--", StringComparison.Ordinal))
            {
                hasCommit = trimmed.Equals("COMMIT;", StringComparison.OrdinalIgnoreCase);
                lastStart = lineStart;
                break;
            }

            endPos = lineStart;
        }

        if (hasCommit && lastStart >= firstEnd)
        {
            var body = span[firstEnd..lastStart];
            if (body.EndsWith("\r\n", StringComparison.Ordinal))
            {
                body = body[..^2];
            }
            else if (body.EndsWith("\n", StringComparison.Ordinal) || body.EndsWith("\r", StringComparison.Ordinal))
            {
                body = body[..^1];
            }

            if (ContainsInnerTransactionBoundary(body))
            {
                innerSql = sql;
                return false;
            }

            innerSql = body.ToString();
            return true;
        }

        innerSql = sql;
        return false;
    }

    private static ReadOnlySpan<char> StripLeadingBlockComments(ReadOnlySpan<char> line, ref bool inBlockComment)
    {
        var i = 0;
        while (i < line.Length)
        {
            if (inBlockComment)
            {
                var closeIdx = line[i..].IndexOf("*/", StringComparison.Ordinal);
                if (closeIdx < 0)
                {
                    return [];
                }

                inBlockComment = false;
                i += closeIdx + 2;
                continue;
            }

            if (char.IsWhiteSpace(line[i]))
            {
                i++;
                continue;
            }

            if (i + 1 < line.Length && line[i] == '/' && line[i + 1] == '*')
            {
                inBlockComment = true;
                i += 2;
                continue;
            }

            break;
        }

        return line[i..];
    }

    private static ReadOnlySpan<char> StripTrailingBlockComments(ReadOnlySpan<char> line, ref bool inBlockComment)
    {
        var end = line.Length;
        while (end > 0)
        {
            if (inBlockComment)
            {
                var openIdx = line[..end].LastIndexOf("/*", StringComparison.Ordinal);
                if (openIdx < 0)
                {
                    return [];
                }

                inBlockComment = false;
                end = openIdx;
                continue;
            }

            if (char.IsWhiteSpace(line[end - 1]))
            {
                end--;
                continue;
            }

            if (end >= 2 && line[end - 2] == '*' && line[end - 1] == '/')
            {
                inBlockComment = true;
                end -= 2;
                continue;
            }

            break;
        }

        return line[..end];
    }

    private static bool ContainsInnerTransactionBoundary(ReadOnlySpan<char> body)
    {
        var sanitized = Services.SqlDdlPatterns.StripCommentsAndLiterals(body.ToString());
        return Services.DbMigrator.ContainsTransactionControlTokens(sanitized);
    }

    public async Task<IAsyncDisposable?> AcquireLockAsync(
        DbConnection conn,
        DbMigratorOptions options,
        CancellationToken ct)
    {
        var lockId = ComputeLockId(options);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandTimeout = options.CommandTimeoutSeconds;
            cmd.CommandText = "SELECT pg_advisory_lock(@lockId);";
            var p = cmd.CreateParameter();
            p.ParameterName = "@lockId";
            p.Value = lockId;
            cmd.Parameters.Add(p);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return new MigrationDialectRegistry.AsyncDisposableLock(() => ReleaseLockAsync(conn, lockId));
    }

    public async Task EnsureHistoryTableAsync(
        DbConnection conn,
        DbMigratorOptions options,
        CancellationToken ct)
    {
        var table = Qualify(options.HistorySchema, DbMigratorConsts.HistoryTableName);
        var schemaCreate = !string.IsNullOrWhiteSpace(options.HistorySchema)
            ? $"CREATE SCHEMA IF NOT EXISTS {Quote(options.HistorySchema)};{Environment.NewLine}"
            : string.Empty;

        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"""
            {schemaCreate}CREATE TABLE IF NOT EXISTS {table} (
                "script_id" uuid NOT NULL,
                "script_name" varchar(512) NOT NULL,
                "checksum_sha256" varchar(64) NOT NULL,
                "applied_at" timestamp with time zone NOT NULL DEFAULT now(),
                CONSTRAINT "pk_{DbMigratorConsts.HistoryTableName}" PRIMARY KEY ("script_id")
            );
            """;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> HistoryTableExistsAsync(
        DbConnection conn,
        DbMigratorOptions options,
        CancellationToken ct)
    {
        var table = Qualify(options.HistorySchema, DbMigratorConsts.HistoryTableName);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT to_regclass('{EscapeLiteral(table)}') IS NOT NULL;";
        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result is true;
    }

    public async Task RecordAppliedAsync(
        DbConnection conn,
        DbMigratorOptions options,
        Guid scriptId,
        string scriptName,
        string checksum,
        CancellationToken ct,
        DbTransaction? transaction = null)
    {
        var table = Qualify(options.HistorySchema, DbMigratorConsts.HistoryTableName);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            INSERT INTO {table} ("script_id", "script_name", "checksum_sha256")
            VALUES (@id, @script, @sum)
            ON CONFLICT ("script_id") DO NOTHING;
            """;

        var p1 = cmd.CreateParameter();
        p1.ParameterName = "@id";
        p1.Value = scriptId;
        cmd.Parameters.Add(p1);

        var p2 = cmd.CreateParameter();
        p2.ParameterName = "@script";
        p2.Value = scriptName;
        cmd.Parameters.Add(p2);

        var p3 = cmd.CreateParameter();
        p3.ParameterName = "@sum";
        p3.Value = checksum;
        cmd.Parameters.Add(p3);

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<EfCoreHistoryReadResult> ReadEfCoreMigrationIdsAsync(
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
    public async Task<Dictionary<(string Schema, string Table), Dictionary<string, LiveColumnInfo>>> ReadLiveColumnsAsync(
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
              {schemaFilter}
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

    private static long ComputeLockId(DbMigratorOptions options)
    {
        var key = $"SharpPersistence.Migrator:{options.HistorySchema ?? "default"}.{DbMigratorConsts.HistoryTableName}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return BitConverter.ToInt64(hash, 0);
    }

    private static async Task ReleaseLockAsync(DbConnection conn, long lockId)
    {
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT pg_advisory_unlock(@lockId);";
            var p = cmd.CreateParameter();
            p.ParameterName = "@lockId";
            p.Value = lockId;
            cmd.Parameters.Add(p);
            await cmd.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Lock is automatically released when the PostgreSQL session closes.
        }
    }

    internal static string NormalizeTypeName(string sqlType)
    {
        var trimmed = sqlType.Trim();
        var lower = trimmed.ToLowerInvariant().Replace(", ", ",", StringComparison.Ordinal);
        if (lower.StartsWith("varchar(", StringComparison.Ordinal))
        {
            return "character varying" + lower["varchar".Length..];
        }

        if (lower.StartsWith("char(", StringComparison.Ordinal))
        {
            return "character" + lower["char".Length..];
        }

        if (lower.StartsWith("decimal(", StringComparison.Ordinal))
        {
            return "numeric" + lower["decimal".Length..];
        }

        if (lower.StartsWith("timestamptz(", StringComparison.Ordinal) && lower.EndsWith(')'))
        {
            return $"timestamp{lower["timestamptz".Length..]} with time zone";
        }

        if (lower.StartsWith("timestamp(", StringComparison.Ordinal) && lower.EndsWith(')'))
        {
            return $"timestamp{lower["timestamp".Length..]} without time zone";
        }

        if (lower.StartsWith("timetz(", StringComparison.Ordinal) && lower.EndsWith(')'))
        {
            return $"time{lower["timetz".Length..]} with time zone";
        }

        if (lower.StartsWith("time(", StringComparison.Ordinal) && lower.EndsWith(')'))
        {
            return $"time{lower["time".Length..]} without time zone";
        }

        var normalized = lower switch
        {
            "int" or "int4" or "serial" or "serial4" => "integer",
            "int8" or "bigserial" or "serial8" => "bigint",
            "int2" or "smallserial" or "serial2" => "smallint",
            "bool" => "boolean",
            "float4" => "real",
            "float8" => "double precision",
            "varchar" => "character varying",
            "char" => "character",
            "decimal" => "numeric",
            "timestamptz" => "timestamp with time zone",
            "timestamp" => "timestamp without time zone",
            "timetz" => "time with time zone",
            "time" => "time without time zone",
            _ => null
        };

        if (normalized is not null)
        {
            return normalized;
        }

        if (trimmed.Contains('"', StringComparison.Ordinal))
        {
            var parts = trimmed.Split('.', 2);
            if (parts.Length == 2)
            {
                var schemaPart = UnquoteIfSimpleLowercase(parts[0]);
                var typePart = UnquoteIfSimpleLowercase(parts[1]);
                return string.Equals(schemaPart, "public", StringComparison.Ordinal)
                    ? typePart
                    : $"{schemaPart}.{typePart}";
            }

            return UnquoteIfSimpleLowercase(trimmed);
        }

        return lower;
    }

    public Task<IReadOnlyList<DoctorCheckItem>> CheckPermissionsAsync(
        DbConnection conn,
        DatabasePermissionRequirements requirements,
        CancellationToken ct) =>
        PostgresPermissionChecker.CheckAsync(conn, requirements, ct);

    private static string UnquoteIfSimpleLowercase(string identifier)
    {
        var t = identifier.Trim();
        if (t.Length >= 2 && t[0] == '"' && t[^1] == '"')
        {
            var inner = t[1..^1].Replace("\"\"", "\"");
            var isSimpleLower = inner.Length > 0 &&
                                (char.IsLower(inner[0]) || inner[0] == '_') &&
                                inner.All(c => char.IsLower(c) || char.IsDigit(c) || c == '_');
            return isSimpleLower ? inner : t;
        }

        return t;
    }

    public async Task ApplyTransactionTimeoutsAsync(
        DbConnection conn,
        DbTransaction tx,
        MigrationExecutionOptions execution,
        CancellationToken ct)
    {
        if (execution.LockWaitTimeout is { } lockTimeout)
        {
            var ms = Math.Max(1L, (long)Math.Ceiling(lockTimeout.TotalMilliseconds));
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"SET LOCAL lock_timeout = '{ms.ToString(System.Globalization.CultureInfo.InvariantCulture)}ms';";
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        if (execution.StatementTimeout is { } stmtTimeout)
        {
            var ms = Math.Max(1L, (long)Math.Ceiling(stmtTimeout.TotalMilliseconds));
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"SET LOCAL statement_timeout = '{ms.ToString(System.Globalization.CultureInfo.InvariantCulture)}ms';";
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task<IAsyncDisposable?> ApplySessionTimeoutsAsync(
        DbConnection conn,
        MigrationExecutionOptions execution,
        bool isConcurrentStatement,
        CancellationToken ct)
    {
        var resetLock = false;
        var resetStmt = false;

        if (execution.LockWaitTimeout is { } lockTimeout)
        {
            var ms = Math.Max(1L, (long)Math.Ceiling(lockTimeout.TotalMilliseconds));
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SET lock_timeout = '{ms.ToString(System.Globalization.CultureInfo.InvariantCulture)}ms';";
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            resetLock = true;
        }

        if (execution.StatementTimeout is { } stmtTimeout && !isConcurrentStatement)
        {
            var ms = Math.Max(1L, (long)Math.Ceiling(stmtTimeout.TotalMilliseconds));
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SET statement_timeout = '{ms.ToString(System.Globalization.CultureInfo.InvariantCulture)}ms';";
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            resetStmt = true;
        }

        if (!resetLock && !resetStmt)
        {
            return null;
        }

        return new AsyncDisposableAction(async () =>
        {
            try
            {
                if (resetLock)
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = "RESET lock_timeout;";
                    await cmd.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                }

                if (resetStmt)
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = "RESET statement_timeout;";
                    await cmd.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch
            {
                // Session settings automatically clear when the connection closes.
            }
        });
    }

    public bool IsLockTimeoutException(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is DbException dbEx &&
                string.Equals(dbEx.SqlState, "55P03", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (current.Message.Contains("55P03", StringComparison.OrdinalIgnoreCase) ||
                current.Message.Contains("lock timeout", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public IReadOnlyList<DoctorCheckItem> CheckServerFeatureCompatibility(
        string? serverVersion,
        IReadOnlyList<(IEntityRegistry Registry, DatabaseModel Model)> models)
    {
        if (!TryParseMajorVersion(serverVersion, out var major))
        {
            return [];
        }

        var items = new List<DoctorCheckItem>();
        foreach (var (registry, model) in models)
        {
            var regName = registry.GetType().Name;
            foreach (var table in model.Tables)
            {
                foreach (var col in table.Columns)
                {
                    if (major < 18 && !col.IsNullable && col.IsNotValid)
                    {
                        items.Add(new DoctorCheckItem(
                            DoctorSeverity.Error,
                            $"[{regName}] Column '{table.QualifiedName}.{col.ColumnName}' uses ValidateExistingRows(false) on a NOT NULL column, which requires PostgreSQL 18+ (connected server: {serverVersion}).",
                            Hint: "Upgrade to PostgreSQL 18+, or use a NOT VALID CHECK (col IS NOT NULL) constraint on PostgreSQL 17 and earlier."));
                    }

                    if (major < 18 && !string.IsNullOrWhiteSpace(col.ComputedColumnSql) && !col.IsComputedStored)
                    {
                        items.Add(new DoctorCheckItem(
                            DoctorSeverity.Error,
                            $"[{regName}] Column '{table.QualifiedName}.{col.ColumnName}' is a VIRTUAL generated column, which requires PostgreSQL 18+ (connected server: {serverVersion}).",
                            Hint: "Use HasComputedColumnSql(..., stored: true) on PostgreSQL 17 and earlier, or upgrade to PostgreSQL 18+."));
                    }
                }

                foreach (var ix in table.Indexes)
                {
                    if (major < 15 && ix.AreNullsDistinct == false)
                    {
                        items.Add(new DoctorCheckItem(
                            DoctorSeverity.Error,
                            $"[{regName}] Index '{ix.Name}' on '{table.QualifiedName}' uses AreNullsDistinct(false) (NULLS NOT DISTINCT), which requires PostgreSQL 15+ (connected server: {serverVersion}).",
                            Hint: "Upgrade to PostgreSQL 15+ or remove AreNullsDistinct(false)."));
                    }
                }
            }
        }

        return items;
    }

    private static bool TryParseMajorVersion(string? serverVersion, out int major)
    {
        major = 0;
        if (string.IsNullOrWhiteSpace(serverVersion))
        {
            return false;
        }

        var span = serverVersion.AsSpan().Trim();
        var end = 0;
        while (end < span.Length && char.IsDigit(span[end]))
        {
            end++;
        }

        return end > 0 && int.TryParse(span[..end], out major);
    }
}