using SharpPersistence.Enums;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Tests;

public sealed class SchemaAdaptationAnalyzerTests
{
    private static DbMigratorOptions CreatePostgresOptions() =>
        new()
        {
            Dialect = SqlDialect.PostgreSql,
            IdentifierCase = SqlIdentifierCase.LowerSnakeCase
        };

    [Fact]
    public void AnalyzeCore_ReportsTypeNullabilityMismatches_AndUnmappedColumns_WithRequiredAutoProps_AndIgnoresMissingInDb()
    {
        var analyzer = new SchemaAdaptationAnalyzer(CreatePostgresOptions());

        var usersTable = new TableSchema
        {
            EntityName = "App.User",
            Schema = "access_control",
            TableName = "users",
            PrimaryKey = new PrimaryKeySchema { Name = "pk_users", ColumnNames = ["id"] },
            Columns =
            [
                new ColumnSchema { PropertyName = "Id", ColumnName = "id", SqlType = "bigint", IsNullable = false },
                new ColumnSchema { PropertyName = "Code", ColumnName = "code", SqlType = "character varying(100)", IsNullable = true },
                // Exists in C# only -> must NOT appear in Adapt report (DB is source of truth)
                new ColumnSchema { PropertyName = "NotYetMigrated", ColumnName = "not_yet_migrated", SqlType = "text", IsNullable = true }
            ]
        };

        var missingTable = new TableSchema
        {
            EntityName = "App.FutureEntity",
            Schema = "access_control",
            TableName = "future_entities",
            Columns = [new ColumnSchema { PropertyName = "Id", ColumnName = "id", SqlType = "bigint", IsNullable = false }]
        };

        var allMapped = new List<(string, TableSchema)>
        {
            ("AccessRegistry", usersTable),
            ("AccessRegistry", missingTable)
        };

        var liveCols = new Dictionary<(string Schema, string Table), Dictionary<string, LiveColumnInfo>>
        {
            [("access_control", "users")] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["id"] = new LiveColumnInfo(false, "bigint"),
                ["code"] = new LiveColumnInfo(false, "character varying(50)"),
                ["username"] = new LiveColumnInfo(false, "character varying(80)"),
                ["middle_name"] = new LiveColumnInfo(true, "text"),
                ["last_login_at"] = new LiveColumnInfo(true, "timestamp with time zone")
            }
        };

        var report = analyzer.AnalyzeCore(
            allMapped,
            allMapped,
            liveCols,
            new Dictionary<(string, string), LiveTableObjects>(),
            [("access_control", "users"), ("access_control", "user_audit_logs"), ("access_control", "__db_migrator_logs")]);

        // Only tables that exist in DB appear
        Assert.Single(report.Tables);
        var usersReport = report.Tables[0];
        Assert.False(usersReport.IsAligned);

        // Matched column with type + nullability drift
        var mismatch = Assert.Single(usersReport.ColumnMismatches);
        Assert.Equal("Code", mismatch.PropertyName);
        Assert.True(mismatch.IsTypeMismatch);
        Assert.True(mismatch.IsNullabilityMismatch);
        Assert.Equal("builder.Property(x => x.Code).HasMaxLength(50).IsRequired();", mismatch.ConfigSnippet);

        // Unmapped DB columns -> all include 'required' keyword
        Assert.Equal(3, usersReport.UnmappedColumns.Count);
        var username = Assert.Single(usersReport.UnmappedColumns, u => u.ColumnName == "username");
        Assert.Equal("public required string Username { get; set; }", username.PropertySnippet);
        Assert.Equal("builder.Property(x => x.Username).HasMaxLength(80);", username.ConfigSnippet);

        var middleName = Assert.Single(usersReport.UnmappedColumns, u => u.ColumnName == "middle_name");
        Assert.Equal("public required string? MiddleName { get; set; }", middleName.PropertySnippet);
        Assert.Null(middleName.ConfigSnippet);

        var lastLogin = Assert.Single(usersReport.UnmappedColumns, u => u.ColumnName == "last_login_at");
        Assert.Equal("public required DateTimeOffset? LastLoginAt { get; set; }", lastLogin.PropertySnippet);

        // Other Tables in Schema excludes mapped + history tables
        var otherGroup = Assert.Single(report.OtherTablesBySchema);
        Assert.Equal("access_control", otherGroup.Schema);
        Assert.Equal(["user_audit_logs"], otherGroup.TableNames);
    }

    [Fact]
    public void AnalyzeCore_GeneratesExactForeignKeyAndIndexSnippets_AndSkipsSnippetsWhenUnmapped()
    {
        var analyzer = new SchemaAdaptationAnalyzer(CreatePostgresOptions());

        var roleTable = new TableSchema
        {
            EntityName = "App.Role",
            Schema = "access_control",
            TableName = "roles",
            Columns = [new ColumnSchema { PropertyName = "Id", ColumnName = "id", SqlType = "bigint", IsNullable = false }]
        };

        var userTable = new TableSchema
        {
            EntityName = "App.User",
            Schema = "access_control",
            TableName = "users",
            PrimaryKey = new PrimaryKeySchema { Name = "pk_users", ColumnNames = ["id"] },
            Columns =
            [
                new ColumnSchema { PropertyName = "Id", ColumnName = "id", SqlType = "bigint", IsNullable = false },
                new ColumnSchema { PropertyName = "TenantId", ColumnName = "tenant_id", SqlType = "bigint", IsNullable = false },
                new ColumnSchema { PropertyName = "Email", ColumnName = "email", SqlType = "character varying(120)", IsNullable = false },
                new ColumnSchema { PropertyName = "RoleId", ColumnName = "role_id", SqlType = "bigint", IsNullable = true }
            ]
        };

        var liveCols = new Dictionary<(string Schema, string Table), Dictionary<string, LiveColumnInfo>>
        {
            [("access_control", "users")] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["id"] = new LiveColumnInfo(false, "bigint"),
                ["tenant_id"] = new LiveColumnInfo(false, "bigint"),
                ["email"] = new LiveColumnInfo(false, "character varying(120)"),
                ["role_id"] = new LiveColumnInfo(true, "bigint")
            }
        };

        var liveObjects = new LiveTableObjects
        {
            PrimaryKey = new LivePrimaryKeyInfo("pk_users", ["id"])
        };
        liveObjects.ForeignKeys["fk_users_role"] = new LiveForeignKeyInfo(
            "fk_users_role", ["role_id"], "access_control", "roles", ["id"], DbReferentialAction.SetNull, IsValidated: false);
        liveObjects.ForeignKeys["fk_users_legacy"] = new LiveForeignKeyInfo(
            "fk_users_legacy", ["role_id"], "access_control", "legacy_roles", ["id"], DbReferentialAction.NoAction, IsValidated: true);
        liveObjects.Indexes["ix_users_tenant_email"] = new LiveIndexInfo(
            "ix_users_tenant_email", ["tenant_id", "email"], IsUnique: true, HasExpressionKey: false);

        var report = analyzer.AnalyzeCore(
            [("AccessRegistry", roleTable), ("AccessRegistry", userTable)],
            [("AccessRegistry", userTable)],
            liveCols,
            new Dictionary<(string, string), LiveTableObjects> { [("access_control", "users")] = liveObjects },
            []);

        var usersReport = Assert.Single(report.Tables);

        var mappedFk = Assert.Single(usersReport.ConstraintSuggestions, c => c.Name == "fk_users_role");
        Assert.Equal(
            "builder.HasForeignKey(x => x.RoleId)\n    .References<Role>(x => x.Id)\n    .HasConstraintName(\"fk_users_role\")\n    .OnDelete(DbReferentialAction.SetNull)\n    .ValidateExistingRows(false);",
            mappedFk.ConfigSnippet);

        var unmappedFk = Assert.Single(usersReport.ConstraintSuggestions, c => c.Name == "fk_users_legacy");
        Assert.Null(unmappedFk.ConfigSnippet);
        Assert.Contains("legacy_roles", unmappedFk.Note);

        var mappedIdx = Assert.Single(usersReport.ConstraintSuggestions, c => c.Name == "ix_users_tenant_email");
        Assert.Equal(
            "builder.HasIndex(x => new { x.TenantId, x.Email })\n    .HasDatabaseName(\"ix_users_tenant_email\")\n    .IsUnique();",
            mappedIdx.ConfigSnippet);
    }

    [Fact]
    public void AnalyzeCore_OracleMixedDefaultAndExplicitSchemas_DoesNotReportMappedTablesAsOtherTables()
    {
        var analyzer = new SchemaAdaptationAnalyzer(new DbMigratorOptions
        {
            Dialect = SqlDialect.Oracle,
            IdentifierCase = SqlIdentifierCase.UpperSnakeCase
        });

        var orders = new TableSchema
        {
            EntityName = "App.Order",
            Schema = null,
            TableName = "ORDERS",
            Columns = [new ColumnSchema { PropertyName = "Id", ColumnName = "ID", SqlType = "NUMBER(19)", IsNullable = false }]
        };

        var users = new TableSchema
        {
            EntityName = "App.User",
            Schema = "APP_USER",
            TableName = "USERS",
            Columns = [new ColumnSchema { PropertyName = "Id", ColumnName = "ID", SqlType = "NUMBER(19)", IsNullable = false }]
        };

        var liveCols = new Dictionary<(string Schema, string Table), Dictionary<string, LiveColumnInfo>>
        {
            [(string.Empty, "ORDERS")] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["ID"] = new LiveColumnInfo(false, "NUMBER(19)")
            },
            [("APP_USER", "USERS")] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["ID"] = new LiveColumnInfo(false, "NUMBER(19)")
            }
        };

        var report = analyzer.AnalyzeCore(
            [("OrdersRegistry", orders), ("UsersRegistry", users)],
            [("OrdersRegistry", orders), ("UsersRegistry", users)],
            liveCols,
            new Dictionary<(string, string), LiveTableObjects>(),
            [("APP_USER", "ORDERS"), ("APP_USER", "USERS"), ("APP_USER", "LEGACY_AUDIT")],
            defaultSchema: "APP_USER");

        Assert.Equal(2, report.Tables.Count);
        var otherGroup = Assert.Single(report.OtherTablesBySchema);
        Assert.Equal("APP_USER", otherGroup.Schema);
        Assert.Equal(["LEGACY_AUDIT"], otherGroup.TableNames);
    }

    [Fact]
    public void AnalyzeCore_And_DriftVerifier_HandleCaseOnlyDuplicateLiveTableKeysWithoutThrowing()
    {
        var options = new DbMigratorOptions
        {
            Dialect = SqlDialect.Oracle,
            IdentifierCase = SqlIdentifierCase.UpperSnakeCase
        };

        var users = new TableSchema
        {
            EntityName = "App.User",
            Schema = "ACM",
            TableName = "USERS",
            Columns = [new ColumnSchema { PropertyName = "Id", ColumnName = "ID", SqlType = "NUMBER(19)", IsNullable = false }]
        };

        var liveCols = new Dictionary<(string Schema, string Table), Dictionary<string, LiveColumnInfo>>
        {
            [("ACM", "USERS")] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["ID"] = new LiveColumnInfo(false, "NUMBER(19)")
            },
            [("acm", "users")] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["ID"] = new LiveColumnInfo(false, "NUMBER(19)")
            }
        };

        var liveObjs = new Dictionary<(string Schema, string Table), LiveTableObjects>
        {
            [("ACM", "USERS")] = new(),
            [("acm", "users")] = new()
        };

        var analyzer = new SchemaAdaptationAnalyzer(options);
        var report = analyzer.AnalyzeCore(
            [("AcmRegistry", users)],
            [("AcmRegistry", users)],
            liveCols,
            liveObjs,
            [("ACM", "USERS")]);

        Assert.Single(report.Tables);
        Assert.True(report.Tables[0].IsAligned);

        var verifier = new SchemaDriftVerifier(options);
        var drift = verifier.VerifyCore([("AcmRegistry", users)], liveCols, liveObjs);
        Assert.Empty(drift);
    }
}
