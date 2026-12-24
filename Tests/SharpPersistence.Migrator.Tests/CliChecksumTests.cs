using Microsoft.Extensions.DependencyInjection;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Cli;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;
using Shouldly;
using Spectre.Console;

namespace SharpPersistence.Migrator.Tests;

public sealed class CliChecksumTests : IDisposable
{
    private readonly string _tempDir;

    public CliChecksumTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sp-cli-checksum-{Guid.NewGuid():N}");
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
    public void BuildUpdateChecksumSql_PostgreSql_UsesHyphenatedUuidAndSchema()
    {
        var id = Guid.Parse("01a0e3f2-cb98-7684-960b-99adaa91e2ec");
        var options = new DbMigratorOptions { Dialect = SqlDialect.PostgreSql, HistorySchema = "public" };

        var sql = MigrationDialectRegistry.Get(options).BuildUpdateChecksumSql(options, id, "abc123");

        sql.ShouldBe("""UPDATE "public"."__db_migrator_logs" SET "checksum_sha256" = 'abc123' WHERE "script_id" = '01a0e3f2-cb98-7684-960b-99adaa91e2ec';""");
    }

    [Fact]
    public void BuildUpdateChecksumSql_Oracle_Uses32CharHexAndNormalizedSchema()
    {
        var id = Guid.Parse("01a0e3f2-cb98-7684-960b-99adaa91e2ec");
        var options = new DbMigratorOptions { Dialect = SqlDialect.Oracle, HistorySchema = "APP_OWNER" };

        var sql = MigrationDialectRegistry.Get(options).BuildUpdateChecksumSql(options, id, "def456");

        sql.ShouldBe("""UPDATE "APP_OWNER"."__db_migrator_logs" SET "checksum_sha256" = 'def456' WHERE "script_id" = '01a0e3f2cb987684960b99adaa91e2ec';""");
    }

    [Fact]
    public async Task BuildStatusItemsAsync_PopulatesStoredAndCurrentChecksumsForAllStates()
    {
        var ct = TestContext.Current.CancellationToken;
        var script1Path = Path.Combine(_tempDir, "01a0e3f2cb987684960b99adaa91e2ec_20260927173855_init.sql");
        var script2Path = Path.Combine(_tempDir, "01a0e3f2cb987684960b99adaa91e2ed_20260927173856_pending.sql");
        await File.WriteAllTextAsync(script1Path, "SELECT 1;\r\n", ct);
        await File.WriteAllTextAsync(script2Path, "SELECT 2;\n", ct);

        var id1 = Guid.Parse("01a0e3f2cb987684960b99adaa91e2ec");
        var id2 = Guid.Parse("01a0e3f2cb987684960b99adaa91e2ed");
        var expectedHash1 = await MigrationScriptStore.ComputeFileSha256Async(script1Path, ct);
        var expectedHash2 = await MigrationScriptStore.ComputeFileSha256Async(script2Path, ct);

        var store = new MigrationScriptStore(new DbMigratorOptions { RootPath = _tempDir });
        var applied = new List<AppliedMigrationRecord>
        {
            new(id1, Path.GetFileName(script1Path), "stale_hash_value", DateTimeOffset.UtcNow)
        };
        var discovered = new List<(Guid, string, string, string)>
        {
            (id1, "AppRegistry", Path.GetFileName(script1Path), script1Path),
            (id2, "AppRegistry", Path.GetFileName(script2Path), script2Path)
        };

        var statuses = await store.BuildStatusItemsAsync(applied, ct, discovered);

        statuses.Count.ShouldBe(2);
        statuses[0].IsApplied.ShouldBeTrue();
        statuses[0].HasChecksumMismatch.ShouldBeTrue();
        statuses[0].StoredChecksumSha256.ShouldBe("stale_hash_value");
        statuses[0].CurrentChecksumSha256.ShouldBe(expectedHash1);

        statuses[1].IsApplied.ShouldBeFalse();
        statuses[1].HasChecksumMismatch.ShouldBeFalse();
        statuses[1].StoredChecksumSha256.ShouldBeNull();
        statuses[1].CurrentChecksumSha256.ShouldBe(expectedHash2);
    }

    [Fact]
    public void StatusCommand_RenderStatus_WithMismatchAndShowChecksums_RendersHashesAndUpdateSql()
    {
        var id = Guid.Parse("01a0e3f2-cb98-7684-960b-99adaa91e2ec");
        var options = new DbMigratorOptions { Dialect = SqlDialect.PostgreSql, HistorySchema = "public" };
        var dialect = MigrationDialectRegistry.Get(options);
        var statuses = new List<MigrationStatusItem>
        {
            new(id, "_translated/AppDbContext", "01a0e3f2cb987684960b99adaa91e2ec_20260927173855_changed_tbl_name.sql", "/tmp/a.sql", true, true, DateTimeOffset.UtcNow, "oldhash", "newhash")
        };

        var (console, writer) = CreateBufferedConsole();
        var exitCode = StatusCommand.RenderStatus(
            statuses,
            (scriptId, checksum) => dialect.BuildUpdateChecksumSql(options, scriptId, checksum),
            showChecksums: true,
            console);

        var rendered = writer.ToString();
        exitCode.ShouldBe(0);
        rendered.ShouldContain("DB Hash:");
        rendered.ShouldContain("oldhash");
        rendered.ShouldContain("Disk Hash:");
        rendered.ShouldContain("newhash");
        rendered.ShouldContain("Update SQL:");
        rendered.ShouldContain("""UPDATE "public"."__db_migrator_logs" SET "checksum_sha256" = 'newhash' WHERE "script_id" = '01a0e3f2-cb98-7684-960b-99adaa91e2ec';""");
    }

    [Fact]
    public async Task RunlistShowCommand_WithChecksumsAndScriptFilter_RendersHashAndUpdateSql()
    {
        var ct = TestContext.Current.CancellationToken;
        var scriptsDir = Path.Combine(_tempDir, DbMigratorConsts.ScriptsDirectory, "SalesRegistry");
        Directory.CreateDirectory(scriptsDir);
        var scriptPath = Path.Combine(scriptsDir, "01a0e3f2cb987684960b99adaa91e2ec_20260927173855_changed_tbl_name.sql");
        await File.WriteAllTextAsync(scriptPath, "SELECT 1;\n", ct);
        var expectedHash = await MigrationScriptStore.ComputeFileSha256Async(scriptPath, ct);

        var options = new DbMigratorOptions
        {
            RootPath = _tempDir,
            Dialect = SqlDialect.PostgreSql,
            HistorySchema = "public"
        };
        using var sp = new ServiceCollection().BuildServiceProvider();
        var manager = new DbMigrator(options, sp);
        await manager.CreateRunlistManager().SyncAsync(prune: false, dryRun: false, ct: ct);

        var (hitConsole, hitWriter) = CreateBufferedConsole();
        var hitCode = await RunlistShowCommand.ExecuteWithManagerAsync(
            manager,
            new RunlistShowSettings { ShowChecksums = true, ScriptFilter = "changed_tbl_name" },
            ct,
            hitConsole);

        var (missConsole, missWriter) = CreateBufferedConsole();
        var missCode = await RunlistShowCommand.ExecuteWithManagerAsync(
            manager,
            new RunlistShowSettings { ShowChecksums = true, ScriptFilter = "does_not_exist" },
            ct,
            missConsole);

        var hitOutput = hitWriter.ToString();
        hitCode.ShouldBe(0);
        hitOutput.ShouldContain(expectedHash);
        hitOutput.ShouldContain($"""UPDATE "public"."__db_migrator_logs" SET "checksum_sha256" = '{expectedHash}' WHERE "script_id" = '01a0e3f2-cb98-7684-960b-99adaa91e2ec';""");

        missCode.ShouldBe(1);
        missWriter.ToString().ShouldContain("does_not_exist");
    }
}
