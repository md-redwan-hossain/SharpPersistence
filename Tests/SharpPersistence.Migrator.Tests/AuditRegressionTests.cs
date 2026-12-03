using SharpPersistence.Enums;
using SharpPersistence.Migrator.Cli.Translators;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Diffing;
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

    private enum TestRole { Admin, User }
}
