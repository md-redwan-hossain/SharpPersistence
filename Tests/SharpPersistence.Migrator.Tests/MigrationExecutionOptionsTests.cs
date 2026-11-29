using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;

namespace SharpPersistence.Migrator.Tests;

public sealed class MigrationExecutionOptionsTests
{
    [Fact]
    public void ConfigureMigrationExecution_SetsAllOptionsAndValidatesArguments()
    {
        var builder = new DbMigratorOptionsBuilder();
        builder.UsePostgreSql(() => throw new NotSupportedException())
            .ConfigureMigrationExecution(exec => exec
                .WithLockWaitTimeout(TimeSpan.FromSeconds(5))
                .WithStatementTimeout(TimeSpan.FromMinutes(2))
                .WithMaxLockRetries(3)
                .WithInitialRetryDelay(TimeSpan.FromSeconds(4)));

        var options = builder.Build();
        Assert.Equal(TimeSpan.FromSeconds(5), options.Execution.LockWaitTimeout);
        Assert.Equal(TimeSpan.FromMinutes(2), options.Execution.StatementTimeout);
        Assert.Equal(3, options.Execution.MaxLockRetries);
        Assert.Equal(TimeSpan.FromSeconds(4), options.Execution.InitialRetryDelay);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            builder.ConfigureMigrationExecution(e => e.WithLockWaitTimeout(TimeSpan.Zero)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            builder.ConfigureMigrationExecution(e => e.WithStatementTimeout(TimeSpan.FromSeconds(-1))));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            builder.ConfigureMigrationExecution(e => e.WithMaxLockRetries(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            builder.ConfigureMigrationExecution(e => e.WithInitialRetryDelay(TimeSpan.Zero)));

        var invalidBuilder = new DbMigratorOptionsBuilder();
        invalidBuilder.UsePostgreSql(() => throw new NotSupportedException())
            .ConfigureMigrationExecution(e => e
                .WithLockWaitTimeout(TimeSpan.FromSeconds(10))
                .WithStatementTimeout(TimeSpan.FromSeconds(10)));
        Assert.Throws<InvalidOperationException>(() => invalidBuilder.Build());
    }

    [Fact]
    public async Task PostgresDialect_AppliesTransactionAndSessionTimeouts_AndDetects55P03()
    {
        var executedSql = new List<string>();
        await using var conn = new RecordingConnection(executedSql);
        var tx = new RecordingTransaction(conn);
        var dialect = new PostgresMigrationDialect();
        var exec = new MigrationExecutionOptions
        {
            LockWaitTimeout = TimeSpan.FromSeconds(5),
            StatementTimeout = TimeSpan.FromMinutes(2)
        };

        await dialect.ApplyTransactionTimeoutsAsync(conn, tx, exec, TestContext.Current.CancellationToken);
        Assert.Contains("SET LOCAL lock_timeout = '5000ms';", executedSql);
        Assert.Contains("SET LOCAL statement_timeout = '120000ms';", executedSql);

        executedSql.Clear();
        await using (var scope = await dialect.ApplySessionTimeoutsAsync(
                         conn,
                         exec,
                         isConcurrentStatement: true,
                         TestContext.Current.CancellationToken))
        {
            Assert.NotNull(scope);
            Assert.Contains("SET lock_timeout = '5000ms';", executedSql);
            Assert.DoesNotContain(executedSql, s => s.Contains("statement_timeout", StringComparison.Ordinal));
        }

        Assert.Contains("RESET lock_timeout;", executedSql);
        Assert.DoesNotContain("RESET statement_timeout;", executedSql);

        Assert.True(dialect.IsLockTimeoutException(new InvalidOperationException("55P03: canceling statement due to lock timeout")));
        Assert.False(dialect.IsLockTimeoutException(new InvalidOperationException("42P01: relation does not exist")));
    }

    [Fact]
    public async Task OracleDialect_AppliesDdlLockTimeoutAndResetsOnDispose_AndDetectsOra00054()
    {
        var executedSql = new List<string>();
        await using var conn = new RecordingConnection(executedSql);
        var dialect = new OracleMigrationDialect();
        var exec = new MigrationExecutionOptions
        {
            LockWaitTimeout = TimeSpan.FromSeconds(5)
        };

        await using (var scope = await dialect.ApplySessionTimeoutsAsync(
                         conn,
                         exec,
                         isConcurrentStatement: false,
                         TestContext.Current.CancellationToken))
        {
            Assert.NotNull(scope);
            Assert.Contains("ALTER SESSION SET DDL_LOCK_TIMEOUT = 5", executedSql);
        }

        Assert.Contains("ALTER SESSION SET DDL_LOCK_TIMEOUT = 0", executedSql);
        Assert.True(dialect.IsLockTimeoutException(new InvalidOperationException("ORA-00054: resource busy and acquire with NOWAIT specified or timeout expired")));
        Assert.False(dialect.IsLockTimeoutException(new InvalidOperationException("ORA-00942: table or view does not exist")));
    }

    private sealed class RecordingConnection(List<string> executedSql) : DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "test";
        public override string DataSource => "fake";
        public override string ServerVersion => "18.0";
        public override ConnectionState State => ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => new RecordingTransaction(this);
        protected override DbCommand CreateDbCommand() => new RecordingCommand(executedSql);
    }

    private sealed class RecordingTransaction(DbConnection conn) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;
        protected override DbConnection DbConnection => conn;
        public override void Commit() { }
        public override void Rollback() { }
    }

    private sealed class RecordingCommand(List<string> executedSql) : DbCommand
    {
        private readonly EmptyParams _params = new();
        [AllowNull]
        public override string CommandText { get; set; } = string.Empty;
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; }
        protected override DbParameterCollection DbParameterCollection => _params;
        protected override DbTransaction? DbTransaction { get; set; }
        public override void Cancel() { }
        public override int ExecuteNonQuery()
        {
            executedSql.Add(CommandText);
            return 0;
        }
        public override object? ExecuteScalar() => null;
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => throw new NotSupportedException();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new NotSupportedException();
    }

    private sealed class EmptyParams : DbParameterCollection
    {
        public override int Count => 0;
        public override object SyncRoot => this;
        public override int Add(object value) => 0;
        public override void AddRange(Array values) { }
        public override void Clear() { }
        public override bool Contains(object value) => false;
        public override bool Contains(string value) => false;
        public override void CopyTo(Array array, int index) { }
        public override IEnumerator GetEnumerator() => Array.Empty<object>().GetEnumerator();
        public override int IndexOf(object value) => -1;
        public override int IndexOf(string parameterName) => -1;
        public override void Insert(int index, object value) { }
        public override void Remove(object value) { }
        public override void RemoveAt(int index) { }
        public override void RemoveAt(string parameterName) { }
        protected override DbParameter GetParameter(int index) => throw new IndexOutOfRangeException();
        protected override DbParameter GetParameter(string parameterName) => throw new IndexOutOfRangeException();
        protected override void SetParameter(int index, DbParameter value) { }
        protected override void SetParameter(string parameterName, DbParameter value) { }
    }
}
