using Microsoft.EntityFrameworkCore.Migrations;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Enums;
using EfCoreMigrationTranslator = SharpPersistence.Migrator.Cli.Translators.EfCoreMigrationTranslator;

namespace SharpPersistence.Migrator.Tests;

[Migration("20260101000000_SampleInitial")]
public sealed class SampleEfCoreMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "users",
            schema: "public",
            columns: table => new
            {
                id = table.Column<Guid>(nullable: false),
                email = table.Column<string>(maxLength: 256, nullable: false),
                role = table.Column<string>(maxLength: 32, nullable: false),
                is_active = table.Column<bool>(nullable: false, defaultValue: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_users", x => x.id);
                table.CheckConstraint("ck_users_role", "role IN ('admin', 'user')");
            });

        migrationBuilder.InsertData(
            schema: "public",
            table: "users",
            columns: ["id", "email", "role", "is_active"],
            values: new object[] { Guid.Parse("11111111-1111-1111-1111-111111111111"), "admin@example.com", "admin", true });

        migrationBuilder.Sql("CREATE INDEX IF NOT EXISTS ix_custom ON public.users (email)");
    }
}

public sealed class EfCoreMigrationTranslatorTests
{
    [Fact]
    public void TranslateFromDirectory_Postgres_GeneratesFormattedMultiLineInsertAndDdl()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sm_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(
                Path.Combine(tempDir, "20260101000000_SampleInitial.cs"),
                """[Migration("20260101000000_SampleInitial")]""");

            var results = EfCoreMigrationTranslator.TranslateFromDirectory(
                tempDir,
                SqlDialect.PostgreSql,
                searchAssemblies: [typeof(SampleEfCoreMigration).Assembly]);

            var item = Assert.Single(results);
            Assert.Equal("20260101000000_SampleInitial", item.MigrationId);
            Assert.Contains("BEGIN;", item.SqlScript);
            Assert.Contains("CREATE TABLE IF NOT EXISTS \"public\".\"users\"", item.SqlScript);
            Assert.Contains("ck_users_role", item.SqlScript);
            Assert.Contains("""INSERT INTO "public"."users" (""", item.SqlScript);
            Assert.Contains("VALUES (", item.SqlScript);
            Assert.Contains("CREATE INDEX IF NOT EXISTS ix_custom ON public.users (email);", item.SqlScript);
            Assert.Contains("COMMIT;", item.SqlScript);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void TranslateFromDirectory_Oracle19_EmitsCatalogGuardedDdlWithoutBeginCommit()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sm_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(
                Path.Combine(tempDir, "20260101000000_SampleInitial.cs"),
                """[Migration("20260101000000_SampleInitial")]""");

            var results = EfCoreMigrationTranslator.TranslateFromDirectory(
                tempDir,
                SqlDialect.Oracle,
                OracleDbCompatibility.Oracle19,
                searchAssemblies: [typeof(SampleEfCoreMigration).Assembly]);

            var item = Assert.Single(results);
            Assert.DoesNotContain("BEGIN;\n", item.SqlScript);
            Assert.Contains("ALL_TABLES WHERE OWNER = 'public' AND TABLE_NAME = 'users'", item.SqlScript);
            Assert.Contains("ALL_CONSTRAINTS WHERE OWNER = 'public' AND TABLE_NAME = 'users' AND CONSTRAINT_NAME = 'ck_users_role'", item.SqlScript);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void TranslateFromDirectory_TranslatesStandaloneAddAndDropUniqueConstraint()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sm_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(
                Path.Combine(tempDir, "20260102000000_UniqueConstraintChange.cs"),
                """[Migration("20260102000000_UniqueConstraintChange")]""");

            var pgResults = EfCoreMigrationTranslator.TranslateFromDirectory(
                tempDir,
                SqlDialect.PostgreSql,
                searchAssemblies: [typeof(SampleUniqueConstraintMigration).Assembly]);

            var pgItem = Assert.Single(pgResults);
            Assert.DoesNotContain("Unsupported EF Core operation skipped", pgItem.SqlScript);
            Assert.Contains("CREATE UNIQUE INDEX", pgItem.SqlScript);
            Assert.Contains("ak_users_email", pgItem.SqlScript);
            Assert.Contains("DROP INDEX IF EXISTS", pgItem.SqlScript);
            Assert.Contains("ak_users_legacy", pgItem.SqlScript);

            var oracleResults = EfCoreMigrationTranslator.TranslateFromDirectory(
                tempDir,
                SqlDialect.Oracle,
                OracleDbCompatibility.Oracle19,
                searchAssemblies: [typeof(SampleUniqueConstraintMigration).Assembly]);

            var oracleItem = Assert.Single(oracleResults);
            Assert.DoesNotContain("Unsupported EF Core operation skipped", oracleItem.SqlScript);
            Assert.Contains("ak_users_email", oracleItem.SqlScript);
            Assert.Contains("ak_users_legacy", oracleItem.SqlScript);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void TranslateFromDirectory_UpdateAndDeleteData_FormatsLiteralsAndHandlesDbNullKeys()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sm_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(
                Path.Combine(tempDir, "20260103000000_DmlAndLiterals.cs"),
                """[Migration("20260103000000_DmlAndLiterals")]""");

            var pg = Assert.Single(EfCoreMigrationTranslator.TranslateFromDirectory(
                tempDir,
                SqlDialect.PostgreSql,
                searchAssemblies: [typeof(SampleDmlAndLiteralsMigration).Assembly]));

            Assert.Contains("UPDATE \"public\".\"items\"", pg.SqlScript);
            Assert.Contains("\"tenant_id\" IS NULL", pg.SqlScript);
            Assert.DoesNotContain("\"tenant_id\" = NULL", pg.SqlScript);
            Assert.Contains("'O''Brien'", pg.SqlScript);
            Assert.Contains("'\\xdeadbeef'", pg.SqlScript);
            Assert.Contains("true", pg.SqlScript);
            Assert.Contains("DELETE FROM \"public\".\"items\"", pg.SqlScript);

            var oracle = Assert.Single(EfCoreMigrationTranslator.TranslateFromDirectory(
                tempDir,
                SqlDialect.Oracle,
                OracleDbCompatibility.Oracle19,
                searchAssemblies: [typeof(SampleDmlAndLiteralsMigration).Assembly]));

            Assert.Contains("\"tenant_id\" IS NULL", oracle.SqlScript);
            Assert.DoesNotContain("\"tenant_id\" = NULL", oracle.SqlScript);
            Assert.Contains("HEXTORAW('DEADBEEF')", oracle.SqlScript);
            Assert.Contains("DATE '2026-05-01'", oracle.SqlScript);
            Assert.Contains("TIMESTAMP '2026-05-01 10:20:30.000000 +00:00'", oracle.SqlScript);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void TranslateFromDirectory_AlterRenameAndSequences_TranslatesForPostgresAndOracle()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sm_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(
                Path.Combine(tempDir, "20260104000000_AlterRenameSeq.cs"),
                """[Migration("20260104000000_AlterRenameSeq")]""");

            var pg = Assert.Single(EfCoreMigrationTranslator.TranslateFromDirectory(
                tempDir,
                SqlDialect.PostgreSql,
                searchAssemblies: [typeof(SampleAlterRenameSequenceMigration).Assembly]));

            Assert.DoesNotContain("Unsupported EF Core operation skipped", pg.SqlScript);
            Assert.Contains("RENAME TO", pg.SqlScript);
            Assert.Contains("RENAME COLUMN", pg.SqlScript);
            Assert.Contains("ALTER TABLE \"public\".\"orders\"", pg.SqlScript);
            Assert.Contains("CREATE SEQUENCE", pg.SqlScript);
            Assert.Contains("ALTER SEQUENCE", pg.SqlScript);
            Assert.Contains("DROP SEQUENCE", pg.SqlScript);

            var oracle = Assert.Single(EfCoreMigrationTranslator.TranslateFromDirectory(
                tempDir,
                SqlDialect.Oracle,
                OracleDbCompatibility.Oracle19,
                searchAssemblies: [typeof(SampleAlterRenameSequenceMigration).Assembly]));

            Assert.DoesNotContain("Unsupported EF Core operation skipped", oracle.SqlScript);
            Assert.Contains("CREATE SEQUENCE", oracle.SqlScript);
            Assert.Contains("ALTER SEQUENCE", oracle.SqlScript);
            Assert.Contains("DROP SEQUENCE", oracle.SqlScript);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void TranslateFromDirectory_SqlOperationRenameConstraint_EmitsIdempotentGuardsOnPostgresAndOracle()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sm_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(
                Path.Combine(tempDir, "20260105000000_RenameConstraintSql.cs"),
                """[Migration("20260105000000_RenameConstraintSql")]""");

            var pg = Assert.Single(EfCoreMigrationTranslator.TranslateFromDirectory(
                tempDir,
                SqlDialect.PostgreSql,
                searchAssemblies: [typeof(SampleRenameConstraintSqlMigration).Assembly]));

            Assert.Contains("pg_catalog.pg_constraint", pg.SqlScript);
            Assert.Contains("t.relname = 'shipments' AND c.conname = 'PK_legacy_shipments'", pg.SqlScript);
            Assert.Contains("t.relname = 'shipments' AND c.conname = 'PK_shipments'", pg.SqlScript);
            Assert.Contains("""ALTER TABLE "shipments" RENAME CONSTRAINT "PK_legacy_shipments" TO "PK_shipments";""", pg.SqlScript);
            Assert.Contains("t.relname = 'shipments' AND c.conname = 'ck_legacy_status'", pg.SqlScript);
            Assert.Contains("t.relname = 'shipments' AND c.conname = 'ck_shipments_status'", pg.SqlScript);
            Assert.Contains("""ALTER TABLE "public"."shipments" RENAME CONSTRAINT "ck_legacy_status" TO "ck_shipments_status";""", pg.SqlScript);
            Assert.Contains("/* already-wrapped */", pg.SqlScript);

            var oracle = Assert.Single(EfCoreMigrationTranslator.TranslateFromDirectory(
                tempDir,
                SqlDialect.Oracle,
                OracleDbCompatibility.Oracle19,
                searchAssemblies: [typeof(SampleRenameConstraintSqlMigration).Assembly]));

            Assert.Contains("ALTER TABLE \"SHIPMENTS\" RENAME CONSTRAINT \"PK_legacy_shipments\" TO \"PK_shipments\"", oracle.SqlScript);
            Assert.Contains("ALTER TABLE \"PUBLIC\".\"SHIPMENTS\" RENAME CONSTRAINT \"CK_LEGACY_STATUS\" TO \"CK_SHIPMENTS_STATUS\"", oracle.SqlScript);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}

[Migration("20260103000000_DmlAndLiterals")]
public sealed class SampleDmlAndLiteralsMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.UpdateData(
            schema: "public",
            table: "items",
            keyColumns: ["id", "tenant_id"],
            keyValues: new object[] { 1, DBNull.Value },
            columns: ["name", "payload", "is_active", "created_date", "updated_at"],
            values: new object[]
            {
                "O'Brien",
                new byte[] { 0xDE, 0xAD, 0xBE, 0xEF },
                true,
                new DateOnly(2026, 5, 1),
                new DateTimeOffset(2026, 5, 1, 10, 20, 30, TimeSpan.Zero)
            });

        migrationBuilder.DeleteData(
            schema: "public",
            table: "items",
            keyColumns: ["id", "tenant_id"],
            keyValues: new object[] { 2, DBNull.Value });
    }
}

[Migration("20260104000000_AlterRenameSeq")]
public sealed class SampleAlterRenameSequenceMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.RenameTable(
            name: "old_orders",
            schema: "public",
            newName: "orders",
            newSchema: "public");

        migrationBuilder.RenameColumn(
            name: "amt",
            schema: "public",
            table: "orders",
            newName: "amount");

        migrationBuilder.AlterColumn<decimal>(
            name: "amount",
            schema: "public",
            table: "orders",
            type: "numeric(18,2)",
            nullable: false,
            oldClrType: typeof(decimal),
            oldType: "numeric(10,2)",
            oldNullable: true);

        migrationBuilder.CreateSequence(
            name: "seq_orders",
            schema: "public",
            startValue: 100L,
            incrementBy: 5);

        migrationBuilder.AlterSequence(
            name: "seq_orders",
            schema: "public",
            incrementBy: 10);

        migrationBuilder.DropSequence(
            name: "seq_legacy",
            schema: "public");
    }
}

[Migration("20260102000000_UniqueConstraintChange")]
public sealed class SampleUniqueConstraintMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddUniqueConstraint(
            name: "ak_users_email",
            schema: "public",
            table: "users",
            column: "email");

        migrationBuilder.DropUniqueConstraint(
            name: "ak_users_legacy",
            schema: "public",
            table: "users");
    }
}

[Migration("20260105000000_RenameConstraintSql")]
public sealed class SampleRenameConstraintSqlMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            "ALTER TABLE shipments RENAME CONSTRAINT \"PK_legacy_shipments\" TO \"PK_shipments\";\n" +
            "ALTER TABLE public.shipments RENAME CONSTRAINT ck_legacy_status TO ck_shipments_status;");

        migrationBuilder.Sql("DO $$ BEGIN /* already-wrapped */ END $$;");
    }
}
