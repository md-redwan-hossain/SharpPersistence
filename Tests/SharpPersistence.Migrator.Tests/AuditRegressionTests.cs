using SharpPersistence.Enums;
using SharpPersistence.Migrator.Cli;
using SharpPersistence.Migrator.Cli.Ui;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Diffing;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;
using Shouldly;

namespace SharpPersistence.Migrator.Tests;

public sealed class AuditRegressionTests
{
    [Fact]
    public void PostgresPermissionExtractor_InspectsDdlInsideDoDollarBlocks()
    {
        const string sql = """
            DO $$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_tables WHERE schemaname = 'sales' AND tablename = 'invoices') THEN
                    CREATE TABLE "sales"."invoices" ("id" bigint PRIMARY KEY);
                END IF;
                ALTER TABLE "sales"."orders" ADD COLUMN "invoice_id" bigint NULL;
            END $$;
            """;

        var req = SqlPermissionRequirementExtractor.Extract(
            [sql],
            new DbMigratorOptions(),
            new PostgresMigrationDialect(),
            historyTableExists: true);

        req.TableCreateSchemas.ShouldContain("sales");
        req.SchemasTouched.ShouldContain("sales");
    }

    [Fact]
    public void StandaloneSchemaDiffer_OrdersSwappedColumnRenames_WithoutCollisions()
    {
        var oldModel = new DbMigratorModel
        {
            Tables =
            [
                new TableSchema
                {
                    EntityName = "Orders",
                    Schema = "public",
                    TableName = "orders",
                    Columns =
                    [
                        new ColumnSchema { PropertyName = "A", ColumnName = "a", SqlType = "text" },
                        new ColumnSchema { PropertyName = "B", ColumnName = "b", SqlType = "text" },
                    ]
                }
            ]
        };

        var newModel = new DbMigratorModel
        {
            Tables =
            [
                new TableSchema
                {
                    EntityName = "Orders",
                    Schema = "public",
                    TableName = "orders",
                    Columns =
                    [
                        new ColumnSchema { PropertyName = "A", ColumnName = "b", SqlType = "text" },
                        new ColumnSchema { PropertyName = "B", ColumnName = "a", SqlType = "text" },
                    ]
                }
            ]
        };

        var init = StandaloneSchemaDiffer.GenerateDiff(oldModel, null, SqlDialect.PostgreSql, interactiveRenamePrompt: false);
        var diff = StandaloneSchemaDiffer.GenerateDiff(newModel, init.UpdatedSnapshotJson, SqlDialect.PostgreSql, interactiveRenamePrompt: false);

        diff.HasChanges.ShouldBeTrue();
        diff.SqlScript.ShouldContain("RENAME COLUMN");
        diff.SqlScript.ShouldContain("sp_tmp_rn_");
    }

    [Fact]
    public void StandaloneSchemaDiffer_DropsAndRecreatesCheckAndIndex_WhenColumnTypeChanges()
    {
        var oldModel = new DbMigratorModel
        {
            Tables =
            [
                new TableSchema
                {
                    EntityName = "Orders",
                    Schema = "public",
                    TableName = "orders",
                    Columns = [new ColumnSchema { PropertyName = "Code", ColumnName = "code", SqlType = "integer" }],
                    Indexes = [new IndexSchema { Name = "ix_orders_code", Keys = [new IndexKeySchema { ColumnName = "code" }] }],
                    CheckConstraints = [new CheckConstraintSchema { Name = "ck_orders_code", Sql = "\"code\" > 0" }]
                }
            ]
        };

        var newModel = new DbMigratorModel
        {
            Tables =
            [
                new TableSchema
                {
                    EntityName = "Orders",
                    Schema = "public",
                    TableName = "orders",
                    Columns = [new ColumnSchema { PropertyName = "Code", ColumnName = "code", SqlType = "varchar(32)" }],
                    Indexes = [new IndexSchema { Name = "ix_orders_code", Keys = [new IndexKeySchema { ColumnName = "code" }] }],
                    CheckConstraints = [new CheckConstraintSchema { Name = "ck_orders_code", Sql = "\"code\" <> ''" }]
                }
            ]
        };

        var init = StandaloneSchemaDiffer.GenerateDiff(oldModel, null, SqlDialect.PostgreSql, interactiveRenamePrompt: false);
        var diff = StandaloneSchemaDiffer.GenerateDiff(newModel, init.UpdatedSnapshotJson, SqlDialect.PostgreSql, interactiveRenamePrompt: false);

        var dropIdx = diff.SqlScript.IndexOf("DROP INDEX IF EXISTS \"public\".\"ix_orders_code\"", StringComparison.Ordinal);
        var dropCk = diff.SqlScript.IndexOf("DROP CONSTRAINT IF EXISTS \"ck_orders_code\"", StringComparison.Ordinal);
        var alterCol = diff.SqlScript.IndexOf("""ALTER COLUMN "code" TYPE varchar(32)""", StringComparison.Ordinal);
        var createIdx = diff.SqlScript.IndexOf("CREATE INDEX IF NOT EXISTS \"ix_orders_code\"", StringComparison.Ordinal);
        var addCk = diff.SqlScript.IndexOf("ADD CONSTRAINT \"ck_orders_code\"", StringComparison.Ordinal);

        dropIdx.ShouldBeGreaterThanOrEqualTo(0);
        dropIdx.ShouldBeLessThan(alterCol);
        dropCk.ShouldBeGreaterThanOrEqualTo(0);
        dropCk.ShouldBeLessThan(alterCol);
        createIdx.ShouldBeGreaterThan(alterCol);
        addCk.ShouldBeGreaterThan(alterCol);
    }

    [Fact]
    public void PostgresDialectGenerator_DefersDropIndexConcurrentlyAfterCommit_WhenDroppingForeignKey()
    {
        var gen = new PostgresDialectGenerator();
        var ops = new List<SchemaOperation>
        {
            new DropForeignKeyOp("sales", "orders", "fk_orders_customer"),
            new DropIndexOp("sales", "orders", "uq_customers_code", IsConcurrent: true),
        };

        var sql = gen.GenerateSql(ops);
        var commitIdx = sql.IndexOf("COMMIT;", StringComparison.Ordinal);
        var dropIdx = sql.IndexOf("DROP INDEX CONCURRENTLY", StringComparison.Ordinal);

        commitIdx.ShouldBeGreaterThan(0);
        dropIdx.ShouldBeGreaterThan(commitIdx);
    }

    [Fact]
    public void UiSchemaSearcher_ReturnsEntityHits_AndDoesNotStarveOnEmptyExclusions()
    {
        var model = new DbMigratorModel
        {
            Tables =
            [
                new TableSchema
                {
                    EntityName = "MyApp.Sales.InvoiceHeader",
                    Schema = "sales",
                    TableName = "invoice_headers",
                    Columns = [new ColumnSchema { PropertyName = "Id", ColumnName = "id", SqlType = "bigint" }]
                }
            ]
        };

        var response = UiSchemaSearcher.Search([("SalesRegistry", model)], "InvoiceHeader", limit: 10);

        response.Hits.ShouldContain(h =>
            h.Kind == "Entity" &&
            h.ShortEntityName == "InvoiceHeader" &&
            h.RegistryName == "SalesRegistry");
    }

    [Fact]
    public void SqlUserSettings_RejectDoubleQuotesAndNewlinesInPassword()
    {
        var migQuote = new SqlMigratorUserSettings { Dialect = "oracle", Password = """bad"pass""" };
        migQuote.Validate().Successful.ShouldBeFalse();

        var migNewline = new SqlMigratorUserSettings { Dialect = "oracle", Password = "bad\npass" };
        migNewline.Validate().Successful.ShouldBeFalse();

        var crudQuote = new SqlCrudUserSettings { Dialect = "oracle", Password = """bad"pass""" };
        crudQuote.Validate().Successful.ShouldBeFalse();

        var valid = new SqlCrudUserSettings { Dialect = "oracle", Password = "GoodPass#2026" };
        valid.Validate().Successful.ShouldBeTrue();
    }

    [Fact]
    public void DbMigratorModel_Build_ScansRegistriesWithoutDiContainer()
    {
        var model = DbMigratorModel.Build(opt => opt
            .UsePostgreSql(() => throw new NotSupportedException("Should not open a connection"))
            .UseNamingConvention(SqlIdentifierCase.LowerSnakeCase));

        model.ShouldNotBeNull();
        model.Dialect.ShouldBe(SqlDialect.PostgreSql);
    }
}
