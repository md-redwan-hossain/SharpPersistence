using EntityWarden.Services;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using EntityWarden.Enums;
using EntityWarden.Abstractions;
using EntityWarden.Configuration;
using EntityWarden.Models;
using static EntityWarden.Dialects.SqlFormatHelper;

namespace EntityWarden.Dialects;

internal sealed class PostgresMigrationDialect : IMigrationDialect
{
    public SqlDialect Dialect => SqlDialect.PostgreSql;
    public string PingSql => "SELECT 1";
    public bool SupportsGlobalExtensionsAndEnums => true;
    public bool SupportsComputedStorageMode => true;
    public bool SupportsTransactionalDdl => true;

    public ISqlDialectGenerator CreateDdlGenerator() => new PostgresDialectGenerator();

    internal static string NormalizeSchema(string? schema) =>
        string.IsNullOrWhiteSpace(schema) ? "public" : schema.Trim();

    public string NormalizeSchemaName(string? schema) => NormalizeSchema(schema);

    public Task<Dictionary<(string Schema, string Table), LiveTableObjects>> ReadLiveTableObjectsAsync(
        DbConnection conn,
        IReadOnlyList<(string RegistryName, TableSchema Table)> expectedTables,
        CancellationToken ct) =>
        PostgresLiveSchemaReader.ReadLiveTableObjectsAsync(conn, expectedTables, ct);
    public Task<IReadOnlyList<(string Schema, string Table)>> ReadLiveTableNamesAsync(
        DbConnection conn,
        IReadOnlyList<string> schemas,
        CancellationToken ct) =>
        PostgresLiveSchemaReader.ReadLiveTableNamesAsync(conn, schemas, ct);
    public bool AreSqlTypesCompatible(string depSqlType, string prinSqlType) =>
        string.Equals(depSqlType, prinSqlType, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(NormalizeTypeName(depSqlType), NormalizeTypeName(prinSqlType), StringComparison.OrdinalIgnoreCase);

    public string ResolveSequenceSqlType(Type clrType)
    {
        var t = Nullable.GetUnderlyingType(clrType) ?? clrType;
        return t == typeof(short) ? "smallint" : t == typeof(int) ? "integer" : "bigint";
    }

    public IEnumerable<string> SplitScriptStatements(string sql) =>
        SplitTopLevelStatements(sql);

    public IEnumerable<string> SplitTopLevelStatements(string sql) => SplitStatements(sql);

    public static IEnumerable<string> SplitStatements(string sql)
    {
        var start = 0;
        var inSingleQuote = false;
        var inEscapeString = false;
        var inDoubleQuote = false;
        var inLineComment = false;
        var blockCommentDepth = 0;
        var atomicDepth = 0;
        var caseDepth = 0;
        string? prevWord = null;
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
                if (inEscapeString && c == '\\' && i + 1 < sql.Length)
                {
                    i++;
                    continue;
                }

                if (c == '\'')
                {
                    if (i + 1 < sql.Length && sql[i + 1] == '\'') i++;
                    else
                    {
                        inSingleQuote = false;
                        inEscapeString = false;
                    }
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

            if (c is 'E' or 'e' &&
                i + 1 < sql.Length &&
                sql[i + 1] == '\'' &&
                (i == 0 || (!char.IsLetterOrDigit(sql[i - 1]) && sql[i - 1] != '_')))
            {
                inSingleQuote = true;
                inEscapeString = true;
                prevWord = null;
                i++;
                continue;
            }

            if (c == '\'') { inSingleQuote = true; inEscapeString = false; prevWord = null; continue; }
            if (c == '"') { inDoubleQuote = true; prevWord = null; continue; }

            if (c == '$' && SqlDdlPatterns.TryReadDollarTag(sql, i, out var tag))
            {
                dollarTag = tag;
                i += tag.Length - 1;
                prevWord = null;
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                var wordStart = i;
                while (i + 1 < sql.Length && (char.IsLetterOrDigit(sql[i + 1]) || sql[i + 1] == '_'))
                {
                    i++;
                }

                var word = sql.AsSpan(wordStart, i - wordStart + 1);
                if (word.Equals("ATOMIC", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(prevWord, "BEGIN", StringComparison.OrdinalIgnoreCase))
                {
                    atomicDepth++;
                }
                else if (atomicDepth > 0 && word.Equals("CASE", StringComparison.OrdinalIgnoreCase))
                {
                    caseDepth++;
                }
                else if (word.Equals("END", StringComparison.OrdinalIgnoreCase))
                {
                    if (caseDepth > 0)
                    {
                        caseDepth--;
                    }
                    else if (atomicDepth > 0)
                    {
                        atomicDepth--;
                    }
                }

                prevWord = word.Equals("BEGIN", StringComparison.OrdinalIgnoreCase) ? "BEGIN" : null;
                continue;
            }

            if (!char.IsWhiteSpace(c))
            {
                prevWord = null;
            }

            if (c == ';' && atomicDepth == 0)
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

            var trimmed = StripTrailingLineComment(StripLeadingBlockComments(span[lineStart..lineEnd], ref inBlockComment)).Trim();
            if (!inBlockComment && trimmed.Length > 0)
            {
                hasBegin = SqlTransactionScanner.IsTransactionBeginStatement(trimmed.ToString());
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
            var lineSpan = span[lineStart..lineEnd];
            if (!inBlockComment)
            {
                lineSpan = StripTrailingLineCommentOutsideBlock(lineSpan);
            }

            var trimmed = StripTrailingLineComment(StripTrailingBlockComments(lineSpan, ref inBlockComment)).Trim();
            if (!inBlockComment && trimmed.Length > 0)
            {
                hasCommit = SqlTransactionScanner.IsTransactionCommitStatement(trimmed.ToString());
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

    private static ReadOnlySpan<char> StripTrailingLineComment(ReadOnlySpan<char> line)
    {
        var idx = line.IndexOf("--", StringComparison.Ordinal);
        return idx >= 0 ? line[..idx] : line;
    }

    private static ReadOnlySpan<char> StripTrailingLineCommentOutsideBlock(ReadOnlySpan<char> line)
    {
        var inSingle = false;
        var inDouble = false;
        var inBlock = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            var next = i + 1 < line.Length ? line[i + 1] : '\0';
            if (inBlock)
            {
                if (c == '*' && next == '/')
                {
                    inBlock = false;
                    i++;
                }

                continue;
            }

            if (inSingle)
            {
                if (c == '\'' && next == '\'')
                {
                    i++;
                }
                else if (c == '\'')
                {
                    inSingle = false;
                }

                continue;
            }

            if (inDouble)
            {
                if (c == '"' && next == '"')
                {
                    i++;
                }
                else if (c == '"')
                {
                    inDouble = false;
                }

                continue;
            }

            if (c == '-' && next == '-')
            {
                return line[..i];
            }

            if (c == '/' && next == '*')
            {
                inBlock = true;
                i++;
            }
            else if (c == '\'')
            {
                inSingle = true;
            }
            else if (c == '"')
            {
                inDouble = true;
            }
        }

        return line;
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
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = options.CommandTimeoutSeconds;
            cmd.CommandText = "SELECT pg_advisory_lock(@lockId);";
            var p = cmd.CreateParameter();
            p.ParameterName = "@lockId";
            p.Value = lockId;
            cmd.Parameters.Add(p);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryClearPool(conn);
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            TryClearPool(conn);
            throw new InvalidOperationException(
                $"Timed out or failed while acquiring PostgreSQL migration advisory lock (lockId={lockId}). " +
                "Another deployment or migration process may still hold the lock.",
                ex);
        }

        return new MigrationDialectRegistry.AsyncDisposableLock(() => ReleaseLockAsync(conn, lockId));
    }

    public async Task EnsureHistoryTableAsync(
        DbConnection conn,
        DbMigratorOptions options,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(options.HistorySchema))
        {
            var schemaBody = $"""
                BEGIN
                    CREATE SCHEMA IF NOT EXISTS {Quote(options.HistorySchema)};
                EXCEPTION
                    WHEN unique_violation OR duplicate_schema THEN
                        NULL;
                END
                """;
            var schemaTag = PickDollarQuoteTag(schemaBody);
            await using var schemaCmd = conn.CreateCommand();
            schemaCmd.CommandTimeout = options.CommandTimeoutSeconds;
            schemaCmd.CommandText = $"DO {schemaTag}{Environment.NewLine}{schemaBody}{Environment.NewLine}{schemaTag};";
            await schemaCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        var table = Qualify(options.HistorySchema, DbMigratorConsts.HistoryTableName);
        var legacyTable = Qualify(options.HistorySchema, DbMigratorConsts.LegacyHistoryTableName);
        var tableBody = $"""
            BEGIN
                IF to_regclass('{EscapeLiteral(table)}') IS NULL AND to_regclass('{EscapeLiteral(legacyTable)}') IS NOT NULL THEN
                    BEGIN
                        ALTER TABLE {legacyTable} RENAME TO {Quote(DbMigratorConsts.HistoryTableName)};
                    EXCEPTION
                        WHEN undefined_table OR duplicate_table THEN
                            NULL;
                    END;
                END IF;
                CREATE TABLE IF NOT EXISTS {table} (
                    "script_id" uuid NOT NULL,
                    "script_name" varchar(512) NOT NULL,
                    "checksum_sha256" varchar(64) NOT NULL,
                    "applied_at" timestamp with time zone NOT NULL DEFAULT now(),
                    CONSTRAINT "pk_{DbMigratorConsts.HistoryTableName}" PRIMARY KEY ("script_id")
                );
            EXCEPTION
                WHEN unique_violation OR duplicate_table THEN
                    NULL;
            END
            """;
        var tableTag = PickDollarQuoteTag(tableBody);
        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = options.CommandTimeoutSeconds;
        cmd.CommandText = $"DO {tableTag}{Environment.NewLine}{tableBody}{Environment.NewLine}{tableTag};";
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static string PickDollarQuoteTag(string body)
    {
        if (!body.Contains("$$", StringComparison.Ordinal))
        {
            return "$$";
        }

        for (var i = 0; ; i++)
        {
            var tag = i == 0 ? "$sp$" : $"$sp{i}$";
            if (!body.Contains(tag, StringComparison.Ordinal))
            {
                return tag;
            }
        }
    }

    public async Task<string?> ResolveHistoryTableNameAsync(
        DbConnection conn,
        DbMigratorOptions options,
        CancellationToken ct)
    {
        var table = Qualify(options.HistorySchema, DbMigratorConsts.HistoryTableName);
        var legacyTable = Qualify(options.HistorySchema, DbMigratorConsts.LegacyHistoryTableName);
        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = options.CommandTimeoutSeconds;
        cmd.CommandText = $"""
            SELECT CASE
                WHEN to_regclass('{EscapeLiteral(table)}') IS NOT NULL THEN '{EscapeLiteral(DbMigratorConsts.HistoryTableName)}'
                WHEN to_regclass('{EscapeLiteral(legacyTable)}') IS NOT NULL THEN '{EscapeLiteral(DbMigratorConsts.LegacyHistoryTableName)}'
                ELSE NULL
            END;
            """;
        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result is string name && name.Length > 0 ? name : null;
    }

    public async Task<bool> HistoryTableExistsAsync(
        DbConnection conn,
        DbMigratorOptions options,
        CancellationToken ct) =>
        await ResolveHistoryTableNameAsync(conn, options, ct).ConfigureAwait(false) is not null;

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
        cmd.CommandTimeout = options.CommandTimeoutSeconds;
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

    public async Task DeleteAppliedAsync(
        DbConnection conn,
        DbMigratorOptions options,
        Guid scriptId,
        CancellationToken ct,
        DbTransaction? transaction = null)
    {
        var table = Qualify(options.HistorySchema, DbMigratorConsts.HistoryTableName);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandTimeout = options.CommandTimeoutSeconds;
        cmd.CommandText = $"""
            DELETE FROM {table}
            WHERE "script_id" = @id;
            """;

        var p1 = cmd.CreateParameter();
        p1.ParameterName = "@id";
        p1.Value = scriptId;
        cmd.Parameters.Add(p1);

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public string BuildUpdateChecksumSql(DbMigratorOptions options, Guid scriptId, string checksumSha256)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(checksumSha256);

        var table = Qualify(options.HistorySchema, DbMigratorConsts.HistoryTableName);
        var escapedChecksum = EscapeLiteral(checksumSha256.Trim());
        return $"""UPDATE {table} SET "checksum_sha256" = '{escapedChecksum}' WHERE "script_id" = '{scriptId:D}';""";
    }

    public Task<EfCoreHistoryReadResult> ReadEfCoreMigrationIdsAsync(
        DbConnection conn,
        string? schemaFilter,
        string? tableFilter,
        CancellationToken ct) =>
        PostgresLiveSchemaReader.ReadEfCoreMigrationIdsAsync(conn, schemaFilter, tableFilter, ct);
    public Task<Dictionary<(string Schema, string Table), Dictionary<string, LiveColumnInfo>>> ReadLiveColumnsAsync(
        DbConnection conn,
        IReadOnlyList<(string RegistryName, TableSchema Table)> expectedTables,
        CancellationToken ct) =>
        PostgresLiveSchemaReader.ReadLiveColumnsAsync(conn, expectedTables, ct);
    private static long ComputeLockId(DbMigratorOptions options)
    {
        var schema = string.IsNullOrWhiteSpace(options.HistorySchema)
            ? "public"
            : options.HistorySchema.Trim();
        var key = $"EntityWarden:{schema}.{DbMigratorConsts.HistoryTableName}";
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
            TryClearPool(conn);
        }
    }

    private static void TryClearPool(DbConnection conn) => SqlFormatHelper.TryClearPool(conn);

    internal static string NormalizeTypeName(string sqlType)
    {
        var trimmed = sqlType.Trim();
        var arraySuffix = string.Empty;
        while (trimmed.EndsWith("[]", StringComparison.Ordinal))
        {
            arraySuffix += "[]";
            trimmed = trimmed[..^2].TrimEnd();
        }

        var normalizedBase = NormalizeNonArrayTypeName(trimmed);
        return string.IsNullOrEmpty(arraySuffix) ? normalizedBase : normalizedBase + arraySuffix;
    }

    private static string NormalizeNonArrayTypeName(string trimmed)
    {
        var lower = trimmed.ToLowerInvariant().Replace(", ", ",", StringComparison.Ordinal);
        var parenIdx = lower.IndexOf('(', StringComparison.Ordinal);
        if (parenIdx > 0 && char.IsWhiteSpace(lower[parenIdx - 1]))
        {
            var basePart = lower[..parenIdx].TrimEnd();
            lower = basePart + lower[parenIdx..];
        }

        if (lower.StartsWith("varchar(", StringComparison.Ordinal))
        {
            return "character varying" + lower["varchar".Length..];
        }

        if (lower.StartsWith("char(", StringComparison.Ordinal))
        {
            return "character" + lower["char".Length..];
        }

        if (lower.StartsWith("bpchar(", StringComparison.Ordinal))
        {
            return "character" + lower["bpchar".Length..];
        }

        if (lower.StartsWith("decimal(", StringComparison.Ordinal))
        {
            lower = "numeric" + lower["decimal".Length..];
        }

        if (lower.StartsWith("numeric(", StringComparison.Ordinal) &&
            lower.EndsWith(')') &&
            !lower.Contains(',', StringComparison.Ordinal))
        {
            var prec = lower["numeric(".Length..^1].Trim();
            if (prec.Length > 0 && prec.All(char.IsDigit))
            {
                return $"numeric({prec},0)";
            }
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
            "float8" or "float" => "double precision",
            "varbit" => "bit varying",
            "varchar" => "character varying",
            "char" or "bpchar" => "character(1)",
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

        if (trimmed.Contains('"', StringComparison.Ordinal) || trimmed.Contains('.', StringComparison.Ordinal))
        {
            var parts = trimmed.Split('.', 2);
            if (parts.Length == 2)
            {
                var schemaPart = UnquoteIfSimpleLowercase(parts[0]);
                var typePart = UnquoteIfSimpleLowercase(parts[1]);
                return string.Equals(schemaPart, "public", StringComparison.OrdinalIgnoreCase)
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

    public Task<IReadOnlyList<DoctorCheckItem>> CheckDataPreflightAsync(
        DbConnection conn,
        IReadOnlyList<DataPreflightCheck> checks,
        CancellationToken ct) =>
        PostgresDataPreflightChecker.CheckAsync(conn, checks, ct);

    public async Task CleanupInvalidConcurrentIndexAsync(
        DbConnection conn,
        string statement,
        int checkTimeoutSeconds,
        int dropTimeoutSeconds,
        CancellationToken ct)
    {
        if (!DbMigrator.TryParseConcurrentIndexTarget(statement, out var schema, out var indexName))
        {
            return;
        }

        await using var checkCmd = conn.CreateCommand();
        checkCmd.CommandTimeout = checkTimeoutSeconds;
        checkCmd.CommandText = schema is null
            ? """
              SELECT n.nspname, c.relname
              FROM pg_catalog.pg_index i
              JOIN pg_catalog.pg_class c ON c.oid = i.indexrelid
              JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
              WHERE n.nspname = current_schema() AND c.relname = @idx AND NOT i.indisvalid
              LIMIT 1;
              """
            : """
              SELECT n.nspname, c.relname
              FROM pg_catalog.pg_index i
              JOIN pg_catalog.pg_class c ON c.oid = i.indexrelid
              JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
              WHERE n.nspname = @sch AND c.relname = @idx AND NOT i.indisvalid
              LIMIT 1;
              """;
        var pIdx = checkCmd.CreateParameter();
        pIdx.ParameterName = "@idx";
        pIdx.Value = indexName;
        checkCmd.Parameters.Add(pIdx);
        if (schema is not null)
        {
            var pSch = checkCmd.CreateParameter();
            pSch.ParameterName = "@sch";
            pSch.Value = schema;
            checkCmd.Parameters.Add(pSch);
        }

        string? invalidSchema = null;
        string? invalidIndex = null;
        await using (var reader = await checkCmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                invalidSchema = reader.GetString(0);
                invalidIndex = reader.GetString(1);
            }
        }

        if (invalidSchema is not null && invalidIndex is not null)
        {
            var qSchema = invalidSchema.Replace("\"", "\"\"", StringComparison.Ordinal);
            var qIndex = invalidIndex.Replace("\"", "\"\"", StringComparison.Ordinal);
            await using var dropCmd = conn.CreateCommand();
            dropCmd.CommandTimeout = dropTimeoutSeconds;
            dropCmd.CommandText = $"""DROP INDEX CONCURRENTLY IF EXISTS "{qSchema}"."{qIndex}";""";
            await dropCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static readonly HashSet<string> PostgresReservedKeywords = new(StringComparer.Ordinal)
    {
        "all", "analyse", "analyze", "and", "any", "array", "as", "asc", "asymmetric",
        "authorization", "binary", "both", "case", "cast", "check", "collate", "collation",
        "column", "concurrently", "constraint", "create", "cross", "current_catalog",
        "current_date", "current_role", "current_schema", "current_time", "current_timestamp",
        "current_user", "default", "deferrable", "desc", "distinct", "do", "else", "end",
        "except", "false", "fetch", "for", "foreign", "freeze", "from", "full", "grant",
        "group", "having", "ilike", "in", "initially", "inner", "intersect", "into", "is",
        "isnull", "join", "lateral", "leading", "left", "like", "limit", "localtime",
        "localtimestamp", "natural", "not", "notnull", "null", "offset", "on", "only", "or",
        "order", "outer", "overlaps", "placing", "primary", "references", "returning", "right",
        "select", "session_user", "similar", "some", "symmetric", "system_user", "table",
        "tablesample", "then", "to", "trailing", "true", "type", "union", "unique", "user",
        "using", "variadic", "verbose", "when", "where", "window", "with"
    };

    private static string UnquoteIfSimpleLowercase(string identifier)
    {
        var t = identifier.Trim();
        if (t.Length >= 2 && t[0] == '"' && t[^1] == '"')
        {
            var inner = t[1..^1].Replace("\"\"", "\"");
            var isSimpleLower = inner.Length > 0 &&
                                (char.IsLower(inner[0]) || inner[0] == '_') &&
                                inner.All(c => char.IsLower(c) || char.IsDigit(c) || c == '_') &&
                                !PostgresReservedKeywords.Contains(inner);
            return isSimpleLower ? inner : t;
        }

        return t.ToLowerInvariant();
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

        try
        {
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
        }
        catch
        {
            if (resetLock)
            {
                try
                {
                    await using var resetCmd = conn.CreateCommand();
                    resetCmd.CommandText = "RESET lock_timeout;";
                    await resetCmd.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    TryClearPool(conn);
                }
            }

            throw;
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
                TryClearPool(conn);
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
        IReadOnlyList<(IEntityRegistry Registry, DbMigratorModel Model)> models)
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

                    if (major < 12 && !string.IsNullOrWhiteSpace(col.ComputedColumnSql) && col.IsComputedStored)
                    {
                        items.Add(new DoctorCheckItem(
                            DoctorSeverity.Error,
                            $"[{regName}] Column '{table.QualifiedName}.{col.ColumnName}' is a STORED generated column, which requires PostgreSQL 12+ (connected server: {serverVersion}).",
                            Hint: "Upgrade to PostgreSQL 12+ or replace the generated column with a trigger/view."));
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

                    if (major < 11 && ix.IncludedPropertyNames is { Count: > 0 })
                    {
                        items.Add(new DoctorCheckItem(
                            DoctorSeverity.Error,
                            $"[{regName}] Index '{ix.Name}' on '{table.QualifiedName}' uses INCLUDE (...) covering columns, which requires PostgreSQL 11+ (connected server: {serverVersion}).",
                            Hint: "Upgrade to PostgreSQL 11+ or remove IncludeProperties(...) from the index."));
                    }
                }
            }
        }

        return items;
    }

    internal static bool TryParseMajorVersion(string? serverVersion, out int major)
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
