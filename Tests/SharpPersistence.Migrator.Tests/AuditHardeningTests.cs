using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Tests;

public sealed class AuditHardeningTests
{
    [Fact]
    public void SqlScriptDependencyAnalyzer_DetectsEnumUsageAcrossHundredsOfCustomTypes()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sp_dep_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var enumLines = Enumerable.Range(0, 500)
                .Select(i => $"CREATE TYPE public.custom_status_{i} AS ENUM ('a', 'b');");
            var enumFile = Path.Combine(tempDir, "0001_enums.sql");
            File.WriteAllText(enumFile, string.Join(Environment.NewLine, enumLines));

            var tableFile = Path.Combine(tempDir, "0002_orders.sql");
            File.WriteAllText(tableFile, """
                CREATE TABLE public.orders (
                    id uuid PRIMARY KEY,
                    status public.custom_status_499 NOT NULL
                );
                """);

            var enumId = Guid.NewGuid();
            var tableId = Guid.NewGuid();
            var entries = new[]
            {
                new RunlistScriptEntry(tableId, "Orders", "0002_orders.sql", tableFile),
                new RunlistScriptEntry(enumId, "Global", "0001_enums.sql", enumFile)
            };

            var issues = SqlScriptDependencyAnalyzer.ValidateOrder(entries);
            Assert.Contains(issues, v =>
                v.Message.Contains("custom_status_499", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SchemaAdaptationAnalyzer_OrdinalComparer_PreservesCaseDistinctSchemas()
    {
        var targets = new List<(string RegistryName, TableSchema Table)>
        {
            ("R1", new TableSchema { EntityName = "SalesOrder", Schema = "Sales", TableName = "Orders" }),
            ("R2", new TableSchema { EntityName = "LowerOrder", Schema = "sales", TableName = "orders" })
        };
        var live = new List<(string Schema, string Table)>
        {
            ("Sales", "Orders"),
            ("sales", "orders")
        };

        var resolved = SchemaAdaptationAnalyzer.ResolveLiveQueryTables(
            targets,
            live,
            tableKeyComparer: SchemaAdaptationAnalyzer.SchemaTableKeyComparer.Ordinal);

        Assert.Equal("Orders", resolved[0].Table.TableName);
        Assert.Equal("orders", resolved[1].Table.TableName);
    }

    [Fact]
    public async Task SnapshotJsonSerializer_StreamRoundTrip_AndDialectValidation()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempFile = Path.Combine(Path.GetTempPath(), $"sp_snap_{Guid.NewGuid():N}.json");
        try
        {
            var model = new DbMigratorModel
            {
                Dialect = SqlDialect.PostgreSql,
                LastScriptId = "abc123",
                Tables =
                [
                    new TableSchema { EntityName = "User", Schema = "public", TableName = "users" }
                ]
            };

            await using (var writeStream = File.Create(tempFile))
            {
                await SnapshotJsonSerializer.SerializeSnapshotAsync(writeStream, model, ct);
            }

            var loaded = await SnapshotJsonSerializer.DeserializeSnapshotFromFileAsync(tempFile, SqlDialect.PostgreSql, ct);
            Assert.NotNull(loaded);
            Assert.Equal("abc123", loaded!.LastScriptId);
            Assert.Single(loaded.Tables);
            Assert.Equal("users", loaded.Tables[0].TableName);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                SnapshotJsonSerializer.DeserializeSnapshotFromFileAsync(tempFile, SqlDialect.Oracle, ct));
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [Fact]
    public void SharedHelpers_TryReadDollarTagAndCatalogTimeout_EnforceRules()
    {
        Assert.True(SqlDdlPatterns.TryReadDollarTag("$$body$$", 0, out var emptyTag));
        Assert.Equal("$$", emptyTag);

        Assert.True(SqlDdlPatterns.TryReadDollarTag("$fn_1$select 1$fn_1$", 0, out var namedTag));
        Assert.Equal("$fn_1$", namedTag);

        Assert.False(SqlDdlPatterns.TryReadDollarTag("$1$invalid$1$", 0, out _));

        using var cmd = new DummyDbCommand { CommandTimeout = 0 };
        MigrationConnectionOpener.ApplyCatalogCommandTimeout(cmd, overrideZero: false);
        Assert.Equal(0, cmd.CommandTimeout);

        MigrationConnectionOpener.ApplyCatalogCommandTimeout(cmd, overrideZero: true);
        Assert.Equal(MigrationConnectionOpener.CatalogCommandTimeoutSeconds, cmd.CommandTimeout);

        cmd.CommandTimeout = 30;
        MigrationConnectionOpener.ApplyCatalogCommandTimeout(cmd, overrideZero: false);
        Assert.Equal(MigrationConnectionOpener.CatalogCommandTimeoutSeconds, cmd.CommandTimeout);
    }

    private sealed class DummyDbCommand : DbCommand
    {
        [AllowNull]
        public override string CommandText { get; set; } = string.Empty;
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; }
        protected override DbParameterCollection DbParameterCollection => throw new NotSupportedException();
        protected override DbTransaction? DbTransaction { get; set; }
        public override void Cancel() { }
        public override int ExecuteNonQuery() => 0;
        public override object? ExecuteScalar() => null;
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => throw new NotSupportedException();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new NotSupportedException();
    }
}
