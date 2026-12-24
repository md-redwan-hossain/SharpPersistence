using System.Reflection;
using System.Runtime.CompilerServices;
using System.Collections.Concurrent;
using System.Data.Common;
using EntityWarden.Enums;
using EntityWarden.Abstractions;
using EntityWarden.Configuration;
using EntityWarden.Models;

namespace EntityWarden.Dialects;

internal readonly record struct LiveColumnInfo(bool IsNullable, string SqlType);

internal sealed record LivePrimaryKeyInfo(string Name, IReadOnlyList<string> Columns);

internal sealed record LiveForeignKeyInfo(
    string Name,
    IReadOnlyList<string> DependentColumns,
    string PrincipalSchema,
    string PrincipalTable,
    IReadOnlyList<string> PrincipalColumns,
    DbReferentialAction OnDelete,
    bool IsValidated);

internal sealed record LiveIndexInfo(
    string Name,
    IReadOnlyList<string> KeyColumns,
    bool IsUnique,
    bool HasExpressionKey);

internal sealed record LiveCheckConstraintInfo(string Name, bool IsValidated);

internal sealed class LiveTableObjects
{
    public LivePrimaryKeyInfo? PrimaryKey { get; set; }
    public Dictionary<string, LiveForeignKeyInfo> ForeignKeys { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, LiveIndexInfo> Indexes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, LiveCheckConstraintInfo> CheckConstraints { get; } = new(StringComparer.OrdinalIgnoreCase);
}

internal interface ISqlDialectMetadata
{
    SqlDialect Dialect { get; }
    bool SupportsGlobalExtensionsAndEnums { get; }
    bool SupportsComputedStorageMode { get; }

    string NormalizeSchemaName(string? schema);
    bool AreSqlTypesCompatible(string depSqlType, string prinSqlType);
    string ResolveSequenceSqlType(Type clrType);
}

internal interface IMigrationDialect : ISqlDialectMetadata
{
    string PingSql { get; }
    bool SupportsTransactionalDdl { get; }

    ISqlDialectGenerator CreateDdlGenerator();
    IEnumerable<string> SplitScriptStatements(string sql);
    IEnumerable<string> SplitTopLevelStatements(string sql) => SplitScriptStatements(sql);
    string FormatEmptyMigration(string migrationName);
    bool TryStripOuterTransaction(string sql, out string innerSql);

    Task<IAsyncDisposable?> AcquireLockAsync(DbConnection conn, DbMigratorOptions options, CancellationToken ct);
    Task ApplyTransactionTimeoutsAsync(DbConnection conn, DbTransaction tx, MigrationExecutionOptions execution, CancellationToken ct) => Task.CompletedTask;
    Task<IAsyncDisposable?> ApplySessionTimeoutsAsync(DbConnection conn, MigrationExecutionOptions execution, bool isConcurrentStatement, CancellationToken ct) => Task.FromResult<IAsyncDisposable?>(null);
    Task CleanupInvalidConcurrentIndexAsync(DbConnection conn, string statement, int checkTimeoutSeconds, int dropTimeoutSeconds, CancellationToken ct) => Task.CompletedTask;
    bool IsLockTimeoutException(Exception ex) => false;
    Task EnsureHistoryTableAsync(DbConnection conn, DbMigratorOptions options, CancellationToken ct);
    Task<bool> HistoryTableExistsAsync(DbConnection conn, DbMigratorOptions options, CancellationToken ct);
    Task<string?> ResolveHistoryTableNameAsync(DbConnection conn, DbMigratorOptions options, CancellationToken ct) =>
        HistoryTableExistsAsync(conn, options, ct).ContinueWith(
            static t => t.Result ? DbMigratorConsts.HistoryTableName : null,
            ct,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    Task RecordAppliedAsync(
        DbConnection conn,
        DbMigratorOptions options,
        Guid scriptId,
        string scriptName,
        string checksum,
        CancellationToken ct,
        DbTransaction? transaction = null);
    Task DeleteAppliedAsync(
        DbConnection conn,
        DbMigratorOptions options,
        Guid scriptId,
        CancellationToken ct,
        DbTransaction? transaction = null);
    string BuildUpdateChecksumSql(DbMigratorOptions options, Guid scriptId, string checksumSha256);
    Task<EfCoreHistoryReadResult> ReadEfCoreMigrationIdsAsync(DbConnection conn, string? schemaFilter, string? tableFilter, CancellationToken ct);
    Task<Dictionary<(string Schema, string Table), Dictionary<string, LiveColumnInfo>>> ReadLiveColumnsAsync(
        DbConnection conn,
        IReadOnlyList<(string RegistryName, TableSchema Table)> expectedTables,
        CancellationToken ct);
    Task<Dictionary<(string Schema, string Table), LiveTableObjects>> ReadLiveTableObjectsAsync(
        DbConnection conn,
        IReadOnlyList<(string RegistryName, TableSchema Table)> expectedTables,
        CancellationToken ct) =>
        Task.FromResult(new Dictionary<(string Schema, string Table), LiveTableObjects>());
    Task<IReadOnlyList<(string Schema, string Table)>> ReadLiveTableNamesAsync(
        DbConnection conn,
        IReadOnlyList<string> schemas,
        CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<(string Schema, string Table)>>([]);
    Task<string?> ResolveDefaultSchemaAsync(DbConnection conn, CancellationToken ct) =>
        Task.FromResult<string?>(null);
    IReadOnlyList<DoctorCheckItem> CheckServerFeatureCompatibility(string? serverVersion, IReadOnlyList<(IEntityRegistry Registry, DbMigratorModel Model)> models) => [];
    Task<IReadOnlyList<DoctorCheckItem>> CheckServerFeatureCompatibilityAsync(
        DbConnection conn,
        IReadOnlyList<(IEntityRegistry Registry, DbMigratorModel Model)> models,
        CancellationToken ct) =>
        Task.FromResult(CheckServerFeatureCompatibility(conn.ServerVersion, models));
    Task<IReadOnlyList<DoctorCheckItem>> CheckPermissionsAsync(
        DbConnection conn,
        DatabasePermissionRequirements requirements,
        CancellationToken ct);

    Task<IReadOnlyList<DoctorCheckItem>> CheckDataPreflightAsync(
        DbConnection conn,
        IReadOnlyList<DataPreflightCheck> checks,
        CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<DoctorCheckItem>>([]);

    bool SupportsInvalidRoutineCheck => false;

    Task<InvalidRoutineSummary> CountInvalidRoutinesAsync(
        DbConnection conn,
        IReadOnlyList<string> schemas,
        CancellationToken ct) =>
        Task.FromResult(InvalidRoutineSummary.Empty);

    Task<InvalidRoutinePage> ReadInvalidRoutinesPageAsync(
        DbConnection conn,
        IReadOnlyList<string> schemas,
        InvalidRoutineQuery query,
        CancellationToken ct) =>
        Task.FromResult(InvalidRoutinePage.Empty);
}

internal static class MigrationDialectRegistry
{
    private static readonly ConcurrentDictionary<SqlDialect, Func<OracleMigratorOptions, IMigrationDialect>> Providers = new();

    public static void Register(SqlDialect dialect, Func<OracleMigratorOptions, IMigrationDialect> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        Providers[dialect] = factory;
    }

    public static IMigrationDialect Get(DbMigratorOptions options) =>
        Get(options.Dialect, options.Oracle);

    public static IMigrationDialect Get(
        SqlDialect dialect,
        OracleDbCompatibility oracleCompatibility = OracleDbCompatibility.Oracle19) =>
        Get(dialect, new OracleMigratorOptions { Compatibility = oracleCompatibility });

    public static IMigrationDialect Get(
        SqlDialect dialect,
        OracleMigratorOptions oracleOptions)
    {
        if (Providers.TryGetValue(dialect, out var factory))
        {
            return factory(oracleOptions);
        }

        if (TryLoadProviderAssembly(dialect) && Providers.TryGetValue(dialect, out factory))
        {
            return factory(oracleOptions);
        }

        var packageHint = dialect switch
        {
            SqlDialect.PostgreSql => "Install EntityWarden.PostgreSql and call UsePostgreSql(...).",
            SqlDialect.Oracle => "Install EntityWarden.Oracle and call UseOracle(...).",
            _ => $"SQL dialect '{dialect}' is not supported yet."
        };
        throw new NotSupportedException($"SQL dialect '{dialect}' is not registered. {packageHint}");
    }

    private const string PostgreSqlProviderAssemblyName = "EntityWarden.PostgreSql";
    private const string OracleProviderAssemblyName = "EntityWarden.Oracle";

    private static bool TryLoadProviderAssembly(SqlDialect dialect)
    {
        var assemblyName = dialect switch
        {
            SqlDialect.PostgreSql => PostgreSqlProviderAssemblyName,
            SqlDialect.Oracle => OracleProviderAssemblyName,
            _ => null
        };

        if (assemblyName is null)
        {
            return false;
        }

        try
        {
            var assembly = Assembly.Load(assemblyName);
            RuntimeHelpers.RunModuleConstructor(assembly.ManifestModule.ModuleHandle);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static void AddLiveColumn(
        Dictionary<(string Schema, string Table), Dictionary<string, LiveColumnInfo>> result,
        string schema,
        string table,
        string column,
        bool isNullable,
        string sqlType)
    {
        var key = (schema, table);
        if (!result.TryGetValue(key, out var cols))
        {
            cols = new Dictionary<string, LiveColumnInfo>(StringComparer.OrdinalIgnoreCase);
            result[key] = cols;
        }

        cols[column] = new LiveColumnInfo(isNullable, sqlType);
    }

    internal sealed class AsyncDisposableLock(Func<Task> release) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await release().ConfigureAwait(false);
    }
}

internal sealed class AsyncDisposableAction(Func<Task> disposeAsync) : IAsyncDisposable
{
    public ValueTask DisposeAsync() => new(disposeAsync());
}

internal sealed record EfCoreHistoryReadResult(IReadOnlyList<string> DiscoveredTables, IReadOnlyList<string> MigrationIds);
