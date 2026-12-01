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
}
