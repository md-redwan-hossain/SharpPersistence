using SharpPersistence.Migrator.Cli;
using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Cli.Ui;
using SharpPersistence.Migrator.Configuration;

namespace SharpPersistence.Migrator.Tests;

public sealed class UiCatalogReaderAndCacheTests
{
    [Fact]
    public async Task CheckScriptAppliedAsync_Postgres_NullHistorySchema_QualifiesPublicAndAppliesTimeout()
    {
        var conn = new FakeDbConnection(scalarHandler: _ => true);
        var options = new DbMigratorOptions
        {
            Dialect = SqlDialect.PostgreSql,
            HistorySchema = null,
            CommandTimeoutSeconds = 77
        };
        var scriptId = Guid.NewGuid();

        var applied = await UiDdlCatalogChecker.CheckScriptAppliedAsync(conn, options, scriptId, TestContext.Current.CancellationToken);

        Assert.True(applied);
        var cmd = Assert.Single(conn.ExecutedCommands);
        Assert.Contains($"\"public\".\"{DbMigratorConsts.HistoryTableName}\"", cmd.CommandText);
        Assert.Equal(77, cmd.CommandTimeout);
        Assert.Equal(scriptId, cmd.CapturedParameters["@id"]);
    }

    [Fact]
    public async Task CheckScriptAppliedAsync_OracleAndPostgres_TrimsHistorySchemaWhitespace()
    {
        var pgConn = new FakeDbConnection(scalarHandler: _ => false);
        var pgOptions = new DbMigratorOptions
        {
            Dialect = SqlDialect.PostgreSql,
            HistorySchema = "  custom_pg  ",
            CommandTimeoutSeconds = 45
        };

        var pgApplied = await UiDdlCatalogChecker.CheckScriptAppliedAsync(pgConn, pgOptions, Guid.NewGuid(), TestContext.Current.CancellationToken);
        Assert.False(pgApplied);
        Assert.Contains($"\"custom_pg\".\"{DbMigratorConsts.HistoryTableName}\"", Assert.Single(pgConn.ExecutedCommands).CommandText);

        var oraConn = new FakeDbConnection(scalarHandler: _ => 1);
        var oraOptions = new DbMigratorOptions
        {
            Dialect = SqlDialect.Oracle,
            HistorySchema = "  MYAPP  ",
            CommandTimeoutSeconds = 60
        };
        var scriptId = Guid.NewGuid();

        var oraApplied = await UiDdlCatalogChecker.CheckScriptAppliedAsync(oraConn, oraOptions, scriptId, TestContext.Current.CancellationToken);
        Assert.True(oraApplied);
        var oraCmd = Assert.Single(oraConn.ExecutedCommands);
        Assert.Contains($"\"MYAPP\".\"{DbMigratorConsts.HistoryTableName}\"", oraCmd.CommandText);
        Assert.Equal(60, oraCmd.CommandTimeout);
        Assert.Equal(scriptId.ToString("N"), oraCmd.CapturedParameters["id"]);
    }

    [Theory]
    [InlineData("Schema", null, null, "HR", "ALL_USERS", "USERNAME = :n")]
    [InlineData("Table", "HR", null, "ORDERS", "ALL_TABLES", "OWNER = :s")]
    [InlineData("Table", null, null, "orders", "USER_TABLES", "TABLE_NAME IN (:n_raw, :n_up)")]
    [InlineData("Column", "HR", "ORDERS", "TOTAL", "ALL_TAB_COLUMNS", "COLUMN_NAME = :n")]
    [InlineData("Index", null, null, "IX_ORDERS", "USER_INDEXES", "INDEX_NAME = :n")]
    [InlineData("Constraint", "HR", "ORDERS", "PK_ORDERS", "ALL_CONSTRAINTS", "CONSTRAINT_NAME = :n")]
    [InlineData("Sequence", null, null, "SEQ_ORDERS", "USER_SEQUENCES", "SEQUENCE_NAME = :n")]
    [InlineData("Type", "HR", null, "ORDER_TYPE", "ALL_TYPES", "TYPE_NAME = :n")]
    public async Task OracleDdlCatalogReader_CheckExistsAsync_CoversAllObjectTypes(
        string objectType,
        string? schema,
        string? tableName,
        string objectName,
        string expectedView,
        string expectedPredicate)
    {
        var conn = new FakeDbConnection(scalarHandler: _ => 1);
        var req = new UiDdlCheckRequestDto("CREATE", objectType, schema, tableName, objectName, objectName);

        var exists = await OracleDdlCatalogReader.CheckExistsAsync(conn, req, TestContext.Current.CancellationToken);

        Assert.True(exists);
        var cmd = Assert.Single(conn.ExecutedCommands);
        Assert.Contains(expectedView, cmd.CommandText);
        Assert.Contains(expectedPredicate, cmd.CommandText);
    }

    [Fact]
    public async Task OracleDdlCatalogReader_EvaluateBatchAsync_ChunksOver900Items_AndEvaluatesCreateVsDrop()
    {
        var statements = new List<UiDdlStatementDto>(950);
        for (var i = 0; i < 950; i++)
        {
            var action = i == 0 ? "DROP" : "CREATE";
            statements.Add(new UiDdlStatementDto(
                Index: i,
                Action: action,
                ObjectType: "Table",
                Schema: null,
                TableName: null,
                ObjectName: $"TBL_{i}",
                Target: $"TBL_{i}",
                Sql: $"{action} TABLE TBL_{i};"));
        }

        var conn = new FakeDbConnection(readerHandler: cmd =>
        {
            if (cmd.CapturedParameters.Values.Any(v => string.Equals(v?.ToString(), "TBL_1", StringComparison.Ordinal)))
            {
                return [new object[] { "TBL_1" }];
            }

            return [];
        });

        var results = await OracleDdlCatalogReader.EvaluateBatchAsync(conn, statements, TestContext.Current.CancellationToken);

        Assert.Equal(950, results.Count);
        Assert.True(conn.ExecutedCommands.Count >= 2, "Expected 950 items to be chunked into multiple Oracle IN queries.");
        Assert.All(conn.ExecutedCommands, c => Assert.True(c.CapturedParameters.Count <= 900));

        Assert.True(results[0].Passed);
        Assert.False(results[0].ExistsInDb);
        Assert.True(results[1].Passed);
        Assert.True(results[1].ExistsInDb);
        Assert.False(results[2].Passed);
        Assert.False(results[2].ExistsInDb);
    }

    [Theory]
    [InlineData("Schema", null, null, "billing", "pg_catalog.pg_namespace")]
    [InlineData("Table", null, null, "orders", "c.relkind IN ('r','p')")]
    [InlineData("Column", "sales", "orders", "amount", "pg_catalog.pg_attribute")]
    [InlineData("Index", null, null, "ix_orders_id", "c.relkind IN ('i','I')")]
    [InlineData("Constraint", "sales", "orders", "pk_orders", "pg_catalog.pg_constraint")]
    [InlineData("Sequence", null, null, "seq_orders", "c.relkind = 'S'")]
    [InlineData("Extension", null, null, "pgcrypto", "pg_catalog.pg_extension")]
    [InlineData("Type", null, null, "order_status", "pg_catalog.pg_type")]
    public async Task PostgresDdlCatalogReader_CheckExistsAsync_CoversAllObjectTypesAndDefaultPublicSchema(
        string objectType,
        string? schema,
        string? tableName,
        string objectName,
        string expectedSqlFragment)
    {
        var conn = new FakeDbConnection(scalarHandler: _ => true);
        var req = new UiDdlCheckRequestDto("CREATE", objectType, schema, tableName, objectName, objectName);

        var exists = await PostgresDdlCatalogReader.CheckExistsAsync(conn, req, TestContext.Current.CancellationToken);

        Assert.True(exists);
        var cmd = Assert.Single(conn.ExecutedCommands);
        Assert.Contains(expectedSqlFragment, cmd.CommandText);
        if (objectType is not ("Schema" or "Extension"))
        {
            Assert.Equal(schema ?? "public", cmd.CapturedParameters["@s"]);
        }
    }

    [Fact]
    public async Task PostgresDdlCatalogReader_EvaluateBatchAsync_HandlesCreateAndDropWithUnnest()
    {
        var statements = new List<UiDdlStatementDto>
        {
            new(0, "CREATE", "Table", null, null, "orders", "orders", "CREATE TABLE orders (...);"),
            new(1, "DROP", "Table", "sales", null, "legacy_orders", "sales.legacy_orders", "DROP TABLE sales.legacy_orders;"),
            new(2, "CREATE", "Extension", null, null, "pgcrypto", "pgcrypto", "CREATE EXTENSION pgcrypto;")
        };

        var conn = new FakeDbConnection(readerHandler: cmd =>
        {
            if (cmd.CommandText.Contains("pg_catalog.pg_class", StringComparison.Ordinal))
            {
                return [new object[] { "public", "orders", "r" }];
            }

            if (cmd.CommandText.Contains("pg_catalog.pg_extension", StringComparison.Ordinal))
            {
                return [new object[] { "pgcrypto" }];
            }

            return [];
        });

        var results = await PostgresDdlCatalogReader.EvaluateBatchAsync(conn, statements, TestContext.Current.CancellationToken);

        Assert.Equal(3, results.Count);
        Assert.True(results[0].Passed);
        Assert.True(results[0].ExistsInDb);
        Assert.True(results[1].Passed);
        Assert.False(results[1].ExistsInDb);
        Assert.True(results[2].Passed);
        Assert.True(results[2].ExistsInDb);
    }

    [Fact]
    public void ParseScriptDdls_Postgres_UsesDialectSplitter_PreservingDollarQuotedAndAtomicBlocks()
    {
        const string sql = """
            CREATE TABLE "public"."orders" ("id" uuid PRIMARY KEY);
            DO $$
            BEGIN
                PERFORM 1;
            END
            $$;
            CREATE INDEX "ix_orders_id" ON "public"."orders" ("id");
            """;

        var ddls = SqlDdlScriptParser.ParseScriptDdls(sql, SqlDialect.PostgreSql);

        Assert.Equal(2, ddls.Count);
        Assert.Equal("Table", ddls[0].ObjectType);
        Assert.Equal("orders", ddls[0].ObjectName);
        Assert.Equal("Index", ddls[1].ObjectType);
        Assert.Equal("ix_orders_id", ddls[1].ObjectName);
    }

    private sealed class FakeDbConnection(
        Func<FakeDbCommand, object?>? scalarHandler = null,
        Func<FakeDbCommand, IReadOnlyList<object[]>>? readerHandler = null) : DbConnection
    {
        public List<FakeDbCommand> ExecutedCommands { get; } = [];

        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "fake";
        public override string DataSource => "fake";
        public override string ServerVersion => "1.0";
        public override ConnectionState State => ConnectionState.Open;

        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();

        protected override DbCommand CreateDbCommand() =>
            new FakeDbCommand(this, scalarHandler, readerHandler);
    }

    private sealed class FakeDbCommand(
        FakeDbConnection owner,
        Func<FakeDbCommand, object?>? scalarHandler,
        Func<FakeDbCommand, IReadOnlyList<object[]>>? readerHandler) : DbCommand
    {
        private readonly FakeDbParameterCollection _parameters = new();

        public Dictionary<string, object?> CapturedParameters { get; } = new(StringComparer.Ordinal);

        [AllowNull]
        public override string CommandText { get; set; } = string.Empty;
        public override int CommandTimeout { get; set; } = 30;
        public override CommandType CommandType { get; set; } = CommandType.Text;
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; } = owner;
        protected override DbParameterCollection DbParameterCollection => _parameters;
        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel() { }
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => new FakeDbParameter();

        private void SnapshotParameters()
        {
            CapturedParameters.Clear();
            foreach (FakeDbParameter p in _parameters)
            {
                CapturedParameters[p.ParameterName] = p.Value;
            }
            owner.ExecutedCommands.Add(this);
        }

        public override int ExecuteNonQuery()
        {
            SnapshotParameters();
            return 0;
        }

        public override object? ExecuteScalar()
        {
            SnapshotParameters();
            return scalarHandler?.Invoke(this);
        }

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        {
            SnapshotParameters();
            var rows = readerHandler?.Invoke(this) ?? [];
            return new FakeDbDataReader(rows);
        }
    }

    private sealed class FakeDbParameter : DbParameter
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

    private sealed class FakeDbParameterCollection : DbParameterCollection
    {
        private readonly List<DbParameter> _items = [];
        public override int Count => _items.Count;
        public override object SyncRoot => ((ICollection)_items).SyncRoot;
        public override int Add(object value) { _items.Add((DbParameter)value); return _items.Count - 1; }
        public override void AddRange(Array values) { foreach (var v in values) Add(v!); }
        public override void Clear() => _items.Clear();
        public override bool Contains(object value) => _items.Contains((DbParameter)value);
        public override bool Contains(string value) => _items.Any(p => p.ParameterName == value);
        public override void CopyTo(Array array, int index) => ((ICollection)_items).CopyTo(array, index);
        public override IEnumerator GetEnumerator() => _items.GetEnumerator();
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

    private sealed class FakeDbDataReader(IReadOnlyList<object[]> rows) : DbDataReader
    {
        private int _index = -1;
        public override int FieldCount => rows.Count > 0 ? rows[0].Length : 0;
        public override bool HasRows => rows.Count > 0;
        public override bool IsClosed => false;
        public override int RecordsAffected => 0;
        public override int Depth => 0;
        public override object this[int ordinal] => rows[_index][ordinal];
        public override object this[string name] => throw new NotSupportedException();
        public override bool Read() => ++_index < rows.Count;
        public override bool NextResult() => false;
        public override bool IsDBNull(int ordinal) => rows[_index][ordinal] is null or DBNull;
        public override string GetString(int ordinal) => Convert.ToString(rows[_index][ordinal])!;
        public override object GetValue(int ordinal) => rows[_index][ordinal];
        public override int GetValues(object[] values) { rows[_index].CopyTo(values, 0); return rows[_index].Length; }
        public override bool GetBoolean(int ordinal) => Convert.ToBoolean(rows[_index][ordinal]);
        public override byte GetByte(int ordinal) => Convert.ToByte(rows[_index][ordinal]);
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override char GetChar(int ordinal) => Convert.ToChar(rows[_index][ordinal]);
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override string GetDataTypeName(int ordinal) => GetFieldType(ordinal).Name;
        public override DateTime GetDateTime(int ordinal) => Convert.ToDateTime(rows[_index][ordinal]);
        public override decimal GetDecimal(int ordinal) => Convert.ToDecimal(rows[_index][ordinal]);
        public override double GetDouble(int ordinal) => Convert.ToDouble(rows[_index][ordinal]);
        public override Type GetFieldType(int ordinal) => rows[_index][ordinal].GetType();
        public override float GetFloat(int ordinal) => Convert.ToSingle(rows[_index][ordinal]);
        public override Guid GetGuid(int ordinal) => (Guid)rows[_index][ordinal];
        public override short GetInt16(int ordinal) => Convert.ToInt16(rows[_index][ordinal]);
        public override int GetInt32(int ordinal) => Convert.ToInt32(rows[_index][ordinal]);
        public override long GetInt64(int ordinal) => Convert.ToInt64(rows[_index][ordinal]);
        public override string GetName(int ordinal) => $"col{ordinal}";
        public override int GetOrdinal(string name) => throw new NotSupportedException();
        public override IEnumerator GetEnumerator() => new DbEnumerator(this);
    }
}
