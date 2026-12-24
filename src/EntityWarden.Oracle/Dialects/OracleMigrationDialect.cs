using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using EntityWarden.Enums;
using EntityWarden.Abstractions;
using EntityWarden.Configuration;
using EntityWarden.Models;
using static EntityWarden.Dialects.SqlFormatHelper;

namespace EntityWarden.Dialects;

internal sealed partial class OracleMigrationDialect(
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

    public async Task<IAsyncDisposable?> AcquireLockAsync(
        DbConnection conn,
        DbMigratorOptions options,
        CancellationToken ct)
    {
        var lockScope = options.HistorySchema;
        if (string.IsNullOrWhiteSpace(lockScope))
        {
            await using var userCmd = conn.CreateCommand();
            userCmd.CommandTimeout = options.CommandTimeoutSeconds;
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
            cmd.CommandTimeout = options.CommandTimeoutSeconds;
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
                    return new MigrationDialectRegistry.AsyncDisposableLock(() => ReleaseLockAsync(conn, lockId, options.CommandTimeoutSeconds));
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
        var legacyTable = Qualify(schema, DbMigratorConsts.LegacyHistoryTableName);
        var renameSql = $"ALTER TABLE {legacyTable} RENAME TO {Quote(DbMigratorConsts.HistoryTableName)}";
        var newCheck = string.IsNullOrWhiteSpace(schema)
            ? $"SELECT COUNT(*) INTO v_new_cnt FROM USER_TABLES WHERE TABLE_NAME = '{EscapeLiteral(DbMigratorConsts.HistoryTableName)}'"
            : $"SELECT COUNT(*) INTO v_new_cnt FROM ALL_TABLES WHERE OWNER = '{EscapeLiteral(schema)}' AND TABLE_NAME = '{EscapeLiteral(DbMigratorConsts.HistoryTableName)}'";
        var oldCheck = string.IsNullOrWhiteSpace(schema)
            ? $"SELECT COUNT(*) INTO v_old_cnt FROM USER_TABLES WHERE TABLE_NAME = '{EscapeLiteral(DbMigratorConsts.LegacyHistoryTableName)}'"
            : $"SELECT COUNT(*) INTO v_old_cnt FROM ALL_TABLES WHERE OWNER = '{EscapeLiteral(schema)}' AND TABLE_NAME = '{EscapeLiteral(DbMigratorConsts.LegacyHistoryTableName)}'";
        await using (var renameCmd = conn.CreateCommand())
        {
            renameCmd.CommandTimeout = options.CommandTimeoutSeconds;
            renameCmd.CommandText =
                $"DECLARE v_new_cnt NUMBER; v_old_cnt NUMBER; BEGIN {newCheck}; {oldCheck}; IF v_new_cnt = 0 AND v_old_cnt > 0 THEN EXECUTE IMMEDIATE '{EscapeLiteral(renameSql)}'; END IF; EXCEPTION WHEN OTHERS THEN IF SQLCODE != -942 AND SQLCODE != -955 THEN RAISE; END IF; END;";
            await renameCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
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

    public async Task<string?> ResolveHistoryTableNameAsync(
        DbConnection conn,
        DbMigratorOptions options,
        CancellationToken ct)
    {
        var schema = NormalizeSchemaName(options.HistorySchema);
        var newName = EscapeLiteral(DbMigratorConsts.HistoryTableName);
        var oldName = EscapeLiteral(DbMigratorConsts.LegacyHistoryTableName);
        var whereClause = string.IsNullOrWhiteSpace(schema)
            ? $"FROM USER_TABLES WHERE TABLE_NAME IN ('{newName}', '{oldName}')"
            : $"FROM ALL_TABLES WHERE OWNER = '{EscapeLiteral(schema)}' AND TABLE_NAME IN ('{newName}', '{oldName}')";

        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = options.CommandTimeoutSeconds;
        cmd.CommandText =
            $"SELECT CASE WHEN SUM(CASE WHEN TABLE_NAME = '{newName}' THEN 1 ELSE 0 END) > 0 THEN '{newName}' " +
            $"WHEN SUM(CASE WHEN TABLE_NAME = '{oldName}' THEN 1 ELSE 0 END) > 0 THEN '{oldName}' ELSE NULL END {whereClause}";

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

    public string BuildUpdateChecksumSql(DbMigratorOptions options, Guid scriptId, string checksumSha256)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(checksumSha256);

        var schema = NormalizeSchemaName(options.HistorySchema);
        var table = Qualify(schema, DbMigratorConsts.HistoryTableName);
        var escapedChecksum = EscapeLiteral(checksumSha256.Trim());
        return $"""UPDATE {table} SET "checksum_sha256" = '{escapedChecksum}' WHERE "script_id" = '{scriptId:N}';""";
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
        var key = $"EntityWarden:{schema}.{DbMigratorConsts.HistoryTableName}";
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

    public Task<IReadOnlyList<DoctorCheckItem>> CheckDataPreflightAsync(
        DbConnection conn,
        IReadOnlyList<DataPreflightCheck> checks,
        CancellationToken ct) =>
        OracleDataPreflightChecker.CheckAsync(conn, checks, ct);

    private static async Task ReleaseLockAsync(DbConnection conn, int lockId, int commandTimeoutSeconds)
    {
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = commandTimeoutSeconds;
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
