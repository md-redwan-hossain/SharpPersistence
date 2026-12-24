using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Diffing;
using SharpPersistence.Migrator.EfCore;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Tests;

public sealed class ValueConverterAndCircularFkTests
{
    private readonly record struct CustomerId(Guid Value);

    private enum OrderStatus
    {
        Pending,
        Paid
    }

    private sealed class Customer
    {
        public CustomerId Id { get; set; }
        public Guid? PrimaryOrderId { get; set; }
    }

    private sealed class Order
    {
        public Guid Id { get; set; }
        public CustomerId CustomerId { get; set; }
        public OrderStatus Status { get; set; }
    }

    private sealed class CommerceRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            var customerIdConverter = new ValueConverter<CustomerId, Guid>(v => v.Value, v => new CustomerId(v));

            registry.Entity<Customer>(b =>
            {
                b.ToTable("customers");
                b.Property(x => x.Id).HasConversion(customerIdConverter);
                b.HasForeignKey(x => x.PrimaryOrderId)
                    .References<Order>(o => o.Id)
                    .IsCircular();
            });

            registry.Entity<Order>(b =>
            {
                b.ToTable("orders");
                b.Property(x => x.CustomerId).HasConversion(customerIdConverter);
                b.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
                b.HasForeignKey(x => x.CustomerId)
                    .References<Customer>(c => c.Id);
            });
        }
    }

    [Fact]
    public void ScanAndDiff_ValueConvertersAndCircularFk_ResolveTypesAndDeferCircularFk()
    {
        var registry = new CommerceRegistry();
        var schema = SchemaScanner.ScanRegistry(
            registry,
            SqlDialect.PostgreSql,
            SqlIdentifierCase.LowerSnakeCase,
            [registry]);

        var orderTable = schema.Tables.Single(t => t.TableName == "orders");
        var customerIdCol = orderTable.Columns.Single(c => c.PropertyName == nameof(Order.CustomerId));
        var statusCol = orderTable.Columns.Single(c => c.PropertyName == nameof(Order.Status));

        Assert.Equal("uuid", customerIdCol.SqlType);
        Assert.Equal("character varying(20)", statusCol.SqlType);

        var diff = StandaloneSchemaDiffer.GenerateDiff(schema, null, SqlDialect.PostgreSql, interactiveRenamePrompt: false);
        Assert.True(diff.HasChanges);
        Assert.DoesNotContain("fk_customers_orders_primary_order_id", diff.SqlScript);
        Assert.Contains("fk_customers_orders_primary_order_id", diff.DeferredSqlScript);
        Assert.Contains("fk_orders_customers_customer_id", diff.SqlScript);
    }

    [Fact]
    public void SplitOracleStatements_SplitsPlSqlBlocksAndStandaloneSql()
    {
        const string script = """
            -- Comment line
            DECLARE
                v_cnt NUMBER := 0;
            BEGIN
                SELECT COUNT(*) INTO v_cnt FROM USER_TABLES WHERE TABLE_NAME = 'USERS';
                IF v_cnt = 0 THEN
                    EXECUTE IMMEDIATE 'CREATE TABLE "USERS" ("ID" RAW(16) NOT NULL)';
                END IF;
            END;
            /

            COMMENT ON TABLE "USERS" IS 'User accounts';
            """;

        var statements = DbMigrator.SplitOracleStatements(script).ToList();

        Assert.Equal(2, statements.Count);
        Assert.StartsWith("DECLARE", statements[0]);
        Assert.EndsWith("END;", statements[0]);
        Assert.Equal("""COMMENT ON TABLE "USERS" IS 'User accounts'""", statements[1]);
    }

    [Fact]
    public void SplitOracleStatements_PreservesMultiLineStringsContainingDashesAndSemicolons()
    {
        const string script = """
            COMMENT ON TABLE "USERS" IS 'Line 1;
            -- keep this dash line;
            It''s Line 3';
            COMMENT ON COLUMN "USERS"."ID" IS 'Primary key';
            """;

        var statements = DbMigrator.SplitOracleStatements(script).ToList();

        Assert.Equal(2, statements.Count);
        Assert.Contains("-- keep this dash line;", statements[0]);
        Assert.Contains("It''s Line 3'", statements[0]);
        Assert.Equal("""COMMENT ON COLUMN "USERS"."ID" IS 'Primary key'""", statements[1]);
    }

    [Fact]
    public void PostgresTryStripOuterTransaction_RejectsMultipleTransactionBlocks()
    {
        var dialect = new PostgresMigrationDialect();
        const string singleTx = """
            BEGIN;
            CREATE TABLE "a" ("id" int);
            COMMIT;
            """;
        const string multiTx = """
            BEGIN;
            CREATE TABLE "a" ("id" int);
            COMMIT;

            BEGIN;
            CREATE TABLE "b" ("id" int);
            COMMIT;
            """;

        Assert.True(dialect.TryStripOuterTransaction(singleTx, out var singleInner));
        Assert.Equal("""CREATE TABLE "a" ("id" int);""", singleInner);

        Assert.False(dialect.TryStripOuterTransaction(multiTx, out var multiInner));
        Assert.Equal(multiTx, multiInner);
    }

    [Fact]
    public void SplitOracleStatements_HandlesInlineStatements_MultilinePlSqlHeaders_AndBlockComments()
    {
        const string script = """
            /* don't split inside comment; */
            CREATE SEQUENCE "S1"; CREATE SEQUENCE "S2";
            CREATE OR REPLACE
            PROCEDURE "P_TEST" AS
            BEGIN
                NULL;
            END;
            /
            """;

        var statements = DbMigrator.SplitOracleStatements(script).ToList();

        Assert.Equal(3, statements.Count);
        Assert.EndsWith("CREATE SEQUENCE \"S1\"", statements[0]);
        Assert.Equal("CREATE SEQUENCE \"S2\"", statements[1]);
        Assert.Contains("PROCEDURE \"P_TEST\"", statements[2]);
        Assert.Contains("NULL;", statements[2]);
    }
}
