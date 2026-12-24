using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Cli;
using SharpPersistence.Migrator.Cli.Translators;
using SharpPersistence.Migrator.Cli.Ui;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Services;
using Shouldly;
using Spectre.Console;

namespace SharpPersistence.Migrator.Tests;

public sealed class SqlIdempotencyConverterTests : IDisposable
{
    private readonly string _tempDir;

    public SqlIdempotencyConverterTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sp-sql-idem-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private static (IAnsiConsole Console, StringWriter Writer) CreateBufferedConsole()
    {
        var writer = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(writer)
        });
        console.Profile.Width = 240;
        return (console, writer);
    }

    [Fact]
    public void Convert_PostgreSqlAllowEmptyScript_PreservesHeaderAndTransactionAndClassifiesStatements()
    {
        const string input = """
            -- SharpPersistence.Migrator script
            BEGIN;

            ALTER TABLE attendance_devices RENAME CONSTRAINT "PK_biometric_devices" TO "PK_attendance_devices";

            ALTER TABLE attendance_devices ADD COLUMN firmware_version VARCHAR(50);

            ALTER TABLE attendance_devices DROP COLUMN legacy_code;

            SELECT create_hypertable('iot_raw_events', by_range('received_at', INTERVAL '1 day'), if_not_exists => TRUE);

            UPDATE attendance_devices SET firmware_version = '1.0' WHERE firmware_version IS NULL;

            COMMIT;
            """;

        var result = SqlIdempotencyConverter.Convert(input, SqlDialect.PostgreSql);

        result.ConvertedCount.ShouldBe(3);
        result.AlreadyIdempotentCount.ShouldBe(1);
        result.ManualReviewCount.ShouldBe(1);
        result.Warnings.ShouldBeEmpty();

        result.OutputSql.ShouldStartWith("-- SharpPersistence.Migrator script");
        result.OutputSql.ShouldContain("BEGIN;");
        result.OutputSql.ShouldContain("COMMIT;");
        result.OutputSql.ShouldContain("IF EXISTS (");
        result.OutputSql.ShouldContain("AND NOT EXISTS (");
        result.OutputSql.ShouldContain("""ALTER TABLE attendance_devices RENAME CONSTRAINT "PK_biometric_devices" TO "PK_attendance_devices";""");
        result.OutputSql.ShouldContain("information_schema.columns");
        result.OutputSql.ShouldContain("ALTER TABLE attendance_devices DROP COLUMN IF EXISTS legacy_code;");
        result.OutputSql.ShouldContain("SELECT create_hypertable('iot_raw_events', by_range('received_at', INTERVAL '1 day'), if_not_exists => TRUE);");
        result.OutputSql.ShouldContain("UPDATE attendance_devices SET firmware_version = '1.0' WHERE firmware_version IS NULL;");
    }

    [Fact]
    public void Convert_PostgreSqlConcurrentIndexInsideTransaction_AddsWarningAndIfNotExists()
    {
        const string input = """
            BEGIN;
            CREATE INDEX CONCURRENTLY idx_orders_created_at ON orders (created_at);
            COMMIT;
            """;

        var result = SqlIdempotencyConverter.Convert(input, SqlDialect.PostgreSql);

        result.ConvertedCount.ShouldBe(1);
        result.OutputSql.ShouldContain("CREATE INDEX CONCURRENTLY IF NOT EXISTS idx_orders_created_at ON orders (created_at);");
        result.Warnings.Count.ShouldBe(1);
        result.Warnings[0].ShouldContain("CONCURRENTLY");
    }

    [Fact]
    public void Convert_OracleCreateRenameDrop_WrapsInPlSqlGuards()
    {
        const string input = """
            CREATE TABLE "ORDERS" ("ID" NUMBER(19) NOT NULL);
            ALTER TABLE "ORDERS" RENAME COLUMN "OLD_COL" TO "NEW_COL";
            DROP INDEX "IX_ORDERS_OLD";
            """;

        var result = SqlIdempotencyConverter.Convert(input, SqlDialect.Oracle);

        result.ConvertedCount.ShouldBe(3);
        result.OutputSql.ShouldContain("FROM ALL_TABLES");
        result.OutputSql.ShouldContain("v_old_count NUMBER;");
        result.OutputSql.ShouldContain("v_new_count NUMBER;");
        result.OutputSql.ShouldContain("IF v_old_count > 0 AND v_new_count = 0 THEN");
        result.OutputSql.ShouldContain("FROM ALL_INDEXES");
        result.OutputSql.ShouldContain("IF v_count > 0 THEN");
    }

    [Fact]
    public async Task SqlIdempotentCommand_StdoutInPlaceAndMissingFile_BehaveCorrectly()
    {
        var ct = TestContext.Current.CancellationToken;
        var sqlPath = Path.Combine(_tempDir, "test.sql");
        await File.WriteAllTextAsync(sqlPath, "DROP TABLE orders;\n", ct);

        using var stdout = new StringWriter();
        var stdoutCode = await SqlIdempotentCommand.ExecuteCoreAsync(
            new SqlIdempotentSettings { FilePath = sqlPath, Dialect = "postgresql" },
            ct,
            stdoutWriter: stdout);

        stdoutCode.ShouldBe(0);
        stdout.ToString().ShouldContain("DROP TABLE IF EXISTS orders;");

        var (console, consoleWriter) = CreateBufferedConsole();
        var inPlaceCode = await SqlIdempotentCommand.ExecuteCoreAsync(
            new SqlIdempotentSettings { FilePath = sqlPath, Dialect = "postgresql", InPlace = true },
            ct,
            console: console);

        inPlaceCode.ShouldBe(0);
        consoleWriter.ToString().ShouldContain("1 converted");
        (await File.ReadAllTextAsync(sqlPath, ct)).ShouldContain("DROP TABLE IF EXISTS orders;");

        var (errConsole, errWriter) = CreateBufferedConsole();
        var missingCode = await SqlIdempotentCommand.ExecuteCoreAsync(
            new SqlIdempotentSettings { FilePath = Path.Combine(_tempDir, "missing.sql"), Dialect = "postgresql" },
            ct,
            console: errConsole);

        missingCode.ShouldBe(1);
        errWriter.ToString().ShouldContain("SQL file not found");
    }

    [Fact]
    public void Convert_PostgreSqlDropWithLeadingCommentContainingDrop_OnlyModifiesRealStatement()
    {
        const string input = """
            -- Cleanup legacy objects
            -- DROP TABLE old_orders
            DROP TABLE orders;
            """;

        var result = SqlIdempotencyConverter.Convert(input, SqlDialect.PostgreSql);

        result.ConvertedCount.ShouldBe(1);
        result.OutputSql.ShouldContain("-- DROP TABLE old_orders");
        result.OutputSql.ShouldNotContain("-- DROP TABLE IF EXISTS old_orders");
        result.OutputSql.ShouldContain("DROP TABLE IF EXISTS orders;");
    }

    [Fact]
    public void Convert_PostgreSqlMultiClauseAlterTableMixedIdempotency_ConvertsUnguardedClauses()
    {
        const string input = """
            ALTER TABLE orders
                DROP COLUMN IF EXISTS legacy_code,
                ADD COLUMN firmware_version VARCHAR(50);
            """;

        var result = SqlIdempotencyConverter.Convert(input, SqlDialect.PostgreSql);

        result.AlreadyIdempotentCount.ShouldBe(1);
        result.ConvertedCount.ShouldBe(1);
        result.OutputSql.ShouldContain("DROP COLUMN IF EXISTS legacy_code");
        result.OutputSql.ShouldContain("information_schema.columns");
        result.OutputSql.ShouldContain("ADD COLUMN firmware_version VARCHAR(50)");
    }

    [Fact]
    public async Task SqlIdempotentCommand_StdoutMode_WritesWarningsToStderr()
    {
        var ct = TestContext.Current.CancellationToken;
        var sqlPath = Path.Combine(_tempDir, "concurrent.sql");
        await File.WriteAllTextAsync(
            sqlPath,
            "BEGIN;\nCREATE INDEX CONCURRENTLY idx_orders_created_at ON orders (created_at);\nCOMMIT;\n",
            ct);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exitCode = await SqlIdempotentCommand.ExecuteCoreAsync(
            new SqlIdempotentSettings { FilePath = sqlPath, Dialect = "postgresql" },
            ct,
            stdoutWriter: stdout,
            stderrWriter: stderr);

        exitCode.ShouldBe(0);
        stdout.ToString().ShouldContain("CREATE INDEX CONCURRENTLY IF NOT EXISTS idx_orders_created_at");
        stdout.ToString().ShouldNotContain("Warning:");
        stderr.ToString().ShouldContain("CONCURRENTLY");
    }

    [Fact]
    public async Task TranslateEfCoreMigrationsAsync_WithIdempotentTrue_WrapsTranslatedDdl()
    {
        var ct = TestContext.Current.CancellationToken;
        var efDir = Path.Combine(_tempDir, "EfMigrations");
        var outDir = Path.Combine(_tempDir, "DbMigrator");
        Directory.CreateDirectory(efDir);

        await File.WriteAllTextAsync(
            Path.Combine(efDir, "20260109000000_AddOrdersRawSql.cs"),
            """[Migration("20260109000000_AddOrdersRawSql")]""",
            ct);

        var options = new DbMigratorOptions
        {
            Dialect = SqlDialect.PostgreSql,
            RootPath = outDir,
            Registries = [new EmptyTestRegistry()]
        };
        using var sp = new ServiceCollection().BuildServiceProvider();
        var migrator = new DbMigrator(options, sp);

        var rawTranslated = await migrator.TranslateEfCoreMigrationsAsync(efDir, dryRun: true, idempotent: false, ct: ct);
        rawTranslated.Count.ShouldBe(1);
        rawTranslated[0].SqlScript.ShouldNotContain("information_schema.columns");

        var translated = await migrator.TranslateEfCoreMigrationsAsync(efDir, dryRun: true, idempotent: true, ct: ct);

        translated.Count.ShouldBe(1);
        translated[0].SqlScript.ShouldContain("information_schema.columns");
        translated[0].SqlScript.ShouldContain("ALTER TABLE orders ADD COLUMN notes VARCHAR(100);");
    }

    private sealed class EmptyTestRegistry : SharpPersistence.Migrator.Abstractions.IEntityRegistry
    {
        public void Configure(SharpPersistence.Migrator.Abstractions.IEntityRegistryBuilder registry)
        {
        }
    }

    [Migration("20260109000000_AddOrdersRawSql")]
    public sealed class SampleRawSqlIdempotentMigration : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE orders ADD COLUMN notes VARCHAR(100);");
        }
    }

    [Fact]
    public void UiCommand_HandleSqlIdempotentRequest_ValidatesAndConverts()
    {
        var (okStatus, okPayload) = UiCommand.HandleSqlIdempotentRequest(
            new UiSqlIdempotentRequestDto { Sql = "DROP TABLE orders;", Dialect = "postgresql" },
            SqlDialect.PostgreSql);

        okStatus.ShouldBe(200);
        var dto = okPayload.ShouldBeOfType<UiSqlIdempotentResponseDto>();
        dto.ConvertedCount.ShouldBe(1);
        dto.OutputSql.ShouldContain("DROP TABLE IF EXISTS orders;");

        var (emptyStatus, _) = UiCommand.HandleSqlIdempotentRequest(
            new UiSqlIdempotentRequestDto { Sql = "   ", Dialect = "postgresql" },
            SqlDialect.PostgreSql);
        emptyStatus.ShouldBe(400);

        var (badDialectStatus, _) = UiCommand.HandleSqlIdempotentRequest(
            new UiSqlIdempotentRequestDto { Sql = "DROP TABLE orders;", Dialect = "mysql" },
            SqlDialect.PostgreSql);
        badDialectStatus.ShouldBe(400);
    }
}
