using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;
using static SharpPersistence.Migrator.Dialects.SqlFormatHelper;

namespace SharpPersistence.Migrator.Dialects;

internal sealed class OracleMigrationDialect(
    OracleDbCompatibility compatibility = OracleDbCompatibility.Oracle19,
    bool emitReferenceGrants = true)
    : IMigrationDialect
{
    public SqlDialect Dialect => SqlDialect.Oracle;
    public string PingSql => "SELECT 1 FROM DUAL";
    public bool SupportsGlobalExtensionsAndEnums => false;
    public bool SupportsComputedStorageMode => false;
    public bool SupportsTransactionalDdl => false;

    public ISqlDialectGenerator CreateDdlGenerator() => new OracleDialectGenerator(compatibility, emitReferenceGrants);

    public string NormalizeSchemaName(string? schema) =>
        string.IsNullOrWhiteSpace(schema) ? string.Empty : schema.Trim();

    public Task<Dictionary<(string Schema, string Table), LiveTableObjects>> ReadLiveTableObjectsAsync(
        DbConnection conn,
        IReadOnlyList<(string RegistryName, TableSchema Table)> expectedTables,
        CancellationToken ct) =>
        OracleLiveSchemaReader.ReadLiveTableObjectsAsync(conn, expectedTables, ct);
    public Task<IReadOnlyList<(string Schema, string Table)>> ReadLiveTableNamesAsync(
        DbConnection conn,
        IReadOnlyList<string> schemas,
        CancellationToken ct) =>
        OracleLiveSchemaReader.ReadLiveTableNamesAsync(conn, schemas, ct);
    public async Task<string?> ResolveDefaultSchemaAsync(DbConnection conn, CancellationToken ct) =>
        await OracleLiveSchemaReader.ReadCurrentUserAsync(conn, ct).ConfigureAwait(false);
    public bool SupportsInvalidRoutineCheck => true;
    public Task<InvalidRoutineSummary> CountInvalidRoutinesAsync(
        DbConnection conn,
        IReadOnlyList<string> schemas,
        CancellationToken ct) =>
        OracleInvalidRoutineReader.CountInvalidRoutinesAsync(conn, schemas, ct);
    public Task<InvalidRoutinePage> ReadInvalidRoutinesPageAsync(
        DbConnection conn,
        IReadOnlyList<string> schemas,
        InvalidRoutineQuery query,
        CancellationToken ct) =>
        OracleInvalidRoutineReader.ReadInvalidRoutinesPageAsync(conn, schemas, query, ct);
    public bool AreSqlTypesCompatible(string depSqlType, string prinSqlType) =>
        string.Equals(depSqlType, prinSqlType, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(NormalizeTypeName(depSqlType), NormalizeTypeName(prinSqlType), StringComparison.OrdinalIgnoreCase);

    internal static string NormalizeTypeName(string sqlType)
    {
        var normalized = sqlType.Trim().ToUpperInvariant()
            .Replace(", ", ",", StringComparison.Ordinal)
            .Replace(" CHAR)", ")", StringComparison.Ordinal)
            .Replace(" BYTE)", ")", StringComparison.Ordinal);

        if (normalized.StartsWith("DECIMAL(", StringComparison.Ordinal))
        {
            normalized = "NUMBER(" + normalized[8..];
        }
        else if (normalized.StartsWith("NUMERIC(", StringComparison.Ordinal))
        {
            normalized = "NUMBER(" + normalized[8..];
        }
        else if (normalized.StartsWith("DEC(", StringComparison.Ordinal))
        {
            normalized = "NUMBER(" + normalized[4..];
        }
        else if (normalized.StartsWith("VARCHAR(", StringComparison.Ordinal))
        {
            normalized = "VARCHAR2(" + normalized[8..];
        }

        if (normalized.EndsWith(",0)", StringComparison.Ordinal) &&
            normalized.StartsWith("NUMBER(", StringComparison.Ordinal))
        {
            normalized = normalized[..^3] + ")";
        }

        return normalized switch
        {
            "INT" or "INTEGER" or "SMALLINT" or "DECIMAL" or "NUMERIC" or "DEC" => "NUMBER(38)",
            "TIMESTAMP" => "TIMESTAMP(6)",
            "TIMESTAMP WITH TIME ZONE" => "TIMESTAMP(6) WITH TIME ZONE",
            "TIMESTAMP WITH LOCAL TIME ZONE" => "TIMESTAMP(6) WITH LOCAL TIME ZONE",
            _ => normalized
        };
    }

    public string ResolveSequenceSqlType(Type clrType) => "NUMBER";

    public IEnumerable<string> SplitScriptStatements(string sql) =>
        SplitStatements(sql);

    public string FormatEmptyMigration(string migrationName) =>
        $"-- Empty migration: {migrationName}{Environment.NewLine}-- Add custom SQL here{Environment.NewLine}";

    public bool TryStripOuterTransaction(string sql, out string innerSql)
    {
        innerSql = sql;
        return false;
    }

    internal static IEnumerable<string> SplitStatements(string sql)
    {
        using var reader = new StringReader(sql);
        var current = new StringBuilder();
        var inPlSqlBlock = false;
        var inSingleQuote = false;
        var inDoubleQuote = false;
        var inBlockComment = false;
        char? altQuoteEnd = null;

        while (reader.ReadLine() is { } rawLine)
        {
            var trimmed = rawLine.Trim();
            if (!inSingleQuote && !inDoubleQuote && !inBlockComment && altQuoteEnd is null &&
                (trimmed.StartsWith("--", StringComparison.Ordinal) || string.IsNullOrEmpty(trimmed)))
            {
                if (inPlSqlBlock)
                {
                    current.AppendLine(rawLine);
                }

                continue;
            }

            if (!inPlSqlBlock && !inSingleQuote && !inDoubleQuote && !inBlockComment && altQuoteEnd is null &&
                IsPlSqlBlockStart(current, trimmed))
            {
                inPlSqlBlock = true;
            }

            if (inPlSqlBlock)
            {
                if (!inSingleQuote && !inDoubleQuote && !inBlockComment && altQuoteEnd is null && IsSlashTerminator(trimmed))
                {
                    var block = current.ToString().Trim();
                    current.Clear();
                    inPlSqlBlock = false;
                    if (!string.IsNullOrWhiteSpace(block))
                    {
                        yield return block;
                    }
                }
                else
                {
                    UpdateQuoteAndCommentState(rawLine, ref inSingleQuote, ref inDoubleQuote, ref inBlockComment, ref altQuoteEnd);
                    current.AppendLine(rawLine);
                }
            }
            else
            {
                if (!inSingleQuote && !inDoubleQuote && !inBlockComment && altQuoteEnd is null &&
                    IsSlashTerminator(trimmed) && current.Length == 0)
                {
                    continue;
                }

                var completed = ConsumeNonPlSqlLine(
                    rawLine,
                    current,
                    ref inSingleQuote,
                    ref inDoubleQuote,
                    ref inBlockComment,
                    ref altQuoteEnd,
                    out var startedPlSqlRemainder);

                foreach (var stmt in completed)
                {
                    yield return stmt;
                }

                if (startedPlSqlRemainder is not null)
                {
                    inPlSqlBlock = true;
                    UpdateQuoteAndCommentState(startedPlSqlRemainder, ref inSingleQuote, ref inDoubleQuote, ref inBlockComment, ref altQuoteEnd);
                    current.AppendLine(startedPlSqlRemainder);
                }
            }
        }

        var tail = current.ToString().Trim();
        if (!string.IsNullOrWhiteSpace(tail))
        {
            yield return inPlSqlBlock ? tail : tail.TrimEnd(';').Trim();
        }
    }

    private static bool IsSlashTerminator(string trimmed)
    {
        if (trimmed == "/")
        {
            return true;
        }

        if (trimmed.Length > 1 && trimmed[0] == '/')
        {
            var rest = trimmed[1..].TrimStart();
            return rest.StartsWith("--", StringComparison.Ordinal);
        }

        return false;
    }

    private static List<string> ConsumeNonPlSqlLine(
        string line,
        StringBuilder current,
        ref bool inSingleQuote,
        ref bool inDoubleQuote,
        ref bool inBlockComment,
        ref char? altQuoteEnd,
        out string? startedPlSqlRemainder)
    {
        startedPlSqlRemainder = null;
        var completed = new List<string>();
        var segmentStart = 0;

        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];

            if (inBlockComment)
            {
                if (c == '*' && i + 1 < line.Length && line[i + 1] == '/')
                {
                    inBlockComment = false;
                    i++;
                    if (string.IsNullOrWhiteSpace(Services.SqlDdlPatterns.StripComments(current.ToString())) &&
                        i + 1 < line.Length &&
                        IsPlSqlBlockStart(current, line[(i + 1)..].Trim()))
                    {
                        current.Append(line, segmentStart, i + 1 - segmentStart);
                        startedPlSqlRemainder = line[(i + 1)..];
                        return completed;
                    }
                }

                continue;
            }

            if (altQuoteEnd is { } endDelim)
            {
                if (c == endDelim && i + 1 < line.Length && line[i + 1] == '\'')
                {
                    altQuoteEnd = null;
                    i++;
                }

                continue;
            }

            if (inSingleQuote)
            {
                if (c == '\'')
                {
                    if (i + 1 < line.Length && line[i + 1] == '\'')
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

            if (inDoubleQuote)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        i++;
                    }
                    else
                    {
                        inDoubleQuote = false;
                    }
                }

                continue;
            }

            if (IsAltQuoteStart(line, i, out var closingDelim))
            {
                altQuoteEnd = closingDelim;
                i += 2;
            }
            else if (c == '\'')
            {
                inSingleQuote = true;
            }
            else if (c == '"')
            {
                inDoubleQuote = true;
            }
            else if (c == '-' && i + 1 < line.Length && line[i + 1] == '-')
            {
                current.Append(line, segmentStart, i - segmentStart);
                segmentStart = line.Length;
                break;
            }
            else if (c == '/' && i + 1 < line.Length && line[i + 1] == '*')
            {
                inBlockComment = true;
                i++;
            }
            else if (c == ';')
            {
                current.Append(line, segmentStart, i - segmentStart);
                var stmt = current.ToString().Trim();
                current.Clear();
                if (!string.IsNullOrWhiteSpace(stmt))
                {
                    completed.Add(stmt);
                }

                segmentStart = i + 1;
                if (segmentStart < line.Length && IsPlSqlBlockStart(current, line[segmentStart..].TrimStart()))
                {
                    startedPlSqlRemainder = line[segmentStart..];
                    return completed;
                }
            }
        }

        if (segmentStart < line.Length)
        {
            current.Append(line, segmentStart, line.Length - segmentStart);
        }

        if (!inSingleQuote && !inBlockComment && altQuoteEnd is null && string.IsNullOrWhiteSpace(current.ToString()))
        {
            current.Clear();
        }
        else if (current.Length > 0)
        {
            current.AppendLine();
        }

        return completed;
    }

    private static void UpdateQuoteAndCommentState(
        string line,
        ref bool inSingleQuote,
        ref bool inDoubleQuote,
        ref bool inBlockComment,
        ref char? altQuoteEnd)
    {
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];

            if (inBlockComment)
            {
                if (c == '*' && i + 1 < line.Length && line[i + 1] == '/')
                {
                    inBlockComment = false;
                    i++;
                }

                continue;
            }

            if (altQuoteEnd is { } endDelim)
            {
                if (c == endDelim && i + 1 < line.Length && line[i + 1] == '\'')
                {
                    altQuoteEnd = null;
                    i++;
                }

                continue;
            }

            if (inSingleQuote)
            {
                if (c == '\'')
                {
                    if (i + 1 < line.Length && line[i + 1] == '\'')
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

            if (inDoubleQuote)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        i++;
                    }
                    else
                    {
                        inDoubleQuote = false;
                    }
                }

                continue;
            }

            if (IsAltQuoteStart(line, i, out var closingDelim))
            {
                altQuoteEnd = closingDelim;
                i += 2;
            }
            else if (c == '\'')
            {
                inSingleQuote = true;
            }
            else if (c == '"')
            {
                inDoubleQuote = true;
            }
            else if (c == '-' && i + 1 < line.Length && line[i + 1] == '-')
            {
                break;
            }
            else if (c == '/' && i + 1 < line.Length && line[i + 1] == '*')
            {
                inBlockComment = true;
                i++;
            }
        }
    }

    private static bool IsAltQuoteStart(string line, int index, out char closingDelimiter)
    {
        closingDelimiter = default;
        if (index + 2 >= line.Length)
        {
            return false;
        }

        if (line[index] is not ('q' or 'Q') || line[index + 1] != '\'')
        {
            return false;
        }

        if (index > 0)
        {
            var prev = line[index - 1];
            if (prev is 'n' or 'N')
            {
                if (index > 1 && IsIdentifierChar(line[index - 2]))
                {
                    return false;
                }
            }
            else if (IsIdentifierChar(prev))
            {
                return false;
            }
        }

        var open = line[index + 2];
        closingDelimiter = open switch
        {
            '[' => ']',
            '{' => '}',
            '(' => ')',
            '<' => '>',
            _ => open
        };
        return true;
    }

    private static bool IsPlSqlBlockStart(StringBuilder current, string trimmedLine)
    {
        var rawCombined = current.Length == 0
            ? trimmedLine
            : $"{current} {trimmedLine}".Trim();
        var combined = Services.SqlDdlPatterns.StripComments(rawCombined).TrimStart();

        if (StartsWithKeyword(combined, "BEGIN") || StartsWithKeyword(combined, "DECLARE"))
        {
            return true;
        }

        if (!TryConsumeKeyword(combined, "CREATE", out var rest))
        {
            return false;
        }

        if (TryConsumeKeyword(rest, "OR", out var afterOr) &&
            TryConsumeKeyword(afterOr, "REPLACE", out var afterReplace))
        {
            rest = afterReplace;
        }

        if (TryConsumeKeyword(rest, "EDITIONABLE", out var afterEd))
        {
            rest = afterEd;
        }
        else if (TryConsumeKeyword(rest, "NONEDITIONABLE", out var afterNonEd))
        {
            rest = afterNonEd;
        }

        if (StartsWithKeyword(rest, "PROCEDURE") ||
            StartsWithKeyword(rest, "FUNCTION") ||
            StartsWithKeyword(rest, "TRIGGER") ||
            StartsWithKeyword(rest, "PACKAGE"))
        {
            return true;
        }

        return TryConsumeKeyword(rest, "TYPE", out var afterType) &&
               StartsWithKeyword(afterType, "BODY");
    }

    private static bool StartsWithKeyword(string text, string keyword) =>
        TryConsumeKeyword(text, keyword, out _);

    private static bool TryConsumeKeyword(string text, string keyword, out string rest)
    {
        if (text.StartsWith(keyword, StringComparison.OrdinalIgnoreCase) &&
            (text.Length == keyword.Length || !IsIdentifierChar(text[keyword.Length])))
        {
            rest = text[keyword.Length..].TrimStart();
            return true;
        }

        rest = text;
        return false;
    }

    private static bool IsIdentifierChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '$';

    public async Task<IAsyncDisposable?> AcquireLockAsync(
        DbConnection conn,
        DbMigratorOptions options,
        CancellationToken ct)
    {
        var lockScope = options.HistorySchema;
        if (string.IsNullOrWhiteSpace(lockScope))
        {
            await using var userCmd = conn.CreateCommand();
            userCmd.CommandText = "SELECT USER FROM DUAL";
            lockScope = Convert.ToString(await userCmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        }

        var lockId = ComputeLockId(lockScope);
        var deadline = options.CommandTimeoutSeconds > 0
            ? DateTimeOffset.UtcNow + TimeSpan.FromSeconds(options.CommandTimeoutSeconds)
            : DateTimeOffset.MaxValue;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            await using var cmd = conn.CreateCommand();
            OracleCommandHelper.EnableBindByName(cmd);
            cmd.CommandText = """
                DECLARE
                    v_res INTEGER;
                BEGIN
                    v_res := DBMS_LOCK.REQUEST(
                        id                => :lockId,
                        lockmode          => 6,
                        timeout           => 1,
                        release_on_commit => FALSE
                    );
                    :res := v_res;
                END;
                """;

            var pId = cmd.CreateParameter();
            pId.ParameterName = "lockId";
            pId.DbType = DbType.Int32;
            pId.Value = lockId;
            cmd.Parameters.Add(pId);

            var pRes = cmd.CreateParameter();
            pRes.ParameterName = "res";
            pRes.DbType = DbType.Int32;
            pRes.Direction = ParameterDirection.Output;
            cmd.Parameters.Add(pRes);

            try
            {
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                TryClearPool(conn);
                throw;
            }
            catch (Exception ex) when (
                ex.Message.Contains("DBMS_LOCK", StringComparison.OrdinalIgnoreCase) &&
                (ex.Message.Contains("PLS-00201", StringComparison.OrdinalIgnoreCase) ||
                 ex.Message.Contains("ORA-06550", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(
                    "Oracle user lacks EXECUTE privilege on SYS.DBMS_LOCK (required for migration locking). " +
                    "Ask a DBA to run: GRANT EXECUTE ON SYS.DBMS_LOCK TO <user>;",
                    ex);
            }

            var res = Convert.ToInt32(pRes.Value, CultureInfo.InvariantCulture);
            switch (res)
            {
                case 0:
                    return new MigrationDialectRegistry.AsyncDisposableLock(() => ReleaseLockAsync(conn, lockId));
                case 4:
                    TryClearPool(conn);
                    throw new InvalidOperationException(
                        $"Oracle session already owns migration lock (id={lockId}); evicted pooled connection to release leaked lock.");
                case 1:
                    if (DateTimeOffset.UtcNow >= deadline)
                    {
                        throw new TimeoutException($"Timed out waiting for Oracle migration lock (id={lockId}).");
                    }

                    await Task.Delay(500, ct).ConfigureAwait(false);
                    break;
                case 2:
                    throw new InvalidOperationException($"Deadlock detected acquiring Oracle migration lock (id={lockId}).");
                default:
                    throw new InvalidOperationException($"DBMS_LOCK.REQUEST failed with code {res} (id={lockId}).");
            }
        }
    }

    public async Task EnsureHistoryTableAsync(
        DbConnection conn,
        DbMigratorOptions options,
        CancellationToken ct)
    {
        var schema = NormalizeSchemaName(options.HistorySchema);
        var table = Qualify(schema, DbMigratorConsts.HistoryTableName);
        var createSql = $"""
            CREATE TABLE {table} (
                "script_id" VARCHAR2(36) NOT NULL,
                "script_name" NVARCHAR2(512) NOT NULL,
                "checksum_sha256" VARCHAR2(64) NOT NULL,
                "applied_at" TIMESTAMP(7) WITH TIME ZONE DEFAULT SYSTIMESTAMP NOT NULL,
                CONSTRAINT "pk_{DbMigratorConsts.HistoryTableName}" PRIMARY KEY ("script_id")
            )
            """;

        await using var oracleCmd = conn.CreateCommand();
        oracleCmd.CommandTimeout = options.CommandTimeoutSeconds;
        oracleCmd.CommandText =
            $"BEGIN EXECUTE IMMEDIATE '{EscapeLiteral(createSql)}'; EXCEPTION WHEN OTHERS THEN IF SQLCODE != -955 THEN RAISE; END IF; END;";
        await oracleCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> HistoryTableExistsAsync(
        DbConnection conn,
        DbMigratorOptions options,
        CancellationToken ct)
    {
        var schema = NormalizeSchemaName(options.HistorySchema);
        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = options.CommandTimeoutSeconds;
        cmd.CommandText = string.IsNullOrWhiteSpace(schema)
            ? $"SELECT COUNT(*) FROM USER_TABLES WHERE TABLE_NAME = '{EscapeLiteral(DbMigratorConsts.HistoryTableName)}'"
            : $"SELECT COUNT(*) FROM ALL_TABLES WHERE OWNER = '{EscapeLiteral(schema)}' AND TABLE_NAME = '{EscapeLiteral(DbMigratorConsts.HistoryTableName)}'";

        var count = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        return count > 0;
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
        var schema = NormalizeSchemaName(options.HistorySchema);
        var table = Qualify(schema, DbMigratorConsts.HistoryTableName);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandTimeout = options.CommandTimeoutSeconds;
        OracleCommandHelper.EnableBindByName(cmd);
        cmd.CommandText = $"""
            MERGE INTO {table} t
            USING (SELECT :id AS "script_id", :script AS "script_name", :sum AS "checksum_sha256" FROM DUAL) s
            ON (t."script_id" = s."script_id")
            WHEN NOT MATCHED THEN INSERT ("script_id", "script_name", "checksum_sha256")
            VALUES (s."script_id", s."script_name", s."checksum_sha256")
            """;

        var p1 = cmd.CreateParameter();
        p1.ParameterName = "id";
        p1.Value = scriptId.ToString("N");
        cmd.Parameters.Add(p1);

        var p2 = cmd.CreateParameter();
        p2.ParameterName = "script";
        p2.Value = scriptName;
        cmd.Parameters.Add(p2);

        var p3 = cmd.CreateParameter();
        p3.ParameterName = "sum";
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
        var schema = NormalizeSchemaName(options.HistorySchema);
        var table = Qualify(schema, DbMigratorConsts.HistoryTableName);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandTimeout = options.CommandTimeoutSeconds;
        OracleCommandHelper.EnableBindByName(cmd);
        cmd.CommandText = $"""
            DELETE FROM {table}
            WHERE "script_id" = :id
            """;

        var p1 = cmd.CreateParameter();
        p1.ParameterName = "id";
        p1.Value = scriptId.ToString("N");
        cmd.Parameters.Add(p1);

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public Task<EfCoreHistoryReadResult> ReadEfCoreMigrationIdsAsync(
        DbConnection conn,
        string? schemaFilter,
        string? tableFilter,
        CancellationToken ct) =>
        OracleLiveSchemaReader.ReadEfCoreMigrationIdsAsync(conn, schemaFilter, tableFilter, ct);
    public Task<Dictionary<(string Schema, string Table), Dictionary<string, LiveColumnInfo>>> ReadLiveColumnsAsync(
        DbConnection conn,
        IReadOnlyList<(string RegistryName, TableSchema Table)> expectedTables,
        CancellationToken ct) =>
        OracleLiveSchemaReader.ReadLiveColumnsAsync(conn, expectedTables, ct);
    private static int ComputeLockId(string? lockScope)
    {
        var schema = string.IsNullOrWhiteSpace(lockScope)
            ? "DEFAULT"
            : lockScope.Trim().ToUpperInvariant();
        var key = $"SharpPersistence.Migrator:{schema}.{DbMigratorConsts.HistoryTableName}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return BitConverter.ToInt32(hash, 0) & 0x3FFFFFFF;
    }

    public async Task<IAsyncDisposable?> ApplySessionTimeoutsAsync(
        DbConnection conn,
        MigrationExecutionOptions execution,
        bool isConcurrentStatement,
        CancellationToken ct)
    {
        if (execution.LockWaitTimeout is not { } lockTimeout)
        {
            return null;
        }

        var seconds = Math.Clamp((int)Math.Ceiling(lockTimeout.TotalSeconds), 1, 1_000_000);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"ALTER SESSION SET DDL_LOCK_TIMEOUT = {seconds.ToString(CultureInfo.InvariantCulture)}";
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return new AsyncDisposableAction(async () =>
        {
            try
            {
                await using var resetCmd = conn.CreateCommand();
                resetCmd.CommandText = "ALTER SESSION SET DDL_LOCK_TIMEOUT = 0";
                await resetCmd.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning(
                    $"Failed to reset Oracle DDL_LOCK_TIMEOUT; evicting pooled session to prevent session-state leakage: {ex.Message}");
                OracleCommandHelper.TryClearPool(conn);
            }
        });
    }

    public bool IsLockTimeoutException(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current.Message.Contains("ORA-00054", StringComparison.OrdinalIgnoreCase) ||
                current.Message.Contains("ORA-04021", StringComparison.OrdinalIgnoreCase) ||
                current.Message.Contains("ORA-30006", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public Task<IReadOnlyList<DoctorCheckItem>> CheckPermissionsAsync(
        DbConnection conn,
        DatabasePermissionRequirements requirements,
        CancellationToken ct) =>
        OraclePermissionChecker.CheckAsync(conn, requirements, ct);

    public async Task<IReadOnlyList<DoctorCheckItem>> CheckServerFeatureCompatibilityAsync(
        DbConnection conn,
        IReadOnlyList<(IEntityRegistry Registry, DbMigratorModel Model)> models,
        CancellationToken ct)
    {
        var items = new List<DoctorCheckItem>();
        string? compatibleParam = null;
        string? maxStringSize = null;

        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT NAME, VALUE FROM V$PARAMETER WHERE NAME IN ('compatible', 'max_string_size')";
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var name = reader.IsDBNull(0) ? null : reader.GetString(0);
                var val = reader.IsDBNull(1) ? null : reader.GetString(1);
                if (string.Equals(name, "compatible", StringComparison.OrdinalIgnoreCase))
                {
                    compatibleParam = val;
                }
                else if (string.Equals(name, "max_string_size", StringComparison.OrdinalIgnoreCase))
                {
                    maxStringSize = val;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (OraclePermissionChecker.IsPrivilegeOrMissingViewError(ex))
            {
                items.Add(new DoctorCheckItem(
                    DoctorSeverity.Warning,
                    $"Unable to read Oracle V$PARAMETER ('compatible', 'max_string_size'): {ex.Message}",
                    Hint: """Grant SELECT ON SYS.V_$PARAMETER to the migration user: GRANT SELECT ON SYS.V_$PARAMETER TO "<user>";"""));
            }
            else
            {
                items.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    $"Failed to query Oracle V$PARAMETER ('compatible', 'max_string_size'): {ex.Message}"));
            }
        }

        items.AddRange(EvaluateServerFeatureCompatibility(
            compatibility,
            conn.ServerVersion,
            compatibleParam,
            maxStringSize,
            models));

        return items;
    }

    internal static IReadOnlyList<DoctorCheckItem> EvaluateServerFeatureCompatibility(
        OracleDbCompatibility configuredCompatibility,
        string? serverVersion,
        string? compatibleParameter,
        string? maxStringSize,
        IReadOnlyList<(IEntityRegistry Registry, DbMigratorModel Model)> models)
    {
        var items = new List<DoctorCheckItem>();

        var hasServer = TryParseMajorMinor(serverVersion, out var serverMajor, out var serverMinor);
        var hasCompat = TryParseMajorMinor(compatibleParameter, out var compatMajor, out var compatMinor);

        int effectiveMajor;
        int effectiveMinor;
        if (hasServer && hasCompat)
        {
            if (compatMajor < serverMajor || (compatMajor == serverMajor && compatMinor < serverMinor))
            {
                effectiveMajor = compatMajor;
                effectiveMinor = compatMinor;
            }
            else
            {
                effectiveMajor = serverMajor;
                effectiveMinor = serverMinor;
            }
        }
        else if (hasCompat)
        {
            effectiveMajor = compatMajor;
            effectiveMinor = compatMinor;
        }
        else if (hasServer)
        {
            effectiveMajor = serverMajor;
            effectiveMinor = serverMinor;
        }
        else
        {
            effectiveMajor = 0;
            effectiveMinor = 0;
        }

        var versionSummary = BuildVersionSummary(serverVersion, compatibleParameter);

        if (effectiveMajor > 0)
        {
            var requiredMajor = configuredCompatibility switch
            {
                OracleDbCompatibility.Oracle19 => 19,
                OracleDbCompatibility.Oracle21 => 21,
                OracleDbCompatibility.Oracle23 => 23,
                _ => 19
            };

            if (effectiveMajor < requiredMajor)
            {
                var suggestedCompat = effectiveMajor >= 21
                    ? nameof(OracleDbCompatibility.Oracle21)
                    : nameof(OracleDbCompatibility.Oracle19);
                items.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    $"Configured Oracle compatibility is {configuredCompatibility} (requires Oracle {requiredMajor}+), but the connected database effective version is {effectiveMajor}.{effectiveMinor} ({versionSummary}).",
                    Hint: $"Use .WithCompatibility(OracleDbCompatibility.{suggestedCompat}) or upgrade the Oracle database and its COMPATIBLE parameter to {requiredMajor}.0.0+."));
            }
        }

        var isStandardStringSize = string.Equals(maxStringSize?.Trim(), "STANDARD", StringComparison.OrdinalIgnoreCase);
        var maxIdentifierBytes = effectiveMajor > 0 && (effectiveMajor < 12 || (effectiveMajor == 12 && effectiveMinor < 2))
            ? 30
            : 128;

        foreach (var (registry, model) in models)
        {
            var regName = registry.GetType().Name;
            if (model.Sequences is not null)
            {
                foreach (var seq in model.Sequences)
                {
                    CheckIdentifierLength(regName, "Sequence", seq.Name, seq.Name, maxIdentifierBytes, versionSummary, items);
                }
            }

            foreach (var table in model.Tables)
            {
                CheckIdentifierLength(regName, "Table", table.TableName, table.QualifiedName, maxIdentifierBytes, versionSummary, items);

                if (table.PrimaryKey is not null)
                {
                    CheckIdentifierLength(regName, "Primary key", table.PrimaryKey.Name, $"{table.QualifiedName}.{table.PrimaryKey.Name}", maxIdentifierBytes, versionSummary, items);
                }

                foreach (var col in table.Columns)
                {
                    CheckIdentifierLength(regName, "Column", col.ColumnName, $"{table.QualifiedName}.{col.ColumnName}", maxIdentifierBytes, versionSummary, items);

                    var sqlType = col.SqlType?.Trim() ?? string.Empty;
                    if (effectiveMajor > 0)
                    {
                        if (effectiveMajor < 21 && string.Equals(sqlType, "JSON", StringComparison.OrdinalIgnoreCase))
                        {
                            items.Add(new DoctorCheckItem(
                                DoctorSeverity.Error,
                                $"[{regName}] Column '{table.QualifiedName}.{col.ColumnName}' uses native Oracle JSON type, which requires Oracle 21c+ ({versionSummary}).",
                                Hint: "Use CLOB/BLOB/VARCHAR2 with an IS JSON check constraint on Oracle 19c, or upgrade to Oracle 21c+."));
                        }

                        if (effectiveMajor < 23 && string.Equals(sqlType, "BOOLEAN", StringComparison.OrdinalIgnoreCase))
                        {
                            items.Add(new DoctorCheckItem(
                                DoctorSeverity.Error,
                                $"[{regName}] Column '{table.QualifiedName}.{col.ColumnName}' uses native Oracle BOOLEAN type, which requires Oracle 23ai+ ({versionSummary}).",
                                Hint: "Use NUMBER(1) on Oracle 19c/21c, or upgrade to Oracle 23ai+."));
                        }
                    }

                    if (isStandardStringSize && TryParseOracleTypeLength(sqlType, out var baseType, out var declaredLength))
                    {
                        if (string.Equals(baseType, "VARCHAR2", StringComparison.OrdinalIgnoreCase) && declaredLength > 4000)
                        {
                            items.Add(new DoctorCheckItem(
                                DoctorSeverity.Error,
                                $"[{regName}] Column '{table.QualifiedName}.{col.ColumnName}' declares {sqlType}, which exceeds the 4000-byte limit when MAX_STRING_SIZE = STANDARD (will fail with ORA-00910).",
                                Hint: "Use CLOB, reduce length to <= 4000, or enable MAX_STRING_SIZE = EXTENDED on the Oracle database."));
                        }
                        else if (string.Equals(baseType, "NVARCHAR2", StringComparison.OrdinalIgnoreCase) && declaredLength > 2000)
                        {
                            items.Add(new DoctorCheckItem(
                                DoctorSeverity.Error,
                                $"[{regName}] Column '{table.QualifiedName}.{col.ColumnName}' declares {sqlType}, which exceeds the 2000-character (4000-byte AL16UTF16) limit when MAX_STRING_SIZE = STANDARD (will fail with ORA-00910).",
                                Hint: "Use NCLOB, reduce length to <= 2000, or enable MAX_STRING_SIZE = EXTENDED on the Oracle database."));
                        }
                        else if (string.Equals(baseType, "RAW", StringComparison.OrdinalIgnoreCase) && declaredLength > 2000)
                        {
                            items.Add(new DoctorCheckItem(
                                DoctorSeverity.Error,
                                $"[{regName}] Column '{table.QualifiedName}.{col.ColumnName}' declares {sqlType}, which exceeds the 2000-byte limit when MAX_STRING_SIZE = STANDARD (will fail with ORA-00910).",
                                Hint: "Use BLOB, reduce length to <= 2000, or enable MAX_STRING_SIZE = EXTENDED on the Oracle database."));
                        }
                    }
                }

                foreach (var ix in table.Indexes)
                {
                    CheckIdentifierLength(regName, "Index", ix.Name, $"{table.QualifiedName}.{ix.Name}", maxIdentifierBytes, versionSummary, items);
                }

                foreach (var fk in table.ForeignKeys)
                {
                    CheckIdentifierLength(regName, "Foreign key", fk.Name, $"{table.QualifiedName}.{fk.Name}", maxIdentifierBytes, versionSummary, items);
                }

                foreach (var ck in table.CheckConstraints)
                {
                    CheckIdentifierLength(regName, "Check constraint", ck.Name, $"{table.QualifiedName}.{ck.Name}", maxIdentifierBytes, versionSummary, items);
                }
            }
        }

        return items;
    }

    private static void CheckIdentifierLength(
        string regName,
        string objectKind,
        string identifier,
        string displayLocation,
        int maxBytes,
        string versionSummary,
        List<DoctorCheckItem> items)
    {
        if (string.IsNullOrEmpty(identifier))
        {
            return;
        }

        var byteCount = Encoding.UTF8.GetByteCount(identifier);
        if (byteCount > maxBytes)
        {
            items.Add(new DoctorCheckItem(
                DoctorSeverity.Error,
                $"[{regName}] {objectKind} '{displayLocation}' is {byteCount} bytes, exceeding Oracle's {maxBytes}-byte identifier limit ({versionSummary}).",
                Hint: maxBytes == 30
                    ? "Shorten the identifier to <= 30 bytes or raise Oracle COMPATIBLE to 12.2.0+."
                    : "Shorten the identifier to <= 128 bytes."));
        }
    }

    private static string BuildVersionSummary(string? serverVersion, string? compatibleParameter)
    {
        var parts = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(serverVersion))
        {
            parts.Add($"server: {serverVersion.Trim()}");
        }

        if (!string.IsNullOrWhiteSpace(compatibleParameter))
        {
            parts.Add($"COMPATIBLE: {compatibleParameter.Trim()}");
        }

        return parts.Count > 0 ? string.Join(", ", parts) : "version unknown";
    }

    private static bool TryParseMajorMinor(string? versionText, out int major, out int minor)
    {
        major = 0;
        minor = 0;
        if (string.IsNullOrWhiteSpace(versionText))
        {
            return false;
        }

        var span = versionText.AsSpan().Trim();
        var i = 0;
        while (i < span.Length && !char.IsDigit(span[i]))
        {
            i++;
        }

        var startMajor = i;
        while (i < span.Length && char.IsDigit(span[i]))
        {
            i++;
        }

        if (i == startMajor || !int.TryParse(span[startMajor..i], NumberStyles.None, CultureInfo.InvariantCulture, out major))
        {
            return false;
        }

        if (i < span.Length && span[i] == '.')
        {
            i++;
            var startMinor = i;
            while (i < span.Length && char.IsDigit(span[i]))
            {
                i++;
            }

            if (i > startMinor)
            {
                int.TryParse(span[startMinor..i], NumberStyles.None, CultureInfo.InvariantCulture, out minor);
            }
        }

        return true;
    }

    private static bool TryParseOracleTypeLength(string sqlType, out string baseType, out int length)
    {
        baseType = string.Empty;
        length = 0;
        var openParen = sqlType.IndexOf('(');
        var closeParen = sqlType.IndexOf(')', openParen + 1);
        if (openParen <= 0 || closeParen <= openParen + 1)
        {
            return false;
        }

        baseType = sqlType[..openParen].Trim();
        var inner = sqlType[(openParen + 1)..closeParen].Trim();
        var spaceIdx = inner.IndexOf(' ');
        var numSpan = spaceIdx > 0 ? inner.AsSpan(0, spaceIdx) : inner.AsSpan();
        return int.TryParse(numSpan, NumberStyles.None, CultureInfo.InvariantCulture, out length);
    }

    private static async Task ReleaseLockAsync(DbConnection conn, int lockId)
    {
        try
        {
            await using var cmd = conn.CreateCommand();
            OracleCommandHelper.EnableBindByName(cmd);
            cmd.CommandText = """
                DECLARE
                    v_res INTEGER;
                BEGIN
                    v_res := DBMS_LOCK.RELEASE(id => :lockId);
                END;
                """;

            var pId = cmd.CreateParameter();
            pId.ParameterName = "lockId";
            pId.DbType = DbType.Int32;
            pId.Value = lockId;
            cmd.Parameters.Add(pId);

            await cmd.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // ODP.NET connection pooling keeps the underlying Oracle session alive on Dispose();
            // evict the pooled connection so the session-level DBMS_LOCK is immediately released.
            System.Diagnostics.Trace.TraceWarning(
                $"Failed to release Oracle migration lock (id={lockId}); clearing connection pool to force session termination: {ex.Message}");
            OracleCommandHelper.TryClearPool(conn);
        }
    }
}

internal static class OracleCommandHelper
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, System.Reflection.PropertyInfo?> BindByNameCache = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, System.Reflection.PropertyInfo?> InitialLongFetchCache = new();

    public static void EnableBindByName(DbCommand cmd)
    {
        var prop = BindByNameCache.GetOrAdd(cmd.GetType(), static type =>
        {
            var p = type.GetProperty("BindByName", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            return p is not null && p.CanWrite && p.PropertyType == typeof(bool) ? p : null;
        });

        prop?.SetValue(cmd, true);
    }

    public static void EnableLongFetch(DbCommand cmd, int bytes = 1024)
    {
        var prop = InitialLongFetchCache.GetOrAdd(cmd.GetType(), static type =>
        {
            var p = type.GetProperty("InitialLONGFetchSize", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            return p is not null && p.CanWrite && p.PropertyType == typeof(int) ? p : null;
        });

        prop?.SetValue(cmd, bytes);
    }

    public static void TryClearPool(DbConnection conn) => SqlFormatHelper.TryClearPool(conn);
}
