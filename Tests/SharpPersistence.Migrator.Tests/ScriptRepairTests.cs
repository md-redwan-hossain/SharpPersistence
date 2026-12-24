using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Cli;
using SharpPersistence.Migrator.Cli.Ui;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Services;
using Shouldly;
using Testcontainers.PostgreSql;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Tests;

public sealed class ScriptRepairTests
{
    [Fact]
    public void ComputeSurvivingStatements_CancelsDroppedObjects_AndKeepsReCreatedLatest()
    {
        var id1 = Guid.CreateVersion7();
        var id2 = Guid.CreateVersion7();
        var id3 = Guid.CreateVersion7();
        var ts = new DateTimeOffset(2026, 11, 30, 14, 25, 18, TimeSpan.Zero);

        var scripts = new List<AppliedScriptInput>
        {
            new(id1, "SalesRegistry", $"{id1:N}_20261130142518_Initial.sql", ts, """
                CREATE TABLE "sales"."orders" ("id" bigint PRIMARY KEY, "customer_id" bigint NOT NULL);
                CREATE INDEX "ix_orders_legacy" ON "sales"."orders" ("customer_id");
                ALTER TABLE "sales"."orders" ADD CONSTRAINT "fk_orders_customer" FOREIGN KEY ("customer_id") REFERENCES "sales"."customers" ("id");
                """),
            new(id2, "SalesRegistry", $"{id2:N}_20261130150000_DropLegacy.sql", ts.AddMinutes(35), """
                DROP INDEX "sales"."ix_orders_legacy";
                ALTER TABLE "sales"."orders" DROP CONSTRAINT "fk_orders_customer";
                """),
            new(id3, "SalesRegistry", $"{id3:N}_20261130160000_ReAddFk.sql", ts.AddHours(2), """
                ALTER TABLE "sales"."orders" ADD CONSTRAINT "fk_orders_customer" FOREIGN KEY ("customer_id") REFERENCES "sales"."customers" ("id") ON DELETE RESTRICT;
                """),
        };

        var surviving = ScriptRepairService.ComputeSurvivingStatements(scripts, SqlDialect.PostgreSql);

        surviving.Count.ShouldBe(2);
        surviving.ShouldContain(e => e.Statement.ObjectType == "Table" && e.Statement.ObjectName == "orders");
        surviving.ShouldNotContain(e => e.Statement.ObjectType == "Index" && e.Statement.ObjectName == "ix_orders_legacy");

        var fk = surviving.Single(e => e.Statement.ObjectType == "Constraint" && e.Statement.ObjectName == "fk_orders_customer");
        fk.ScriptId.ShouldBe(id3);
        fk.Statement.Sql.ShouldContain("ON DELETE RESTRICT");
    }

    [Fact]
    public void ComputeSurvivingStatements_DropTable_RemovesChildColumnsAndConstraints()
    {
        var id1 = Guid.CreateVersion7();
        var id2 = Guid.CreateVersion7();
        var ts = new DateTimeOffset(2026, 11, 30, 14, 25, 18, TimeSpan.Zero);

        var scripts = new List<AppliedScriptInput>
        {
            new(id1, "SalesRegistry", $"{id1:N}_Initial.sql", ts, """
                CREATE TABLE "sales"."temp_items" ("id" bigint PRIMARY KEY);
                ALTER TABLE "sales"."temp_items" ADD COLUMN "note" text;
                ALTER TABLE "sales"."temp_items" ADD CONSTRAINT "ck_temp_items_id" CHECK ("id" > 0);
                """),
            new(id2, "SalesRegistry", $"{id2:N}_DropTemp.sql", ts.AddMinutes(5), """
                DROP TABLE "sales"."temp_items";
                """),
        };

        var surviving = ScriptRepairService.ComputeSurvivingStatements(scripts, SqlDialect.PostgreSql);
        surviving.ShouldBeEmpty();
    }

    [Fact]
    public void ComputeSurvivingStatements_RenamesRemoveOldKeys_AndCascadeTableRenameToChildren()
    {
        var id1 = Guid.CreateVersion7();
        var id2 = Guid.CreateVersion7();
        var ts = new DateTimeOffset(2026, 11, 30, 14, 25, 18, TimeSpan.Zero);

        var scripts = new List<AppliedScriptInput>
        {
            new(id1, "SalesRegistry", $"{id1:N}_Initial.sql", ts, """
                CREATE TABLE "sales"."orders_v1" ("id" bigint PRIMARY KEY);
                ALTER TABLE "sales"."orders_v1" ADD COLUMN "user_id" bigint;
                ALTER TABLE "sales"."orders_v1" ADD CONSTRAINT "fk_old" FOREIGN KEY ("user_id") REFERENCES "sales"."users" ("id");
                CREATE INDEX "ix_orders_old" ON "sales"."orders_v1" ("user_id");
                CREATE TABLE "sales"."invoices" ("id" bigint PRIMARY KEY);
                ALTER TABLE "sales"."invoices" ADD COLUMN "old_col" text;
                ALTER TABLE "sales"."invoices" ADD CONSTRAINT "ck_old" CHECK ("id" > 0);
                """),
            new(id2, "SalesRegistry", $"{id2:N}_Renames.sql", ts.AddMinutes(10), """
                ALTER TABLE "sales"."orders_v1" RENAME TO "orders";
                ALTER INDEX "sales"."ix_orders_old" RENAME TO "ix_orders_new";
                ALTER TABLE "sales"."invoices" RENAME COLUMN "old_col" TO "new_col";
                ALTER TABLE "sales"."invoices" RENAME CONSTRAINT "ck_old" TO "ck_new";
                """),
        };

        var surviving = ScriptRepairService.ComputeSurvivingStatements(scripts, SqlDialect.PostgreSql);

        surviving.Count.ShouldBe(7);
        surviving.ShouldContain(s => s.Statement.ObjectType == "Table" && s.Statement.ObjectName == "orders");
        surviving.ShouldContain(s => s.Statement.ObjectType == "Column" && s.Statement.TableName == "orders" && s.Statement.ObjectName == "user_id");
        surviving.ShouldContain(s => s.Statement.ObjectType == "Constraint" && s.Statement.TableName == "orders" && s.Statement.ObjectName == "fk_old");
        surviving.ShouldContain(s => s.Statement.ObjectType == "Index" && s.Statement.TableName == "orders" && s.Statement.ObjectName == "ix_orders_new");
        surviving.ShouldContain(s => s.Statement.ObjectType == "Table" && s.Statement.ObjectName == "invoices");
        surviving.ShouldContain(s => s.Statement.ObjectType == "Column" && s.Statement.TableName == "invoices" && s.Statement.ObjectName == "new_col");
        surviving.ShouldContain(s => s.Statement.ObjectType == "Constraint" && s.Statement.TableName == "invoices" && s.Statement.ObjectName == "ck_new");
        surviving.ShouldNotContain(s =>
            s.Statement.ObjectName == "orders_v1" ||
            s.Statement.ObjectName == "ix_orders_old" ||
            s.Statement.ObjectName == "old_col" ||
            s.Statement.ObjectName == "ck_old");
    }

    [Fact]
    public void FormatRepairSql_UsesHyphenFreeUuid_TwoLineComment_NoBanner()
    {
        var id = Guid.Parse("019a01b8-3a27-7f1d-9c4e-5b2a1f8d3c01");
        var ts = new DateTimeOffset(2026, 11, 30, 14, 25, 18, TimeSpan.Zero);
        var stmt = new UiDdlStatementDto(
            0, "CREATE", "Index", "sales", null, "ix_orders_note", "sales.ix_orders_note",
            "CREATE INDEX IF NOT EXISTS \"ix_orders_note\" ON \"sales\".\"orders\" (\"note\");");

        var entry = new MissingDdlEntry(
            id,
            "SalesRegistry",
            $"{id:N}_20261130142518_add_orders_table.sql",
            "add_orders_table",
            ts,
            stmt,
            ScriptRepairService.EnsureIdempotentSql(stmt, SqlDialect.PostgreSql));

        var sql = ScriptRepairService.FormatRepairSql([entry]);
        var lines = sql.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

        lines[0].ShouldBe("-- 019a01b83a277f1d9c4e5b2a1f8d3c01");
        lines[1].ShouldBe("-- SalesRegistry [add_orders_table] [2026-11-30 14:25:18 UTC]");
        lines[2].ShouldStartWith("CREATE INDEX IF NOT EXISTS");
    }

    [Fact]
    public void BuildRepairFileName_FormatsWithAndWithoutName_AndDeterministicHash8()
    {
        var utc = new DateTimeOffset(2026, 12, 1, 18, 58, 3, TimeSpan.Zero);
        var sql = "-- sample\nCREATE INDEX IF NOT EXISTS ix_a ON sales.orders (id);\n";
        var expectedHash = MigrationScriptStore.ComputeSha256(sql)[..8];

        ScriptRepairService.BuildRepairFileName(null, sql, utc)
            .ShouldBe($"20261201185803_{expectedHash}.sql");

        ScriptRepairService.BuildRepairFileName("Restore Orders FK!", sql, utc)
            .ShouldBe($"20261201185803_Restore_Orders_FK_{expectedHash}.sql");
    }

    [Fact]
    public void EnsureIdempotentSql_WrapsRawStatements_ForPostgresAndOracle()
    {
        var pgFk = new UiDdlStatementDto(
            0, "ADD", "Constraint", "sales", "orders", "fk_orders_customer", "fk_orders_customer",
            "ALTER TABLE \"sales\".\"orders\" ADD CONSTRAINT \"fk_orders_customer\" FOREIGN KEY (\"customer_id\") REFERENCES \"sales\".\"customers\" (\"id\");");

        var pgWrapped = ScriptRepairService.EnsureIdempotentSql(pgFk, SqlDialect.PostgreSql);
        pgWrapped.ShouldStartWith("DO $$");
        pgWrapped.ShouldContain("pg_constraint");
        pgWrapped.ShouldContain("fk_orders_customer");

        var pgConcurrent = new UiDdlStatementDto(
            0, "CREATE", "Index", "sales", null, "ix_orders_note", "sales.ix_orders_note",
            "CREATE INDEX CONCURRENTLY \"ix_orders_note\" ON \"sales\".\"orders\" (\"note\");");

        var pgConcurrentWrapped = ScriptRepairService.EnsureIdempotentSql(pgConcurrent, SqlDialect.PostgreSql);
        pgConcurrentWrapped.ShouldContain("CREATE INDEX CONCURRENTLY IF NOT EXISTS");
        pgConcurrentWrapped.ShouldNotContain("DO $$");

        var oraFk = new UiDdlStatementDto(
            0, "ADD", "Constraint", "SALES", "ORDERS", "FK_ORDERS_CUSTOMER", "FK_ORDERS_CUSTOMER",
            "ALTER TABLE \"SALES\".\"ORDERS\" ADD CONSTRAINT \"FK_ORDERS_CUSTOMER\" FOREIGN KEY (\"CUSTOMER_ID\") REFERENCES \"SALES\".\"CUSTOMERS\" (\"ID\");");

        var oraWrapped = ScriptRepairService.EnsureIdempotentSql(oraFk, SqlDialect.Oracle);
        oraWrapped.ShouldStartWith("DECLARE");
        oraWrapped.ShouldContain("ALL_CONSTRAINTS");
        oraWrapped.ShouldContain("EXECUTE IMMEDIATE");
        oraWrapped.TrimEnd().ShouldEndWith("/");
    }

    [Fact]
    public void EnsureIdempotentSql_PreservesMixedCaseIdentifiers_FiltersConstraintByTable_AndIgnoresConcurrentlyInComment()
    {
        var pgPascalTable = new UiDdlStatementDto(
            0, "CREATE", "Table", "Sales", "Orders", "Orders", "Sales.Orders",
            "CREATE TABLE \"Sales\".\"Orders\" (\"Id\" bigint PRIMARY KEY);");

        var pgTableWrapped = ScriptRepairService.EnsureIdempotentSql(pgPascalTable, SqlDialect.PostgreSql);
        pgTableWrapped.ShouldContain("table_schema IN ('Sales', 'sales')");
        pgTableWrapped.ShouldContain("table_name IN ('Orders', 'orders')");

        var pgFk = new UiDdlStatementDto(
            0, "ADD", "Constraint", "Sales", "Orders", "FK_Orders_Customer", "FK_Orders_Customer",
            "ALTER TABLE \"Sales\".\"Orders\" ADD CONSTRAINT \"FK_Orders_Customer\" FOREIGN KEY (\"CustomerId\") REFERENCES \"Sales\".\"Customers\" (\"Id\");");

        var pgFkWrapped = ScriptRepairService.EnsureIdempotentSql(pgFk, SqlDialect.PostgreSql);
        pgFkWrapped.ShouldContain("cl.relname IN ('Orders', 'orders')");
        pgFkWrapped.ShouldContain("c.conname IN ('FK_Orders_Customer', 'fk_orders_customer')");

        var pgCommentConcurrently = new UiDdlStatementDto(
            0, "CREATE", "Index", "sales", "orders", "ix_orders_note", "ix_orders_note",
            "-- run CONCURRENTLY later\nCREATE INDEX \"ix_orders_note\" ON \"sales\".\"orders\" (\"note\");");

        var pgCommentWrapped = ScriptRepairService.EnsureIdempotentSql(pgCommentConcurrently, SqlDialect.PostgreSql);
        pgCommentWrapped.ShouldStartWith("DO $$");
        pgCommentWrapped.ShouldContain("pg_indexes WHERE schemaname = 'sales' AND indexname = 'ix_orders_note'");
        pgCommentWrapped.ShouldNotContain("CONCURRENTLY IF NOT EXISTS");

        var oraLowerTable = new UiDdlStatementDto(
            0, "CREATE", "Table", "sales", "orders", "orders", "sales.orders",
            "CREATE TABLE \"sales\".\"orders\" (\"id\" NUMBER(19) PRIMARY KEY);");

        var oraWrapped = ScriptRepairService.EnsureIdempotentSql(oraLowerTable, SqlDialect.Oracle);
        oraWrapped.ShouldContain("OWNER IN ('sales', 'SALES') AND TABLE_NAME IN ('orders', 'ORDERS')");

        var pgAlreadyDoBlock = new UiDdlStatementDto(
            0, "ADD", "Constraint", "sales", "orders", "fk_orders_cust", "fk_orders_cust",
            "DO $$\nBEGIN\n    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'fk_orders_cust') THEN\n        ALTER TABLE \"sales\".\"orders\" ADD CONSTRAINT \"fk_orders_cust\" FOREIGN KEY (\"cust_id\") REFERENCES \"sales\".\"customers\" (\"id\");\n    END IF;\nEND $$;");

        var pgAlreadyWrapped = ScriptRepairService.EnsureIdempotentSql(pgAlreadyDoBlock, SqlDialect.PostgreSql);
        pgAlreadyWrapped.ShouldBe(pgAlreadyDoBlock.Sql);
    }

    [Fact]
    public async Task MigrationScriptStore_ExcludesRepairsDirectory_FromDiscoveryAndRunlistSync()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sp_repair_excl_{Guid.NewGuid():N}");
        try
        {
            var scriptsDir = Path.Combine(tempDir, DbMigratorConsts.ScriptsDirectory);
            var regDir = Path.Combine(scriptsDir, "SalesRegistry");
            var repairsDir = Path.Combine(scriptsDir, DbMigratorConsts.RepairsDirectoryName);
            Directory.CreateDirectory(regDir);
            Directory.CreateDirectory(repairsDir);

            var scriptId = Guid.CreateVersion7();
            await File.WriteAllTextAsync(
                Path.Combine(regDir, $"{scriptId:N}_20261130142518_Initial.sql"),
                "CREATE TABLE IF NOT EXISTS \"sales\".\"orders\" (\"id\" bigint PRIMARY KEY);",
                TestContext.Current.CancellationToken);

            await File.WriteAllTextAsync(
                Path.Combine(repairsDir, "20261201185803_RestoreFk_a1b2c3d4.sql"),
                "CREATE INDEX IF NOT EXISTS \"ix_orders_id\" ON \"sales\".\"orders\" (\"id\");",
                TestContext.Current.CancellationToken);

            var options = new DbMigratorOptions();
            options.OverrideRootPath(tempDir);
            var store = new MigrationScriptStore(options);
            var runlist = new MigrationRunlistManager(options, store);

            var sync = await runlist.SyncAsync(prune: false, dryRun: false, TestContext.Current.CancellationToken);
            sync.AddedCount.ShouldBe(1);

            var discovered = store.DiscoverScripts();
            discovered.Count.ShouldBe(1);
            discovered[0].ScriptId.ShouldBe(scriptId);
            discovered[0].RegistryName.ShouldBe("SalesRegistry");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ScanLiveAsync_DetectsDroppedConstraintAndIndex_AndGeneratedSqlIsIdempotent()
    {
        await using var pg = new PostgreSqlBuilder("postgres:17-alpine")
            .WithDatabase("repair_test_db")
            .WithUsername("repair_test_user")
            .WithPassword("repair_test_pass")
            .Build();
        await pg.StartAsync(TestContext.Current.CancellationToken);

        var tempDir = Path.Combine(Path.GetTempPath(), $"sp_repair_pg_{Guid.NewGuid():N}");
        try
        {
            var scriptsDir = Path.Combine(tempDir, DbMigratorConsts.ScriptsDirectory);
            var regDir = Path.Combine(scriptsDir, "SalesRegistry");
            Directory.CreateDirectory(regDir);

            var scriptId = Guid.CreateVersion7();
            var scriptSql = """
                CREATE SCHEMA IF NOT EXISTS "sales";
                CREATE TABLE "sales"."customers" ("id" bigint PRIMARY KEY);
                CREATE TABLE "sales"."orders" ("id" bigint PRIMARY KEY, "customer_id" bigint NOT NULL, "note" text);
                ALTER TABLE "sales"."orders" ADD CONSTRAINT "fk_orders_customer" FOREIGN KEY ("customer_id") REFERENCES "sales"."customers" ("id");
                CREATE INDEX "ix_orders_note" ON "sales"."orders" ("note");
                """;
            await File.WriteAllTextAsync(
                Path.Combine(regDir, $"{scriptId:N}_20261130142518_Initial.sql"),
                scriptSql,
                TestContext.Current.CancellationToken);

            var cs = pg.GetConnectionString();
            var services = new ServiceCollection();
            services.AddDbMigrator(opt =>
            {
                opt.UsePostgreSql(() => new NpgsqlConnection(cs));
                opt.UseRootPath(tempDir);
            });
            await using var sp = services.BuildServiceProvider();
            var migrator = (DbMigrator)sp.GetRequiredService<IDbMigrator>();

            var store = new MigrationScriptStore(migrator.Options);
            var runlist = new MigrationRunlistManager(migrator.Options, store);
            await runlist.SyncAsync(prune: false, dryRun: false, TestContext.Current.CancellationToken);

            await migrator.MigrateAsync(new MigrateOptions { SkipPermissionCheck = true }, cancellationToken: TestContext.Current.CancellationToken);

            // Manually drop FK and index on the live DB
            await using (var conn = new NpgsqlConnection(cs))
            {
                await conn.OpenAsync(TestContext.Current.CancellationToken);
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    ALTER TABLE "sales"."orders" DROP CONSTRAINT "fk_orders_customer";
                    DROP INDEX "sales"."ix_orders_note";
                    """;
                await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }

            // Scan live DB for missing objects
            var scan = await ScriptRepairService.ScanLiveAsync(
                migrator,
                registryFilter: null,
                TestContext.Current.CancellationToken);

            scan.Connected.ShouldBeTrue();
            scan.Error.ShouldBeNull();
            scan.MissingEntries.Count.ShouldBe(2);
            scan.MissingEntries.ShouldContain(e => e.Statement.ObjectType == "Index" && e.Statement.ObjectName == "ix_orders_note");
            scan.MissingEntries.ShouldContain(e => e.Statement.ObjectType == "Constraint" && e.Statement.ObjectName == "fk_orders_customer");
            scan.RepairSql.ShouldContain($"-- {scriptId:N}");
            scan.RepairSql.ShouldContain("-- SalesRegistry [Initial] [2026-11-30 14:25:18 UTC]");

            // Execute the generated repair SQL TWICE to prove both repair and idempotency
            await using (var conn = new NpgsqlConnection(cs))
            {
                await conn.OpenAsync(TestContext.Current.CancellationToken);
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = scan.RepairSql;
                    await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
                }
            }

            // Re-scan: everything should now be in sync
            var afterScan = await ScriptRepairService.ScanLiveAsync(
                migrator,
                registryFilter: null,
                TestContext.Current.CancellationToken);

            afterScan.Connected.ShouldBeTrue();
            afterScan.MissingEntries.ShouldBeEmpty();

            // VerifySingleTableAsync: missing table vs existing synced table
            await using (var conn = new NpgsqlConnection(cs))
            {
                await conn.OpenAsync(TestContext.Current.CancellationToken);
                var verifier = new SchemaDriftVerifier(migrator.Options);

                var missingTable = new SharpPersistence.Migrator.Models.TableSchema
                {
                    EntityName = "MissingEntity",
                    Schema = "sales",
                    TableName = "does_not_exist",
                };
                var (missingExists, missingItems) = await verifier.VerifySingleTableAsync(
                    conn, "SalesRegistry", missingTable, TestContext.Current.CancellationToken);
                missingExists.ShouldBeFalse();
                missingItems.ShouldContain(i => i.Kind == "MissingTable");

                var customersTable = new SharpPersistence.Migrator.Models.TableSchema
                {
                    EntityName = "Customer",
                    Schema = "sales",
                    TableName = "customers",
                    Columns =
                    [
                        new SharpPersistence.Migrator.Models.ColumnSchema
                        {
                            PropertyName = "Id",
                            ColumnName = "id",
                            SqlType = "bigint",
                            IsNullable = false,
                        },
                    ],
                    PrimaryKey = new SharpPersistence.Migrator.Models.PrimaryKeySchema
                    {
                        Name = "customers_pkey",
                        ColumnNames = ["id"],
                    },
                };
                var (exists, items) = await verifier.VerifySingleTableAsync(
                    conn, "SalesRegistry", customersTable, TestContext.Current.CancellationToken);
                exists.ShouldBeTrue();
                items.ShouldBeEmpty();
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void ComputeSurvivingStatements_DropTableAlsoRemovesItsIndexes()
    {
        var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var scripts = new List<AppliedScriptInput>
        {
            new(
                Guid.NewGuid(),
                "SalesRegistry",
                "01_Init.sql",
                t0,
                """
                CREATE TABLE "sales"."legacy_orders" ("id" bigint NOT NULL, "code" text NOT NULL);
                CREATE INDEX "ix_legacy_orders_code" ON "sales"."legacy_orders" ("code");
                """),
            new(
                Guid.NewGuid(),
                "SalesRegistry",
                "02_DropLegacy.sql",
                t0.AddMinutes(5),
                """
                DROP TABLE IF EXISTS "sales"."legacy_orders";
                """)
        };

        var surviving = ScriptRepairService.ComputeSurvivingStatements(scripts, SqlDialect.PostgreSql);
        surviving.ShouldBeEmpty();
    }

    [Fact]
    public void ComputeSurvivingStatements_TableRename_RewritesChildDdlWithoutCorruptingSchemaOrLiterals()
    {
        var t0 = DateTime.UtcNow;
        var scripts = new List<AppliedScriptInput>
        {
            new(
                Guid.NewGuid(),
                "SalesRegistry",
                "01_Init.sql",
                t0,
                """
                CREATE TABLE "orders"."orders" ("orders" text DEFAULT 'orders', "code" text NOT NULL);
                CREATE INDEX "ix_orders_code" ON "orders"."orders" ("code");
                """),
            new(
                Guid.NewGuid(),
                "SalesRegistry",
                "02_Rename.sql",
                t0.AddMinutes(5),
                """
                ALTER TABLE "orders"."orders" RENAME TO "orders$v2";
                """)
        };

        var surviving = ScriptRepairService.ComputeSurvivingStatements(scripts, SqlDialect.PostgreSql);
        var tableStmt = surviving.Single(s => s.Statement.ObjectType == "Table").Statement;
        var idxStmt = surviving.Single(s => s.Statement.ObjectType == "Index").Statement;

        tableStmt.Sql.ShouldContain("""CREATE TABLE "orders"."orders$v2" ("orders" text DEFAULT 'orders'""");
        idxStmt.TableName.ShouldBe("orders$v2");
        idxStmt.Sql.ShouldContain("""ON "orders"."orders$v2" ("code")""");
    }

    [Fact]
    public void ComputeSurvivingStatements_ColumnRename_RewritesSurvivingIndexColumnReference()
    {
        var t0 = DateTime.UtcNow;
        var scripts = new List<AppliedScriptInput>
        {
            new(
                Guid.NewGuid(),
                "SalesRegistry",
                "01_Init.sql",
                t0,
                """
                CREATE TABLE "sales"."orders" ("id" bigint NOT NULL, "code" text NOT NULL);
                CREATE INDEX "ix_orders_code" ON "sales"."orders" ("code");
                """),
            new(
                Guid.NewGuid(),
                "SalesRegistry",
                "02_RenameCol.sql",
                t0.AddMinutes(5),
                """
                ALTER TABLE "sales"."orders" RENAME COLUMN "code" TO "order_code";
                """)
        };

        var surviving = ScriptRepairService.ComputeSurvivingStatements(scripts, SqlDialect.PostgreSql);
        var idxStmt = surviving.Single(s => s.Statement.ObjectType == "Index").Statement;
        idxStmt.Sql.ShouldContain("""("order_code")""");
    }

    [Fact]
    public void ComputeSurvivingStatements_ColumnRename_DoesNotRewriteReferencedTableColumnInForeignKey()
    {
        var t0 = DateTime.UtcNow;
        var scripts = new List<AppliedScriptInput>
        {
            new(
                Guid.NewGuid(),
                "SalesRegistry",
                "01_Init.sql",
                t0,
                """
                CREATE TABLE "sales"."orders" ("id" bigint NOT NULL, "customer_id" bigint NOT NULL);
                ALTER TABLE "sales"."orders" ADD CONSTRAINT "fk_orders_customer" FOREIGN KEY ("id") REFERENCES "sales"."customers" ("id");
                """),
            new(
                Guid.NewGuid(),
                "SalesRegistry",
                "02_RenameCol.sql",
                t0.AddMinutes(5),
                """
                ALTER TABLE "sales"."orders" RENAME COLUMN "id" TO "order_id";
                """)
        };

        var surviving = ScriptRepairService.ComputeSurvivingStatements(scripts, SqlDialect.PostgreSql);
        var fkStmt = surviving.Single(s => s.Statement.ObjectType == "Constraint").Statement;
        fkStmt.Sql.ShouldContain("""FOREIGN KEY ("order_id") REFERENCES "sales"."customers" ("id")""");
    }

    [Fact]
    public void ComputeSurvivingStatements_OracleColumnRename_RewritesParenthesizedAddColumnNotTableName()
    {
        var t0 = DateTime.UtcNow;
        var scripts = new List<AppliedScriptInput>
        {
            new(
                Guid.NewGuid(),
                "SalesRegistry",
                "01_Init.sql",
                t0,
                """
                CREATE TABLE "sales"."orders" ("id" NUMBER NOT NULL);
                ALTER TABLE "sales"."orders" ADD ("orders" NUMBER);
                """),
            new(
                Guid.NewGuid(),
                "SalesRegistry",
                "02_RenameCol.sql",
                t0.AddMinutes(5),
                """
                ALTER TABLE "sales"."orders" RENAME COLUMN "orders" TO "order_num";
                """)
        };

        var surviving = ScriptRepairService.ComputeSurvivingStatements(scripts, SqlDialect.Oracle);
        var colStmt = surviving.Single(s => s.Statement.ObjectType == "Column").Statement;
        colStmt.ObjectName.ShouldBe("order_num");
        colStmt.Sql.ShouldContain("""ALTER TABLE "sales"."orders" ADD ("order_num" NUMBER)""");
    }
}
