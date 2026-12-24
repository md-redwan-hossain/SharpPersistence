using SharpPersistence.Migrator.Cli;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Cli.Ui;

namespace SharpPersistence.Migrator.Tests;

public sealed class UiDdlCatalogCheckerTests
{
    [Fact]
    public void ParseScriptDdls_Postgres_ExtractsTablesColumnsIndexesAndDrops()
    {
        const string sql = """
            CREATE TABLE IF NOT EXISTS "sales"."orders" (
                "id" bigint NOT NULL,
                "code" varchar(50) NOT NULL,
                CONSTRAINT "pk_orders" PRIMARY KEY ("id")
            );

            ALTER TABLE "sales"."orders" ADD COLUMN IF NOT EXISTS "notes" text;

            CREATE UNIQUE INDEX CONCURRENTLY IF NOT EXISTS "ix_orders_code" ON "sales"."orders" ("code");

            DROP TABLE IF EXISTS "sales"."legacy_orders";
            """;

        var stmts = SqlDdlScriptParser.ParseScriptDdls(sql, SqlDialect.PostgreSql);

        Assert.Contains(stmts, s => s.ObjectType == "Table" && s.Action == "CREATE" && s.Target.Contains("orders", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(stmts, s => s.ObjectType == "Column" && s.Action == "ADD" && s.Target.Contains("notes", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(stmts, s => s.ObjectType == "Index" && s.Action == "CREATE" && s.Target.Contains("ix_orders_code", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(stmts, s => s.ObjectType == "Table" && s.Action == "DROP" && s.Target.Contains("legacy_orders", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ParseScriptDdls_Oracle_ExtractsDdlFromGuardedPlSqlBlocks()
    {
        const string sql = """
            DECLARE
                v_cnt NUMBER;
            BEGIN
                SELECT COUNT(*) INTO v_cnt FROM ALL_TABLES WHERE OWNER = 'SALES' AND TABLE_NAME = 'ORDERS';
                IF v_cnt = 0 THEN
                    EXECUTE IMMEDIATE 'CREATE TABLE "SALES"."ORDERS" ("ID" NUMBER(19) NOT NULL)';
                END IF;
            END;
            /

            DECLARE
                v_cnt NUMBER;
            BEGIN
                SELECT COUNT(*) INTO v_cnt FROM ALL_INDEXES WHERE OWNER = 'SALES' AND INDEX_NAME = 'IX_ORDERS_ID';
                IF v_cnt = 0 THEN
                    EXECUTE IMMEDIATE 'CREATE INDEX "SALES"."IX_ORDERS_ID" ON "SALES"."ORDERS" ("ID")';
                END IF;
            END;
            /
            """;

        var stmts = SqlDdlScriptParser.ParseScriptDdls(sql, SqlDialect.Oracle);

        Assert.Contains(stmts, s => s.ObjectType == "Table" && s.Action == "CREATE" && s.Target.Contains("ORDERS", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(stmts, s => s.ObjectType == "Index" && s.Action == "CREATE" && s.Target.Contains("IX_ORDERS_ID", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ParseScriptDdls_Oracle_NormalizesUnquotedToUpper_PreservesQuoted_AndParsesType()
    {
        const string sql = """
            CREATE TABLE sales."mixedCaseTbl" (id NUMBER);
            CREATE TYPE sales.order_type AS OBJECT (id NUMBER);
            """;

        var stmts = SqlDdlScriptParser.ParseScriptDdls(sql, SqlDialect.Oracle);

        Assert.Contains(stmts, s => s.ObjectType == "Table" && s.Schema == "SALES" && s.ObjectName == "mixedCaseTbl");
        Assert.Contains(stmts, s => s.ObjectType == "Type" && s.Schema == "SALES" && s.ObjectName == "ORDER_TYPE");
    }

    [Fact]
    public void ParseScriptDdls_Postgres_HandlesDigitDollarTagAndWordBoundaryThen()
    {
        const string sql = """
            CREATE FUNCTION public.fn_demo() RETURNS void AS $1$
            BEGIN
                PERFORM 1;
            END;
            $1$ LANGUAGE plpgsql;

            DO $$
            BEGIN
                IF authenticity > 0 THEN
                    CREATE TABLE public.then_events (id bigint PRIMARY KEY);
                END IF;
            END
            $$;
            """;

        var stmts = SqlDdlScriptParser.ParseScriptDdls(sql, SqlDialect.PostgreSql);

        Assert.Contains(stmts, s => s.ObjectType == "Table" && s.Action == "CREATE" && s.ObjectName == "then_events");
    }
}
