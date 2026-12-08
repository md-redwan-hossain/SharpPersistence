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
}
