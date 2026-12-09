using SharpPersistence.Abstractions;
using SharpPersistence.Abstractions.Attributes;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Cli;
using SharpPersistence.Migrator.Cli.Translators;
using SharpPersistence.Migrator.Cli.Ui;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Diffing;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.PostgreSql;
using SharpPersistence.Migrator.Services;
using Shouldly;

namespace SharpPersistence.Migrator.Tests;

public sealed class ModelCreationPhaseAndReviewRegressionTests
{
    private sealed class OptionalAddress { public string Street { get; set; } = string.Empty; }
    private sealed class OptionalOwnerEntity { public int Id { get; set; } public OptionalAddress? Shipping { get; set; } }

    private sealed class OptionalOwnerConfig : IEntityConfiguration<OptionalOwnerEntity>
    {
        public void Configure(EntityBuilder<OptionalOwnerEntity> builder)
        {
            builder.ToTable("optional_owners");
            builder.HasKey(x => x.Id);
            builder.OwnsOne(x => x.Shipping, a => a.Property(p => p.Street).HasMaxLength(100));
        }
    }

    private sealed class OptionalOwnerRegistry : IEntityRegistry
    {
        public string Name => "OptionalOwnerRegistry";
        public string? DefaultSchema => "public";

        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Map<OptionalOwnerEntity, OptionalOwnerConfig>();
            registry.ConfigureProperties<string>(ModelCreationPhase.AfterEntityConfigClass, c => c.IsRequired());
        }
    }

    [Fact]
    public void AfterPhaseConfigureProperties_PreservesOptionalOwnsOneNullability()
    {
        var opts = new DbMigratorOptionsBuilder()
            .UsePostgreSql()
            .AddRegistry<OptionalOwnerRegistry>()
            .Build();

        var model = SchemaScanner.ScanRegistries(
            opts.Dialect,
            opts.IdentifierCase,
            opts.PropertyConventions,
            opts.PostgreSql.Enums,
            opts.SqlExpressionOptions,
            opts.PluralizeTableNames,
            opts.EntityConventions,
            opts.TableNameConventions,
            opts.EntityReplacements,
            [.. opts.Registries]);

        var streetCol = model.Tables.Single().Columns.Single(c => c.PropertyName == "Shipping.Street");
        streetCol.IsNullable.ShouldBeTrue();
    }

    private readonly record struct MixedGroupA : IEntityGroup;
    private readonly record struct MixedGroupB : IEntityGroup;

    [Entity]
    [Entity<MixedGroupB>(ReadOnly = true)]
    private sealed class MixedWritableAndReadOnlyEntity { public int Id { get; set; } }

    [Entity<MixedGroupB>(ReadOnly = true)]
    private sealed class PureReadOnlyEntity { public int Id { get; set; } }

    [Fact]
    public void SchemaScanner_IsEntityReadOnly_RequiresAllEntityAttributesToBeReadOnly()
    {
        SchemaScanner.IsEntityReadOnly(typeof(MixedWritableAndReadOnlyEntity)).ShouldBeFalse();
        SchemaScanner.IsEntityReadOnly(typeof(PureReadOnlyEntity)).ShouldBeTrue();
    }

    [Fact]
    public void ConfigurePropertiesAndEntities_RejectInvalidModelCreationPhase()
    {
        var optBuilder = new DbMigratorOptionsBuilder();
        Should.Throw<ArgumentOutOfRangeException>(() =>
            optBuilder.ConfigureProperties<string>((ModelCreationPhase)99, _ => { }));
        Should.Throw<ArgumentOutOfRangeException>(() =>
            optBuilder.ConfigureEntities((ModelCreationPhase)99, _ => { }));
    }

    [Fact]
    public void EfCoreConfigTranslator_HandlesExpressionBodiedOwnsOne_AndLeavesNonBuilderCallsUntouched()
    {
        const string efConfig = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            namespace Sample.Configs;

            public sealed class EdgeConfiguration : IEntityTypeConfiguration<Policy>
            {
                public void Configure(EntityTypeBuilder<Policy> builder)
                {
                    builder.OwnsOne(x => x.Address, a => a.Property(p => p.Version).IsConcurrencyToken());
                    helper.HasSentinel(true);
                }
            }
            """;

        var result = EfCoreConfigTranslator.TranslateSource(
            efConfig,
            "EdgeConfiguration.cs",
            addEntityConfigurationAttribute: false);

        result.ShouldNotBeNull();
        result.TranslatedSource.ShouldNotBeNull();
        result.TranslatedSource.ShouldContain("a.Property(p => p.Version).Ef.IsConcurrencyToken()");
        result.TranslatedSource.ShouldContain("helper.HasSentinel(true);");
        result.TranslatedSource.ShouldNotContain("helper.Ef.HasSentinel");
    }

    [Fact]
    public void EnsureRuntimeStateDir_CreatesSelfIgnoringGitIgnoreInsideRuntimeStateFolder()
    {
        var tempBase = Path.Combine(Path.GetTempPath(), $"sp-runtime-state-test-{Guid.NewGuid():N}");
        try
        {
            var stateDir = FileOperationJournal.EnsureRuntimeStateDir(tempBase);
            stateDir.ShouldBe(Path.Combine(tempBase, DbMigratorConsts.RuntimeStateDirectoryName));
            Directory.Exists(stateDir).ShouldBeTrue();

            var gitIgnorePath = Path.Combine(stateDir, ".gitignore");
            File.Exists(gitIgnorePath).ShouldBeTrue();
            File.ReadAllText(gitIgnorePath).ShouldContain("\n*\n");
            File.Exists(Path.Combine(tempBase, ".gitignore")).ShouldBeFalse();
        }
        finally
        {
            if (Directory.Exists(tempBase))
            {
                Directory.Delete(tempBase, recursive: true);
            }
        }
    }

    [Fact]
    public void PostgresDialectGenerator_DropsConcurrentIndexBeforeBegin_WhenTableIsRenamedOrMoved()
    {
        var generator = new PostgresDialectGenerator();
        var sql = generator.GenerateSql(
        [
            new DropTableOp("public", "obsolete_table"),
            new DropIndexOp("old_schema", "orders", "ix_orders_code", IsConcurrent: true),
            new RenameTableOp("old_schema", "orders", "new_schema", "orders")
        ]);

        var dropIxPos = sql.IndexOf("DROP INDEX CONCURRENTLY", StringComparison.Ordinal);
        var beginPos = sql.IndexOf("BEGIN;", StringComparison.Ordinal);
        dropIxPos.ShouldBeGreaterThanOrEqualTo(0);
        beginPos.ShouldBeGreaterThan(dropIxPos);
    }

    [Fact]
    public void PostgresDialectGenerator_EmitsFkAfterConcurrentUniqueIndex_WhenFkReferencesThatIndex()
    {
        var generator = new PostgresDialectGenerator();
        var sql = generator.GenerateSql(
        [
            new CreateIndexOp(
                "public",
                "parents",
                new IndexSchema
                {
                    Name = "uq_parents_code",
                    IsUnique = true,
                    IsCreatedConcurrently = true,
                    Keys = [new IndexKeySchema { ColumnName = "code" }],
                    PropertyNames = ["Code"]
                }),
            new AddForeignKeyOp(
                "public",
                "children",
                new ForeignKeySchema
                {
                    Name = "fk_children_parents_code",
                    PrincipalSchema = "public",
                    PrincipalTable = "parents",
                    DependentColumns = ["parent_code"],
                    PrincipalColumns = ["code"]
                })
        ]);

        var createIxPos = sql.IndexOf("CREATE UNIQUE INDEX CONCURRENTLY", StringComparison.Ordinal);
        var addFkPos = sql.IndexOf("fk_children_parents_code", StringComparison.Ordinal);
        createIxPos.ShouldBeGreaterThanOrEqualTo(0);
        addFkPos.ShouldBeGreaterThan(createIxPos);
    }

    private sealed class SqlOperation
    {
        public string Sql { get; init; } = string.Empty;
    }

    [Fact]
    public void ScriptRepairService_WrapOracleIdempotent_PreservesSurrogatePairAcross7500CharChunkBoundary()
    {
        const string prefix = "CREATE TABLE \"BIG_TBL\" (\"ID\" NUMBER(10) PRIMARY KEY) /* ";
        var padToBoundary = new string('A', 7499 - prefix.Length);
        const string surrogatePair = "\uD83D\uDE00"; // starts at index 7499, straddling the 7500-char boundary
        var tail = new string('B', 25000) + " */";
        var rawDdl = prefix + padToBoundary + surrogatePair + tail;
        rawDdl.Length.ShouldBeGreaterThan(30000);

        var stmt = new UiDdlStatementDto(
            Index: 0,
            Action: "CREATE",
            ObjectType: "Table",
            Schema: null,
            TableName: "BIG_TBL",
            ObjectName: "BIG_TBL",
            Target: "BIG_TBL",
            Sql: rawDdl);

        var wrapped = ScriptRepairService.WrapOracleIdempotent(stmt, rawDdl);
        wrapped.ShouldContain("TO_CLOB('");

        const string chunkPrefix = "v_sql := v_sql || TO_CLOB('";
        const string chunkSuffix = "');";
        var reconstructed = new System.Text.StringBuilder();
        foreach (var line in wrapped.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith(chunkPrefix, StringComparison.Ordinal) &&
                trimmed.EndsWith(chunkSuffix, StringComparison.Ordinal))
            {
                var literal = trimmed[chunkPrefix.Length..^chunkSuffix.Length].Replace("''", "'");
                reconstructed.Append(literal);
            }
        }

        reconstructed.ToString().ShouldBe(rawDdl);
    }

    [Fact]
    public void ScriptRepairService_EnsureTerminator_AppendsSlashToOraclePlSqlEndingWithBlockComment()
    {
        const string plSqlWithComment = "BEGIN NULL; END; /* repair */";
        var repaired = ScriptRepairService.EnsureTerminator(plSqlWithComment, SqlDialect.Oracle);
        repaired.ShouldBe(plSqlWithComment + "\n/");

        const string alreadyTerminated = "BEGIN NULL; END;\n/";
        ScriptRepairService.EnsureTerminator(alreadyTerminated, SqlDialect.Oracle)
            .ShouldBe(alreadyTerminated);
    }

    [Fact]
    public void EfCoreMigrationTranslator_OracleSqlOperation_HandlesTrailingBlockComment()
    {
        var generator = MigrationDialectRegistry.Get(SqlDialect.Oracle).CreateDdlGenerator();
        var ops = new object[]
        {
            new SqlOperation { Sql = "UPDATE t SET c = 1 /* backfill */" },
            new SqlOperation { Sql = "BEGIN NULL; END; /* done */" }
        };

        var sql = EfCoreMigrationTranslator.TranslateOperations("20261208_Test", ops, generator, SqlDialect.Oracle);
        sql.ShouldContain("UPDATE t SET c = 1 /* backfill */;");
        sql.ShouldContain("BEGIN NULL; END; /* done */" + Environment.NewLine + "/");
    }

    [Fact]
    public void ScriptRepairService_WrapOracleIdempotent_PreservesPlSqlBlockCommentAndChunkedEndSemicolon()
    {
        var stmt = new UiDdlStatementDto(
            Index: 0,
            Action: "CREATE",
            ObjectType: "Table",
            Schema: null,
            TableName: "BIG_TBL",
            ObjectName: "BIG_TBL",
            Target: "BIG_TBL",
            Sql: string.Empty);

        const string shortPlSql = "BEGIN NULL; END; /* trailing comment */";
        var shortWrapped = ScriptRepairService.WrapOracleIdempotent(stmt, shortPlSql);
        shortWrapped.ShouldContain("EXECUTE IMMEDIATE 'BEGIN NULL; END; /* trailing comment */';");

        var largePlSql = "BEGIN /* " + new string('X', 32000) + " */ NULL; END;\n/";
        var largeWrapped = ScriptRepairService.WrapOracleIdempotent(stmt, largePlSql);
        largeWrapped.ShouldContain("TO_CLOB('");
        largeWrapped.ShouldContain("NULL; END;");
        largeWrapped.ShouldNotContain("NULL; END;\n/");
    }

    private sealed class FakeAlphaRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder builder) { }
    }

    private sealed class FakeBetaRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder builder) { }
    }

    [Fact]
    public void DiffSettings_Validate_EnforcesRegistryAllAndAllowEmptyCombinations()
    {
        new DiffSettings { MigrationName = "Init", RegistryFilters = ["FakeAlphaRegistry"], AllRegistries = true }
            .Validate().Successful.ShouldBeFalse();

        new DiffSettings { MigrationName = "Seed", AllowEmpty = true, AllRegistries = true }
            .Validate().Successful.ShouldBeFalse();

        new DiffSettings { MigrationName = "Seed", AllowEmpty = true, RegistryFilters = ["FakeAlphaRegistry", "FakeBetaRegistry"] }
            .Validate().Successful.ShouldBeFalse();

        new DiffSettings { MigrationName = "Seed", AllowEmpty = true, RegistryFilters = ["FakeAlphaRegistry", "fakealpharegistry"] }
            .Validate().Successful.ShouldBeTrue();

        new DiffSettings { MigrationName = "Init", RegistryFilters = ["   "] }
            .Validate().Successful.ShouldBeFalse();

        new DiffSettings { MigrationName = "Init", AllRegistries = true }
            .Validate().Successful.ShouldBeTrue();
    }

    [Fact]
    public void DiffCommand_ResolveTargetRegistries_HandlesSingleMultiInteractiveCiAndErrors()
    {
        var single = new[] { typeof(FakeAlphaRegistry) };
        var multi = new[] { typeof(FakeBetaRegistry), typeof(FakeAlphaRegistry) };

        // 0 registries fails fast
        var emptyResult = DiffCommand.ResolveTargetRegistries([], new DiffSettings { MigrationName = "Init" }, isInteractive: true);
        emptyResult.IsSuccess.ShouldBeFalse();

        // 1 registry auto-selects without prompting even when non-interactive (unfiltered so _global still runs)
        var singleResult = DiffCommand.ResolveTargetRegistries(single, new DiffSettings { MigrationName = "Init" }, isInteractive: false);
        singleResult.IsSuccess.ShouldBeTrue();
        singleResult.SelectedFilters.ShouldBeNull();

        // 2+ registries in non-interactive mode fails with available list
        var ciResult = DiffCommand.ResolveTargetRegistries(multi, new DiffSettings { MigrationName = "Init", NonInteractive = true }, isInteractive: false);
        ciResult.IsSuccess.ShouldBeFalse();
        ciResult.ErrorMessage.ShouldNotBeNull();
        ciResult.ErrorMessage.ShouldContain("FakeAlphaRegistry");
        ciResult.ErrorMessage.ShouldContain("FakeBetaRegistry");

        // 2+ registries with --all succeeds with null (all)
        var allResult = DiffCommand.ResolveTargetRegistries(multi, new DiffSettings { MigrationName = "Init", AllRegistries = true }, isInteractive: false);
        allResult.IsSuccess.ShouldBeTrue();
        allResult.SelectedFilters.ShouldBeNull();

        // Typo fails fast
        var typoResult = DiffCommand.ResolveTargetRegistries(multi, new DiffSettings { MigrationName = "Init", RegistryFilters = ["MissingRegistry"] }, isInteractive: false);
        typoResult.IsSuccess.ShouldBeFalse();
        typoResult.ErrorMessage!.ShouldContain("Unknown registry 'MissingRegistry'");

        // Virtual folder _global / _deferred gives explicit message
        var globalResult = DiffCommand.ResolveTargetRegistries(multi, new DiffSettings { MigrationName = "Init", RegistryFilters = ["_global"] }, isInteractive: false);
        globalResult.IsSuccess.ShouldBeFalse();
        globalResult.ErrorMessage!.ShouldContain("virtual script folder");

        // Interactive mode puts "* All registries" at the bottom when --allow-empty is false
        IReadOnlyList<DiffCommand.RegistryChoice>? captured = null;
        var interactiveAll = DiffCommand.ResolveTargetRegistries(
            multi,
            new DiffSettings { MigrationName = "Init" },
            isInteractive: true,
            promptSelector: choices =>
            {
                captured = choices;
                return choices[^1];
            });
        interactiveAll.IsSuccess.ShouldBeTrue();
        interactiveAll.SelectedFilters.ShouldBeNull();
        captured.ShouldNotBeNull();
        captured!.Select(static c => c.DisplayName).ToArray()
            .ShouldBe(["FakeAlphaRegistry", "FakeBetaRegistry", "* All registries"]);

        // Interactive mode omits "* All registries" when --allow-empty is true
        IReadOnlyList<DiffCommand.RegistryChoice>? capturedEmpty = null;
        var interactiveAllowEmpty = DiffCommand.ResolveTargetRegistries(
            multi,
            new DiffSettings { MigrationName = "Seed", AllowEmpty = true },
            isInteractive: true,
            promptSelector: choices =>
            {
                capturedEmpty = choices;
                return choices[0];
            });
        interactiveAllowEmpty.IsSuccess.ShouldBeTrue();
        interactiveAllowEmpty.SelectedFilters.ShouldBe(["FakeAlphaRegistry"]);
        capturedEmpty!.Any(static c => c.IsAll).ShouldBeFalse();
    }

    [Fact]
    public async Task MigrationScriptGenerator_GenerateAsync_ThrowsOnUnknownOrVirtualRegistryFilter()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sp_gen_filter_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var options = new DbMigratorOptions
            {
                Dialect = SqlDialect.PostgreSql,
                RootPath = tempRoot,
                Registries = [new FakeAlphaRegistry(), new FakeBetaRegistry()]
            };

            var migrator = new DbMigrator(options, new DummyServiceProvider());

            await Should.ThrowAsync<InvalidOperationException>(() =>
                migrator.GenerateAsync("Init", ["DoesNotExist"], dryRun: true));

            await Should.ThrowAsync<InvalidOperationException>(() =>
                migrator.GenerateAsync("Init", ["_deferred"], dryRun: true));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private sealed class TopoParentEntity { public int Id { get; set; } }
    private sealed class TopoChildEntity { public int Id { get; set; } public int ParentId { get; set; } }

    private sealed class TopoParentRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder builder)
        {
            builder.Entity<TopoParentEntity>(e =>
            {
                e.ToTable("topo_parents");
                e.HasKey(x => x.Id);
            });
        }
    }

    private sealed class TopoChildRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder builder)
        {
            builder.Entity<TopoChildEntity>(e =>
            {
                e.ToTable("topo_children");
                e.HasKey(x => x.Id);
                e.HasForeignKey(x => x.ParentId).References<TopoParentEntity>(p => p.Id);
            });
        }
    }

    [Fact]
    public async Task MigrationScriptGenerator_GenerateAsync_RepeatableRegistryFilterPreservesTopologicalOrder()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sp_gen_topo_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var options = new DbMigratorOptions
            {
                Dialect = SqlDialect.PostgreSql,
                RootPath = tempRoot,
                Registries = [new TopoChildRegistry(), new TopoParentRegistry()]
            };

            var migrator = new DbMigrator(options, new DummyServiceProvider());
            // Pass child BEFORE parent in CLI filter order; generator must still emit parent first.
            var generated = await migrator.GenerateAsync(
                "InitTopo",
                ["TopoChildRegistry", "TopoParentRegistry"],
                dryRun: true,
                ct: TestContext.Current.CancellationToken);

            generated.Select(static g => g.RegistryName).ToArray()
                .ShouldBe(["TopoParentRegistry", "TopoChildRegistry"]);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private sealed class DummyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private static class CollisionHolderA
    {
        public sealed class SharedNameRegistry : IEntityRegistry
        {
            public void Configure(IEntityRegistryBuilder builder) { }
        }
    }

    private static class CollisionHolderB
    {
        public sealed class SharedNameRegistry : IEntityRegistry
        {
            public void Configure(IEntityRegistryBuilder builder) { }
        }
    }

    [Fact]
    public void DiffCommand_ResolveTargetRegistries_DisambiguatesCollidingSimpleNamesWithFullName()
    {
        var colliding = new[]
        {
            typeof(CollisionHolderA.SharedNameRegistry),
            typeof(CollisionHolderB.SharedNameRegistry)
        };

        var ambiguous = DiffCommand.ResolveTargetRegistries(
            colliding,
            new DiffSettings { MigrationName = "Init", RegistryFilters = ["SharedNameRegistry"] },
            isInteractive: false);
        ambiguous.IsSuccess.ShouldBeFalse();
        ambiguous.ErrorMessage.ShouldNotBeNull();
        ambiguous.ErrorMessage.ShouldContain("ambiguous");

        var fullNameA = typeof(CollisionHolderA.SharedNameRegistry).FullName!;
        var exact = DiffCommand.ResolveTargetRegistries(
            colliding,
            new DiffSettings { MigrationName = "Init", RegistryFilters = [fullNameA] },
            isInteractive: false);
        exact.IsSuccess.ShouldBeTrue();
        exact.SelectedFilters.ShouldBe([fullNameA]);
    }

    [Fact]
    public void CliEnvironment_ValidateScriptLabel_RejectsInvalidAndAllowsSpacedNames()
    {
        CliEnvironment.ValidateScriptLabel("Add Trading Type", "--name").ShouldBeNull();
        CliEnvironment.ValidateScriptLabel("Add_Order-Total_2", "--name").ShouldBeNull();

        CliEnvironment.ValidateScriptLabel("   ", "--name").ShouldNotBeNull();
        CliEnvironment.ValidateScriptLabel("../escape", "--name").ShouldNotBeNull();
        CliEnvironment.ValidateScriptLabel("a/b", "--name").ShouldNotBeNull();
        CliEnvironment.ValidateScriptLabel("a\\b", "--name").ShouldNotBeNull();
        CliEnvironment.ValidateScriptLabel("---", "--name").ShouldNotBeNull();
        CliEnvironment.ValidateScriptLabel(new string('A', 101), "--name").ShouldNotBeNull();
    }

    [Fact]
    public void CliEnvironment_IsCiEnvironment_RespectsTruthyAndFalsyEnvValues()
    {
        CliEnvironment.IsCiEnvironment(k => k == "CI" ? "true" : null).ShouldBeTrue();
        CliEnvironment.IsCiEnvironment(k => k == "GITHUB_ACTIONS" ? "1" : null).ShouldBeTrue();
        CliEnvironment.IsCiEnvironment(k => k == "CI" ? "false" : null).ShouldBeFalse();
        CliEnvironment.IsCiEnvironment(k => k == "CI" ? "0" : null).ShouldBeFalse();
        CliEnvironment.IsCiEnvironment(_ => null).ShouldBeFalse();
    }

    [Fact]
    public void CliEnvironment_TryFormatFriendlyError_UnwrapsWrappedExceptions()
    {
        var wrappedJson = new System.Reflection.TargetInvocationException(
            new System.Text.Json.JsonException("Unexpected token"));
        CliEnvironment.TryFormatFriendlyError(wrappedJson, out var jsonMsg).ShouldBeTrue();
        jsonMsg.ShouldContain("Invalid JSON");

        var wrappedIo = new AggregateException(new IOException("File locked"));
        CliEnvironment.TryFormatFriendlyError(wrappedIo, out var ioMsg).ShouldBeTrue();
        ioMsg.ShouldContain("I/O error");
    }

    [Fact]
    public void MigrationScriptGenerator_FindClosestRegistryName_SuggestsPrefixAndTypoButNotShortNoise()
    {
        var candidates = new[] { "AccessControlRegistry", "SalesRegistry", "SewingMachineRegistry" };

        MigrationScriptGenerator.FindClosestRegistryName("Sales", candidates).ShouldBe("SalesRegistry");
        MigrationScriptGenerator.FindClosestRegistryName("SalesRegstry", candidates).ShouldBe("SalesRegistry");
        MigrationScriptGenerator.FindClosestRegistryName("SewingMachinRegistry", candidates).ShouldBe("SewingMachineRegistry");
        MigrationScriptGenerator.FindClosestRegistryName("Foo", ["Bar", "Baz"]).ShouldBeNull();

        // Repair allows _global/_deferred while model-based commands reject them
        var regTypes = new[] { typeof(FakeAlphaRegistry) };
        MigrationScriptGenerator.TryResolveRegistryFilters(regTypes, ["_global"], allowVirtualFolders: true)
            .IsSuccess.ShouldBeTrue();
        MigrationScriptGenerator.TryResolveRegistryFilters(regTypes, ["_global"], allowVirtualFolders: false)
            .IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public void UiCommand_ResolvePort_AutoProbesWhenOmittedAndFailsWhenExplicitPortBusy()
    {
        UiCommand.ResolvePort(null, p => p == 5079).ShouldBe(5079);
        UiCommand.ResolvePort(8080, p => p == 8080).ShouldBe(8080);

        Should.Throw<InvalidOperationException>(() =>
            UiCommand.ResolvePort(5077, _ => false))
            .Message.ShouldContain("Port 5077 is already in use");

        Should.Throw<InvalidOperationException>(() =>
            UiCommand.ResolvePort(null, _ => false))
            .Message.ShouldContain("5077-5087");
    }

    [Fact]
    public void TargetAssemblyLoader_FormatBuildFailureOutput_ExtractsErrorLinesAndFallsBackToTail()
    {
        const string msbuildOut = """
            Determining projects to restore...
            All projects are up-to-date for restore.
            D:\App\Program.cs(12,5): error CS0103: The name 'foo' does not exist
            D:\App\App.csproj : error NU1109: Detected package downgrade
            Build FAILED.
            """;

        var concise = TargetAssemblyLoader.FormatBuildFailureOutput(msbuildOut, string.Empty, verbose: false);
        concise.ShouldContain("error CS0103");
        concise.ShouldContain("error NU1109");
        concise.ShouldNotContain("Determining projects to restore");

        var fallback = TargetAssemblyLoader.FormatBuildFailureOutput("line1\nline2\nfailed without code", string.Empty, verbose: false);
        fallback.ShouldContain("failed without code");
    }

    [Fact]
    public void CliVersionGuard_Evaluate_EnforcesOlderCliOnMutatingCommandsAndWarnsOnReadOnly()
    {
        var cli = new Version(1, 6, 0, 0);
        var newerTarget = new Version(1, 7, 2, 0);

        // Older CLI + mutating command -> Error
        var mutating = CliVersionGuard.Evaluate(cli, newerTarget, "1.4.0", isMutatingCommand: true, ignoreMismatch: false);
        mutating.Severity.ShouldBe(VersionCheckSeverity.Error);
        mutating.Message.ShouldNotBeNull();
        mutating.Message.ShouldContain("dotnet tool update -g SharpPersistence.Migrator.Cli");
        mutating.Message.ShouldContain("dotnet tool update SharpPersistence.Migrator.Cli");

        // Older CLI + mutating command + bypass -> Warning
        var bypassed = CliVersionGuard.Evaluate(cli, newerTarget, "1.4.0", isMutatingCommand: true, ignoreMismatch: true);
        bypassed.Severity.ShouldBe(VersionCheckSeverity.Warning);

        // Older CLI + read-only command -> Warning
        var readOnly = CliVersionGuard.Evaluate(cli, newerTarget, "1.4.0", isMutatingCommand: false, ignoreMismatch: false);
        readOnly.Severity.ShouldBe(VersionCheckSeverity.Warning);

        // Exact match -> Ok
        CliVersionGuard.Evaluate(new Version(1, 7, 2), new Version(1, 7, 2, 0), "1.4.5", isMutatingCommand: true, ignoreMismatch: false)
            .Severity.ShouldBe(VersionCheckSeverity.Ok);

        // CLI 1 patch ahead -> Ok (no nag)
        CliVersionGuard.Evaluate(new Version(1, 7, 2), new Version(1, 7, 1), "1.4.5", isMutatingCommand: true, ignoreMismatch: false)
            .Severity.ShouldBe(VersionCheckSeverity.Ok);

        // CLI minor ahead -> Warning
        CliVersionGuard.Evaluate(new Version(1, 8, 0), new Version(1, 7, 2), "1.5.0", isMutatingCommand: true, ignoreMismatch: false)
            .Severity.ShouldBe(VersionCheckSeverity.Warning);
    }

    [Fact]
    public void CliVersionGuard_TryReadVersionFromDepsJson_ParsesStandardAndPrereleaseVersions()
    {
        const string depsStandard = """
            {
              "libraries": {
                "SharpPersistence.Migrator/1.7.2": { "type": "package" }
              }
            }
            """;
        CliVersionGuard.TryReadVersionFromDepsJson(depsStandard).ShouldBe(new Version(1, 7, 2));

        const string depsPrerelease = """
            {
              "libraries": {
                "SharpPersistence.Migrator/1.8.0-preview.1+abc1234": { "type": "package" }
              }
            }
            """;
        CliVersionGuard.TryReadVersionFromDepsJson(depsPrerelease).ShouldBe(new Version(1, 8, 0));

        CliVersionGuard.TryReadVersionFromDepsJson("{}").ShouldBeNull();
    }

    [Fact]
    public void CliPickers_FormatScriptChoice_UsesLocalTimeWithYearAndSurvivesSearchMarkupRoundTrip()
    {
        var id = Guid.Parse("019ac0e8b3a27f1d9c4e5b2a1f8d3c01");
        var entry = new RunlistScriptEntry(
            id,
            "SalesRegistry",
            "019ac0e8b3a27f1d9c4e5b2a1f8d3c01_20261208123045_add_orders.sql",
            @"D:\repo\DbMigrator\Scripts\SalesRegistry\019ac0e8b3a27f1d9c4e5b2a1f8d3c01_20261208123045_add_orders.sql");

        var utcPlus6 = TimeZoneInfo.CreateCustomTimeZone("UTC+6", TimeSpan.FromHours(6), "UTC+6", "UTC+6");
        var formatted = CliPickers.FormatScriptChoice(entry, isApplied: true, localTimeZone: utcPlus6);

        // Must survive Spectre.Console's EnableSearch() Markup.Remove -> new Markup round-trip
        var stripped = Spectre.Console.Markup.Remove(formatted);
        var reparsed = new Spectre.Console.Markup(stripped);
        reparsed.ShouldNotBeNull();

        stripped.ShouldBe("019ac0e8b3a27f1d9c4e5b2a1f8d3c01 | SalesRegistry | add_orders | Dec 08, 2026, 06:30 PM | Applied");
    }

    [Fact]
    public void CliPickers_ResolveOptionalRegistryFilter_HandlesOmittedExplicitInteractiveAndCi()
    {
        var regs = new[] { typeof(FakeBetaRegistry), typeof(FakeAlphaRegistry) };

        // Omitted -r -> all registries (null)
        var omitted = CliPickers.ResolveOptionalRegistryFilter(null, regs, isInteractive: false, allowVirtualFolders: false, "adapt");
        omitted.IsSuccess.ShouldBeTrue();
        omitted.ResolvedRegistry.ShouldBeNull();

        // Explicit -r -> validated
        var explicitValid = CliPickers.ResolveOptionalRegistryFilter(
            new Spectre.Console.Cli.FlagValue<string> { IsSet = true, Value = "FakeAlphaRegistry" },
            regs,
            isInteractive: false,
            allowVirtualFolders: false,
            "adapt");
        explicitValid.IsSuccess.ShouldBeTrue();
        explicitValid.ResolvedRegistry.ShouldBe("FakeAlphaRegistry");

        // Bare -r in non-interactive mode -> error
        var bareCi = CliPickers.ResolveOptionalRegistryFilter(
            new Spectre.Console.Cli.FlagValue<string> { IsSet = true },
            regs,
            isInteractive: false,
            allowVirtualFolders: false,
            "adapt");
        bareCi.IsSuccess.ShouldBeFalse();

        // Bare -r in interactive mode -> picker receives sorted choices
        IReadOnlyList<string>? captured = null;
        var bareInteractive = CliPickers.ResolveOptionalRegistryFilter(
            new Spectre.Console.Cli.FlagValue<string> { IsSet = true },
            regs,
            isInteractive: true,
            allowVirtualFolders: false,
            "adapt",
            choices =>
            {
                captured = choices;
                return choices[0];
            });
        bareInteractive.IsSuccess.ShouldBeTrue();
        bareInteractive.ResolvedRegistry.ShouldBe("FakeAlphaRegistry");
        captured.ShouldBe(["FakeAlphaRegistry", "FakeBetaRegistry"]);

        // Bare -r on a 1-registry project auto-selects without invoking the prompt
        var promptInvoked = false;
        var singleRegistry = CliPickers.ResolveOptionalRegistryFilter(
            new Spectre.Console.Cli.FlagValue<string> { IsSet = true },
            [typeof(FakeAlphaRegistry)],
            isInteractive: true,
            allowVirtualFolders: false,
            "doctor",
            choices =>
            {
                promptInvoked = true;
                return choices[0];
            });
        singleRegistry.IsSuccess.ShouldBeTrue();
        singleRegistry.ResolvedRegistry.ShouldBe("FakeAlphaRegistry");
        promptInvoked.ShouldBeFalse();
    }

    [Fact]
    public void MigrateSettings_And_UndoSettings_Validate_FlagValueToScriptId()
    {
        var validId = Guid.CreateVersion7().ToString("N");

        // MigrateSettings: bare --to allowed in interactive, rejected in --ci
        new MigrateSettings
        {
            ToScriptId = new Spectre.Console.Cli.FlagValue<string> { IsSet = true },
            NonInteractive = false
        }.Validate().Successful.ShouldBeTrue();

        new MigrateSettings
        {
            ToScriptId = new Spectre.Console.Cli.FlagValue<string> { IsSet = true },
            NonInteractive = true
        }.Validate().Successful.ShouldBeFalse();

        // MigrateSettings: --steps + bare --to rejected
        new MigrateSettings
        {
            Steps = 1,
            ToScriptId = new Spectre.Console.Cli.FlagValue<string> { IsSet = true }
        }.Validate().Successful.ShouldBeFalse();

        // MigrateSettings: invalid GUID rejected, valid GUID accepted
        new MigrateSettings
        {
            ToScriptId = new Spectre.Console.Cli.FlagValue<string> { IsSet = true, Value = "not-a-guid" }
        }.Validate().Successful.ShouldBeFalse();

        new MigrateSettings
        {
            ToScriptId = new Spectre.Console.Cli.FlagValue<string> { IsSet = true, Value = validId }
        }.Validate().Successful.ShouldBeTrue();

        // UndoSettings: bare --to allowed in interactive, rejected in --ci (even with --dry-run)
        new UndoSettings
        {
            ToScriptId = new Spectre.Console.Cli.FlagValue<string> { IsSet = true },
            NonInteractive = false
        }.Validate().Successful.ShouldBeTrue();

        new UndoSettings
        {
            Registry = "SalesRegistry",
            DryRun = true,
            NonInteractive = true,
            ToScriptId = new Spectre.Console.Cli.FlagValue<string> { IsSet = true }
        }.Validate().Successful.ShouldBeFalse();

        // UndoSettings: --steps + bare --to rejected
        new UndoSettings
        {
            Steps = 1,
            ToScriptId = new Spectre.Console.Cli.FlagValue<string> { IsSet = true }
        }.Validate().Successful.ShouldBeFalse();

        // UndoSettings: invalid GUID and Guid.Empty rejected, valid GUID accepted
        new UndoSettings
        {
            ToScriptId = new Spectre.Console.Cli.FlagValue<string> { IsSet = true, Value = "not-a-guid" }
        }.Validate().Successful.ShouldBeFalse();

        new UndoSettings
        {
            ToScriptId = new Spectre.Console.Cli.FlagValue<string> { IsSet = true, Value = Guid.Empty.ToString("N") }
        }.Validate().Successful.ShouldBeFalse();

        new UndoSettings
        {
            ToScriptId = new Spectre.Console.Cli.FlagValue<string> { IsSet = true, Value = validId }
        }.Validate().Successful.ShouldBeTrue();
    }
}
