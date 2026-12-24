using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Cli.Ui;

internal static class UiDdlCatalogChecker
{
    public static async Task<UiDdlCheckResultDto> CheckSingleAsync(
        DbMigratorOptions options,
        MigrationConnectionOpener opener,
        UiDdlCheckRequestDto req,
        CancellationToken ct)
    {
        DbConnection? conn = null;

        try
        {
            conn = await opener.OpenAsync(ct).ConfigureAwait(false);
            return await EvaluateObjectAsync(conn, options.Dialect, req, null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var root = MigrationDoctor.UnwrapException(ex);
            return new UiDdlCheckResultDto(null, req.Target, false, false, root.Message, root.Message);
        }
        finally
        {
            if (conn is not null)
                await conn.DisposeAsync().ConfigureAwait(false);
        }
    }

    public static async Task<UiScriptLiveCheckDto> CheckScriptAsync(
        DbMigratorOptions options,
        MigrationConnectionOpener opener,
        string scriptId,
        string sql,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var statements = SqlDdlScriptParser.ParseScriptDdls(sql, options.Dialect);
        var historyStore = new MigrationHistoryStore(options);

        DbConnection? conn = null;

        try
        {
            conn = await opener.OpenAsync(ct).ConfigureAwait(false);

            bool? isApplied = null;
            if (Guid.TryParse(scriptId, out var parsedId) &&
                await historyStore.HistoryTableExistsAsync(conn, ct).ConfigureAwait(false))
            {
                isApplied = await CheckScriptAppliedAsync(conn, options, parsedId, ct).ConfigureAwait(false);
            }

            List<UiDdlCheckResultDto> results;
            if (options.Dialect == SqlDialect.PostgreSql && statements.Count > 1)
            {
                results = await PostgresDdlCatalogReader.EvaluateBatchAsync(conn, statements, ct).ConfigureAwait(false);
            }
            else if (options.Dialect == SqlDialect.Oracle && statements.Count > 1)
            {
                results = await OracleDdlCatalogReader.EvaluateBatchAsync(conn, statements, ct).ConfigureAwait(false);
            }
            else
            {
                results = new List<UiDdlCheckResultDto>(statements.Count);
                foreach (var stmt in statements)
                {
                    var req = new UiDdlCheckRequestDto(stmt.Action, stmt.ObjectType, stmt.Schema, stmt.TableName, stmt.ObjectName, stmt.Target);
                    results.Add(await EvaluateObjectAsync(conn, options.Dialect, req, stmt.Index, ct).ConfigureAwait(false));
                }
            }

            sw.Stop();
            return new UiScriptLiveCheckDto(scriptId, true, isApplied, sw.ElapsedMilliseconds, null, results);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            var root = MigrationDoctor.UnwrapException(ex);
            return new UiScriptLiveCheckDto(scriptId, false, null, sw.ElapsedMilliseconds, root.Message, []);
        }
        finally
        {
            if (conn is not null)
                await conn.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal static async Task<bool> CheckScriptAppliedAsync(
        DbConnection conn,
        DbMigratorOptions options,
        Guid scriptId,
        CancellationToken ct)
    {
        var dialect = MigrationDialectRegistry.Get(options);
        var schema = dialect.NormalizeSchemaName(options.HistorySchema);
        var table = SqlFormatHelper.Qualify(schema, DbMigratorConsts.HistoryTableName);
        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = options.CommandTimeoutSeconds;
        if (options.Dialect == SqlDialect.Oracle)
        {
            OracleCommandHelper.EnableBindByName(cmd);
            cmd.CommandText = $"""SELECT COUNT(*) FROM {table} WHERE "script_id" = :id""";
            DataPreflightHelper.AddParam(cmd, "id", scriptId.ToString("N"));
            var count = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
            return count > 0;
        }

        cmd.CommandText = $"""SELECT EXISTS (SELECT 1 FROM {table} WHERE "script_id" = @id)""";
        DataPreflightHelper.AddParam(cmd, "@id", scriptId);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
    }

    private static async Task<UiDdlCheckResultDto> EvaluateObjectAsync(
        DbConnection conn,
        SqlDialect dialect,
        UiDdlCheckRequestDto req,
        int? index,
        CancellationToken ct)
    {
        var exists = dialect == SqlDialect.Oracle
            ? await OracleDdlCatalogReader.CheckExistsAsync(conn, req, ct).ConfigureAwait(false)
            : await PostgresDdlCatalogReader.CheckExistsAsync(conn, req, ct).ConfigureAwait(false);

        return BuildCheckResult(index, req.Action, req.ObjectType, req.Target, exists);
    }

    internal static void ApplyCatalogCommandTimeout(DbCommand cmd) =>
        MigrationConnectionOpener.ApplyCatalogCommandTimeout(cmd, overrideZero: true);

    internal static UiDdlCheckResultDto BuildCheckResult(UiDdlStatementDto s, bool exists) =>
        BuildCheckResult(s.Index, s.Action, s.ObjectType, s.Target, exists);

    private static UiDdlCheckResultDto BuildCheckResult(
        int? index,
        string action,
        string objectType,
        string target,
        bool exists)
    {
        var isDrop = string.Equals(action, "DROP", StringComparison.OrdinalIgnoreCase);
        var passed = isDrop ? !exists : exists;
        var detail = exists
            ? $"{objectType} '{target}' exists in database."
            : $"{objectType} '{target}' does not exist in database.";
        return new UiDdlCheckResultDto(index, target, passed, exists, detail, null);
    }
}
