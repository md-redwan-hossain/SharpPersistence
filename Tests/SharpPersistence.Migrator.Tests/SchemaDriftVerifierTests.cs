using SharpPersistence.Enums;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Tests;

public sealed class SchemaDriftVerifierTests
{
    private static DbMigratorOptions CreatePostgresOptions() =>
        new()
        {
            Dialect = SqlDialect.PostgreSql,
            IdentifierCase = SqlIdentifierCase.LowerSnakeCase
        };

    [Fact]
    public void VerifyCore_DetectsMissingTable_MissingColumn_ExtraColumn_TypeAndNullabilityDrift()
    {
        var verifier = new SchemaDriftVerifier(CreatePostgresOptions());

        var orders = new TableSchema
        {
            EntityName = "App.Order",
            Schema = "sales",
            TableName = "orders",
            PrimaryKey = new PrimaryKeySchema { Name = "pk_orders", ColumnNames = ["id"] },
            Columns =
            [
                new ColumnSchema { PropertyName = "Id", ColumnName = "id", SqlType = "bigint", IsNullable = false },
                new ColumnSchema { PropertyName = "Code", ColumnName = "code", SqlType = "character varying(100)", IsNullable = false },
                new ColumnSchema { PropertyName = "MissingCol", ColumnName = "missing_col", SqlType = "text", IsNullable = true }
            ]
        };

        var missingTable = new TableSchema
        {
            EntityName = "App.Invoice",
            Schema = "sales",
            TableName = "invoices",
            Columns = [new ColumnSchema { PropertyName = "Id", ColumnName = "id", SqlType = "bigint", IsNullable = false }]
        };

        var liveCols = new Dictionary<(string Schema, string TableName), Dictionary<string, LiveColumnInfo>>
        {
            [("sales", "orders")] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["ID"] = new LiveColumnInfo(false, "bigint"), // case difference must match consistently with Adapt
                ["CODE"] = new LiveColumnInfo(true, "character varying(50)"),
                ["extra_col"] = new LiveColumnInfo(true, "integer")
            }
        };

        var liveObjects = new Dictionary<(string Schema, string TableName), LiveTableObjects>
        {
            [("sales", "orders")] = new()
            {
                PrimaryKey = new LivePrimaryKeyInfo("pk_orders", ["id"])
            }
        };

        var items = verifier.VerifyCore(
            [("SalesRegistry", orders), ("SalesRegistry", missingTable)],
            liveCols,
            liveObjects);

        Assert.Contains(items, i => i.Kind == "MissingTable" && i.TableName == "sales.invoices");
        Assert.Contains(items, i => i.Kind == "MissingColumn" && i.ColumnName == "missing_col");
        Assert.Contains(items, i => i.Kind == "ExtraColumn" && i.ColumnName == "extra_col");
        Assert.Contains(items, i => i.Kind == "TypeMismatch" && i.ColumnName == "code");
        Assert.Contains(items, i => i.Kind == "NullabilityMismatch" && i.ColumnName == "code");
        // ID matched case-insensitively without false MissingColumn/ExtraColumn, while flagging exact-case drift
        Assert.DoesNotContain(items, i => string.Equals(i.ColumnName, "id", StringComparison.OrdinalIgnoreCase) && i.Kind is "MissingColumn" or "ExtraColumn");
        Assert.Contains(items, i => i.Kind == "ColumnNameCaseMismatch" && i.ColumnName == "id" && i.Actual == "ID");
    }

    [Fact]
    public void VerifyCore_DetectsMissingPrimaryKey_ForeignKeyMismatch_AndMissingIndex()
    {
        var verifier = new SchemaDriftVerifier(CreatePostgresOptions());

        var orders = new TableSchema
        {
            EntityName = "App.Order",
            Schema = "sales",
            TableName = "orders",
            PrimaryKey = new PrimaryKeySchema { Name = "pk_orders", ColumnNames = ["id"] },
            Columns =
            [
                new ColumnSchema { PropertyName = "Id", ColumnName = "id", SqlType = "bigint", IsNullable = false },
                new ColumnSchema { PropertyName = "CustomerId", ColumnName = "customer_id", SqlType = "bigint", IsNullable = false }
            ],
            ForeignKeys =
            [
                new ForeignKeySchema
                {
                    Name = "fk_orders_customer",
                    DependentColumns = ["customer_id"],
                    PrincipalSchema = "sales",
                    PrincipalTable = "customers",
                    PrincipalColumns = ["id"],
                    OnDelete = DbReferentialAction.Cascade,
                    IsNotValid = false
                }
            ],
            Indexes =
            [
                new IndexSchema
                {
                    Name = "ix_orders_customer_id",
                    IsUnique = false,
                    Keys = [new IndexKeySchema { ColumnName = "customer_id" }]
                }
            ]
        };

        var liveCols = new Dictionary<(string Schema, string TableName), Dictionary<string, LiveColumnInfo>>
        {
            [("sales", "orders")] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["id"] = new LiveColumnInfo(false, "bigint"),
                ["customer_id"] = new LiveColumnInfo(false, "bigint")
            }
        };

        var liveObj = new LiveTableObjects();
        liveObj.ForeignKeys["fk_orders_customer"] = new LiveForeignKeyInfo(
            "fk_orders_customer",
            ["customer_id"],
            "sales",
            "customers",
            ["id"],
            DbReferentialAction.NoAction,
            IsValidated: false);

        var items = verifier.VerifyCore(
            [("SalesRegistry", orders)],
            liveCols,
            new Dictionary<(string, string), LiveTableObjects> { [("sales", "orders")] = liveObj });

        Assert.Contains(items, i => i.Kind == "MissingPrimaryKey");
        Assert.Contains(items, i => i.Kind == "ForeignKeyMismatch");
        Assert.Contains(items, i => i.Kind == "MissingIndex");
    }

    [Fact]
    public void VerifyCore_MatchesSchemaAndTableNamesCaseInsensitively_AndFlagsExactCaseDrift()
    {
        var verifier = new SchemaDriftVerifier(CreatePostgresOptions());
        var orders = new TableSchema
        {
            EntityName = "App.Order",
            Schema = "sales",
            TableName = "orders",
            PrimaryKey = new PrimaryKeySchema { Name = "pk_orders", ColumnNames = ["id"] },
            Columns = [new ColumnSchema { PropertyName = "Id", ColumnName = "id", SqlType = "bigint", IsNullable = false }]
        };

        var liveCols = new Dictionary<(string Schema, string TableName), Dictionary<string, LiveColumnInfo>>
        {
            [("SALES", "ORDERS")] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["ID"] = new LiveColumnInfo(false, "bigint")
            }
        };
        var liveObjs = new Dictionary<(string Schema, string TableName), LiveTableObjects>
        {
            [("SALES", "ORDERS")] = new() { PrimaryKey = new LivePrimaryKeyInfo("pk_orders", ["id"]) }
        };

        var items = verifier.VerifyCore([("SalesRegistry", orders)], liveCols, liveObjs);
        Assert.DoesNotContain(items, i => i.Kind is "MissingTable" or "MissingColumn" or "ExtraColumn");
        Assert.Contains(items, i => i.Kind == "TableNameCaseMismatch" && i.Expected == "orders" && i.Actual == "ORDERS");
        Assert.Contains(items, i => i.Kind == "ColumnNameCaseMismatch" && i.Expected == "id" && i.Actual == "ID");
    }

    [Fact]
    public void VerifyCore_Oracle_DetectsQuotedMixedCaseColumnAndTableDrift()
    {
        var verifier = new SchemaDriftVerifier(new DbMigratorOptions
        {
            Dialect = SqlDialect.Oracle,
            IdentifierCase = SqlIdentifierCase.UpperSnakeCase
        });

        var table = new TableSchema
        {
            EntityName = "Smm.GmtMachineStatus",
            Schema = "SMM",
            TableName = "GMT_MACHINE_STATUS",
            PrimaryKey = new PrimaryKeySchema { Name = "PK_GMT_MACHINE_STATUS", ColumnNames = ["ID"] },
            Columns = [new ColumnSchema { PropertyName = "Id", ColumnName = "ID", SqlType = "NUMBER(19)", IsNullable = false }]
        };

        var liveCols = new Dictionary<(string Schema, string TableName), Dictionary<string, LiveColumnInfo>>
        {
            [("SMM", "Gmt_Machine_Status")] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = new LiveColumnInfo(false, "NUMBER(19)")
            }
        };
        var liveObjs = new Dictionary<(string Schema, string TableName), LiveTableObjects>
        {
            [("SMM", "Gmt_Machine_Status")] = new() { PrimaryKey = new LivePrimaryKeyInfo("PK_GMT_MACHINE_STATUS", ["Id"]) }
        };

        var items = verifier.VerifyCore([("SmmRegistry", table)], liveCols, liveObjs);
        Assert.Contains(items, i => i.Kind == "TableNameCaseMismatch" && i.Details.Contains("ORA-00942", StringComparison.Ordinal));
        Assert.Contains(items, i => i.Kind == "ColumnNameCaseMismatch" && i.Details.Contains("ORA-00904", StringComparison.Ordinal));
    }

    [Fact]
    public void VerifyCore_DetectsIndexNameMismatch_WhenLiveIndexCoversSameColumnsUnderDifferentName()
    {
        var verifier = new SchemaDriftVerifier(CreatePostgresOptions());
        var plans = new TableSchema
        {
            EntityName = "Kpi.EmployeePerformancePlan",
            Schema = "kpi",
            TableName = "empl_pm_plan",
            PrimaryKey = new PrimaryKeySchema { Name = "pk_empl_pm_plan", ColumnNames = ["id"] },
            Columns =
            [
                new ColumnSchema { PropertyName = "Id", ColumnName = "id", SqlType = "bigint", IsNullable = false },
                new ColumnSchema { PropertyName = "FiscalYearId", ColumnName = "rf_fiscal_year_id", SqlType = "bigint", IsNullable = false },
                new ColumnSchema { PropertyName = "EmployeeId", ColumnName = "hr_employee_id", SqlType = "bigint", IsNullable = false }
            ],
            Indexes =
            [
                new IndexSchema
                {
                    Name = "uq_empl_pm_plan_rf_fiscal_year_id_hr_employee_id",
                    IsUnique = true,
                    Keys =
                    [
                        new IndexKeySchema { ColumnName = "rf_fiscal_year_id" },
                        new IndexKeySchema { ColumnName = "hr_employee_id" }
                    ]
                }
            ]
        };

        var liveCols = new Dictionary<(string Schema, string TableName), Dictionary<string, LiveColumnInfo>>
        {
            [("kpi", "empl_pm_plan")] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["id"] = new LiveColumnInfo(false, "bigint"),
                ["rf_fiscal_year_id"] = new LiveColumnInfo(false, "bigint"),
                ["hr_employee_id"] = new LiveColumnInfo(false, "bigint")
            }
        };

        var liveObj = new LiveTableObjects
        {
            PrimaryKey = new LivePrimaryKeyInfo("pk_empl_pm_plan", ["id"])
        };
        liveObj.Indexes["ix_empl_pm_plan_rf_fiscal_year_id_hr_employee_id"] = new LiveIndexInfo(
            "ix_empl_pm_plan_rf_fiscal_year_id_hr_employee_id",
            ["rf_fiscal_year_id", "hr_employee_id"],
            IsUnique: true,
            HasExpressionKey: false);

        var items = verifier.VerifyCore(
            [("KpiRegistry", plans)],
            liveCols,
            new Dictionary<(string, string), LiveTableObjects> { [("kpi", "empl_pm_plan")] = liveObj });

        var mismatch = Assert.Single(items);
        Assert.Equal("IndexNameMismatch", mismatch.Kind);
        Assert.Contains(""".HasDatabaseName("ix_empl_pm_plan_rf_fiscal_year_id_hr_employee_id")""", mismatch.Details, StringComparison.Ordinal);
        Assert.DoesNotContain(items, i => i.Kind is "MissingIndex" or "ExtraIndex");
    }
}
