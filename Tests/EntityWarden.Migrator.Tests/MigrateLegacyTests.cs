using EntityWarden.Cli;
using Shouldly;
using Xunit;

namespace EntityWarden.Migrator.Tests;

public sealed class MigrateLegacyTests : IDisposable
{
    private readonly string _tempRoot;

    public MigrateLegacyTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ew-migrate-legacy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public void Run_MigratesPackagesNamespacesFoldersConfigAndTools_AndIsIdempotent()
    {
        var scriptsDir = Path.Combine(_tempRoot, "DbMigrator", "Scripts");
        Directory.CreateDirectory(scriptsDir);
        File.WriteAllText(Path.Combine(scriptsDir, "db-migrator-runlist.jsonc"), "{ \"scripts\": [] }");
        File.WriteAllText(Path.Combine(_tempRoot, "db-migrator-config.json"), "{ \"defaultProject\": \"DbMigrator/Scripts\" }");

        var configDir = Path.Combine(_tempRoot, ".config");
        Directory.CreateDirectory(configDir);
        File.WriteAllText(
            Path.Combine(configDir, "dotnet-tools.json"),
            """
            {
              "version": 1,
              "isRoot": true,
              "tools": {
                "sharppersistence.migrator.cli": {
                  "version": "2.4.0",
                  "commands": [
                    "db-migrator"
                  ]
                }
              }
            }
            """);

        File.WriteAllText(
            Path.Combine(_tempRoot, "Directory.Packages.props"),
            """
            <Project>
              <ItemGroup>
                <PackageVersion Include="SharpPersistence" Version="3.1.0" />
                <PackageVersion Include="SharpPersistence.Migrator" Version="2.3.1" />
                <PackageVersion Include="SharpPersistence.Migrator.PostgreSql" Version="2.3.1" />
                <PackageVersion Include="SharpPersistence.EfCore" Version="11.3.0" />
                <PackageVersion Include="SharpPersistence.Migrator.EfCore" Version="11.6.2" />
                <PackageVersion Include="SharpPersistence.Migrator.EfCore.PostgreSql" Version="11.6.2" />
              </ItemGroup>
            </Project>
            """);

        File.WriteAllText(
            Path.Combine(_tempRoot, "App.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <SharpPersistenceAllowMultipleDialects>true</SharpPersistenceAllowMultipleDialects>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="SharpPersistence" />
                <PackageReference Include="SharpPersistence.Migrator" />
                <PackageReference Include="SharpPersistence.EfCore" />
                <PackageReference Include="SharpPersistence.Migrator.EfCore" />
              </ItemGroup>
            </Project>
            """);

        File.WriteAllText(
            Path.Combine(_tempRoot, "Program.cs"),
            """
            using SharpPersistence;
            using SharpPersistence.Migrator;
            using SharpPersistence.EfCore;
            using SharpPersistence.Migrator.EfCore;
            using SharpPersistence.Migrator.PostgreSql;

            #pragma warning disable SPM007
            #pragma warning disable SPJP001
            #pragma warning disable SPSQL001
            public sealed class Demo { }
            """);

        var dryReport = LegacyMigrationEngine.Run(_tempRoot, "1.0.0", dryRun: true);
        dryReport.TotalChanges.ShouldBeGreaterThan(0);
        Directory.Exists(Path.Combine(_tempRoot, "DbMigrator")).ShouldBeTrue();
        File.Exists(Path.Combine(_tempRoot, "db-migrator-config.json")).ShouldBeTrue();

        var realReport = LegacyMigrationEngine.Run(_tempRoot, "1.0.0", dryRun: false);
        realReport.RenamedDirectories.Count.ShouldBe(1);
        realReport.RenamedFiles.Count.ShouldBe(2);
        realReport.UpdatedProjectFiles.Count.ShouldBe(2);
        realReport.UpdatedCSharpFiles.Count.ShouldBe(1);

        Directory.Exists(Path.Combine(_tempRoot, "EntityWarden", "Scripts")).ShouldBeTrue();
        File.Exists(Path.Combine(_tempRoot, "EntityWarden", "Scripts", "migration-runlist.jsonc")).ShouldBeTrue();
        File.Exists(Path.Combine(_tempRoot, "entity-warden-config.json")).ShouldBeTrue();

        var props = File.ReadAllText(Path.Combine(_tempRoot, "Directory.Packages.props"));
        props.ShouldContain("Include=\"EntityWarden\" Version=\"1.0.0\"");
        props.ShouldContain("Include=\"EntityWarden.PostgreSql\" Version=\"1.0.0\"");
        props.ShouldContain("Include=\"EntityWarden.EfCore\" Version=\"1.0.0\"");
        props.ShouldContain("Include=\"EntityWarden.EfCore.PostgreSql\" Version=\"1.0.0\"");
        props.Split("Include=\"EntityWarden\"").Length.ShouldBe(2);
        props.Split("Include=\"EntityWarden.EfCore\"").Length.ShouldBe(2);

        var csproj = File.ReadAllText(Path.Combine(_tempRoot, "App.csproj"));
        csproj.ShouldContain("<EntityWardenAllowMultipleDialects>true</EntityWardenAllowMultipleDialects>");
        csproj.Split("Include=\"EntityWarden\"").Length.ShouldBe(2);
        csproj.Split("Include=\"EntityWarden.EfCore\"").Length.ShouldBe(2);

        var cs = File.ReadAllText(Path.Combine(_tempRoot, "Program.cs"));
        cs.Split("using EntityWarden;").Length.ShouldBe(2);
        cs.Split("using EntityWarden.EfCore;").Length.ShouldBe(2);
        cs.ShouldNotContain("using EntityWarden.PostgreSql;");
        cs.ShouldContain("EW007");
        cs.ShouldContain("EWJP001");
        cs.ShouldContain("EWSQL001");

        var tools = File.ReadAllText(Path.Combine(configDir, "dotnet-tools.json"));
        tools.ShouldContain("\"entitywarden.cli\"");
        tools.ShouldContain("\"version\": \"1.0.0\"");
        tools.ShouldContain("\"entity-warden\"");

        var secondReport = LegacyMigrationEngine.Run(_tempRoot, "1.0.0", dryRun: false);
        secondReport.TotalChanges.ShouldBe(0);
    }

    [Fact]
    public void Run_PreservesMultiTfmItemGroups_AndProtectsDbMigratorProjectFolder()
    {
        var projDir = Path.Combine(_tempRoot, "src", "DbMigrator");
        var assetsDir = Path.Combine(projDir, "DbMigrator");
        Directory.CreateDirectory(Path.Combine(assetsDir, "Scripts"));
        Directory.CreateDirectory(Path.Combine(assetsDir, ".db-migrator-runtime-state"));

        File.WriteAllText(Path.Combine(projDir, "DbMigrator.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="SharpPersistence.Migrator" />
              </ItemGroup>
            </Project>
            """);

        File.WriteAllText(Path.Combine(_tempRoot, "Directory.Packages.props"), """
            <Project>
              <ItemGroup Condition="'$(TargetFramework)' == 'net10.0'">
                <PackageVersion Include="SharpPersistence.EfCore" Version="0.9.0" />
                <PackageVersion Include="SharpPersistence.Migrator.EfCore" Version="0.9.0" />
              </ItemGroup>
              <ItemGroup Condition="'$(TargetFramework)' == 'net11.0'">
                <PackageVersion Include="SharpPersistence.EfCore" Version="0.9.0" />
                <PackageVersion Include="SharpPersistence.Migrator.EfCore" Version="0.9.0" />
              </ItemGroup>
            </Project>
            """);

        File.WriteAllText(Path.Combine(_tempRoot, ".editorconfig"), """
            [*.cs]
            dotnet_diagnostic.SPM007.severity = warning
            dotnet_diagnostic.SPJP001.severity = error
            dotnet_diagnostic.SPSQL001.severity = suggestion
            """);

        var report = LegacyMigrationEngine.Run(_tempRoot, "1.0.0", dryRun: false);
        report.TotalChanges.ShouldBeGreaterThan(0);

        // Project directory named DbMigrator (containing DbMigrator.csproj) must NOT be renamed
        Directory.Exists(projDir).ShouldBeTrue();
        File.Exists(Path.Combine(projDir, "DbMigrator.csproj")).ShouldBeTrue();

        // Inner DbMigrator assets directory and .db-migrator-runtime-state MUST be renamed
        Directory.Exists(Path.Combine(projDir, "EntityWarden", "Scripts")).ShouldBeTrue();
        Directory.Exists(Path.Combine(projDir, "EntityWarden", ".entity-warden-runtime-state")).ShouldBeTrue();

        // Both TFM ItemGroups in Directory.Packages.props must keep EntityWarden.EfCore (deduped per ItemGroup, not globally)
        var props = File.ReadAllText(Path.Combine(_tempRoot, "Directory.Packages.props"));
        props.Split("Include=\"EntityWarden.EfCore\" Version=\"1.0.0\"").Length.ShouldBe(3);

        // .editorconfig diagnostic IDs must be updated
        var editorConfig = File.ReadAllText(Path.Combine(_tempRoot, ".editorconfig"));
        editorConfig.ShouldContain("dotnet_diagnostic.EW007.severity = warning");
        editorConfig.ShouldContain("dotnet_diagnostic.EWJP001.severity = error");
        editorConfig.ShouldContain("dotnet_diagnostic.EWSQL001.severity = suggestion");
    }

    [Fact]
    public void Run_RewritesLegacyDbMigratorShellSymbols_AndHistoryTableName()
    {
        var csPath = Path.Combine(_tempRoot, "LegacySetup.cs");
        File.WriteAllText(csPath, """
            using SharpPersistence.Migrator;
            using SharpPersistence.Migrator.Configuration;
            using SharpPersistence.Migrator.Models;

            namespace SampleApp;

            public sealed class LegacyFactory : IDesignTimeDbMigratorFactory
            {
                public ValueTask ConfigureAsync(DbMigratorOptionsBuilder options, string[] args, CancellationToken ct = default)
                {
                    DbMigratorOptions? captured = options.Options;
                    _ = captured;
                    return ValueTask.CompletedTask;
                }
            }

            public static class LegacyWiring
            {
                public const string HistoryTable = "__db_migrator_logs";

                public static void Register(IServiceCollection services, DbMigratorModel model)
                {
                    services.AddDbMigrator(_ => { });
                    _ = model;
                }
            }
            """);

        var report = LegacyMigrationEngine.Run(_tempRoot, "1.0.0", dryRun: false);
        report.TotalChanges.ShouldBeGreaterThan(0);

        var updated = File.ReadAllText(csPath);
        updated.ShouldContain("IDesignTimeEntityWardenFactory");
        updated.ShouldContain("EntityWardenOptionsBuilder");
        updated.ShouldContain("EntityWardenOptions?");
        updated.ShouldContain("EntityWardenModel");
        updated.ShouldContain("services.AddEntityWarden(");
        updated.ShouldContain("__entity_warden_migrations");

        updated.ShouldNotContain("IDesignTimeDbMigratorFactory");
        updated.ShouldNotContain("DbMigratorOptionsBuilder");
        updated.ShouldNotContain("DbMigratorOptions");
        updated.ShouldNotContain("DbMigratorModel");
        updated.ShouldNotContain("AddDbMigrator");
        updated.ShouldNotContain("__db_migrator_logs");

        var secondReport = LegacyMigrationEngine.Run(_tempRoot, "1.0.0", dryRun: false);
        secondReport.TotalChanges.ShouldBe(0);
    }
}
