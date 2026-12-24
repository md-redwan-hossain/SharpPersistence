using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.PostgreSql;
using SharpPersistence.Migrator.Services;
using Xunit;

namespace SharpPersistence.Migrator.Tests;

public sealed class DataPreflightAnalyzerTests
{
    [Fact]
    public void AnalyzeScripts_PostgreSql_DetectsAllFiveKindsAndUnwrapsDoBlocks()
    {
        var dialect = new PostgresMigrationDialect();
        const string sql = """
            ALTER TABLE IF EXISTS "catalog_items" ADD COLUMN IF NOT EXISTS "sku" character varying(100) NOT NULL;
            ALTER TABLE IF EXISTS "catalog_items" ADD COLUMN IF NOT EXISTS "status" character varying(20) NOT NULL DEFAULT 'active';
            ALTER TABLE IF EXISTS "catalog_items" ALTER COLUMN "description" SET NOT NULL;
            ALTER TABLE IF EXISTS "catalog_items" ALTER COLUMN "label" TYPE character varying(50);
            ALTER TABLE IF EXISTS "catalog_items" ALTER COLUMN "quantity" TYPE integer;
            DO $$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_indexes WHERE indexname = 'ux_catalog_items_sku') THEN
                    CREATE UNIQUE INDEX "ux_catalog_items_sku" ON "catalog_items" ("sku");
                END IF;
            END $$;
            CREATE UNIQUE INDEX "ux_catalog_items_filtered" ON "catalog_items" ("sku") WHERE "sku" IS NOT NULL;
            CREATE UNIQUE INDEX "ux_catalog_items_expr" ON "catalog_items" (lower("sku"));
            """;

        var checks = MigrationDataPreflightAnalyzer.AnalyzeScripts([("01_changes.sql", sql)], dialect);

        Assert.Equal(5, checks.Count);
        Assert.Contains(checks, static c => c.Kind == DataPreflightCheckKind.AddNotNullColumnWithoutDefault && c.ColumnNames[0] == "sku");
        Assert.DoesNotContain(checks, static c => c.Kind == DataPreflightCheckKind.AddNotNullColumnWithoutDefault && c.ColumnNames[0] == "status");
        Assert.Contains(checks, static c => c.Kind == DataPreflightCheckKind.SetColumnNotNull && c.ColumnNames[0] == "description");
        Assert.Contains(checks, static c => c.Kind == DataPreflightCheckKind.ShrinkColumnLength && c.ColumnNames[0] == "label" && c.TargetMaxLength == 50);
        Assert.Contains(checks, static c => c.Kind == DataPreflightCheckKind.NarrowNumericType && c.ColumnNames[0] == "quantity" && c.TargetMaxValue == int.MaxValue);
        Assert.Single(checks, static c => c.Kind == DataPreflightCheckKind.AddUniqueConstraint && c.ColumnNames[0] == "sku");
    }

    [Fact]
    public void AnalyzeScripts_TracksCreatedTablesAndPriorBackfillUpdates()
    {
        var dialect = new PostgresMigrationDialect();
        const string sql = """
            CREATE TABLE IF NOT EXISTS "brand_new_items" ("id" uuid PRIMARY KEY);
            ALTER TABLE "brand_new_items" ADD COLUMN "code" varchar(50) NOT NULL;
            UPDATE "existing_items" SET "code" = 'LEGACY' WHERE "code" IS NULL;
            ALTER TABLE "existing_items" ALTER COLUMN "code" SET NOT NULL;
            """;

        var checks = MigrationDataPreflightAnalyzer.AnalyzeScripts([("02_backfill.sql", sql)], dialect);

        var single = Assert.Single(checks);
        Assert.Equal("existing_items", single.TableName);
        Assert.Equal(DataPreflightCheckKind.SetColumnNotNull, single.Kind);
        Assert.True(single.HasPriorDataModificationOnTable);
    }

    [Fact]
    public void AnalyzeScripts_Oracle_DetectsModifyAndExecuteImmediateAndBuildsSafeProbeSql()
    {
        var dialect = new OracleMigrationDialect();
        const string sql = """
            BEGIN
                EXECUTE IMMEDIATE 'ALTER TABLE "CATALOG_ITEMS" ADD ("SKU" VARCHAR2(100 CHAR) NOT NULL)';
            END;
            /
            ALTER TABLE "CATALOG_ITEMS" MODIFY ("LABEL" VARCHAR2(50 BYTE) NOT NULL);
            ALTER TABLE "CATALOG_ITEMS" MODIFY ("PRICE" NUMBER(10, 2));
            CREATE UNIQUE INDEX "UX_CATALOG_SKU" ON "CATALOG_ITEMS" ("SKU");
            """;

        var checks = MigrationDataPreflightAnalyzer.AnalyzeScripts([("03_oracle.sql", sql)], dialect);

        Assert.Equal(5, checks.Count);
        var liveCols = new Dictionary<string, OracleDataPreflightChecker.LiveOracleColumnInfo>(StringComparer.OrdinalIgnoreCase)
        {
            ["LABEL"] = new("LABEL", Nullable: true, "VARCHAR2", CharLength: 200, DataLength: 200, DataPrecision: null, DataScale: null),
            ["PRICE"] = new("PRICE", Nullable: true, "NUMBER", CharLength: null, DataLength: null, DataPrecision: 18, DataScale: 2),
            ["SKU_EXISTING"] = new("SKU_EXISTING", Nullable: true, "VARCHAR2", CharLength: 100, DataLength: 100, DataPrecision: null, DataScale: null)
        };

        var addNotNull = Assert.Single(checks, static c => c.Kind == DataPreflightCheckKind.AddNotNullColumnWithoutDefault);
        Assert.Equal("""SELECT 1 FROM "CATALOG_ITEMS" WHERE ROWNUM = 1""", OracleDataPreflightChecker.BuildProbeSqlIfApplicable(addNotNull, liveCols));

        var setNotNull = Assert.Single(checks, static c => c.Kind == DataPreflightCheckKind.SetColumnNotNull);
        Assert.Equal("""SELECT 1 FROM "CATALOG_ITEMS" WHERE "LABEL" IS NULL AND ROWNUM = 1""", OracleDataPreflightChecker.BuildProbeSqlIfApplicable(setNotNull, liveCols));

        var shrink = Assert.Single(checks, static c => c.Kind == DataPreflightCheckKind.ShrinkColumnLength);
        Assert.True(shrink.TargetLengthIsBytes);
        Assert.Equal("""SELECT 1 FROM "CATALOG_ITEMS" WHERE LENGTHB("LABEL") > 50 AND ROWNUM = 1""", OracleDataPreflightChecker.BuildProbeSqlIfApplicable(shrink, liveCols));

        var narrow = Assert.Single(checks, static c => c.Kind == DataPreflightCheckKind.NarrowNumericType);
        Assert.Equal("""SELECT 1 FROM "CATALOG_ITEMS" WHERE ABS("PRICE") >= 100000000 AND ROWNUM = 1""", OracleDataPreflightChecker.BuildProbeSqlIfApplicable(narrow, liveCols));

        var uniqueCheck = new DataPreflightCheck
        {
            Kind = DataPreflightCheckKind.AddUniqueConstraint,
            ScriptName = "03_oracle.sql",
            StatementNumber = 4,
            Schema = null,
            TableName = "CATALOG_ITEMS",
            ColumnNames = ["SKU_EXISTING"],
            TargetMaxLength = null,
            TargetLengthIsBytes = false,
            TargetMinValue = null,
            TargetMaxValue = null,
            TargetAbsExclusiveLimit = null,
            TargetTypeLabel = string.Empty,
            HasPriorDataModificationOnTable = false
        };
        Assert.Equal(
            """SELECT 1 FROM (SELECT 1 FROM "CATALOG_ITEMS" WHERE "SKU_EXISTING" IS NOT NULL GROUP BY "SKU_EXISTING" HAVING COUNT(*) > 1) WHERE ROWNUM = 1""",
            OracleDataPreflightChecker.BuildProbeSqlIfApplicable(uniqueCheck, liveCols));
    }

    [Fact]
    public void AnalyzeScripts_HandlesMultiClauseAlterTable_AndFoldsUnquotedIdentifiers()
    {
        var pg = new PostgresMigrationDialect();
        const string pgSql = """
            ALTER TABLE CatalogItems ADD COLUMN "a" int NOT NULL, ADD COLUMN "b" int NOT NULL DEFAULT 0;
            ALTER TABLE "catalog_items" ALTER COLUMN "label" TYPE varchar(10), ALTER COLUMN "label" SET NOT NULL;
            """;
        var pgChecks = MigrationDataPreflightAnalyzer.AnalyzeScripts([("04_multi.sql", pgSql)], pg);
        Assert.Equal(3, pgChecks.Count);
        Assert.Contains(pgChecks, static c => c.Kind == DataPreflightCheckKind.AddNotNullColumnWithoutDefault && c.TableName == "catalogitems" && c.ColumnNames[0] == "a");
        Assert.DoesNotContain(pgChecks, static c => c.ColumnNames[0] == "b");
        Assert.Contains(pgChecks, static c => c.Kind == DataPreflightCheckKind.ShrinkColumnLength && c.ColumnNames[0] == "label" && c.TargetMaxLength == 10);
        Assert.Contains(pgChecks, static c => c.Kind == DataPreflightCheckKind.SetColumnNotNull && c.ColumnNames[0] == "label");

        var ora = new OracleMigrationDialect();
        const string oraSql = """
            ALTER TABLE orders MODIFY ("A" VARCHAR2(10) NOT NULL, "B" NUMBER(5));
            """;
        var oraChecks = MigrationDataPreflightAnalyzer.AnalyzeScripts([("05_ora_multi.sql", oraSql)], ora);
        Assert.Equal(3, oraChecks.Count);
        Assert.All(oraChecks, static c => Assert.Equal("ORDERS", c.TableName));
        Assert.Contains(oraChecks, static c => c.Kind == DataPreflightCheckKind.SetColumnNotNull && c.ColumnNames[0] == "A");
        Assert.Contains(oraChecks, static c => c.Kind == DataPreflightCheckKind.ShrinkColumnLength && c.ColumnNames[0] == "A" && c.TargetMaxLength == 10);
        Assert.Contains(oraChecks, static c => c.Kind == DataPreflightCheckKind.NarrowNumericType && c.ColumnNames[0] == "B");
    }
}

[Collection(PostgresIntegrationCollection.Name)]
[Trait("Category", "Integration")]
public sealed class PostgresDataPreflightIntegrationTests(PostgresContainerFixture fixture)
{
    [Fact]
    public async Task MigrateAsync_AndDryRun_BlockAllFiveDataViolationsBeforeTouchingDatabase()
    {
        var ct = TestContext.Current.CancellationToken;
        var connStr = await fixture.CreateIsolatedDatabaseAsync(ct);
        var tempDir = Path.Combine(Path.GetTempPath(), $"sp_preflight_pg_{Guid.NewGuid():N}");
        try
        {
            await using (var conn = new NpgsqlConnection(connStr))
            {
                await conn.OpenAsync(ct);
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE "catalog_items" (
                        "id" integer PRIMARY KEY,
                        "code" varchar(100) NULL,
                        "label" varchar(100) NULL,
                        "big_qty" bigint NULL,
                        "dup_key" varchar(50) NULL
                    );
                    INSERT INTO "catalog_items" ("id", "code", "label", "big_qty", "dup_key") VALUES
                        (1, NULL, 'this-label-is-definitely-longer-than-10-chars', 5000000000, 'DUP'),
                        (2, 'OK', 'short', 42, 'DUP');
                    """;
                await cmd.ExecuteNonQueryAsync(ct);
            }

            var scriptsDir = Path.Combine(tempDir, "DbMigrator", "Scripts", "CatalogRegistry");
            Directory.CreateDirectory(scriptsDir);
            var scriptId = Guid.CreateVersion7();
            var scriptPath = Path.Combine(scriptsDir, $"{scriptId:N}_20261216120000_risky_changes.sql");
            await File.WriteAllTextAsync(scriptPath, """
                ALTER TABLE IF EXISTS "catalog_items" ADD COLUMN IF NOT EXISTS "required_col" varchar(50) NOT NULL;
                ALTER TABLE IF EXISTS "catalog_items" ALTER COLUMN "code" SET NOT NULL;
                ALTER TABLE IF EXISTS "catalog_items" ALTER COLUMN "label" TYPE varchar(10);
                ALTER TABLE IF EXISTS "catalog_items" ALTER COLUMN "big_qty" TYPE integer;
                CREATE UNIQUE INDEX IF NOT EXISTS "ux_catalog_items_dup_key" ON "catalog_items" ("dup_key");
                """, ct);

            var migrator = await CreatePgMigratorAsync(connStr, tempDir, ct);

            var dryEx = await Assert.ThrowsAsync<InvalidOperationException>(
                () => migrator.MigrateAsync(new MigrateOptions { DryRun = true, SkipPermissionCheck = true }, progress: null, cancellationToken: ct));
            Assert.Contains("Data preflight failed (5 issue(s) found", dryEx.Message, StringComparison.Ordinal);
            Assert.Contains("required_col", dryEx.Message, StringComparison.Ordinal);
            Assert.Contains("code", dryEx.Message, StringComparison.Ordinal);
            Assert.Contains("label", dryEx.Message, StringComparison.Ordinal);
            Assert.Contains("big_qty", dryEx.Message, StringComparison.Ordinal);
            Assert.Contains("dup_key", dryEx.Message, StringComparison.Ordinal);

            var liveEx = await Assert.ThrowsAsync<InvalidOperationException>(
                () => migrator.MigrateAsync(new MigrateOptions { DryRun = false, SkipPermissionCheck = true }, progress: null, cancellationToken: ct));
            Assert.Contains("Data preflight failed (5 issue(s) found", liveEx.Message, StringComparison.Ordinal);

            var skipped = await migrator.MigrateAsync(new MigrateOptions { DryRun = true, SkipPermissionCheck = true, SkipDataCheck = true }, progress: null, cancellationToken: ct);
            Assert.Single(skipped);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task MigrateAsync_AllowsWideningAndBackfillUpdateBeforeSetNotNull()
    {
        var ct = TestContext.Current.CancellationToken;
        var connStr = await fixture.CreateIsolatedDatabaseAsync(ct);
        var tempDir = Path.Combine(Path.GetTempPath(), $"sp_preflight_pg_ok_{Guid.NewGuid():N}");
        try
        {
            await using (var conn = new NpgsqlConnection(connStr))
            {
                await conn.OpenAsync(ct);
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE "catalog_items" (
                        "id" integer PRIMARY KEY,
                        "code" varchar(50) NULL,
                        "label" varchar(20) NULL
                    );
                    INSERT INTO "catalog_items" ("id", "code", "label") VALUES (1, NULL, 'hello world');
                    """;
                await cmd.ExecuteNonQueryAsync(ct);
            }

            var scriptsDir = Path.Combine(tempDir, "DbMigrator", "Scripts", "CatalogRegistry");
            Directory.CreateDirectory(scriptsDir);
            var scriptId = Guid.CreateVersion7();
            var scriptPath = Path.Combine(scriptsDir, $"{scriptId:N}_20261216120500_safe_backfill_and_widen.sql");
            await File.WriteAllTextAsync(scriptPath, """
                UPDATE "catalog_items" SET "code" = 'LEGACY-' || "id" WHERE "code" IS NULL;
                ALTER TABLE IF EXISTS "catalog_items" ALTER COLUMN "code" SET NOT NULL;
                ALTER TABLE IF EXISTS "catalog_items" ALTER COLUMN "label" TYPE varchar(100);
                """, ct);

            var migrator = await CreatePgMigratorAsync(connStr, tempDir, ct);

            var messages = new List<string>();
            var progress = new SyncProgress(messages);
            var applied = await migrator.MigrateAsync(new MigrateOptions { DryRun = false, SkipPermissionCheck = true }, progress: progress, cancellationToken: ct);
            Assert.Single(applied);
            Assert.Contains(messages, static m => m.StartsWith("Warning:", StringComparison.Ordinal) && m.Contains("code", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class SyncProgress(List<string> messages) : IProgress<string>
    {
        public void Report(string value) => messages.Add(value);
    }

    private static async Task<DbMigrator> CreatePgMigratorAsync(string connStr, string tempDir, CancellationToken ct)
    {
        var services = new ServiceCollection();
        services.AddDbMigrator(b =>
        {
            b.UsePostgreSql(() => new NpgsqlConnection(connStr));
            b.UseRootPath(tempDir);
        });
        var sp = services.BuildServiceProvider();
        var migrator = (DbMigrator)sp.GetRequiredService<IDbMigrator>();
        await migrator.CreateRunlistManager().SyncAsync(ct: ct);
        return migrator;
    }

    [Fact]
    public void AnalyzeScripts_PreservesStringLiteralsContainingCommentTokens()
    {
        var dialect = new PostgresMigrationDialect();
        const string sql = """
            ALTER TABLE "orders" ADD COLUMN "sep" varchar(10) DEFAULT '--', ADD COLUMN "customer_id" uuid NOT NULL;
            ALTER TABLE "orders" ADD COLUMN "note" varchar(20) DEFAULT '/* keep */', ADD COLUMN "tenant_id" uuid NOT NULL;
            """;

        var checks = MigrationDataPreflightAnalyzer.AnalyzeScripts([("01_comments_in_strings.sql", sql)], dialect);

        Assert.Contains(checks, static c => c.Kind == DataPreflightCheckKind.AddNotNullColumnWithoutDefault && c.ColumnNames[0] == "customer_id");
        Assert.Contains(checks, static c => c.Kind == DataPreflightCheckKind.AddNotNullColumnWithoutDefault && c.ColumnNames[0] == "tenant_id");
    }
}
