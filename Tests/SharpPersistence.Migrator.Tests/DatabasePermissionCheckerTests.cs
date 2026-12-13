using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Tests;

public sealed class DatabasePermissionCheckerTests
{
    [Fact]
    public void Extractor_ParsesPostgresDdlAndHandWrittenSql_WithDeduplication()
    {
        var options = new DbMigratorOptions
        {
            Dialect = SqlDialect.PostgreSql,
            HistorySchema = "public"
        };
        var dialect = MigrationDialectRegistry.Get(options);

        var script1 = """
            -- Initial migration
            CREATE EXTENSION IF NOT EXISTS "pg_trgm";
            CREATE SCHEMA IF NOT EXISTS "billing";
            CREATE TYPE "billing"."invoice_status" AS ENUM ('draft', 'paid');
            CREATE SEQUENCE IF NOT EXISTS "billing"."invoice_seq";
            CREATE TABLE IF NOT EXISTS "billing"."invoices" (
                "id" bigint NOT NULL,
                "user_id" bigint NOT NULL,
                CONSTRAINT "fk_invoices_users" FOREIGN KEY ("user_id") REFERENCES "access_control"."users" ("id")
            ) TABLESPACE "fast_ssd";
            CREATE INDEX IF NOT EXISTS "ix_invoices_user" ON "billing"."invoices" ("user_id");
            """;

        var script2 = """
            ALTER TABLE "billing"."invoices" ADD COLUMN IF NOT EXISTS "notes" text NULL;
            DROP TABLE IF EXISTS "billing"."legacy_invoices";
            DROP INDEX IF EXISTS "billing"."ix_old";
            """;

        var req = SqlPermissionRequirementExtractor.Extract([script1, script2], options, dialect, historyTableExists: false);

        Assert.True(req.RequiresHistoryTableCreation);
        Assert.Contains("billing", req.SchemasToCreate);
        Assert.Contains("public", req.TableCreateSchemas);
        Assert.Contains("billing", req.TableCreateSchemas);
        Assert.Contains("billing", req.SequenceCreateSchemas);
        Assert.Contains("billing", req.TypeSchemas);
        Assert.Contains(new QualifiedObjectName("billing", "invoices"), req.TableAlters);
        Assert.Contains(new QualifiedObjectName("billing", "legacy_invoices"), req.TableDrops);
        Assert.Contains(new QualifiedObjectName("billing", "invoices"), req.IndexCreateTables);
        Assert.Contains("billing", req.IndexDropSchemas);
        Assert.Contains("pg_trgm", req.Extensions);
        Assert.Contains("fast_ssd", req.Tablespaces);
        Assert.Contains(req.ForeignKeyReferences, f =>
            f.PrincipalSchema == "access_control" &&
            f.PrincipalTable == "users" &&
            f.ConstraintName == "fk_invoices_users");
    }

    [Fact]
    public void Extractor_UnwrapsOracleExecuteImmediateBlocks()
    {
        var options = new DbMigratorOptions
        {
            Dialect = SqlDialect.Oracle
        };
        var dialect = MigrationDialectRegistry.Get(options);

        var oracleScript = """
            BEGIN
                EXECUTE IMMEDIATE 'CREATE TABLE "BILLING"."INVOICES" ("ID" NUMBER(19) NOT NULL) TABLESPACE "USERS"';
            EXCEPTION
                WHEN OTHERS THEN IF SQLCODE != -955 THEN RAISE; END IF;
            END;
            /
            BEGIN
                EXECUTE IMMEDIATE 'ALTER TABLE "BILLING"."INVOICES" ADD CONSTRAINT "FK_INV_USER" FOREIGN KEY ("USER_ID") REFERENCES "CORE"."USERS" ("ID")';
            END;
            /
            BEGIN
                EXECUTE IMMEDIATE 'CREATE SEQUENCE "BILLING"."INV_SEQ" START WITH 1';
            END;
            /
            """;

        var req = SqlPermissionRequirementExtractor.Extract([oracleScript], options, dialect, historyTableExists: true);

        Assert.False(req.RequiresHistoryTableCreation);
        Assert.Contains("BILLING", req.TableCreateSchemas);
        Assert.Contains("BILLING", req.SequenceCreateSchemas);
        Assert.Contains(new QualifiedObjectName("BILLING", "INVOICES"), req.TableAlters);
        Assert.Contains("USERS", req.Tablespaces);
        Assert.Contains(req.ForeignKeyReferences, f =>
            f.PrincipalSchema == "CORE" &&
            f.PrincipalTable == "USERS" &&
            f.ConstraintName == "FK_INV_USER");
    }

    [Fact]
    public void Extractor_IgnoresDdlKeywordsInsideStringLiterals_AndPairsFkPerStatement()
    {
        var options = new DbMigratorOptions { Dialect = SqlDialect.PostgreSql };
        var dialect = MigrationDialectRegistry.Get(options);

        var sql = """
            INSERT INTO "logs" ("msg") VALUES ('FOREIGN KEY ("x") REFERENCES "secret"."vault" ("id") TABLESPACE "fake_ts"');
            ALTER TABLE "sales"."orders" ADD CONSTRAINT "fk_orders_users" FOREIGN KEY ("user_id") REFERENCES "core"."users" ("id");
            ALTER TABLE "billing"."invoices" ADD CONSTRAINT "fk_inv_orders" FOREIGN KEY ("order_id") REFERENCES "sales"."orders" ("id");
            """;

        var req = SqlPermissionRequirementExtractor.Extract([sql], options, dialect, historyTableExists: true);

        Assert.DoesNotContain("fake_ts", req.Tablespaces);
        Assert.DoesNotContain(req.ForeignKeyReferences, f => f.PrincipalTable == "vault");
        Assert.Contains(req.ForeignKeyReferences, f =>
            f.DependentSchema == "sales" && f.PrincipalSchema == "core" && f.PrincipalTable == "users");
        Assert.Contains(req.ForeignKeyReferences, f =>
            f.DependentSchema == "billing" && f.PrincipalSchema == "sales" && f.PrincipalTable == "orders");
    }

    [Fact]
    public void OracleSplitStatements_HandlesProceduresTriggersAndTrailingComments()
    {
        var sql = """
            DROP TABLE "OLD_LOG"; -- cleanup old table
            CREATE OR REPLACE TRIGGER "TRG_AUDIT"
            BEFORE INSERT ON "ORDERS"
            FOR EACH ROW
            BEGIN
                :NEW."CREATED_AT" := SYSTIMESTAMP;
            END;
            /
            CREATE TABLE "NEW_LOG" ("ID" NUMBER(19));
            """;

        var stmts = OracleMigrationDialect.SplitStatements(sql).ToList();

        Assert.Equal(3, stmts.Count);
        Assert.Equal("""DROP TABLE "OLD_LOG" """.Trim(), stmts[0]);
        Assert.Contains("""BEFORE INSERT ON "ORDERS" """.Trim(), stmts[1]);
        Assert.Contains(""":NEW."CREATED_AT" := SYSTIMESTAMP;""", stmts[1]);
        Assert.Equal("""CREATE TABLE "NEW_LOG" ("ID" NUMBER(19))""", stmts[2]);
    }

    [Fact]
    public async Task OraclePermissionChecker_FlagsMissingSchemaPrivsQuotaAndDirectReferences()
    {
        var req = new DatabasePermissionRequirements { HistoryTableName = "__db_migrator_logs" };
        req.SchemasTouched.Add("BILLING");
        req.SchemasTouched.Add("CORE");
        req.TableCreateSchemas.Add("BILLING");
        req.TableCreateSchemas.Add("");
        req.ForeignKeyReferences.Add(new ForeignKeyReferenceRequirement("BILLING", "CORE", "USERS", "FK_INV_USERS"));

        await using var conn = new FakeOracleConnection(sql =>
        {
            if (sql.Contains("FROM USER_USERS", StringComparison.OrdinalIgnoreCase))
                return [["APP_USER", "USERS"]];
            if (sql.Contains("FROM SESSION_PRIVS", StringComparison.OrdinalIgnoreCase))
                return [["CREATE TABLE"]];
            if (sql.Contains("FROM ALL_USERS", StringComparison.OrdinalIgnoreCase))
                return [["CORE"]]; // BILLING missing
            if (sql.Contains("FROM USER_TS_QUOTAS", StringComparison.OrdinalIgnoreCase))
                return [["USERS", 100L, 100L]]; // exhausted quota
            if (sql.Contains("FROM ALL_TABLES", StringComparison.OrdinalIgnoreCase))
                return [["CORE", "USERS"]];
            if (sql.Contains("FROM USER_TAB_PRIVS_RECD", StringComparison.OrdinalIgnoreCase))
                return [];
            return [];
        });

        var checks = await OraclePermissionChecker.CheckAsync(conn, req, TestContext.Current.CancellationToken);

        Assert.Contains(checks, c => c.Severity == DoctorSeverity.Error && c.Message.Contains("Schema 'BILLING' does not exist"));
        Assert.Contains(checks, c => c.Severity == DoctorSeverity.Error && c.Message.Contains("CREATE ANY TABLE"));
        Assert.Contains(checks, c => c.Severity == DoctorSeverity.Error && c.Message.Contains("ORA-01950"));
        Assert.Contains(checks, c => c.Severity == DoctorSeverity.Error && c.Message.Contains("direct REFERENCES privilege on 'CORE.USERS'"));
    }

    [Fact]
    public async Task OraclePermissionChecker_FlagsMissingVParameterPrivilege()
    {
        var req = new DatabasePermissionRequirements { HistoryTableName = "__db_migrator_logs" };
        req.TableCreateSchemas.Add("");

        await using var conn = new FakeOracleConnection(sql =>
        {
            if (sql.Contains("FROM USER_USERS", StringComparison.OrdinalIgnoreCase))
                return [["APP_USER", "USERS"]];
            if (sql.Contains("FROM SESSION_PRIVS", StringComparison.OrdinalIgnoreCase))
                return [["CREATE TABLE"], ["UNLIMITED TABLESPACE"]];
            if (sql.Contains("FROM V$PARAMETER", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("ORA-00942: table or view does not exist");
            return [];
        });

        var checks = await OraclePermissionChecker.CheckAsync(conn, req, TestContext.Current.CancellationToken);

        Assert.Contains(checks, c =>
            c.Severity == DoctorSeverity.Warning &&
            c.Message.Contains("SYS.V_$PARAMETER", StringComparison.Ordinal) &&
            c.Hint is not null &&
            c.Hint.Contains("""GRANT SELECT ON SYS.V_$PARAMETER TO "APP_USER";""", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OracleServerFeatureCompatibility_FlagsCompatibilityMismatchTypesAndStandardStringSize()
    {
        var model = new DbMigratorModel
        {
            Tables =
            [
                new TableSchema
                {
                    TableName = "ORDERS",
                    Columns =
                    [
                        new ColumnSchema { ColumnName = "PAYLOAD", SqlType = "JSON" },
                        new ColumnSchema { ColumnName = "IS_ACTIVE", SqlType = "BOOLEAN" },
                        new ColumnSchema { ColumnName = "NOTES", SqlType = "VARCHAR2(8000 CHAR)" },
                        new ColumnSchema { ColumnName = "TOKEN", SqlType = "RAW(3000)" }
                    ]
                }
            ]
        };

        var registry = new DummyRegistry();
        var dialect = new OracleMigrationDialect(OracleDbCompatibility.Oracle23);

        // Server binary is 23.5, but COMPATIBLE is pinned to 19.0.0 and MAX_STRING_SIZE is STANDARD
        await using var conn = new FakeOracleConnection(
            sql => sql.Contains("FROM V$PARAMETER", StringComparison.OrdinalIgnoreCase)
                ? [["compatible", "19.0.0"], ["max_string_size", "STANDARD"]]
                : [],
            serverVersion: "23.5.0.24.07");

        var checks = await dialect.CheckServerFeatureCompatibilityAsync(
            conn,
            [(registry, model)],
            TestContext.Current.CancellationToken);

        Assert.Contains(checks, c => c.Severity == DoctorSeverity.Error && c.Message.Contains("Oracle23") && c.Message.Contains("19.0"));
        Assert.Contains(checks, c => c.Severity == DoctorSeverity.Error && c.Message.Contains("native Oracle JSON type"));
        Assert.Contains(checks, c => c.Severity == DoctorSeverity.Error && c.Message.Contains("native Oracle BOOLEAN type"));
        Assert.Contains(checks, c => c.Severity == DoctorSeverity.Error && c.Message.Contains("VARCHAR2(8000 CHAR)") && c.Message.Contains("MAX_STRING_SIZE = STANDARD"));
        Assert.Contains(checks, c => c.Severity == DoctorSeverity.Error && c.Message.Contains("RAW(3000)") && c.Message.Contains("MAX_STRING_SIZE = STANDARD"));
    }

    [Fact]
    public async Task OracleServerFeatureCompatibility_PassesOnOracle23Extended_AndFlagsMissingVParameter()
    {
        var model = new DbMigratorModel
        {
            Tables =
            [
                new TableSchema
                {
                    TableName = "ORDERS",
                    Columns =
                    [
                        new ColumnSchema { ColumnName = "PAYLOAD", SqlType = "JSON" },
                        new ColumnSchema { ColumnName = "IS_ACTIVE", SqlType = "BOOLEAN" },
                        new ColumnSchema { ColumnName = "NOTES", SqlType = "VARCHAR2(8000 CHAR)" }
                    ]
                }
            ]
        };

        var registry = new DummyRegistry();
        var dialect = new OracleMigrationDialect(OracleDbCompatibility.Oracle23);

        await using var okConn = new FakeOracleConnection(
            sql => sql.Contains("FROM V$PARAMETER", StringComparison.OrdinalIgnoreCase)
                ? [["compatible", "23.0.0"], ["max_string_size", "EXTENDED"]]
                : [],
            serverVersion: "23.5.0.24.07");

        var okChecks = await dialect.CheckServerFeatureCompatibilityAsync(
            okConn,
            [(registry, model)],
            TestContext.Current.CancellationToken);

        Assert.Empty(okChecks);

        await using var deniedConn = new FakeOracleConnection(
            sql => sql.Contains("FROM V$PARAMETER", StringComparison.OrdinalIgnoreCase)
                ? throw new InvalidOperationException("ORA-00942: table or view does not exist")
                : [],
            serverVersion: "23.5.0.24.07");

        var deniedChecks = await dialect.CheckServerFeatureCompatibilityAsync(
            deniedConn,
            [(registry, model)],
            TestContext.Current.CancellationToken);

        Assert.Contains(deniedChecks, c =>
            c.Severity == DoctorSeverity.Warning &&
            c.Message.Contains("V$PARAMETER", StringComparison.Ordinal) &&
            c.Hint is not null &&
            c.Hint.Contains("GRANT SELECT ON SYS.V_$PARAMETER", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OraclePermissionChecker_ChecksVParameterEvenWithoutDdl_AndDistinguishesNonPermissionErrors()
    {
        var emptyReq = new DatabasePermissionRequirements { HistoryTableName = "__db_migrator_logs" };

        await using var deniedConn = new FakeOracleConnection(sql =>
        {
            if (sql.Contains("FROM USER_USERS", StringComparison.OrdinalIgnoreCase))
                return [["APP_USER", "USERS"]];
            if (sql.Contains("FROM V$PARAMETER", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("ORA-00942: table or view does not exist");
            return [];
        });

        var deniedChecks = await OraclePermissionChecker.CheckAsync(deniedConn, emptyReq, TestContext.Current.CancellationToken);
        Assert.Contains(deniedChecks, c =>
            c.Severity == DoctorSeverity.Warning &&
            c.Hint is not null &&
            c.Hint.Contains("""GRANT SELECT ON SYS.V_$PARAMETER TO "APP_USER";""", StringComparison.Ordinal));

        await using var netErrConn = new FakeOracleConnection(sql =>
        {
            if (sql.Contains("FROM USER_USERS", StringComparison.OrdinalIgnoreCase))
                return [["APP_USER", "USERS"]];
            if (sql.Contains("FROM V$PARAMETER", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("ORA-03113: end-of-file on communication channel");
            return [];
        });

        var netChecks = await OraclePermissionChecker.CheckAsync(netErrConn, emptyReq, TestContext.Current.CancellationToken);
        Assert.Contains(netChecks, c =>
            c.Severity == DoctorSeverity.Warning &&
            c.Message.Contains("ORA-03113", StringComparison.Ordinal) &&
            c.Hint is null);

        await using var sqlSpyCmd = netErrConn.CreateCommand();
        var predicate = SqlFormatHelper.BuildOracleChunkedInPredicate(sqlSpyCmd, "OWNER", "o", ["billing", "sales"]);
        Assert.Equal("OWNER IN (:o0, :o1)", predicate);
        Assert.Equal(["o0", "o1"], sqlSpyCmd.Parameters.Cast<DbParameter>().Select(p => p.ParameterName).ToList());
    }

    [Fact]
    public async Task OracleServerFeatureCompatibility_ChecksNvarchar2Limit_AndPrimaryKeyAndSequenceIdentifierLengths()
    {
        var model = new DbMigratorModel
        {
            Sequences =
            [
                new SequenceSchema { Name = "SEQ_VERY_LONG_SEQUENCE_NAME_OVER_30_BYTES" }
            ],
            Tables =
            [
                new TableSchema
                {
                    TableName = "ORDERS",
                    PrimaryKey = new PrimaryKeySchema { Name = "PK_VERY_LONG_PRIMARY_KEY_NAME_OVER_30_BYTES" },
                    Columns =
                    [
                        new ColumnSchema { ColumnName = "SUMMARY", SqlType = "NVARCHAR2(2000)" },
                        new ColumnSchema { ColumnName = "DETAILS", SqlType = "NVARCHAR2(3000)" }
                    ]
                }
            ]
        };

        var registry = new DummyRegistry();
        var dialect = new OracleMigrationDialect(OracleDbCompatibility.Oracle19);

        await using var conn = new FakeOracleConnection(
            sql => sql.Contains("FROM V$PARAMETER", StringComparison.OrdinalIgnoreCase)
                ? [["compatible", "12.1.0"], ["max_string_size", "STANDARD"]]
                : [],
            serverVersion: "19.24.0.0.0");

        var checks = await dialect.CheckServerFeatureCompatibilityAsync(
            conn,
            [(registry, model)],
            TestContext.Current.CancellationToken);

        Assert.Contains(checks, c => c.Severity == DoctorSeverity.Error && c.Message.Contains("NVARCHAR2(3000)") && c.Message.Contains("2000-character"));
        Assert.DoesNotContain(checks, c => c.Message.Contains("NVARCHAR2(2000)"));
        Assert.Contains(checks, c => c.Severity == DoctorSeverity.Error && c.Message.Contains("Primary key") && c.Message.Contains("30-byte"));
        Assert.Contains(checks, c => c.Severity == DoctorSeverity.Error && c.Message.Contains("Sequence") && c.Message.Contains("30-byte"));
    }

    [Fact]
    public void OracleDialectGenerator_CrossSchemaFk_EmitsGuardedReferenceGrantByDefault_Deduplicates_AndCanBeDisabled()
    {
        var ops = new List<SharpPersistence.Migrator.Diffing.SchemaOperation>
        {
            new SharpPersistence.Migrator.Diffing.AddForeignKeyOp(
                "FAM",
                "FIXED_ASSET_ITEM",
                new ForeignKeySchema
                {
                    Name = "FK_FAI_ACTION_STATUS",
                    DependentColumns = ["ACTION_STATUS_ID"],
                    PrincipalSchema = "CNFG",
                    PrincipalTable = "WORKFLOW_ACTIONS",
                    PrincipalColumns = ["ID"]
                }),
            new SharpPersistence.Migrator.Diffing.AddForeignKeyOp(
                "FAM",
                "FIXED_ASSET_LOG",
                new ForeignKeySchema
                {
                    Name = "FK_FAL_ACTION_STATUS",
                    DependentColumns = ["ACTION_STATUS_ID"],
                    PrincipalSchema = "CNFG",
                    PrincipalTable = "WORKFLOW_ACTIONS",
                    PrincipalColumns = ["ID"]
                }),
            new SharpPersistence.Migrator.Diffing.AddForeignKeyOp(
                "FAM",
                "FIXED_ASSET_ITEM",
                new ForeignKeySchema
                {
                    Name = "FK_FAI_SAME_SCHEMA",
                    DependentColumns = ["PARENT_ID"],
                    PrincipalSchema = "FAM",
                    PrincipalTable = "FIXED_ASSET_GROUP",
                    PrincipalColumns = ["ID"]
                })
        };

        var defaultSql = new OracleDialectGenerator().GenerateSql(ops);
        var grantToken = """GRANT REFERENCES ON "CNFG"."WORKFLOW_ACTIONS" TO "FAM" """.TrimEnd();
        var grantCount = defaultSql.Split(grantToken, StringSplitOptions.None).Length - 1;
        Assert.Equal(1, grantCount);
        Assert.True(
            defaultSql.IndexOf(grantToken, StringComparison.Ordinal) <
            defaultSql.IndexOf("FK_FAI_ACTION_STATUS", StringComparison.Ordinal));
        Assert.DoesNotContain("FIXED_ASSET_GROUP\" TO \"FAM\"", defaultSql, StringComparison.Ordinal);

        var disabledSql = new OracleDialectGenerator(emitReferenceGrants: false).GenerateSql(ops);
        Assert.DoesNotContain("GRANT REFERENCES", disabledSql, StringComparison.Ordinal);

        var model = new DbMigratorModel
        {
            Dialect = SqlDialect.Oracle,
            Tables =
            [
                new TableSchema
                {
                    Schema = "FAM",
                    TableName = "FIXED_ASSET_ITEM",
                    Columns =
                    [
                        new ColumnSchema { ColumnName = "ID", SqlType = "RAW(16)" },
                        new ColumnSchema { ColumnName = "ACTION_STATUS_ID", SqlType = "RAW(16)" }
                    ],
                    ForeignKeys =
                    [
                        new ForeignKeySchema
                        {
                            Name = "FK_FAI_ACTION_STATUS",
                            DependentColumns = ["ACTION_STATUS_ID"],
                            PrincipalSchema = "CNFG",
                            PrincipalTable = "WORKFLOW_ACTIONS",
                            PrincipalColumns = ["ID"]
                        }
                    ]
                }
            ]
        };

        var diffWithGrantsDisabled = SharpPersistence.Migrator.Diffing.StandaloneSchemaDiffer.GenerateDiff(
            model,
            existingSnapshotJson: null,
            sqlDialect: SqlDialect.Oracle,
            interactiveRenamePrompt: false,
            oracleOptions: new OracleMigratorOptions { EmitReferenceGrants = false });
        Assert.DoesNotContain("GRANT REFERENCES", diffWithGrantsDisabled.SqlScript, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OraclePermissionChecker_InlineReferenceGrant_RequiresGrantAnyObjectPrivilege()
    {
        var dialect = new OracleMigrationDialect();
        var sql = new OracleDialectGenerator().GenerateSql(
        [
            new SharpPersistence.Migrator.Diffing.AddForeignKeyOp(
                "FAM",
                "FIXED_ASSET_ITEM",
                new ForeignKeySchema
                {
                    Name = "FK_FAI_ACTION_STATUS",
                    DependentColumns = ["ACTION_STATUS_ID"],
                    PrincipalSchema = "CNFG",
                    PrincipalTable = "WORKFLOW_ACTIONS",
                    PrincipalColumns = ["ID"]
                })
        ]);

        var opts = new DbMigratorOptions { Dialect = SqlDialect.Oracle };
        var req = SqlPermissionRequirementExtractor.Extract([sql], opts, dialect, historyTableExists: true);
        Assert.Contains(req.ObjectGrants, g =>
            g.ObjectSchema == "CNFG" &&
            g.ObjectName == "WORKFLOW_ACTIONS" &&
            g.Grantee == "FAM" &&
            g.Privilege == "REFERENCES");

        await using var missingGrantPrivConn = new FakeOracleConnection(query =>
        {
            if (query.Contains("FROM USER_USERS", StringComparison.OrdinalIgnoreCase)) return [["DB_MIGRATOR", "USERS"]];
            if (query.Contains("FROM SESSION_PRIVS", StringComparison.OrdinalIgnoreCase)) return [["ALTER ANY TABLE"], ["UNLIMITED TABLESPACE"], ["EXECUTE ANY PROCEDURE"]];
            if (query.Contains("FROM ALL_USERS", StringComparison.OrdinalIgnoreCase)) return [["FAM"], ["CNFG"]];
            if (query.Contains("FROM ALL_TABLES", StringComparison.OrdinalIgnoreCase)) return [["CNFG", "WORKFLOW_ACTIONS"]];
            return [];
        });

        var missingChecks = await OraclePermissionChecker.CheckAsync(missingGrantPrivConn, req, TestContext.Current.CancellationToken);
        Assert.Contains(missingChecks, c =>
            c.Severity == DoctorSeverity.Error &&
            c.Message.Contains("GRANT ANY OBJECT PRIVILEGE", StringComparison.Ordinal));
        Assert.DoesNotContain(missingChecks, c =>
            c.Message.Contains("lacks direct REFERENCES privilege", StringComparison.Ordinal));

        await using var fullPrivConn = new FakeOracleConnection(query =>
        {
            if (query.Contains("FROM USER_USERS", StringComparison.OrdinalIgnoreCase)) return [["DB_MIGRATOR", "USERS"]];
            if (query.Contains("FROM SESSION_PRIVS", StringComparison.OrdinalIgnoreCase))
            {
                return
                [
                    ["CREATE ANY TABLE"], ["ALTER ANY TABLE"], ["DROP ANY TABLE"],
                    ["CREATE ANY INDEX"], ["ALTER ANY INDEX"], ["DROP ANY INDEX"],
                    ["CREATE ANY SEQUENCE"], ["ALTER ANY SEQUENCE"], ["DROP ANY SEQUENCE"], ["SELECT ANY SEQUENCE"],
                    ["COMMENT ANY TABLE"],
                    ["GRANT ANY OBJECT PRIVILEGE"], ["UNLIMITED TABLESPACE"], ["EXECUTE ANY PROCEDURE"]
                ];
            }
            if (query.Contains("FROM ALL_USERS", StringComparison.OrdinalIgnoreCase)) return [["FAM"], ["CNFG"]];
            if (query.Contains("FROM ALL_TABLES", StringComparison.OrdinalIgnoreCase)) return [["CNFG", "WORKFLOW_ACTIONS"]];
            return [];
        });

        var passChecks = await OraclePermissionChecker.CheckAsync(fullPrivConn, req, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(passChecks, c => c.Severity == DoctorSeverity.Error);
    }

    [Fact]
    public async Task OraclePermissionChecker_CrossSchemaFkWithoutInlineGrant_ChecksAllTabPrivsForDependentSchema()
    {
        var dialect = new OracleMigrationDialect();
        var sql = new OracleDialectGenerator(emitReferenceGrants: false).GenerateSql(
        [
            new SharpPersistence.Migrator.Diffing.AddForeignKeyOp(
                "FAM",
                "FIXED_ASSET_ITEM",
                new ForeignKeySchema
                {
                    Name = "FK_FAI_ACTION_STATUS",
                    DependentColumns = ["ACTION_STATUS_ID"],
                    PrincipalSchema = "CNFG",
                    PrincipalTable = "WORKFLOW_ACTIONS",
                    PrincipalColumns = ["ID"]
                })
        ]);

        var opts = new DbMigratorOptions { Dialect = SqlDialect.Oracle };
        var req = SqlPermissionRequirementExtractor.Extract(
            [sql, """GRANT SELECT ON "CNFG"."WORKFLOW_ACTIONS" TO PUBLIC;"""],
            opts,
            dialect,
            historyTableExists: true);
        Assert.DoesNotContain("PUBLIC", req.SchemasTouched);

        List<object[]> coreCrossSchemaPrivs =
        [
            ["CREATE ANY TABLE"], ["ALTER ANY TABLE"], ["DROP ANY TABLE"],
            ["CREATE ANY INDEX"], ["ALTER ANY INDEX"], ["DROP ANY INDEX"],
            ["CREATE ANY SEQUENCE"], ["ALTER ANY SEQUENCE"], ["DROP ANY SEQUENCE"], ["SELECT ANY SEQUENCE"],
            ["COMMENT ANY TABLE"],
            ["REFERENCES ANY TABLE"], ["GRANT ANY OBJECT PRIVILEGE"], ["UNLIMITED TABLESPACE"], ["EXECUTE ANY PROCEDURE"]
        ];

        await using var dbaVisibleConn = new FakeOracleConnection(query =>
        {
            if (query.Contains("FROM USER_USERS", StringComparison.OrdinalIgnoreCase)) return [["DB_MIGRATOR", "USERS"]];
            if (query.Contains("FROM SESSION_PRIVS", StringComparison.OrdinalIgnoreCase)) return coreCrossSchemaPrivs;
            if (query.Contains("FROM ALL_USERS", StringComparison.OrdinalIgnoreCase)) return [["FAM"], ["CNFG"]];
            if (query.Contains("FROM ALL_TABLES", StringComparison.OrdinalIgnoreCase)) return [["CNFG", "WORKFLOW_ACTIONS"]];
            if (query.Contains("FROM DBA_TAB_PRIVS", StringComparison.OrdinalIgnoreCase)) return [];
            return [];
        });

        var dbaChecks = await OraclePermissionChecker.CheckAsync(dbaVisibleConn, req, TestContext.Current.CancellationToken);
        Assert.Contains(dbaChecks, c =>
            c.Severity == DoctorSeverity.Error &&
            c.Message.Contains("Oracle schema 'FAM' lacks direct REFERENCES privilege on 'CNFG.WORKFLOW_ACTIONS'", StringComparison.Ordinal) &&
            c.Hint == """GRANT REFERENCES ON "CNFG"."WORKFLOW_ACTIONS" TO "FAM";""");

        await using var noDbaViewConn = new FakeOracleConnection(query =>
        {
            if (query.Contains("FROM USER_USERS", StringComparison.OrdinalIgnoreCase)) return [["DB_MIGRATOR", "USERS"]];
            if (query.Contains("FROM SESSION_PRIVS", StringComparison.OrdinalIgnoreCase)) return coreCrossSchemaPrivs;
            if (query.Contains("FROM ALL_USERS", StringComparison.OrdinalIgnoreCase)) return [["FAM"], ["CNFG"]];
            if (query.Contains("FROM ALL_TABLES", StringComparison.OrdinalIgnoreCase)) return [["CNFG", "WORKFLOW_ACTIONS"]];
            if (query.Contains("FROM DBA_TAB_PRIVS", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("ORA-00942: table or view does not exist");
            if (query.Contains("FROM ALL_TAB_PRIVS", StringComparison.OrdinalIgnoreCase)) return [];
            return [];
        });

        var fallbackChecks = await OraclePermissionChecker.CheckAsync(noDbaViewConn, req, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(fallbackChecks, c => c.Severity == DoctorSeverity.Error);
        Assert.Contains(fallbackChecks, c =>
            c.Severity == DoctorSeverity.Warning &&
            c.Message.Contains("Could not confirm via ALL_TAB_PRIVS", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OraclePermissionChecker_HybridBaseline_FlagsMissingSequencePrivsForIdentityAndSkipsUnusedNonCorePrivs()
    {
        var dialect = new OracleMigrationDialect();
        var sql = """
            DECLARE
                v_cnt NUMBER := 0;
            BEGIN
                SELECT COUNT(*) INTO v_cnt FROM ALL_TABLES WHERE OWNER = 'ACM' AND TABLE_NAME = 'OUTBOX';
                IF v_cnt = 0 THEN
                    EXECUTE IMMEDIATE 'CREATE TABLE "ACM"."OUTBOX" (
                        "ID" NUMBER(19) GENERATED ALWAYS AS IDENTITY NOT NULL,
                        CONSTRAINT "PK_OUTBOX" PRIMARY KEY ("ID")
                    )';
                END IF;
            END;
            """;

        var req = SqlPermissionRequirementExtractor.Extract([sql], new DbMigratorOptions { Dialect = SqlDialect.Oracle }, dialect, historyTableExists: true);
        Assert.Contains("ACM", req.SequenceCreateSchemas);

        // User has table/index/comment privileges, but is missing sequence privileges (exact ORA-01031 case)
        await using var conn = new FakeOracleConnection(query =>
        {
            if (query.Contains("FROM USER_USERS", StringComparison.OrdinalIgnoreCase)) return [["DB_MIGRATOR", "USERS"]];
            if (query.Contains("FROM SESSION_PRIVS", StringComparison.OrdinalIgnoreCase))
            {
                return
                [
                    ["CREATE ANY TABLE"], ["ALTER ANY TABLE"], ["DROP ANY TABLE"],
                    ["CREATE ANY INDEX"], ["ALTER ANY INDEX"], ["DROP ANY INDEX"],
                    ["COMMENT ANY TABLE"], ["UNLIMITED TABLESPACE"], ["EXECUTE ANY PROCEDURE"]
                ];
            }
            if (query.Contains("FROM ALL_USERS", StringComparison.OrdinalIgnoreCase)) return [["ACM"]];
            return [];
        });

        var checks = await OraclePermissionChecker.CheckAsync(conn, req, TestContext.Current.CancellationToken);
        Assert.Contains(checks, c =>
            c.Severity == DoctorSeverity.Error &&
            c.Message.Contains("CREATE ANY SEQUENCE", StringComparison.Ordinal) &&
            c.Message.Contains("SELECT ANY SEQUENCE", StringComparison.Ordinal));
        Assert.DoesNotContain(checks, c => c.Message.Contains("SYNONYM", StringComparison.Ordinal));
        Assert.DoesNotContain(checks, c => c.Message.Contains("DELETE ANY TABLE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OraclePermissionChecker_OwnSchemaIdentity_RequiresOnlyCreateTableAndCreateSequence()
    {
        var dialect = new OracleMigrationDialect();
        var sql = """
            CREATE TABLE "APP_USER"."ORDERS" (
                "ID" NUMBER(19) GENERATED ALWAYS AS IDENTITY NOT NULL
            );
            """;

        var req = SqlPermissionRequirementExtractor.Extract([sql], new DbMigratorOptions { Dialect = SqlDialect.Oracle }, dialect, historyTableExists: true);
        await using var conn = new FakeOracleConnection(query =>
        {
            if (query.Contains("FROM USER_USERS", StringComparison.OrdinalIgnoreCase)) return [["APP_USER", "USERS"]];
            if (query.Contains("FROM SESSION_PRIVS", StringComparison.OrdinalIgnoreCase))
            {
                return [["CREATE TABLE"], ["UNLIMITED TABLESPACE"], ["EXECUTE ANY PROCEDURE"]];
            }
            return [];
        });

        var checks = await OraclePermissionChecker.CheckAsync(conn, req, TestContext.Current.CancellationToken);
        Assert.Contains(checks, c => c.Severity == DoctorSeverity.Error && c.Message.Contains("CREATE SEQUENCE", StringComparison.Ordinal));
        Assert.DoesNotContain(checks, c => c.Message.Contains("ANY ", StringComparison.Ordinal));
    }

    [Fact]
    public void SqlPermissionRequirementExtractor_ExtractsNonCoreDdlAndCrossSchemaDml()
    {
        var dialect = new OracleMigrationDialect();
        var sql = """
            CREATE OR REPLACE VIEW "ACM"."V_ROLES" AS SELECT 1 FROM DUAL;
            CREATE OR REPLACE TRIGGER "ACM"."TRG_ROLES" BEFORE INSERT ON "ACM"."ROLES" FOR EACH ROW BEGIN NULL; END;
            INSERT INTO "ACM"."ROLES" ("NAME") VALUES ('Admin');
            UPDATE "ACM"."ROLES" SET "NAME" = 'SuperAdmin';
            DELETE FROM "ACM"."ROLES" WHERE "NAME" = 'Temp';
            """;

        var req = SqlPermissionRequirementExtractor.Extract([sql], new DbMigratorOptions { Dialect = SqlDialect.Oracle }, dialect, historyTableExists: true);
        Assert.Contains("ACM", req.ViewCreateSchemas);
        Assert.Contains("ACM", req.TriggerCreateSchemas);
        Assert.Contains("ACM", req.DmlInsertSchemas);
        Assert.Contains("ACM", req.DmlUpdateSchemas);
        Assert.Contains("ACM", req.DmlDeleteSchemas);
        Assert.Contains("ACM", req.DmlSelectSchemas);

        var checks = new List<DoctorCheckItem>();
        OraclePermissionChecker.CheckSystemPrivileges(
            "DB_MIGRATOR",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "CREATE ANY TABLE", "ALTER ANY TABLE", "DROP ANY TABLE",
                "CREATE ANY INDEX", "ALTER ANY INDEX", "DROP ANY INDEX",
                "CREATE ANY SEQUENCE", "ALTER ANY SEQUENCE", "DROP ANY SEQUENCE", "SELECT ANY SEQUENCE",
                "COMMENT ANY TABLE"
            },
            req,
            s => string.IsNullOrWhiteSpace(s) ? "DB_MIGRATOR" : s.Trim().ToUpperInvariant(),
            touchesOtherSchemas: true,
            checks);

        Assert.Contains(checks, c => c.Message.Contains("CREATE ANY VIEW", StringComparison.Ordinal));
        Assert.Contains(checks, c => c.Message.Contains("CREATE ANY TRIGGER", StringComparison.Ordinal));
        Assert.Contains(checks, c => c.Message.Contains("INSERT ANY TABLE", StringComparison.Ordinal));
        Assert.Contains(checks, c => c.Message.Contains("UPDATE ANY TABLE", StringComparison.Ordinal));
        Assert.Contains(checks, c => c.Message.Contains("DELETE ANY TABLE", StringComparison.Ordinal));
        Assert.Contains(checks, c => c.Message.Contains("SELECT ANY TABLE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PostgresPermissionChecker_ChecksViewSchemaCreate_ExistingHistoryTable_AndExistingTableDml()
    {
        var dialect = new PostgresMigrationDialect();
        var sql = """
            CREATE OR REPLACE VIEW "reporting"."v_sales" AS SELECT 1;
            CREATE OR REPLACE FUNCTION "reporting"."fn_ping"() RETURNS int LANGUAGE sql AS $$ SELECT 1 $$;
            INSERT INTO "sales"."currencies" ("code") VALUES ('USD');
            UPDATE "sales"."currencies" SET "code" = 'EUR';
            DELETE FROM "sales"."audit_log" WHERE "id" = 1;
            """;

        var req = SqlPermissionRequirementExtractor.Extract(
            [sql],
            new DbMigratorOptions { Dialect = SqlDialect.PostgreSql },
            dialect,
            historyTableExists: true);

        await using var conn = new FakeOracleConnection(query =>
        {
            if (query.Contains("FROM pg_catalog.pg_roles", StringComparison.OrdinalIgnoreCase))
            {
                return [["app_migrator", "appdb", false, false]];
            }

            if (query.Contains("FROM pg_catalog.pg_namespace", StringComparison.OrdinalIgnoreCase))
            {
                return
                [
                    ["public", true, true],
                    ["reporting", true, false],
                    ["sales", true, true]
                ];
            }

            if (query.Contains("FROM pg_catalog.pg_class", StringComparison.OrdinalIgnoreCase))
            {
                return
                [
                    ["public", DbMigratorConsts.HistoryTableName, false, false, false, false, false, false],
                    ["sales", "currencies", false, false, true, false, false, false],
                    ["sales", "audit_log", false, false, false, true, true, false]
                ];
            }

            return [];
        });

        var checks = await PostgresPermissionChecker.CheckAsync(conn, req, TestContext.Current.CancellationToken);

        Assert.Contains(checks, c =>
            c.Severity == DoctorSeverity.Error &&
            c.Message.Contains("lacks CREATE privilege on schema 'reporting'", StringComparison.Ordinal));
        Assert.Contains(checks, c =>
            c.Severity == DoctorSeverity.Error &&
            c.Message.Contains("lacks SELECT, INSERT privilege(s) on migration history table 'public.__db_migrator_logs'", StringComparison.Ordinal));
        Assert.Contains(checks, c =>
            c.Severity == DoctorSeverity.Error &&
            c.Message.Contains("lacks INSERT, UPDATE privilege(s) on existing table 'sales.currencies'", StringComparison.Ordinal));
        Assert.Contains(checks, c =>
            c.Severity == DoctorSeverity.Error &&
            c.Message.Contains("lacks DELETE, SELECT privilege(s) on existing table 'sales.audit_log'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PostgresPermissionChecker_Pg12_SkipsAvailableExtensionVersionsTrustedColumn()
    {
        var dialect = new PostgresMigrationDialect();
        var sql = """
            CREATE EXTENSION IF NOT EXISTS "uuid-ossp";
            CREATE EXTENSION IF NOT EXISTS "pg_trgm";
            """;

        var req = SqlPermissionRequirementExtractor.Extract(
            [sql],
            new DbMigratorOptions { Dialect = SqlDialect.PostgreSql },
            dialect,
            historyTableExists: true);

        var executedQueries = new List<string>();
        await using var conn = new FakeOracleConnection(query =>
        {
            executedQueries.Add(query);

            if (query.Contains("FROM pg_catalog.pg_roles", StringComparison.OrdinalIgnoreCase))
            {
                return [["app_user", "appdb", false, true]];
            }

            if (query.Contains("FROM pg_catalog.pg_extension", StringComparison.OrdinalIgnoreCase))
            {
                return [["uuid-ossp", true, false]];
            }

            if (query.Contains("FROM pg_catalog.pg_namespace", StringComparison.OrdinalIgnoreCase))
            {
                return [["public", true, true]];
            }

            if (query.Contains("FROM pg_catalog.pg_class", StringComparison.OrdinalIgnoreCase))
            {
                return [["public", DbMigratorConsts.HistoryTableName, true, true, false, false, false, false]];
            }

            return [];
        }, serverVersion: "12.18");

        var checks = await PostgresPermissionChecker.CheckAsync(conn, req, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(executedQueries, q => q.Contains("pg_available_extension_versions", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(checks, c => c.Message.Contains("uuid-ossp", StringComparison.Ordinal));
        Assert.Contains(checks, c =>
            c.Severity == DoctorSeverity.Error &&
            c.Message.Contains("cannot install PostgreSQL extension 'pg_trgm'", StringComparison.Ordinal));
    }

    private sealed class DummyRegistry : SharpPersistence.Migrator.Abstractions.IEntityRegistry
    {
        public string Name => "Dummy";
        public void Configure(SharpPersistence.Migrator.Abstractions.IEntityRegistryBuilder builder) { }
    }

    private sealed class FakeOracleConnection(Func<string, List<object[]>> queryHandler, string serverVersion = "19.0") : DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "ORCL";
        public override string DataSource => "fake";
        public override string ServerVersion => serverVersion;
        public override ConnectionState State => ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => new FakeOracleCommand(queryHandler);
    }

    private sealed class FakeOracleCommand(Func<string, List<object[]>> queryHandler) : DbCommand
    {
        private readonly FakeParamCollection _params = new();
        [AllowNull]
        public override string CommandText { get; set; } = string.Empty;
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; }
        protected override DbParameterCollection DbParameterCollection => _params;
        protected override DbTransaction? DbTransaction { get; set; }
        public override void Cancel() { }
        public override int ExecuteNonQuery() => 0;
        public override object? ExecuteScalar() => null;
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => new FakeParam();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => new FakeReader(queryHandler(CommandText));
    }

    private sealed class FakeParam : DbParameter
    {
        public override DbType DbType { get; set; }
        public override ParameterDirection Direction { get; set; }
        public override bool IsNullable { get; set; }
        [AllowNull]
        public override string ParameterName { get; set; } = string.Empty;
        public override int Size { get; set; }
        [AllowNull]
        public override string SourceColumn { get; set; } = string.Empty;
        public override bool SourceColumnNullMapping { get; set; }
        public override object? Value { get; set; }
        public override void ResetDbType() { }
    }

    private sealed class FakeParamCollection : DbParameterCollection
    {
        private readonly List<object> _items = [];
        public override int Count => _items.Count;
        public override object SyncRoot => _items;
        public override int Add(object value) { _items.Add(value); return _items.Count - 1; }
        public override void AddRange(Array values) { foreach (var v in values) _items.Add(v!); }
        public override void Clear() => _items.Clear();
        public override bool Contains(object value) => _items.Contains(value);
        public override bool Contains(string value) => false;
        public override void CopyTo(Array array, int index) => ((ICollection)_items).CopyTo(array, index);
        public override IEnumerator GetEnumerator() => _items.GetEnumerator();
        public override int IndexOf(object value) => _items.IndexOf(value);
        public override int IndexOf(string parameterName) => -1;
        public override void Insert(int index, object value) => _items.Insert(index, value);
        public override void Remove(object value) => _items.Remove(value);
        public override void RemoveAt(int index) => _items.RemoveAt(index);
        public override void RemoveAt(string parameterName) { }
        protected override DbParameter GetParameter(int index) => (DbParameter)_items[index];
        protected override DbParameter GetParameter(string parameterName) => throw new NotSupportedException();
        protected override void SetParameter(int index, DbParameter value) => _items[index] = value;
        protected override void SetParameter(string parameterName, DbParameter value) { }
    }

    private sealed class FakeReader(List<object[]> rows) : DbDataReader
    {
        private int _index = -1;
        public override int FieldCount => rows.Count > 0 ? rows[0].Length : 0;
        public override bool HasRows => rows.Count > 0;
        public override bool IsClosed => false;
        public override int RecordsAffected => 0;
        public override int Depth => 0;
        public override object this[int ordinal] => rows[_index][ordinal];
        public override object this[string name] => throw new NotSupportedException();
        public override bool Read() => ++_index < rows.Count;
        public override string GetString(int ordinal) => (string)rows[_index][ordinal];
        public override object GetValue(int ordinal) => rows[_index][ordinal];
        public override bool IsDBNull(int ordinal) => rows[_index][ordinal] is null or DBNull;
        public override bool GetBoolean(int ordinal) => (bool)rows[_index][ordinal];
        public override byte GetByte(int ordinal) => Convert.ToByte(rows[_index][ordinal]);
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => 0;
        public override char GetChar(int ordinal) => Convert.ToChar(rows[_index][ordinal]);
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => 0;
        public override string GetDataTypeName(int ordinal) => string.Empty;
        public override DateTime GetDateTime(int ordinal) => (DateTime)rows[_index][ordinal];
        public override decimal GetDecimal(int ordinal) => Convert.ToDecimal(rows[_index][ordinal]);
        public override double GetDouble(int ordinal) => Convert.ToDouble(rows[_index][ordinal]);
        public override IEnumerator GetEnumerator() => rows.GetEnumerator();
        public override Type GetFieldType(int ordinal) => rows[_index][ordinal].GetType();
        public override float GetFloat(int ordinal) => Convert.ToSingle(rows[_index][ordinal]);
        public override Guid GetGuid(int ordinal) => (Guid)rows[_index][ordinal];
        public override short GetInt16(int ordinal) => Convert.ToInt16(rows[_index][ordinal]);
        public override int GetInt32(int ordinal) => Convert.ToInt32(rows[_index][ordinal]);
        public override long GetInt64(int ordinal) => Convert.ToInt64(rows[_index][ordinal]);
        public override string GetName(int ordinal) => string.Empty;
        public override int GetOrdinal(string name) => -1;
        public override int GetValues(object[] values) => 0;
        public override bool NextResult() => false;
    }
}
