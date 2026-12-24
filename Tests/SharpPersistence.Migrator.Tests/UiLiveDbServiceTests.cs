using Microsoft.Extensions.DependencyInjection;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Cli;
using SharpPersistence.Migrator.Cli.Ui;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Tests;

public sealed class UiLiveDbServiceTests
{
    private static LoadedMigrationContext CreateFailingConnectionContext(string tempDir)
    {
        var options = new DbMigratorOptions
        {
            Dialect = SqlDialect.PostgreSql,
            RootPath = tempDir,
            ConnectionFactory = _ => throw new InvalidOperationException("Simulated live DB unavailable.")
        };

        var migrator = new DbMigrator(options, new ServiceCollection().BuildServiceProvider());
        return new LoadedMigrationContext(
            ServiceScopeOwner: null,
            Manager: migrator,
            RootPath: tempDir,
            HostName: "TestHost",
            StartupProjectDisplayPath: "TestHost.csproj",
            BootstrapSource: "unit-test");
    }

    [Fact]
    public async Task ScanRepairAsync_WhenConnectionFails_ReturnsDisconnectedResultAndDoesNotCacheFailure()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sp_live_ui_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var openAttempts = 0;
            var options = new DbMigratorOptions
            {
                Dialect = SqlDialect.PostgreSql,
                RootPath = tempDir,
                ConnectionFactory = _ =>
                {
                    Interlocked.Increment(ref openAttempts);
                    throw new InvalidOperationException("Simulated connection failure.");
                }
            };
            var loaded = new LoadedMigrationContext(null, new DbMigrator(options, new ServiceCollection().BuildServiceProvider()), tempDir, "TestHost", "TestHost.csproj", "unit-test");
            using var service = new UiLiveDbService(loaded);

            var first = await service.ScanRepairAsync(null, TestContext.Current.CancellationToken);
            var second = await service.ScanRepairAsync(null, TestContext.Current.CancellationToken);

            Assert.False(first.Connected);
            Assert.Contains("Simulated connection failure.", first.Error);
            Assert.False(second.Connected);
            Assert.Equal(2, openAttempts);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task GetRepairScanSqlChunkAndRaw_WhenDisconnected_ReturnsEmptySafePayload()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sp_live_ui_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var service = new UiLiveDbService(CreateFailingConnectionContext(tempDir));

            var chunk = await service.GetRepairScanSqlChunkAsync("Orders", null, 0, 50, TestContext.Current.CancellationToken);
            var (fileName, sql) = await service.GetRepairScanSqlRawAsync("Orders", null, TestContext.Current.CancellationToken);

            Assert.Equal("repair-Orders.sql", chunk.FileName);
            Assert.Equal("repair-Orders.sql", fileName);
            Assert.Equal(0, chunk.TotalLines);
            Assert.Empty(chunk.Lines);
            Assert.Equal(string.Empty, sql);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task CheckTableLiveDiffAndInspectOtherTable_WhenConnectionFails_ReturnGracefulErrors()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sp_live_ui_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var service = new UiLiveDbService(CreateFailingConnectionContext(tempDir));
            var table = new TableSchema
            {
                EntityName = "Order",
                Schema = "public",
                TableName = "orders"
            };

            var diff = await service.CheckTableLiveDiffAsync("Orders", table, TestContext.Current.CancellationToken);
            var other = await service.InspectOtherTableAsync("public", "legacy_audit", TestContext.Current.CancellationToken);

            Assert.False(diff.Connected);
            Assert.Contains("Simulated live DB unavailable.", diff.Error);
            Assert.False(other.Connected);
            Assert.Contains("Simulated live DB unavailable.", other.Error);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task GetAdaptReportAsync_ConcurrentDifferentKeys_UsesStripedLocksAndReturnsErrorOnDbFailure()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sp_live_ui_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var service = new UiLiveDbService(CreateFailingConnectionContext(tempDir));

            var t1 = service.GetAdaptReportAsync("RegistryA", TestContext.Current.CancellationToken);
            var t2 = service.GetAdaptReportAsync("RegistryB", TestContext.Current.CancellationToken);
            var results = await Task.WhenAll(t1, t2);

            Assert.All(results, r =>
            {
                Assert.False(r.Connected);
                Assert.Contains("Simulated live DB unavailable.", r.Error);
            });
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task OracleMigrationDialect_AcquireAndReleaseLock_SetsCommandTimeout()
    {
        var conn = new LockRecordingDbConnection();
        var dialect = new OracleMigrationDialect();
        var options = new DbMigratorOptions
        {
            Dialect = SqlDialect.Oracle,
            HistorySchema = null,
            CommandTimeoutSeconds = 93
        };

        await using (await dialect.AcquireLockAsync(conn, options, TestContext.Current.CancellationToken))
        {
        }

        Assert.Equal(3, conn.RecordedTimeouts.Count);
        Assert.All(conn.RecordedTimeouts, timeout => Assert.Equal(93, timeout));
    }

    [Fact]
    public void SqlUserSettings_Validate_EnforcesSharedRulesAcrossBothCommands()
    {
        var migratorBadDialect = new SqlMigratorUserSettings { Dialect = "mysql" }.Validate();
        var crudBadDialect = new SqlCrudUserSettings { Dialect = "mysql" }.Validate();
        Assert.False(migratorBadDialect.Successful);
        Assert.False(crudBadDialect.Successful);

        var migratorBadUser = new SqlMigratorUserSettings { Dialect = "oracle", User = "bad;user" }.Validate();
        var crudBadUser = new SqlCrudUserSettings { Dialect = "oracle", User = "bad;user" }.Validate();
        Assert.False(migratorBadUser.Successful);
        Assert.False(crudBadUser.Successful);

        var migratorBadPwd = new SqlMigratorUserSettings { Dialect = "oracle", Password = "a\"b" }.Validate();
        var crudBadPwd = new SqlCrudUserSettings { Dialect = "oracle", Password = "a\"b" }.Validate();
        Assert.False(migratorBadPwd.Successful);
        Assert.False(crudBadPwd.Successful);

        var migratorOk = new SqlMigratorUserSettings { Dialect = "oracle", User = "DB_MIGRATOR", Tablespace = "USERS" }.Validate();
        var crudOk = new SqlCrudUserSettings { Dialect = "oracle", User = "APP_USER" }.Validate();
        Assert.True(migratorOk.Successful);
        Assert.True(crudOk.Successful);
    }

    private sealed class LockRecordingDbConnection : DbConnection
    {
        public List<int> RecordedTimeouts { get; } = [];

        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "ORCL";
        public override string DataSource => "localhost";
        public override string ServerVersion => "19c";
        public override ConnectionState State => ConnectionState.Open;

        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => new LockRecordingDbCommand(RecordedTimeouts);
    }

    private sealed class LockRecordingDbCommand(List<int> recordedTimeouts) : DbCommand
    {
        private readonly LockRecordingParameterCollection _parameters = new();

        [AllowNull]
        public override string CommandText { get; set; } = string.Empty;
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; } = CommandType.Text;
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; }
        protected override DbParameterCollection DbParameterCollection => _parameters;
        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel() { }
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => new LockRecordingParameter();

        public override int ExecuteNonQuery()
        {
            recordedTimeouts.Add(CommandTimeout);
            foreach (DbParameter p in _parameters)
            {
                if (p.Direction == ParameterDirection.Output)
                {
                    p.Value = 0;
                }
            }
            return 0;
        }

        public override object ExecuteScalar()
        {
            recordedTimeouts.Add(CommandTimeout);
            return "APP_SCHEMA";
        }

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new NotSupportedException();
    }

    private sealed class LockRecordingParameter : DbParameter
    {
        public override DbType DbType { get; set; }
        public override ParameterDirection Direction { get; set; } = ParameterDirection.Input;
        public override bool IsNullable { get; set; }
        [AllowNull]
        public override string ParameterName { get; set; } = string.Empty;
        public override int Size { get; set; }
        [AllowNull]
        public override string SourceColumn { get; set; } = string.Empty;
        public override bool SourceColumnNullMapping { get; set; }
        public override object? Value { get; set; }
        public override void ResetDbType() { }
    }

    private sealed class LockRecordingParameterCollection : DbParameterCollection
    {
        private readonly List<DbParameter> _items = [];
        public override int Count => _items.Count;
        public override object SyncRoot => this;
        public override int Add(object value) { _items.Add((DbParameter)value); return _items.Count - 1; }
        public override void AddRange(Array values) { foreach (var v in values) Add(v); }
        public override void Clear() => _items.Clear();
        public override bool Contains(object value) => _items.Contains((DbParameter)value);
        public override bool Contains(string value) => _items.Any(p => p.ParameterName == value);
        public override void CopyTo(Array array, int index) => ((System.Collections.ICollection)_items).CopyTo(array, index);
        public override System.Collections.IEnumerator GetEnumerator() => _items.GetEnumerator();
        public override int IndexOf(object value) => _items.IndexOf((DbParameter)value);
        public override int IndexOf(string parameterName) => _items.FindIndex(p => p.ParameterName == parameterName);
        public override void Insert(int index, object value) => _items.Insert(index, (DbParameter)value);
        public override void Remove(object value) => _items.Remove((DbParameter)value);
        public override void RemoveAt(int index) => _items.RemoveAt(index);
        public override void RemoveAt(string parameterName) { var i = IndexOf(parameterName); if (i >= 0) _items.RemoveAt(i); }
        protected override DbParameter GetParameter(int index) => _items[index];
        protected override DbParameter GetParameter(string parameterName) => _items[IndexOf(parameterName)];
        protected override void SetParameter(int index, DbParameter value) => _items[index] = value;
        protected override void SetParameter(string parameterName, DbParameter value) => _items[IndexOf(parameterName)] = value;
    }
}
