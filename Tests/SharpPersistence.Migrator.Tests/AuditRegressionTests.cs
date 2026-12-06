using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Cli;
using SharpPersistence.Migrator.Cli.Translators;
using SharpPersistence.Migrator.Cli.Ui;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Diffing;
using SharpPersistence.Migrator.EfCore.PostgreSql;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Tests;

public sealed class AuditRegressionTests
{
    [Fact]
    public void MultiBlockScriptWithConcurrently_IsDetectedAfterOuterTransactionStrip()
    {
        const string sql = """
            BEGIN;
            CREATE TABLE demo (id bigint PRIMARY KEY);
            COMMIT;
            CREATE INDEX CONCURRENTLY ix_demo_id ON demo (id);
            BEGIN;
            ALTER TABLE demo ADD COLUMN note text;
            COMMIT;
            """;

        var dialect = MigrationDialectRegistry.Get(SqlDialect.PostgreSql);
        var stripped = dialect.TryStripOuterTransaction(sql, out var innerSql);

        // Even if outer BEGIN/COMMIT were stripped, innerSql still has non-outer transaction control / CONCURRENTLY
        if (stripped)
        {
            Assert.True(DbMigrator.ContainsNonOuterTransactionalControl(innerSql));
        }
        else
        {
            Assert.True(DbMigrator.ContainsNonOuterTransactionalControl(sql));
        }
    }

    [Theory]
    [InlineData("BEGIN;")]
    [InlineData("BEGIN WORK;")]
    [InlineData("BEGIN TRANSACTION;")]
    [InlineData("BEGIN ISOLATION LEVEL SERIALIZABLE;")]
    [InlineData("START TRANSACTION;")]
    public void IsTransactionBeginStatement_RecognizesAllBeginVariants(string stmt)
    {
        Assert.True(DbMigrator.IsTransactionBeginStatement(stmt));
    }

    [Theory]
    [InlineData("COMMIT;")]
    [InlineData("COMMIT WORK;")]
    [InlineData("COMMIT TRANSACTION;")]
    [InlineData("END;")]
    [InlineData("END WORK;")]
    public void IsTransactionCommitStatement_RecognizesAllCommitVariants(string stmt)
    {
        Assert.True(DbMigrator.IsTransactionCommitStatement(stmt));
    }

    [Fact]
    public void WorkspaceEntityPropertyIndex_ResolvesMultiFileEntitiesWithoutPrefixCollision()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sp_idx_{Guid.NewGuid():N}");
        var entitiesDir = Path.Combine(tempDir, "Entities");
        var configsDir = Path.Combine(tempDir, "Configs");
        Directory.CreateDirectory(entitiesDir);
        Directory.CreateDirectory(configsDir);

        try
        {
            File.WriteAllText(Path.Combine(tempDir, "Demo.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            File.WriteAllText(Path.Combine(entitiesDir, "BudgetLine.cs"), """
                namespace Demo.Entities;
                public sealed class BudgetLine
                {
                    public string BudgetPeriod { get; set; } = string.Empty;
                }
                """);
            File.WriteAllText(Path.Combine(entitiesDir, "Budget.cs"), """
                namespace Demo.Entities;
                public sealed class Budget
                {
                    public char BudgetPeriod { get; set; }
                    public string Label { get; set; } = string.Empty;
                }
                """);

            var map = WorkspaceEntityPropertyIndex.Build(configsDir, Path.Combine(configsDir, "Out") + Path.DirectorySeparatorChar, ["Budget"]);

            Assert.NotNull(map);
            Assert.Equal("char", map![("Budget", "BudgetPeriod")]);
            Assert.Equal("string", map[("Budget", "Label")]);
            Assert.False(map.ContainsKey(("BudgetLine", "BudgetPeriod")));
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
    public void StandaloneSchemaDiffer_DropsChildForeignKeysBeforeDroppingParentAndChildTables()
    {
        var oldModel = new DatabaseModel
        {
            Tables =
            [
                new TableSchema
                {
                    EntityName = "Demo.Account",
                    TableName = "accounts",
                    PrimaryKey = new PrimaryKeySchema { Name = "pk_accounts", ColumnNames = ["id"], PropertyNames = ["Id"] },
                    Columns = [new ColumnSchema { ColumnName = "id", PropertyName = "Id", SqlType = "bigint", ClrTypeName = "long" }]
                },
                new TableSchema
                {
                    EntityName = "Demo.Voucher",
                    TableName = "vouchers",
                    PrimaryKey = new PrimaryKeySchema { Name = "pk_vouchers", ColumnNames = ["id"], PropertyNames = ["Id"] },
                    Columns =
                    [
                        new ColumnSchema { ColumnName = "id", PropertyName = "Id", SqlType = "bigint", ClrTypeName = "long" },
                        new ColumnSchema { ColumnName = "account_id", PropertyName = "AccountId", SqlType = "bigint", ClrTypeName = "long" }
                    ],
                    ForeignKeys =
                    [
                        new ForeignKeySchema
                        {
                            Name = "fk_vouchers_account_id",
                            DependentColumns = ["account_id"],
                            DependentProperties = ["AccountId"],
                            PrincipalEntityName = "Demo.Account",
                            PrincipalTable = "accounts",
                            PrincipalColumns = ["id"],
                            PrincipalProperties = ["Id"]
                        }
                    ]
                }
            ]
        };

        var oldJson = StandaloneSchemaDiffer.GenerateDiff(oldModel, null, SqlDialect.PostgreSql, interactiveRenamePrompt: false).UpdatedSnapshotJson;
        var diff = StandaloneSchemaDiffer.GenerateDiff(new DatabaseModel(), oldJson, SqlDialect.PostgreSql, interactiveRenamePrompt: false);

        Assert.True(diff.HasChanges);
        var dropFkIdx = diff.SqlScript.IndexOf("DROP CONSTRAINT", StringComparison.OrdinalIgnoreCase);
        var dropParentIdx = diff.SqlScript.IndexOf("DROP TABLE IF EXISTS \"accounts\"", StringComparison.OrdinalIgnoreCase);
        Assert.True(dropFkIdx >= 0, diff.SqlScript);
        Assert.True(dropParentIdx > dropFkIdx, $"Expected DROP CONSTRAINT before DROP TABLE \"accounts\". SQL:\n{diff.SqlScript}");
    }

    [Fact]
    public void StandaloneSchemaDiffer_DefersDropExtensionUntilAfterDependentTableDrops()
    {
        var oldModel = new DatabaseModel
        {
            Extensions = [new PostgresExtensionSchema("btree_gist")],
            Tables =
            [
                new TableSchema
                {
                    EntityName = "Demo.Slot",
                    TableName = "slots",
                    PrimaryKey = new PrimaryKeySchema { Name = "pk_slots", ColumnNames = ["id"], PropertyNames = ["Id"] },
                    Columns = [new ColumnSchema { ColumnName = "id", PropertyName = "Id", SqlType = "bigint", ClrTypeName = "long" }]
                }
            ]
        };

        var oldJson = StandaloneSchemaDiffer.GenerateDiff(oldModel, null, SqlDialect.PostgreSql, interactiveRenamePrompt: false).UpdatedSnapshotJson;
        var diff = StandaloneSchemaDiffer.GenerateDiff(new DatabaseModel(), oldJson, SqlDialect.PostgreSql, interactiveRenamePrompt: false);

        Assert.True(diff.HasChanges);
        var dropTableIdx = diff.SqlScript.IndexOf("DROP TABLE", StringComparison.OrdinalIgnoreCase);
        var dropExtIdx = diff.SqlScript.IndexOf("DROP EXTENSION", StringComparison.OrdinalIgnoreCase);
        Assert.True(dropTableIdx >= 0, diff.SqlScript);
        Assert.True(dropExtIdx > dropTableIdx, $"Expected DROP EXTENSION after DROP TABLE. SQL:\n{diff.SqlScript}");
    }

    [Theory]
    [InlineData(SqlDialect.PostgreSql, "VALIDATE CONSTRAINT")]
    [InlineData(SqlDialect.Oracle, "ENABLE VALIDATE")]
    public void StandaloneSchemaDiffer_EmitsValidateConstraintOp_WhenFkAndCheckConstraintBecomeValidated(
        SqlDialect dialect,
        string expectedSqlFragment)
    {
        static DatabaseModel BuildModel(bool isNotValid) => new()
        {
            Tables =
            [
                new TableSchema
                {
                    EntityName = "Demo.Customer",
                    TableName = "customers",
                    PrimaryKey = new PrimaryKeySchema { Name = "pk_customers", ColumnNames = ["id"], PropertyNames = ["Id"] },
                    Columns = [new ColumnSchema { ColumnName = "id", PropertyName = "Id", SqlType = "bigint", ClrTypeName = "long" }]
                },
                new TableSchema
                {
                    EntityName = "Demo.Order",
                    TableName = "orders",
                    PrimaryKey = new PrimaryKeySchema { Name = "pk_orders", ColumnNames = ["id"], PropertyNames = ["Id"] },
                    Columns =
                    [
                        new ColumnSchema { ColumnName = "id", PropertyName = "Id", SqlType = "bigint", ClrTypeName = "long" },
                        new ColumnSchema { ColumnName = "customer_id", PropertyName = "CustomerId", SqlType = "bigint", ClrTypeName = "long" },
                        new ColumnSchema { ColumnName = "amount", PropertyName = "Amount", SqlType = "bigint", ClrTypeName = "long" }
                    ],
                    ForeignKeys =
                    [
                        new ForeignKeySchema
                        {
                            Name = "fk_orders_customer",
                            DependentColumns = ["customer_id"],
                            PrincipalEntityName = "Demo.Customer",
                            PrincipalTable = "customers",
                            PrincipalColumns = ["id"],
                            IsNotValid = isNotValid
                        }
                    ],
                    CheckConstraints =
                    [
                        new CheckConstraintSchema
                        {
                            Name = "ck_orders_amount",
                            Sql = "\"amount\" > 0",
                            IsNotValid = isNotValid
                        }
                    ]
                }
            ]
        };

        var phase1 = StandaloneSchemaDiffer.GenerateDiff(BuildModel(isNotValid: true), null, dialect, interactiveRenamePrompt: false);
        var phase2 = StandaloneSchemaDiffer.GenerateDiff(BuildModel(isNotValid: false), phase1.UpdatedSnapshotJson, dialect, interactiveRenamePrompt: false);

        Assert.True(phase2.HasChanges, "Expected ValidateConstraintOp changes when flipping IsNotValid from true to false.");
        Assert.Contains(expectedSqlFragment, phase2.SqlScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("fk_orders_customer", phase2.SqlScript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ck_orders_amount", phase2.SqlScript, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DROP CONSTRAINT", phase2.SqlScript, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SchemaFinalizer_HasConversionStringEnum_AndOracleTimeSpanLiteral_FormatAccurately()
    {
        var pgLit = SchemaFinalizer.FormatDefaultLiteral(
            TestRole.Admin,
            SqlDialect.PostgreSql,
            new Dictionary<string, PostgresEnumSchema>(),
            valueConverter: null,
            providerClrType: typeof(string));
        Assert.Equal("'Admin'", pgLit);

        var oracleTs = SchemaFinalizer.FormatDefaultLiteral(
            TimeSpan.FromHours(1),
            SqlDialect.Oracle,
            new Dictionary<string, PostgresEnumSchema>());
        Assert.Contains("DAY(8) TO SECOND(7)", oracleTs, StringComparison.Ordinal);
    }

    [Fact]
    public void CircularFkDeferredUndoPatch_MatchesMainPostChecksum_AndRenameResumeCrashRecoveryWorks()
    {
        var dialect = MigrationDialectRegistry.Get(SqlDialect.PostgreSql);
        var model = new DatabaseModel
        {
            Dialect = SqlDialect.PostgreSql,
            Tables =
            [
                new TableSchema
                {
                    Schema = "public",
                    TableName = "depts",
                    EntityName = "Depts",
                    Columns = [new ColumnSchema { ColumnName = "id", PropertyName = "Id", SqlType = "bigint", ClrTypeName = "long" }],
                    ForeignKeys =
                    [
                        new ForeignKeySchema
                        {
                            Name = "fk_depts_lead",
                            DependentColumns = ["id"],
                            PrincipalEntityName = "Emps",
                            PrincipalTable = "emps",
                            PrincipalColumns = ["id"],
                            IsCircular = true
                        }
                    ]
                }
            ]
        };

        var fullJson = SnapshotJsonSerializer.SerializeSnapshot(model);
        var midJson = UndoSnapshotPatchBuilder.RemoveForeignKeysFromSnapshot(
            fullJson,
            [new AddForeignKeyOp("public", "depts", model.Tables[0].ForeignKeys[0])],
            dialect);

        var mainPatch = UndoSnapshotPatchBuilder.BuildRegistryPatch(
            Guid.CreateVersion7(), "OrgRegistry", null, midJson, "CREATE TABLE ...", null, dialect);
        var deferredPatch = UndoSnapshotPatchBuilder.BuildRegistryPatch(
            Guid.CreateVersion7(), "OrgRegistry", midJson, fullJson, "ALTER TABLE ... ADD CONSTRAINT ...", null, dialect);

        var afterDeferredUndo = UndoSnapshotPatchBuilder.ApplyPatchInMemory(deferredPatch, fullJson, dialect);
        Assert.NotNull(afterDeferredUndo);
        Assert.Equal(mainPatch.PostSnapshotChecksum, SnapshotJsonSerializer.ComputeSha256(afterDeferredUndo!));

        // Crash recovery when snapshot already moved to RenamedFromSnapshot path
        var tmpDir = Path.Combine(Path.GetTempPath(), $"sp_undo_crash_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var oldPath = Path.Combine(tmpDir, "OldReg.json");
            File.WriteAllText(oldPath, fullJson);
            var renamePatch = new UndoSnapshotPatch
            {
                ScriptId = Guid.CreateVersion7().ToString("N"),
                SnapshotName = "NewReg",
                SnapshotExistedBefore = true,
                RenamedFromSnapshot = "OldReg"
            };
            UndoSnapshotPatchBuilder.ApplyPatch(renamePatch, tmpDir, dialect);
            Assert.Equal(fullJson, File.ReadAllText(oldPath));
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void EfCoreConfigTranslator_SupportsTwoArgHasIndexHasOperators_AndPreservesToTableTrivia()
    {
        const string input = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            namespace Demo.Configs;

            public class Item { public long Id { get; set; } public string Name { get; set; } = ""; }

            public class ItemConfig : IEntityTypeConfiguration<Item>
            {
                public void Configure(EntityTypeBuilder<Item> builder)
                {
                    // Leading comment before ToTable
                    builder.ToTable("items", "sales", t => t.HasComment("kept"));
                    builder.HasIndex(x => x.Name, "ix_items_name").HasOperators("gin_trgm_ops");
                }
            }
            """;

        var result = EfCoreConfigTranslator.TranslateSource(input);
        Assert.NotNull(result);
        Assert.Contains("// Leading comment before ToTable", result.TranslatedSource);
        Assert.Contains(".HasOperator(\"gin_trgm_ops\")", result.TranslatedSource);
    }

    [Fact]
    public void PostgresAndOracleValidateNotNull_IncludeFallbackForRenamedColumns()
    {
        var oldCol = new ColumnSchema { ColumnName = "region", SqlType = "text", IsNullable = false, IsNotValid = true };
        var newCol = new ColumnSchema { ColumnName = "region", SqlType = "text", IsNullable = false, IsNotValid = false };

        var pgSql = MigrationDialectRegistry.Get(SqlDialect.PostgreSql)
            .CreateDdlGenerator()
            .GenerateSql([new AlterColumnOp("public", "orders", oldCol, newCol)]);
        Assert.Contains("contype = 'n'", pgSql);

        var oraOld = new ColumnSchema { ColumnName = "REGION", SqlType = "NVARCHAR2(50)", IsNullable = false, IsNotValid = true };
        var oraNew = new ColumnSchema { ColumnName = "REGION", SqlType = "NVARCHAR2(50)", IsNullable = false, IsNotValid = false };
        var oraSql = MigrationDialectRegistry.Get(SqlDialect.Oracle)
            .CreateDdlGenerator()
            .GenerateSql([new AlterColumnOp(null, "ORDERS", oraOld, oraNew)]);
        Assert.Contains("USER_CONS_COLUMNS", oraSql);
        Assert.Contains("CONSTRAINT_NAME LIKE 'NN\\_%'", oraSql);
    }

    [Fact]
    public void SourceFileEnumerator_DoesNotSkipSiblingDirectoryWithMatchingPrefix()
    {
        var root = Path.Combine(Path.GetTempPath(), $"sp_enum_{Guid.NewGuid():N}");
        var excluded = Path.Combine(root, "Migrations");
        var sibling = Path.Combine(root, "MigrationsOld");
        Directory.CreateDirectory(excluded);
        Directory.CreateDirectory(sibling);
        try
        {
            File.WriteAllText(Path.Combine(excluded, "Excluded.cs"), "// x");
            var kept = Path.Combine(sibling, "Kept.cs");
            File.WriteAllText(kept, "// ok");

            var files = Cli.Config.SourceFileEnumerator.EnumerateFiles(root, "*.cs", excluded).ToList();
            Assert.Contains(kept, files);
            Assert.DoesNotContain(Path.Combine(excluded, "Excluded.cs"), files);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ScriptRepairService_AvoidsDollarDollarCollision_WhenSqlContainsDollarDollar()
    {
        var stmt = new Cli.Ui.UiDdlStatementDto(
            0, "ADD", "Constraint", "sales", "orders", "ck_orders_note", "ck_orders_note",
            "ALTER TABLE \"sales\".\"orders\" ADD CONSTRAINT \"ck_orders_note\" CHECK (note <> $$bad$$);");

        var wrapped = Cli.ScriptRepairService.EnsureIdempotentSql(stmt, SqlDialect.PostgreSql);
        Assert.StartsWith("DO $sp_repair$", wrapped);
        Assert.Contains("END $sp_repair$;", wrapped);
    }

    [Fact]
    public void PartitionGlobalSql_HandlesAddEnumValueAndDropType_WithoutNestedBeginCommit()
    {
        var opts = new Configuration.DbMigratorOptions { Dialect = SqlDialect.PostgreSql };
        var dialect = MigrationDialectRegistry.Get(SqlDialect.PostgreSql);
        var gen = new MigrationScriptGenerator(opts, dialect, new MigrationScriptStore(opts));

        var sql = dialect.CreateDdlGenerator().GenerateSql(
        [
            new AddEnumValueOp("public", "order_status", "Archived"),
            new DropEnumOp("public", "legacy_status")
        ]);

        var (preSql, deferredDropSql) = gen.PartitionGlobalSql(sql);

        Assert.Contains("ADD VALUE IF NOT EXISTS 'Archived'", preSql);
        Assert.DoesNotContain("BEGIN;\r\nBEGIN;", preSql);
        Assert.DoesNotContain("BEGIN;\nBEGIN;", preSql);
        Assert.Equal(1, preSql.Split("BEGIN;", StringSplitOptions.None).Length - 1);
        Assert.Equal(1, preSql.Split("COMMIT;", StringSplitOptions.None).Length - 1);
        Assert.Contains("DROP TYPE IF EXISTS", deferredDropSql);
        Assert.Equal(1, deferredDropSql.Split("BEGIN;", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void SqlScriptDependencyAnalyzer_OrdersDropBeforeLaterRecreate_WithoutCycle()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"sp_dep_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            RunlistScriptEntry MakeScript(string ts, string name, string sql)
            {
                var id = Guid.CreateVersion7();
                var path = Path.Combine(dir, $"{id:N}_{ts}_{name}.sql");
                File.WriteAllText(path, sql);
                return new RunlistScriptEntry(id, "SalesRegistry", Path.GetFileName(path), path);
            }

            var s1Create = MakeScript("20260101000001", "create_t", "CREATE TABLE \"public\".\"items\" (\"id\" bigint PRIMARY KEY);");
            var s2Alter = MakeScript("20260101000002", "alter_t", "ALTER TABLE \"public\".\"items\" ADD COLUMN \"a\" text;");
            var s3Drop = MakeScript("20260101000003", "drop_t", "DROP TABLE \"public\".\"items\";");
            var s4Recreate = MakeScript("20260101000004", "recreate_t", "CREATE TABLE \"public\".\"items\" (\"id\" bigint PRIMARY KEY);");
            var s5AlterNew = MakeScript("20260101000005", "alter_new_t", "ALTER TABLE \"public\".\"items\" ADD COLUMN \"b\" text;");

            var sorted = SqlScriptDependencyAnalyzer.SortByDependenciesAndTimestamp(
                [s5AlterNew, s3Drop, s4Recreate, s1Create, s2Alter],
                []);

            var order = sorted.Select(s => s.Id).ToList();
            Assert.True(order.IndexOf(s1Create.Id) < order.IndexOf(s2Alter.Id));
            Assert.True(order.IndexOf(s2Alter.Id) < order.IndexOf(s3Drop.Id));
            Assert.True(order.IndexOf(s3Drop.Id) < order.IndexOf(s4Recreate.Id));
            Assert.True(order.IndexOf(s4Recreate.Id) < order.IndexOf(s5AlterNew.Id));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SqlTransactionScanner_SqlDdlPatterns_And_OracleInParams_HandleAtomicDollarAndColonPrefixes()
    {
        Assert.False(DbMigrator.ContainsNonOuterTransactionalControl("""
            CREATE FUNCTION demo_fn() RETURNS integer
            LANGUAGE SQL
            BEGIN ATOMIC
                RETURN 1;
            END;
            """));

        var stmts = SqlDdlPatterns.EnumerateSanitizedStatements([
            """
            DO $$
            BEGIN
                EXECUTE 'SELECT 1; SELECT 2';
            END
            $$;
            CREATE TABLE "sales"."orders" ("id" bigint PRIMARY KEY);
            """
        ]).ToList();
        Assert.Contains(stmts, s => s.Contains("CREATE TABLE", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(stmts, s => s.Contains("SELECT 2", StringComparison.OrdinalIgnoreCase));

        var pgDdls = SharpPersistence.Migrator.Cli.Ui.UiDdlCatalogChecker.ParseScriptDdls(
            "CREATE TABLE sales.Orders (Id bigint);",
            SqlDialect.PostgreSql);
        Assert.Contains(pgDdls, d => d.ObjectType == "Table" && d.Schema == "sales" && d.ObjectName == "orders");
    }

    [Fact]
    public void TargetLoadContext_ResolvesSharedContractAssembly_WhenRequestedVersionIsHigherThanHost()
    {
        var alc = new SharpPersistence.Migrator.Cli.TargetAssemblyLoader.TargetLoadContext(
            typeof(SharpPersistence.Migrator.Cli.TargetAssemblyLoader).Assembly.Location);

        var requested = new System.Reflection.AssemblyName("SharpPersistence.Migrator.Oracle")
        {
            Version = new Version(99, 0, 0, 0)
        };

        var loaded = alc.LoadFromAssemblyName(requested);

        Assert.Equal("SharpPersistence.Migrator.Oracle", loaded.GetName().Name);
        Assert.Same(
            System.Runtime.Loader.AssemblyLoadContext.Default,
            System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(loaded));
    }

    [Fact]
    public void OracleDialect_HandlesNoValidateGuards_SearchConditionRollback_And_CacheOne()
    {
        var gen = new OracleDialectGenerator();
        var oldNullable = new ColumnSchema { PropertyName = "Code", ColumnName = "CODE", ClrTypeName = "string", SqlType = "NVARCHAR2(20)", IsNullable = true };
        var newNoValidate = new ColumnSchema { PropertyName = "Code", ColumnName = "CODE", ClrTypeName = "string", SqlType = "NVARCHAR2(20)", IsNullable = false, IsNotValid = true };

        var addNoValidateSql = gen.GenerateSql([new AlterColumnOp("APP", "ITEMS", oldNullable, newNoValidate)]);
        Assert.Contains("FROM ALL_CONSTRAINTS WHERE OWNER = 'APP' AND TABLE_NAME = 'ITEMS' AND CONSTRAINT_NAME = 'NN_ITEMS_CODE'", addNoValidateSql);
        Assert.Contains("IF v_cnt = 0 THEN", addNoValidateSql);

        var rollbackSql = gen.GenerateSql([new AlterColumnOp("APP", "ITEMS", newNoValidate, oldNullable)]);
        Assert.Contains("SELECT c.CONSTRAINT_NAME, c.SEARCH_CONDITION", rollbackSql);
        Assert.Contains("UPPER(TRIM(r.SEARCH_CONDITION)) LIKE '%IS NOT NULL'", rollbackSql);

        var idCol = new ColumnSchema
        {
            PropertyName = "Id",
            ColumnName = "ID",
            ClrTypeName = "long",
            SqlType = "NUMBER(19)",
            IsNullable = false,
            IdentityStrategy = IdentityGenerationStrategy.ByDefault,
            IdentityOptions = new IdentityColumnOptions { StartValue = 1, IncrementBy = 1, NumbersToCache = 1 }
        };
        var createTableSql = gen.GenerateSql([new CreateTableOp(new TableSchema { EntityName = "Items", TableName = "ITEMS", Columns = [idCol] })]);
        Assert.Contains("NOCACHE", createTableSql);
        Assert.DoesNotContain("CACHE 1", createTableSql);
    }

    [Fact]
    public void PostgresAndOracleSplitters_HandleEscapeStrings_NqAltQuotes_DoComments_And_CompoundExclusions()
    {
        var pgDialect = new PostgresMigrationDialect();
        var pgStmts = pgDialect.SplitTopLevelStatements("UPDATE notes SET body = E'it\\'s; done'; CREATE INDEX CONCURRENTLY ix_notes ON notes (id);").ToList();
        Assert.Equal(2, pgStmts.Count);
        Assert.Contains("E'it\\'s; done'", pgStmts[0]);

        var oraStmts = OracleMigrationDialect.SplitStatements("INSERT INTO notes VALUES (nq'[it's; ok]');\nINSERT INTO notes VALUES ('done');").ToList();
        Assert.Equal(2, oraStmts.Count);
        Assert.Contains("nq'[it's; ok]'", oraStmts[0]);

        var doDdls = SharpPersistence.Migrator.Cli.Ui.UiDdlCatalogChecker.ParseScriptDdls("""
            DO $$
            BEGIN
                -- don't fail if already exists;
                /* nested /* 'quote'; */ comment */
                ALTER TABLE "public"."orders" ADD CONSTRAINT "ck_orders_total" CHECK ("total" > 0);
            END $$;
            """, SqlDialect.PostgreSql);
        Assert.Contains(doDdls, d => d.ObjectType == "Constraint" && d.ObjectName == "ck_orders_total");

        var pgGen = new PostgresDialectGenerator();
        var ex = new ExclusionConstraintSchema
        {
            Name = "ex_orders_expr",
            Method = "gist",
            Elements = [new ExclusionConstraintElementSchema { ExpressionSql = "(a + b) + (c + d)", Operator = "=" }]
        };
        var exSql = pgGen.GenerateSql([new AddExclusionConstraintOp("public", "orders", ex)]);
        Assert.Contains("EXCLUDE USING gist (((a + b) + (c + d)) WITH =)", exSql);
    }

    [Fact]
    public void SolutionProjectScanner_IgnoresCharLiteralQuote_WhenStrippingComments()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"sp_scan_char_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var csprojPath = Path.Combine(dir, "App.csproj");
            File.WriteAllText(csprojPath, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><OutputType>Exe</OutputType></PropertyGroup>
                  <ItemGroup><PackageReference Include="SharpPersistence.Migrator" /></ItemGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(dir, "Program.cs"), """
                class Helper { bool IsQuote(char c) => c == '"'; }
                // .AddDbMigrator(opt => { });
                """);

            var slnDir = Path.Combine(dir, "sln");
            Directory.CreateDirectory(slnDir);
            var slnPath = Path.Combine(slnDir, "Test.sln");
            File.WriteAllText(slnPath, $$"""
                Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "App", "..\App.csproj", "{11111111-1111-1111-1111-111111111111}"
                EndProject
                """);

            var discovered = SharpPersistence.Migrator.Cli.Config.SolutionProjectScanner.ScanSolution(slnDir);
            Assert.False(Assert.Single(discovered).IsMigratorRoot);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class OwnedOwnerAddr { public string City { get; set; } = string.Empty; }
    private sealed class OwnedOwnerEntity { public long Id { get; set; } public OwnedOwnerAddr Address { get; set; } = new(); }
    private sealed class MismatchedOwnedProjection { public long Id { get; set; } public string? Address { get; set; } }

    private sealed class MismatchedOwnedRegistry : SharpPersistence.Migrator.Abstractions.IEntityRegistry
    {
        public void Configure(SharpPersistence.Migrator.Abstractions.IEntityRegistryBuilder builder)
        {
            builder.Entity<OwnedOwnerEntity>(e =>
            {
                e.HasKey(x => x.Id);
                e.OwnsOne(x => x.Address);
            });
        }
    }

    private sealed class MismatchedProjectionDbContext(
        Microsoft.EntityFrameworkCore.DbContextOptions<MismatchedProjectionDbContext> options,
        DatabaseModel schema) : Microsoft.EntityFrameworkCore.DbContext(options)
    {
        protected override void OnModelCreating(Microsoft.EntityFrameworkCore.ModelBuilder modelBuilder)
        {
            modelBuilder.ApplyDatabaseModelForPostgreSql(schema, [typeof(MismatchedOwnedProjection)]);
        }
    }

    [Fact]
    public void EfCoreModelBridge_ReplacedProjection_IgnoresOwnedNavigationWithMismatchedClrType()
    {
        var opts = new DbMigratorOptionsBuilder()
            .UsePostgreSql(static () => throw new NotSupportedException())
            .AddRegistry<MismatchedOwnedRegistry>()
            .ReplaceEntityTypes(r => r.Replace<MismatchedOwnedProjection, OwnedOwnerEntity>())
            .Build();

        var schema = SchemaScanner.ScanRegistries(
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

        var dbOptions = new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<MismatchedProjectionDbContext>()
            .UseNpgsql("Host=localhost;Database=unused")
            .Options;

        using var ctx = new MismatchedProjectionDbContext(dbOptions, schema);
        var et = ctx.Model.FindEntityType(typeof(MismatchedOwnedProjection));
        Assert.NotNull(et);
        Assert.Empty(et.GetNavigations());
    }

    [Fact]
    public void PostgresDialect_TryStripOuterTransaction_HandlesTrailingLineComments()
    {
        const string sql = """
            BEGIN; -- start migration
            CREATE TABLE demo (id bigint PRIMARY KEY);
            COMMIT; -- end migration
            """;

        var dialect = MigrationDialectRegistry.Get(SqlDialect.PostgreSql);
        var stripped = dialect.TryStripOuterTransaction(sql, out var innerSql);

        Assert.True(stripped);
        Assert.Contains("CREATE TABLE demo", innerSql, StringComparison.Ordinal);
        Assert.DoesNotContain("BEGIN;", innerSql, StringComparison.Ordinal);
        Assert.DoesNotContain("COMMIT;", innerSql, StringComparison.Ordinal);
    }

    [Fact]
    public void SqlDdlPatterns_HandlesBracketInsideStringAfterConcatInsideArray()
    {
        const string sql = "SELECT ARRAY['a' || '[b'] FROM orders; DROP TABLE legacy_tbl;";
        var stripped = SqlDdlPatterns.StripCommentsAndLiterals(sql);

        Assert.Contains("DROP TABLE legacy_tbl", stripped, StringComparison.Ordinal);
        Assert.DoesNotContain("[b", stripped, StringComparison.Ordinal);
    }

    private sealed class KeylessAuditEntity { public string Code { get; set; } = string.Empty; }
    private sealed class OwnedIncludeAddr { public string City { get; set; } = string.Empty; public string Zip { get; set; } = string.Empty; }
    private sealed class OwnedIncludeOwner { public long Id { get; set; } public OwnedIncludeAddr Addr { get; set; } = new(); }
    private sealed class IndexerSourceEntity { public long Id { get; set; } public string Name { get; set; } = string.Empty; }
    private sealed class IndexerProjectionEntity
    {
        public long Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string this[int i] => Name;
        public string this[string k] => Name;
    }

    private sealed class BridgeEdgeCasesRegistry : SharpPersistence.Migrator.Abstractions.IEntityRegistry
    {
        public void Configure(SharpPersistence.Migrator.Abstractions.IEntityRegistryBuilder builder)
        {
            builder.Entity<KeylessAuditEntity>(e => e.Property(x => x.Code));
            builder.Entity<OwnedIncludeOwner>(e =>
            {
                e.HasKey(x => x.Id);
                e.OwnsOne(x => x.Addr, o =>
                {
                    o.HasIndex(a => a.City).IncludeProperties(x => x.Addr.Zip);
                });
            });
            builder.Entity<IndexerSourceEntity>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.Name);
            });
        }
    }

    private sealed class BridgeEdgeCasesDbContext(
        Microsoft.EntityFrameworkCore.DbContextOptions<BridgeEdgeCasesDbContext> options,
        DatabaseModel schema) : Microsoft.EntityFrameworkCore.DbContext(options)
    {
        protected override void OnModelCreating(Microsoft.EntityFrameworkCore.ModelBuilder modelBuilder)
        {
            modelBuilder.ApplyDatabaseModelForPostgreSql(
                schema,
                [typeof(KeylessAuditEntity), typeof(OwnedIncludeOwner), typeof(IndexerProjectionEntity)]);
        }
    }

    [Fact]
    public void EfCoreModelBridge_HandlesKeylessEntity_OwnedIncludeIndex_AndOverloadedIndexers()
    {
        var opts = new DbMigratorOptionsBuilder()
            .UsePostgreSql(static () => throw new NotSupportedException())
            .AddRegistry<BridgeEdgeCasesRegistry>()
            .ReplaceEntityTypes(r => r.Replace<IndexerProjectionEntity, IndexerSourceEntity>())
            .Build();

        var schema = SchemaScanner.ScanRegistries(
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

        var dbOptions = new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<BridgeEdgeCasesDbContext>()
            .UseNpgsql("Host=localhost;Database=unused")
            .Options;

        using var ctx = new BridgeEdgeCasesDbContext(dbOptions, schema);

        var keylessType = ctx.Model.FindEntityType(typeof(KeylessAuditEntity));
        Assert.NotNull(keylessType);
        Assert.Null(keylessType.FindPrimaryKey());

        var ownedNav = ctx.Model.FindEntityType(typeof(OwnedIncludeOwner))?.FindNavigation(nameof(OwnedIncludeOwner.Addr));
        Assert.NotNull(ownedNav);
        Assert.NotEmpty(ownedNav.TargetEntityType.GetIndexes());

        var projType = ctx.Model.FindEntityType(typeof(IndexerProjectionEntity));
        Assert.NotNull(projType);
        Assert.NotNull(projType.FindProperty(nameof(IndexerProjectionEntity.Name)));
    }

    private sealed class FilteredOwnerEntity
    {
        public long Id { get; set; }
        public bool IsDeleted { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    private sealed class FilteredTwinEntity
    {
        public long Id { get; set; }
        public bool IsDeleted { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    private sealed class FilteredOwnerRegistry : SharpPersistence.Migrator.Abstractions.IEntityRegistry
    {
        public void Configure(SharpPersistence.Migrator.Abstractions.IEntityRegistryBuilder builder)
        {
            builder.Entity<FilteredOwnerEntity>(e =>
            {
                e.HasKey(x => x.Id);
                e.HasQueryFilter(x => !x.IsDeleted);
            });
        }
    }

    private sealed class FilteredTwinDbContext(
        Microsoft.EntityFrameworkCore.DbContextOptions<FilteredTwinDbContext> options,
        DatabaseModel schema) : Microsoft.EntityFrameworkCore.DbContext(options)
    {
        protected override void OnModelCreating(Microsoft.EntityFrameworkCore.ModelBuilder modelBuilder)
        {
            modelBuilder.ApplyDatabaseModelForPostgreSql(schema, [typeof(FilteredTwinEntity)]);
        }
    }

    [Fact]
    public void EfCoreModelBridge_ReplacedProjection_RebindsQueryFilter()
    {
        var opts = new DbMigratorOptionsBuilder()
            .UsePostgreSql(static () => throw new NotSupportedException())
            .AddRegistry<FilteredOwnerRegistry>()
            .ReplaceEntityTypes(r => r.Replace<FilteredTwinEntity, FilteredOwnerEntity>())
            .Build();

        var schema = SchemaScanner.ScanRegistries(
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

        var dbOptions = new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<FilteredTwinDbContext>()
            .UseNpgsql("Host=localhost;Database=unused")
            .Options;

        using var ctx = new FilteredTwinDbContext(dbOptions, schema);
        var et = ctx.Model.FindEntityType(typeof(FilteredTwinEntity));
        Assert.NotNull(et);
        Assert.NotEmpty(et.GetDeclaredQueryFilters());
    }

    [Fact]
    public void PostgresDialectGenerator_ValidatesOperatorSyntax_AndUsesFormatArgForRenameSchema()
    {
        var generator = new PostgresDialectGenerator();

        var exConstraint = new ExclusionConstraintSchema
        {
            Name = "ex_slots",
            Method = "gist",
            Elements =
            [
                new ExclusionConstraintElementSchema
                {
                    ColumnName = "room_id",
                    Operator = "OPERATOR(pg_catalog.=)) WHERE (true"
                }
            ]
        };

        Assert.Throws<ArgumentException>(() => generator.GenerateSql([new AddExclusionConstraintOp(null, "slots", exConstraint)]));

        var renameSql = generator.GenerateSql([new RenameTableOp("sales%2026", "orders%1", null, "orders%1")]);
        Assert.Contains("EXECUTE format('ALTER TABLE %I.%I SET SCHEMA %I', 'sales%2026', 'orders%1', current_schema());", renameSql, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MigrationScriptStore_ComputeFileSha256Async_MatchesStringHashAcrossBomAndLineEndings()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"sp_sha_{Guid.NewGuid():N}.sql");
        try
        {
            const string body = "CREATE TABLE t1 (id bigint);\r\nCREATE TABLE t2 (id bigint);\rCREATE TABLE t3 (id bigint);\n";
            var utf8WithBom = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
            await File.WriteAllTextAsync(tempFile, body, utf8WithBom, TestContext.Current.CancellationToken);

            var expected = MigrationScriptStore.ComputeSha256(body);
            var actual = await MigrationScriptStore.ComputeFileSha256Async(tempFile, TestContext.Current.CancellationToken);
            Assert.Equal(expected, actual);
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
    public void DbMigrator_TryParseConcurrentIndexTarget_ExtractsTableSchemaAndIndexName()
    {
        Assert.True(DbMigrator.TryParseConcurrentIndexTarget(
            "CREATE UNIQUE INDEX CONCURRENTLY IF NOT EXISTS \"IX_Orders_Code\" ON ONLY \"sales\".\"orders\" (\"code\");",
            out var schema,
            out var indexName));
        Assert.Equal("sales", schema);
        Assert.Equal("IX_Orders_Code", indexName);

        Assert.True(DbMigrator.TryParseConcurrentIndexTarget(
            "CREATE INDEX CONCURRENTLY ix_orders_id ON orders (id);",
            out var defaultSchema,
            out var unquotedIndex));
        Assert.Null(defaultSchema);
        Assert.Equal("ix_orders_id", unquotedIndex);
    }

    [Fact]
    public void DbMigrator_FormatSqlSnippet_PreservesLinesWithNumbersAndTruncatesLongStatements()
    {
        var snippet = DbMigrator.FormatSqlSnippet("DECLARE\r\n    v_cnt NUMBER := 0;\nBEGIN\n    EXECUTE IMMEDIATE 'CREATE INDEX ix_test ON t (c)';\nEND;");
        var lines = snippet.Split(Environment.NewLine);
        Assert.Equal(5, lines.Length);
        Assert.Equal("  1: DECLARE", lines[0]);
        Assert.Equal("  2:     v_cnt NUMBER := 0;", lines[1]);
        Assert.Equal("  5: END;", lines[4]);

        var longSql = new string('A', 300);
        var truncated = DbMigrator.FormatSqlSnippet(longSql, maxLength: 20);
        Assert.Equal("  1: " + new string('A', 15) + "...", truncated);
    }

    [Fact]
    public async Task DbMigrator_ExecuteScriptWithHistoryActionAsync_CapturesStatementNumberAndFormattedSqlOnFailure()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddDbMigrator(opt => opt.UseOracle(() => throw new NotSupportedException()));
        await using var sp = services.BuildServiceProvider();
        var migrator = (DbMigrator)sp.GetRequiredService<IDbMigrator>();

        await using var fakeConn = new FailingOnSecondCommandConnection();
        const string script = "CREATE TABLE t1 (id NUMBER(19));\n/\nCREATE UNIQUE INDEX uq_t1 ON t1 (code);\n/";

        var ex = await Assert.ThrowsAsync<DbMigrator.StatementExecutionException>(() =>
            migrator.ExecuteScriptWithHistoryActionAsync(
                fakeConn,
                script,
                (_, _) => Task.CompletedTask,
                TestContext.Current.CancellationToken));

        Assert.Equal(2, ex.StatementNumber);
        Assert.Contains("  1: CREATE UNIQUE INDEX uq_t1 ON t1 (code)", ex.SqlSnippet, StringComparison.Ordinal);
        Assert.IsType<InvalidOperationException>(ex.InnerException);
        Assert.Contains("ORA-01408", ex.InnerException!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OracleLiveSchemaReader_TryUnwrapOracleSimpleColumn_ValidatesEscapedQuotes()
    {
        Assert.True(OracleLiveSchemaReader.TryUnwrapOracleSimpleColumn("\"EMAIL\"", out var col1));
        Assert.Equal("EMAIL", col1);

        Assert.True(OracleLiveSchemaReader.TryUnwrapOracleSimpleColumn("\"COL\"\"NAME\"", out var col2));
        Assert.Equal("COL\"NAME", col2);

        Assert.True(OracleLiveSchemaReader.TryUnwrapOracleSimpleColumn("email", out var col3));
        Assert.Equal("EMAIL", col3);

        Assert.False(OracleLiveSchemaReader.TryUnwrapOracleSimpleColumn("\"A\"\"B\" || \"C\"\"D\"", out _));
        Assert.False(OracleLiveSchemaReader.TryUnwrapOracleSimpleColumn("\"A\" || \"B\"", out _));
        Assert.False(OracleLiveSchemaReader.TryUnwrapOracleSimpleColumn("LOWER(\"EMAIL\")", out _));
    }

    [Fact]
    public async Task UiDataService_WhenSchemaScanFails_StillStartsAndDoctorReportsErrors()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sp-ui-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
            services.AddDbMigrator(opt => opt
                .UseOracle(() => throw new NotSupportedException())
                .UseRootPath(tempRoot)
                .AddRegistry<DuplicateIndexUiTestRegistry>());
            await using var sp = services.BuildServiceProvider();
            var migrator = (DbMigrator)sp.GetRequiredService<IDbMigrator>();
            var context = new SharpPersistence.Migrator.Cli.LoadedMigrationContext(
                ServiceScopeOwner: null,
                Manager: migrator,
                RootPath: tempRoot,
                HostName: "TestHost",
                StartupProjectDisplayPath: "TestHost.csproj",
                BootstrapSource: "Test");

            var uiService = new SharpPersistence.Migrator.Cli.Ui.UiDataService(context);
            Assert.False(string.IsNullOrWhiteSpace(uiService.ScanError));

            var overview = uiService.BuildOverview();
            Assert.Equal(uiService.ScanError, overview.ScanError);
            Assert.Equal(1, overview.TotalEntities);
            var reg = Assert.Single(overview.Registries);
            var table = Assert.Single(reg.Tables);
            Assert.Equal("DUP_UI_TEST", table.TableName);

            var doctor = await uiService.BuildDoctorAsync(checkDatabase: false, TestContext.Current.CancellationToken);
            Assert.True(doctor.ErrorCount >= 1);
            Assert.Contains(
                doctor.RegistryReports.SelectMany(r => r.Items),
                item => item.Severity == "Error" && item.Message.Contains("UK_DUP_PK", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AsyncDesignTimeDbMigratorFactory_ConfiguresAsynchronouslyAndDisposesWithScopeOwner()
    {
        var factory = new AsyncDisposableTestFactory();
        var optionsBuilder = new DbMigratorOptionsBuilder();
        await factory.ConfigureAsync(optionsBuilder, [], TestContext.Current.CancellationToken);

        Assert.True(factory.Configured);

        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddDbMigrator(optionsBuilder);
        var provider = services.BuildServiceProvider();

        var mgr = provider.GetRequiredService<IDbMigrator>();
        Assert.NotNull(mgr);

        var owner = SharpPersistence.Migrator.Cli.TargetAssemblyLoader.WrapScopeOwner(provider, factory);
        await SharpPersistence.Migrator.Cli.TargetAssemblyLoader.DisposeAsync(owner);

        Assert.True(factory.Disposed);
    }

    [Fact]
    public async Task DiagnoseAsync_ReportsProgressPhases()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sp-progress-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
            services.AddDbMigrator(opt => opt
                .UseOracle(() => throw new NotSupportedException())
                .UseRootPath(tempRoot)
                .AddRegistry<DuplicateIndexUiTestRegistry>());
            await using var sp = services.BuildServiceProvider();
            var migrator = (DbMigrator)sp.GetRequiredService<IDbMigrator>();

            var phases = new List<string>();
            var progress = new SyncTestProgress(phases.Add);

            var report = await migrator.DiagnoseAsync(
                registryFilter: null,
                checkDatabase: false,
                progress: progress,
                ct: TestContext.Current.CancellationToken);

            Assert.True(report.HasErrors);
            Assert.Contains(phases, p => p.Contains("Validating DI wiring", StringComparison.Ordinal));
            Assert.Contains(phases, p => p.Contains("Validating registry 1/1: DuplicateIndexUiTestRegistry", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task MigrateAsync_DryRun_ReportsProgressPhase()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sp-migrate-prog-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
            services.AddDbMigrator(opt => opt
                .UsePostgreSql(() => throw new NotSupportedException())
                .UseRootPath(tempRoot)
                .AddRegistry<HealthyUiProgressRegistry>());
            await using var sp = services.BuildServiceProvider();
            var migrator = (DbMigrator)sp.GetRequiredService<IDbMigrator>();

            var phases = new List<string>();
            var pending = await migrator.MigrateAsync(
                dryRun: true,
                skipPermissionCheck: false,
                progress: new SyncTestProgress(phases.Add),
                cancellationToken: TestContext.Current.CancellationToken);

            Assert.Empty(pending);
            Assert.Contains(phases, p => p.Contains("Checking pending migrations", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task PlanUndoAsync_DefaultsStepsToOne_WhenStepsAndToScriptIdAreOmitted()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sp-undo-default-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
            services.AddDbMigrator(opt => opt
                .UsePostgreSql(() => new OfflineNoHistoryConnection())
                .UseRootPath(tempRoot)
                .AllowMigrationUndoIf(_ => true)
                .AddRegistry<HealthyUiProgressRegistry>());
            await using var sp = services.BuildServiceProvider();
            var migrator = (DbMigrator)sp.GetRequiredService<IDbMigrator>();

            await migrator.GenerateAsync("Initial", interactiveRenamePrompt: false, ct: TestContext.Current.CancellationToken);

            var plan = await migrator.PlanUndoAsync(
                nameof(HealthyUiProgressRegistry),
                steps: null,
                toScriptId: null,
                resume: false,
                cancellationToken: TestContext.Current.CancellationToken);

            Assert.Single(plan.Items);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task UiDataService_BuildMigrationStatusAsync_MatchesRunlistIdsAndCountsPending()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sp-ui-status-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
            services.AddDbMigrator(opt => opt
                .UsePostgreSql(() => new OfflineNoHistoryConnection())
                .UseRootPath(tempRoot)
                .AddRegistry<HealthyUiProgressRegistry>());
            await using var sp = services.BuildServiceProvider();
            var migrator = (DbMigrator)sp.GetRequiredService<IDbMigrator>();

            await migrator.GenerateAsync("Initial", interactiveRenamePrompt: false, ct: TestContext.Current.CancellationToken);

            var context = new SharpPersistence.Migrator.Cli.LoadedMigrationContext(
                ServiceScopeOwner: null,
                Manager: migrator,
                RootPath: tempRoot,
                HostName: "TestHost",
                StartupProjectDisplayPath: "TestHost.csproj",
                BootstrapSource: "Test");

            var uiService = new SharpPersistence.Migrator.Cli.Ui.UiDataService(context);
            var runlist = uiService.BuildRunlist();
            var status = await uiService.BuildMigrationStatusAsync(TestContext.Current.CancellationToken);

            Assert.Single(runlist.Scripts);
            Assert.Single(status.Scripts);
            Assert.Equal(runlist.Scripts[0].Id, status.Scripts[0].Id);
            Assert.Equal(1, status.PendingCount);
            Assert.Equal(0, status.AppliedCount);
            Assert.Equal(0, status.ChecksumMismatchCount);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task PlanUndoAsync_WhenDatabaseIsUnreachable_FallsBackToOfflinePlan()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sp-undo-offline-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
            services.AddDbMigrator(opt => opt
                .UsePostgreSql(() => throw new InvalidOperationException("DB offline"))
                .UseRootPath(tempRoot)
                .AllowMigrationUndoIf(_ => true)
                .AddRegistry<HealthyUiProgressRegistry>());
            await using var sp = services.BuildServiceProvider();
            var migrator = (DbMigrator)sp.GetRequiredService<IDbMigrator>();

            await migrator.GenerateAsync("Initial", interactiveRenamePrompt: false, ct: TestContext.Current.CancellationToken);

            var plan = await migrator.PlanUndoAsync(
                nameof(HealthyUiProgressRegistry),
                steps: null,
                toScriptId: null,
                resume: false,
                cancellationToken: TestContext.Current.CancellationToken);

            var item = Assert.Single(plan.Items);
            Assert.False(item.IsAppliedInDatabase);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private sealed class HealthyUiProgressRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder builder)
        {
            builder.Entity<DuplicateIndexUiTestEntity>(e =>
            {
                e.ToTable("healthy_progress_test");
                e.HasKey(x => x.Id);
            });
        }
    }

    private sealed class SyncTestProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    private sealed class OfflineNoHistoryConnection : System.Data.Common.DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "fake";
        public override string DataSource => "fake";
        public override string ServerVersion => "1.0";
        public override System.Data.ConnectionState State => System.Data.ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override System.Data.Common.DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override System.Data.Common.DbCommand CreateDbCommand() => new ScalarFalseCommand(this);

        private sealed class ScalarFalseCommand(OfflineNoHistoryConnection owner) : System.Data.Common.DbCommand
        {
            [AllowNull]
            public override string CommandText { get; set; } = string.Empty;
            public override int CommandTimeout { get; set; }
            public override System.Data.CommandType CommandType { get; set; }
            public override bool DesignTimeVisible { get; set; }
            public override System.Data.UpdateRowSource UpdatedRowSource { get; set; }
            protected override System.Data.Common.DbConnection? DbConnection { get; set; } = owner;
            protected override System.Data.Common.DbParameterCollection DbParameterCollection => throw new NotSupportedException();
            protected override System.Data.Common.DbTransaction? DbTransaction { get; set; }
            public override void Cancel() { }
            public override void Prepare() { }
            public override int ExecuteNonQuery() => 0;
            public override object? ExecuteScalar() => false;
            protected override System.Data.Common.DbParameter CreateDbParameter() => throw new NotSupportedException();
            protected override System.Data.Common.DbDataReader ExecuteDbDataReader(System.Data.CommandBehavior behavior) => throw new NotSupportedException();
        }
    }

    private sealed class AsyncDisposableTestFactory : IDesignTimeDbMigratorFactory, IAsyncDisposable
    {
        public bool Configured { get; private set; }
        public bool Disposed { get; private set; }

        public async ValueTask ConfigureAsync(
            DbMigratorOptionsBuilder options,
            string[] args,
            CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            options.UsePostgreSql(() => throw new NotSupportedException());
            Configured = true;
        }

        public async ValueTask DisposeAsync()
        {
            await Task.Yield();
            Disposed = true;
        }
    }

    private sealed class DuplicateIndexUiTestEntity
    {
        public long Id { get; set; }
        public string Code { get; set; } = string.Empty;
    }

    private sealed class DuplicateIndexUiTestRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder builder)
        {
            builder.Entity<DuplicateIndexUiTestEntity>(e =>
            {
                e.ToTable("DUP_UI_TEST");
                e.HasKey(x => x.Id);
                e.HasIndex(x => x.Id).HasDatabaseName("UK_DUP_PK").IsUnique();
            });
        }
    }

    private sealed class FailingOnSecondCommandConnection : System.Data.Common.DbConnection
    {
        private int _execCount;
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "fake";
        public override string DataSource => "fake";
        public override string ServerVersion => "1.0";
        public override System.Data.ConnectionState State => System.Data.ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override System.Data.Common.DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override System.Data.Common.DbCommand CreateDbCommand() => new FailingCommand(this);

        private sealed class FailingCommand(FailingOnSecondCommandConnection owner) : System.Data.Common.DbCommand
        {
            [AllowNull]
            public override string CommandText { get; set; } = string.Empty;
            public override int CommandTimeout { get; set; }
            public override System.Data.CommandType CommandType { get; set; }
            public override bool DesignTimeVisible { get; set; }
            public override System.Data.UpdateRowSource UpdatedRowSource { get; set; }
            protected override System.Data.Common.DbConnection? DbConnection { get; set; } = owner;
            protected override System.Data.Common.DbParameterCollection DbParameterCollection => throw new NotSupportedException();
            protected override System.Data.Common.DbTransaction? DbTransaction { get; set; }
            public override void Cancel() { }
            public override void Prepare() { }
            public override int ExecuteNonQuery()
            {
                if (++owner._execCount == 2)
                {
                    throw new InvalidOperationException("ORA-01408: such column list already indexed");
                }

                return 0;
            }
            public override object? ExecuteScalar() => null;
            protected override System.Data.Common.DbParameter CreateDbParameter() => throw new NotSupportedException();
            protected override System.Data.Common.DbDataReader ExecuteDbDataReader(System.Data.CommandBehavior behavior) => throw new NotSupportedException();
        }
    }

    [Fact]
    public async Task OracleLiveSchemaReader_ReadLiveColumnsAsync_ExpandsLowercaseSchemaToUppercase()
    {
        await using var conn = new CapturingOracleConnection();
        var table = new TableSchema
        {
            TableName = "bookings",
            Schema = "sales"
        };

        var result = await OracleLiveSchemaReader.ReadLiveColumnsAsync(
            conn,
            [("SalesRegistry", table)],
            CancellationToken.None);

        Assert.Empty(result);
        Assert.NotEmpty(conn.ExecutedCommands);
        Assert.Contains(conn.ExecutedCommands, sql => sql.Contains("OWNER IN ('sales', 'SALES')", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PostgresLiveSchemaReader_ChunksBy2000AndSetsTimeout()
    {
        await using var conn = new CapturingPostgresConnection();
        var tables = Enumerable.Range(1, 2500)
            .Select(i => ("BigRegistry", new TableSchema { TableName = $"tbl_{i}", Schema = "public" }))
            .ToList();

        _ = await PostgresLiveSchemaReader.ReadLiveTableObjectsAsync(conn, tables, CancellationToken.None);
        Assert.Equal(8, conn.TableBatches.Count); // 4 catalog queries x 2 batches (2000 + 500)
        Assert.Equal(2000, conn.TableBatches[0].Length);
        Assert.Equal(500, conn.TableBatches[4].Length);
        Assert.All(conn.CommandTimeouts, t => Assert.True(t >= 120));

        conn.TableBatches.Clear();
        conn.CommandTimeouts.Clear();

        _ = await PostgresLiveSchemaReader.ReadLiveColumnsAsync(conn, tables, CancellationToken.None);
        Assert.Equal(2, conn.TableBatches.Count); // 1 catalog query x 2 batches (2000 + 500)
        Assert.Equal(2000, conn.TableBatches[0].Length);
        Assert.Equal(500, conn.TableBatches[1].Length);
        Assert.All(conn.CommandTimeouts, t => Assert.True(t >= 120));
    }

    [Fact]
    public void DoctorCrossRegistryValidator_PostgresAllowsSameConstraintNameAcrossTables_OracleDetectsCaseInsensitiveTableCollision()
    {
        var pgBuilder = new DbMigratorOptionsBuilder();
        pgBuilder.UsePostgreSql(() => new CapturingPostgresConnection());
        var pgOptions = pgBuilder.Build();
        var pgValidator = new DoctorCrossRegistryValidator(pgOptions, MigrationDialectRegistry.Get(SqlDialect.PostgreSql));

        var tb1 = new TableDefinition(typeof(CrossRegEntityA), "orders", "public", SqlDialect.PostgreSql, SqlIdentifierCase.LowerSnakeCase);
        tb1.CheckConstraints["ck_positive"] = new CheckConstraintDefinition("ck_positive", "amount > 0", null);
        var tb2 = new TableDefinition(typeof(CrossRegEntityB), "invoices", "public", SqlDialect.PostgreSql, SqlIdentifierCase.LowerSnakeCase);
        tb2.CheckConstraints["ck_positive"] = new CheckConstraintDefinition("ck_positive", "amount > 0", null);

        var pgChecks = new List<DoctorCheckItem>();
        pgValidator.Validate(
            new Dictionary<Type, (string, TableDefinition)>
            {
                [typeof(CrossRegEntityA)] = ("RegA", tb1),
                [typeof(CrossRegEntityB)] = ("RegB", tb2)
            },
            pgChecks,
            hasRegistryErrors: false);

        Assert.DoesNotContain(pgChecks, c => c.Severity == DoctorSeverity.Error && c.Message.Contains("Duplicate constraint name", StringComparison.Ordinal));

        var oraBuilder = new DbMigratorOptionsBuilder();
        oraBuilder.UseOracle(() => new CapturingOracleConnection());
        var oraOptions = oraBuilder.Build();
        var oraValidator = new DoctorCrossRegistryValidator(oraOptions, MigrationDialectRegistry.Get(SqlDialect.Oracle));

        var oraTb1 = new TableDefinition(typeof(CrossRegEntityA), "orders", "sales", SqlDialect.Oracle, SqlIdentifierCase.UpperSnakeCase);
        var oraTb2 = new TableDefinition(typeof(CrossRegEntityB), "ORDERS", "SALES", SqlDialect.Oracle, SqlIdentifierCase.UpperSnakeCase);

        var oraChecks = new List<DoctorCheckItem>();
        oraValidator.Validate(
            new Dictionary<Type, (string, TableDefinition)>
            {
                [typeof(CrossRegEntityA)] = ("RegA", oraTb1),
                [typeof(CrossRegEntityB)] = ("RegB", oraTb2)
            },
            oraChecks,
            hasRegistryErrors: false);

        Assert.Contains(oraChecks, c => c.Severity == DoctorSeverity.Error && c.Message.Contains("Table ownership collision", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OracleDdlCatalogReader_ExpandsLowercaseIdentifiersInSingleAndBatchChecks()
    {
        await using var conn = new CapturingOracleWithParamsConnection();
        var req = new UiDdlCheckRequestDto("CREATE", "Table", "sales", null, "bookings", "sales.bookings");
        var exists = await OracleDdlCatalogReader.CheckExistsAsync(conn, req, CancellationToken.None);

        Assert.False(exists);
        Assert.Single(conn.Commands);
        Assert.Contains("OWNER IN (:s0, :s1)", conn.Commands[0].Sql, StringComparison.Ordinal);
        Assert.Contains("TABLE_NAME IN (:n0, :n1)", conn.Commands[0].Sql, StringComparison.Ordinal);
        Assert.Contains("SALES", conn.Commands[0].ParamValues);
        Assert.Contains("BOOKINGS", conn.Commands[0].ParamValues);
        Assert.True(conn.Commands[0].Timeout >= 120);

        conn.Commands.Clear();
        var batch = await OracleDdlCatalogReader.EvaluateBatchAsync(
            conn,
            [new UiDdlStatementDto(0, "CREATE", "Table", "sales", null, "bookings", "sales.bookings", "CREATE TABLE sales.bookings (id NUMBER);")],
            CancellationToken.None);

        Assert.Single(batch);
        Assert.Single(conn.Commands);
        Assert.Contains("SALES", conn.Commands[0].ParamValues);
        Assert.Contains("BOOKINGS", conn.Commands[0].ParamValues);
        Assert.True(conn.Commands[0].Timeout >= 120);
    }

    [Fact]
    public async Task PostgresDdlCatalogReader_EvaluateBatchAsync_ChunksBy2000AndSetsTimeout()
    {
        await using var conn = new CapturingPostgresConnection();
        var stmts = Enumerable.Range(1, 2500)
            .Select(i => new UiDdlStatementDto(i - 1, "CREATE", "Table", "public", null, $"tbl_{i}", $"public.tbl_{i}", $"CREATE TABLE tbl_{i} (id int);"))
            .ToList();

        var results = await PostgresDdlCatalogReader.EvaluateBatchAsync(conn, stmts, CancellationToken.None);

        Assert.Equal(2500, results.Count);
        Assert.Equal(2, conn.CommandTimeouts.Count);
        Assert.All(conn.CommandTimeouts, t => Assert.True(t >= 120));
    }

    [Fact]
    public void UiDataService_ReadRunlistScriptSql_ReturnsUndoSqlAndFlagsHasUndoSql()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sp_ui_undo_{Guid.NewGuid():N}");
        try
        {
            var scriptsDir = Path.Combine(tempRoot, DbMigratorConsts.ScriptsDirectory, "SalesRegistry");
            Directory.CreateDirectory(scriptsDir);

            var scriptId = Guid.CreateVersion7();
            var upPath = Path.Combine(scriptsDir, $"{scriptId:N}_20261205120000_init.sql");
            var undoPath = MigrationScriptGenerator.GetUndoSqlPath(upPath);
            File.WriteAllText(upPath, "CREATE TABLE demo (id bigint PRIMARY KEY);");
            File.WriteAllText(undoPath, "DROP TABLE IF EXISTS demo;");

            var runlistPath = Path.Combine(tempRoot, DbMigratorConsts.ScriptsDirectory, DbMigratorConsts.RunlistFileName);
            File.WriteAllText(runlistPath, $"[\"{scriptId:N}\"]");

            var optBuilder = new DbMigratorOptionsBuilder();
            optBuilder.UsePostgreSql(() => new CapturingPostgresConnection()).UseRootPath(tempRoot);
            var options = optBuilder.Build();
            using var sp = new ServiceCollection().BuildServiceProvider();
            var migrator = new DbMigrator(options, sp);
            var loaded = new LoadedMigrationContext(null, migrator, tempRoot, "TestHost", "Test.csproj", "TestFactory");
            var uiData = new UiDataService(loaded);

            var runlist = uiData.BuildRunlist();
            Assert.Null(runlist.Error);
            var item = Assert.Single(runlist.Scripts);
            Assert.True(item.HasUndoSql);
            Assert.Equal("CREATE TABLE demo (id bigint PRIMARY KEY);", uiData.ReadRunlistScriptSql(item.Id));
            Assert.Equal("DROP TABLE IF EXISTS demo;", uiData.ReadRunlistScriptSql(item.Id, undo: true));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    private sealed class CrossRegEntityA { public long Id { get; set; } }
    private sealed class CrossRegEntityB { public long Id { get; set; } }

    private sealed class CapturingOracleWithParamsConnection : System.Data.Common.DbConnection
    {
        public List<(string Sql, int Timeout, List<object?> ParamValues)> Commands { get; } = [];
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "oracle";
        public override string DataSource => "oracle";
        public override string ServerVersion => "19.0";
        public override System.Data.ConnectionState State => System.Data.ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override System.Data.Common.DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override System.Data.Common.DbCommand CreateDbCommand() => new CapturingCmd(this);

        private sealed class CapturingCmd(CapturingOracleWithParamsConnection owner) : System.Data.Common.DbCommand
        {
            private readonly CapturingPostgresConnection.CapturingPgParameterCollection _params = new();
            [AllowNull]
            public override string CommandText { get; set; } = string.Empty;
            public override int CommandTimeout { get; set; } = 30;
            public override System.Data.CommandType CommandType { get; set; }
            public override bool DesignTimeVisible { get; set; }
            public override System.Data.UpdateRowSource UpdatedRowSource { get; set; }
            protected override System.Data.Common.DbConnection? DbConnection { get; set; } = owner;
            protected override System.Data.Common.DbParameterCollection DbParameterCollection => _params;
            protected override System.Data.Common.DbTransaction? DbTransaction { get; set; }
            public override void Cancel() { }
            public override void Prepare() { }
            public override int ExecuteNonQuery() => 0;
            public override object? ExecuteScalar()
            {
                owner.Commands.Add((CommandText, CommandTimeout, _params.Items.Select(p => p.Value).ToList()));
                return 0;
            }
            protected override System.Data.Common.DbParameter CreateDbParameter() => new CapturingPostgresConnection.CapturingPgParameter();
            protected override System.Data.Common.DbDataReader ExecuteDbDataReader(System.Data.CommandBehavior behavior)
            {
                owner.Commands.Add((CommandText, CommandTimeout, _params.Items.Select(p => p.Value).ToList()));
                return new CapturingOracleConnection.EmptyDataReader();
            }
        }
    }

    private sealed class CapturingPostgresConnection : System.Data.Common.DbConnection
    {
        public List<string[]> TableBatches { get; } = [];
        public List<int> CommandTimeouts { get; } = [];
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "pg";
        public override string DataSource => "pg";
        public override string ServerVersion => "17.0";
        public override System.Data.ConnectionState State => System.Data.ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override System.Data.Common.DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override System.Data.Common.DbCommand CreateDbCommand() => new CapturingPgCommand(this);

        private sealed class CapturingPgCommand(CapturingPostgresConnection owner) : System.Data.Common.DbCommand
        {
            private readonly CapturingPgParameterCollection _params = new();
            [AllowNull]
            public override string CommandText { get; set; } = string.Empty;
            public override int CommandTimeout { get; set; } = 30;
            public override System.Data.CommandType CommandType { get; set; }
            public override bool DesignTimeVisible { get; set; }
            public override System.Data.UpdateRowSource UpdatedRowSource { get; set; }
            protected override System.Data.Common.DbConnection? DbConnection { get; set; } = owner;
            protected override System.Data.Common.DbParameterCollection DbParameterCollection => _params;
            protected override System.Data.Common.DbTransaction? DbTransaction { get; set; }
            public override void Cancel() { }
            public override void Prepare() { }
            public override int ExecuteNonQuery() => 0;
            public override object? ExecuteScalar() => null;
            protected override System.Data.Common.DbParameter CreateDbParameter() => new CapturingPgParameter();
            protected override System.Data.Common.DbDataReader ExecuteDbDataReader(System.Data.CommandBehavior behavior)
            {
                owner.CommandTimeouts.Add(CommandTimeout);
                var tablesParam = _params.Items.FirstOrDefault(p => p.ParameterName == "@tables")?.Value as string[] ?? [];
                owner.TableBatches.Add(tablesParam);
                return new CapturingOracleConnection.EmptyDataReader();
            }
        }

        internal sealed class CapturingPgParameter : System.Data.Common.DbParameter
        {
            public override System.Data.DbType DbType { get; set; }
            public override System.Data.ParameterDirection Direction { get; set; }
            public override bool IsNullable { get; set; }
            [AllowNull]
            public override string ParameterName { get; set; } = string.Empty;
            [AllowNull]
            public override string SourceColumn { get; set; } = string.Empty;
            public override object? Value { get; set; }
            public override bool SourceColumnNullMapping { get; set; }
            public override int Size { get; set; }
            public override void ResetDbType() { }
        }

        internal sealed class CapturingPgParameterCollection : System.Data.Common.DbParameterCollection
        {
            public List<System.Data.Common.DbParameter> Items { get; } = [];
            public override int Count => Items.Count;
            public override object SyncRoot => Items;
            public override int Add(object value) { Items.Add((System.Data.Common.DbParameter)value); return Items.Count - 1; }
            public override void AddRange(Array values) { foreach (var v in values) Add(v!); }
            public override void Clear() => Items.Clear();
            public override bool Contains(object value) => Items.Contains((System.Data.Common.DbParameter)value);
            public override bool Contains(string value) => Items.Any(p => p.ParameterName == value);
            public override void CopyTo(Array array, int index) => throw new NotSupportedException();
            public override System.Collections.IEnumerator GetEnumerator() => Items.GetEnumerator();
            protected override System.Data.Common.DbParameter GetParameter(int index) => Items[index];
            protected override System.Data.Common.DbParameter GetParameter(string parameterName) => Items.First(p => p.ParameterName == parameterName);
            public override int IndexOf(object value) => Items.IndexOf((System.Data.Common.DbParameter)value);
            public override int IndexOf(string parameterName) => Items.FindIndex(p => p.ParameterName == parameterName);
            public override void Insert(int index, object value) => Items.Insert(index, (System.Data.Common.DbParameter)value);
            public override void Remove(object value) => Items.Remove((System.Data.Common.DbParameter)value);
            public override void RemoveAt(int index) => Items.RemoveAt(index);
            public override void RemoveAt(string parameterName) => Items.RemoveAll(p => p.ParameterName == parameterName);
            protected override void SetParameter(int index, System.Data.Common.DbParameter value) => Items[index] = value;
            protected override void SetParameter(string parameterName, System.Data.Common.DbParameter value) => throw new NotSupportedException();
        }
    }

    private sealed class CapturingOracleConnection : System.Data.Common.DbConnection
    {
        public List<string> ExecutedCommands { get; } = [];
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "oracle";
        public override string DataSource => "oracle";
        public override string ServerVersion => "19.0";
        public override System.Data.ConnectionState State => System.Data.ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override System.Data.Common.DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override System.Data.Common.DbCommand CreateDbCommand() => new CapturingCommand(this);

        private sealed class CapturingCommand(CapturingOracleConnection owner) : System.Data.Common.DbCommand
        {
            [AllowNull]
            public override string CommandText { get; set; } = string.Empty;
            public override int CommandTimeout { get; set; }
            public override System.Data.CommandType CommandType { get; set; }
            public override bool DesignTimeVisible { get; set; }
            public override System.Data.UpdateRowSource UpdatedRowSource { get; set; }
            protected override System.Data.Common.DbConnection? DbConnection { get; set; } = owner;
            protected override System.Data.Common.DbParameterCollection DbParameterCollection => throw new NotSupportedException();
            protected override System.Data.Common.DbTransaction? DbTransaction { get; set; }
            public override void Cancel() { }
            public override void Prepare() { }
            public override int ExecuteNonQuery() => 0;
            public override object? ExecuteScalar() => null;
            protected override System.Data.Common.DbParameter CreateDbParameter() => throw new NotSupportedException();
            protected override System.Data.Common.DbDataReader ExecuteDbDataReader(System.Data.CommandBehavior behavior)
            {
                owner.ExecutedCommands.Add(CommandText);
                return new EmptyDataReader();
            }
        }

        internal sealed class EmptyDataReader : System.Data.Common.DbDataReader
        {
            public override int FieldCount => 0;
            public override bool HasRows => false;
            public override bool IsClosed => false;
            public override int RecordsAffected => 0;
            public override int Depth => 0;
            public override object this[int ordinal] => throw new NotSupportedException();
            public override object this[string name] => throw new NotSupportedException();
            public override bool GetBoolean(int ordinal) => throw new NotSupportedException();
            public override byte GetByte(int ordinal) => throw new NotSupportedException();
            public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
            public override char GetChar(int ordinal) => throw new NotSupportedException();
            public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
            public override string GetDataTypeName(int ordinal) => throw new NotSupportedException();
            public override DateTime GetDateTime(int ordinal) => throw new NotSupportedException();
            public override decimal GetDecimal(int ordinal) => throw new NotSupportedException();
            public override double GetDouble(int ordinal) => throw new NotSupportedException();
            public override System.Collections.IEnumerator GetEnumerator() => throw new NotSupportedException();
            public override Type GetFieldType(int ordinal) => throw new NotSupportedException();
            public override float GetFloat(int ordinal) => throw new NotSupportedException();
            public override Guid GetGuid(int ordinal) => throw new NotSupportedException();
            public override short GetInt16(int ordinal) => throw new NotSupportedException();
            public override int GetInt32(int ordinal) => throw new NotSupportedException();
            public override long GetInt64(int ordinal) => throw new NotSupportedException();
            public override string GetName(int ordinal) => throw new NotSupportedException();
            public override int GetOrdinal(string name) => throw new NotSupportedException();
            public override string GetString(int ordinal) => throw new NotSupportedException();
            public override object GetValue(int ordinal) => throw new NotSupportedException();
            public override int GetValues(object[] values) => throw new NotSupportedException();
            public override bool IsDBNull(int ordinal) => throw new NotSupportedException();
            public override bool NextResult() => false;
            public override bool Read() => false;
        }
    }

    private enum TestRole { Admin, User }
}
