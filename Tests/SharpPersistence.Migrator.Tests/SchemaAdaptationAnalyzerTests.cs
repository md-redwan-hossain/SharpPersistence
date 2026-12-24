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
        Assert.Equal("builder.Property(x => x.Code)\n    .HasMaxLength(50)\n    .IsRequired();", mismatch.ConfigSnippet.Replace("\r\n", "\n"));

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

    [Theory]
    [InlineData(SqlDialect.Oracle, "DateOnly", "NVARCHAR2(10)",
        "builder.Property(x => x.Col)\n    .HasConversion<string>()\n    .HasMaxLength(10);",
        "// If using the EF Core Bridge:\n// builder.Property(x => x.Col)\n//     .HasConversion(new DateOnlyToStringConverter())\n//     .HasMaxLength(10);")]
    [InlineData(SqlDialect.Oracle, "DateOnly?", "NVARCHAR2(10)",
        "builder.Property(x => x.Col)\n    .HasConversion<string>()\n    .HasMaxLength(10);",
        "// If using the EF Core Bridge:\n// builder.Property(x => x.Col)\n//     .HasConversion(new DateOnlyToStringConverter())\n//     .HasMaxLength(10);")]
    [InlineData(SqlDialect.PostgreSql, "TimeOnly", "varchar(16)",
        "builder.Property(x => x.Col)\n    .HasConversion<string>()\n    .HasMaxLength(16);",
        "// If using the EF Core Bridge:\n// builder.Property(x => x.Col)\n//     .HasConversion(new TimeOnlyToStringConverter())\n//     .HasMaxLength(16);")]
    [InlineData(SqlDialect.PostgreSql, "Guid", "varchar(36)",
        "builder.Property(x => x.Col)\n    .HasConversion<string>()\n    .HasMaxLength(36);",
        "// If using the EF Core Bridge:\n// builder.Property(x => x.Col)\n//     .HasConversion(new GuidToStringConverter())\n//     .HasMaxLength(36);")]
    [InlineData(SqlDialect.PostgreSql, "OrderStatus", "varchar(32)",
        "builder.Property(x => x.Col)\n    .HasConversion<string>()\n    .HasMaxLength(32);",
        "// If using the EF Core Bridge:\n// builder.Property(x => x.Col)\n//     .HasConversion(new EnumToStringConverter<OrderStatus>())\n//     .HasMaxLength(32);")]
    [InlineData(SqlDialect.PostgreSql, "TimeSpan", "bigint",
        "builder.Property(x => x.Col).HasConversion<long>();",
        "// If using the EF Core Bridge:\n// builder.Property(x => x.Col).HasConversion(new TimeSpanToTicksConverter());")]
    [InlineData(SqlDialect.Oracle, "DateTime", "NUMBER(19)",
        "builder.Property(x => x.Col).HasConversion<long>();",
        "// If using the EF Core Bridge:\n// builder.Property(x => x.Col).HasConversion(new DateTimeToTicksConverter());")]
    [InlineData(SqlDialect.PostgreSql, "Guid", "bytea",
        "builder.Property(x => x.Col).HasConversion<byte[]>();",
        "// If using the EF Core Bridge:\n// builder.Property(x => x.Col).HasConversion(new GuidToBytesConverter());")]
    [InlineData(SqlDialect.PostgreSql, "string", "boolean",
        "builder.Property(x => x.Col).HasConversion<bool>();",
        "// If using the EF Core Bridge:\n// builder.Property(x => x.Col).HasConversion(new StringToBoolConverter());")]
    [InlineData(SqlDialect.PostgreSql, "string", "uuid",
        "builder.Property(x => x.Col).HasConversion<Guid>();",
        "// If using the EF Core Bridge:\n// builder.Property(x => x.Col).HasConversion(new StringToGuidConverter());")]
    [InlineData(SqlDialect.PostgreSql, "string", "integer",
        "builder.Property(x => x.Col).HasConversion<int>();",
        "// If using the EF Core Bridge:\n// builder.Property(x => x.Col).HasConversion(new StringToNumberConverter<int>());")]
    public void BuildColumnConfigSnippet_EmitsEfCorePredefinedConversions(
        SqlDialect dialect,
        string clrTypeName,
        string liveSqlType,
        string expectedPrimary,
        string expectedAlternative)
    {
        var actual = AdaptationSnippetGenerator.BuildColumnConfigSnippet(
            "Col", liveSqlType, liveIsNullable: false, includeType: true, includeNullability: false,
            dialect: dialect, csharpClrTypeName: clrTypeName, isEnum: clrTypeName == "OrderStatus");

        Assert.Equal($"{expectedPrimary}\n\n{expectedAlternative}", actual?.Replace("\r\n", "\n"));
    }

    [Fact]
    public void BuildColumnConfigSnippet_SkipsDuplicateHasConversion_WhenProviderClrTypeAlreadyMatches()
    {
        var actual = AdaptationSnippetGenerator.BuildColumnConfigSnippet(
            "PendingFrom", "NVARCHAR2(20)", liveIsNullable: false, includeType: true, includeNullability: false,
            dialect: SqlDialect.Oracle, csharpClrTypeName: "DateOnly", currentProviderClrType: typeof(string));

        Assert.Equal("builder.Property(x => x.PendingFrom).HasMaxLength(20);", actual);
    }

    [Fact]
    public void BuildColumnConfigSnippet_DoesNotEmitHasConversion_ForNonEnumCustomStruct_AndRespectsOracle23Bool()
    {
        var customStruct = AdaptationSnippetGenerator.BuildColumnConfigSnippet(
            "OrderId", "NUMBER(19)", liveIsNullable: false, includeType: true, includeNullability: false,
            dialect: SqlDialect.Oracle, csharpClrTypeName: "OrderId", isEnum: false);
        Assert.DoesNotContain("HasConversion", customStruct);

        var realEnum = AdaptationSnippetGenerator.BuildColumnConfigSnippet(
            "Status", "VARCHAR2(20)", liveIsNullable: false, includeType: true, includeNullability: false,
            dialect: SqlDialect.Oracle, csharpClrTypeName: "OrderStatus", isEnum: true);
        Assert.Contains(".HasConversion<string>()", realEnum);

        var oracle23Bool = AdaptationSnippetGenerator.BuildColumnConfigSnippet(
            "IsActive", "NUMBER(1)", liveIsNullable: false, includeType: true, includeNullability: false,
            dialect: SqlDialect.Oracle, csharpClrTypeName: "string", oracleCompatibility: OracleDbCompatibility.Oracle23);
        Assert.Contains(""".HasColumnType("NUMBER(1)")""", oracle23Bool);
    }

    [Fact]
    public void BuildColumnConfigSnippet_EmitsOracleUnicodeModifiers_ForMismatchedAndUnmappedColumns()
    {
        var varchar2 = AdaptationSnippetGenerator.BuildColumnConfigSnippet(
            "Code", "VARCHAR2(100)", liveIsNullable: false, includeType: true, includeNullability: false,
            dialect: SqlDialect.Oracle, csharpClrTypeName: "string");
        Assert.Equal("builder.Property(x => x.Code)\n    .HasMaxLength(100)\n    .IsUnicode(false);", varchar2?.Replace("\r\n", "\n"));

        var clob = AdaptationSnippetGenerator.BuildColumnConfigSnippet(
            "Notes", "CLOB", liveIsNullable: false, includeType: true, includeNullability: false,
            dialect: SqlDialect.Oracle, csharpClrTypeName: "string");
        Assert.Equal("builder.Property(x => x.Notes).IsUnicode(false);", clob);

        var fixedChar = AdaptationSnippetGenerator.BuildColumnConfigSnippet(
            "Flag", "CHAR(2)", liveIsNullable: false, includeType: true, includeNullability: false,
            dialect: SqlDialect.Oracle, csharpClrTypeName: "string");
        Assert.Equal("builder.Property(x => x.Flag)\n    .HasColumnType(\"CHAR(2)\")\n    .IsUnicode(false);", fixedChar?.Replace("\r\n", "\n"));

        var nvarcharFromNonUnicode = AdaptationSnippetGenerator.BuildColumnConfigSnippet(
            "Title", "NVARCHAR2(50)", liveIsNullable: false, includeType: true, includeNullability: false,
            dialect: SqlDialect.Oracle, csharpClrTypeName: "string", csharpIsUnicode: false);
        Assert.Equal("builder.Property(x => x.Title)\n    .HasMaxLength(50)\n    .IsUnicode();", nvarcharFromNonUnicode?.Replace("\r\n", "\n"));

        var nclobFromNonUnicode = AdaptationSnippetGenerator.BuildColumnConfigSnippet(
            "Summary", "NCLOB", liveIsNullable: false, includeType: true, includeNullability: false,
            dialect: SqlDialect.Oracle, csharpClrTypeName: "string", csharpIsUnicode: false);
        Assert.Equal("builder.Property(x => x.Summary).IsUnicode();", nclobFromNonUnicode);

        var unmappedOracleVarchar = AdaptationSnippetGenerator.BuildUnmappedColumnConfigSnippet(
            "LegacyCode", "LEGACY_CODE", "LEGACY_CODE", "VARCHAR2(40)", SqlDialect.Oracle);
        Assert.Equal("builder.Property(x => x.LegacyCode)\n    .HasMaxLength(40)\n    .IsUnicode(false);", unmappedOracleVarchar?.Replace("\r\n", "\n"));

        var unmappedOracleClob = AdaptationSnippetGenerator.BuildUnmappedColumnConfigSnippet(
            "LegacyNotes", "LEGACY_NOTES", "LEGACY_NOTES", "CLOB", SqlDialect.Oracle);
        Assert.Equal("builder.Property(x => x.LegacyNotes).IsUnicode(false);", unmappedOracleClob);

        var unmappedPgVarchar = AdaptationSnippetGenerator.BuildUnmappedColumnConfigSnippet(
            "Code", "code", "code", "varchar(40)", SqlDialect.PostgreSql);
        Assert.Equal("builder.Property(x => x.Code).HasMaxLength(40);", unmappedPgVarchar);
    }

    [Fact]
    public void AnalyzeCore_ReportsIndexNameMismatch_WhenLiveIndexCoversSameColumnsUnderDifferentName()
    {
        var table = new TableSchema
        {
            EntityName = "Kpi.EmployeePerformancePlan",
            Schema = "KPI",
            TableName = "EMPL_PM_PLAN",
            PrimaryKey = new PrimaryKeySchema { Name = "PK_EMPL_PM_PLAN", ColumnNames = ["EMPL_PM_PLAN_ID"] },
            Columns =
            [
                new ColumnSchema { PropertyName = "Id", ColumnName = "EMPL_PM_PLAN_ID", SqlType = "NUMBER(19)", IsNullable = false },
                new ColumnSchema { PropertyName = "FiscalYearId", ColumnName = "RF_FISCAL_YEAR_ID", SqlType = "NUMBER(19)", IsNullable = false },
                new ColumnSchema { PropertyName = "EmployeeId", ColumnName = "HR_EMPLOYEE_ID", SqlType = "NUMBER(19)", IsNullable = false }
            ],
            Indexes =
            [
                new IndexSchema
                {
                    Name = "UQ_EMPL_PM_PLAN_RF_FISCAL_YEAR_ID_HR_EMPLOYEE_ID",
                    IsUnique = true,
                    Keys =
                    [
                        new IndexKeySchema { ColumnName = "RF_FISCAL_YEAR_ID" },
                        new IndexKeySchema { ColumnName = "HR_EMPLOYEE_ID" }
                    ]
                }
            ]
        };

        var liveCols = new Dictionary<(string Schema, string Table), Dictionary<string, LiveColumnInfo>>(
            SchemaAdaptationAnalyzer.SchemaTableKeyComparer.Instance)
        {
            [("KPI", "EMPL_PM_PLAN")] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["EMPL_PM_PLAN_ID"] = new LiveColumnInfo(false, "NUMBER(19)"),
                ["RF_FISCAL_YEAR_ID"] = new LiveColumnInfo(false, "NUMBER(19)"),
                ["HR_EMPLOYEE_ID"] = new LiveColumnInfo(false, "NUMBER(19)")
            }
        };

        var liveObjects = new LiveTableObjects
        {
            PrimaryKey = new LivePrimaryKeyInfo("PK_EMPL_PM_PLAN", ["EMPL_PM_PLAN_ID"])
        };
        liveObjects.Indexes["IX_EMPL_PM_PLAN_RF_FISCAL_YEAR_ID_HR_EMPLOYEE_ID"] = new LiveIndexInfo(
            "IX_EMPL_PM_PLAN_RF_FISCAL_YEAR_ID_HR_EMPLOYEE_ID",
            ["RF_FISCAL_YEAR_ID", "HR_EMPLOYEE_ID"],
            IsUnique: true,
            HasExpressionKey: false);

        var liveObjs = new Dictionary<(string Schema, string Table), LiveTableObjects>(
            SchemaAdaptationAnalyzer.SchemaTableKeyComparer.Instance)
        {
            [("KPI", "EMPL_PM_PLAN")] = liveObjects
        };

        var analyzer = new SchemaAdaptationAnalyzer(new DbMigratorOptions
        {
            Dialect = SqlDialect.Oracle,
            IdentifierCase = SqlIdentifierCase.UpperSnakeCase
        });

        var report = analyzer.AnalyzeCore(
            [("KpiRegistry", table)],
            [("KpiRegistry", table)],
            liveCols,
            liveObjs,
            []);

        var tbl = Assert.Single(report.Tables);
        var idxSuggestion = Assert.Single(tbl.ConstraintSuggestions, c => c.Kind == "Index");
        Assert.Equal("IX_EMPL_PM_PLAN_RF_FISCAL_YEAR_ID_HR_EMPLOYEE_ID", idxSuggestion.Name);
        Assert.Contains("UQ_EMPL_PM_PLAN_RF_FISCAL_YEAR_ID_HR_EMPLOYEE_ID", idxSuggestion.Summary, StringComparison.Ordinal);
        Assert.Contains(""".HasDatabaseName("IX_EMPL_PM_PLAN_RF_FISCAL_YEAR_ID_HR_EMPLOYEE_ID")""", idxSuggestion.ConfigSnippet, StringComparison.Ordinal);
    }

    [Fact]
    public void AnalyzeCore_OracleForeignKey_TreatsRestrictAndNoActionAsEquivalent()
    {
        var userTable = new TableSchema
        {
            EntityName = "Acm.User",
            Schema = "ACM",
            TableName = "USERS",
            PrimaryKey = new PrimaryKeySchema { Name = "PK_USERS", ColumnNames = ["ID"] },
            Columns = [new ColumnSchema { PropertyName = "Id", ColumnName = "ID", SqlType = "NUMBER(19)", IsNullable = false }]
        };

        var sessionTable = new TableSchema
        {
            EntityName = "Acm.UserSession",
            Schema = "ACM",
            TableName = "USER_SESSIONS",
            PrimaryKey = new PrimaryKeySchema { Name = "PK_USER_SESSIONS", ColumnNames = ["ID"] },
            Columns =
            [
                new ColumnSchema { PropertyName = "Id", ColumnName = "ID", SqlType = "NUMBER(19)", IsNullable = false },
                new ColumnSchema { PropertyName = "UserId", ColumnName = "USER_ID", SqlType = "NUMBER(19)", IsNullable = false }
            ],
            ForeignKeys =
            [
                new ForeignKeySchema
                {
                    Name = "FK_USER_USER_SESSION",
                    DependentColumns = ["USER_ID"],
                    PrincipalSchema = "ACM",
                    PrincipalTable = "USERS",
                    PrincipalColumns = ["ID"],
                    OnDelete = DbReferentialAction.Restrict
                }
            ]
        };

        var liveCols = new Dictionary<(string Schema, string Table), Dictionary<string, LiveColumnInfo>>(
            SchemaAdaptationAnalyzer.SchemaTableKeyComparer.Instance)
        {
            [("ACM", "USER_SESSIONS")] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["ID"] = new LiveColumnInfo(false, "NUMBER(19)"),
                ["USER_ID"] = new LiveColumnInfo(false, "NUMBER(19)")
            }
        };

        var liveObjects = new LiveTableObjects
        {
            PrimaryKey = new LivePrimaryKeyInfo("PK_USER_SESSIONS", ["ID"])
        };
        liveObjects.ForeignKeys["FK_USER_USER_SESSION"] = new LiveForeignKeyInfo(
            "FK_USER_USER_SESSION",
            ["USER_ID"],
            "ACM",
            "USERS",
            ["ID"],
            DbReferentialAction.NoAction,
            IsValidated: true);

        var liveObjs = new Dictionary<(string Schema, string Table), LiveTableObjects>(
            SchemaAdaptationAnalyzer.SchemaTableKeyComparer.Instance)
        {
            [("ACM", "USER_SESSIONS")] = liveObjects
        };

        var analyzer = new SchemaAdaptationAnalyzer(new DbMigratorOptions
        {
            Dialect = SqlDialect.Oracle,
            IdentifierCase = SqlIdentifierCase.UpperSnakeCase
        });

        var report = analyzer.AnalyzeCore(
            [("AcmRegistry", sessionTable)],
            [("AcmRegistry", userTable), ("AcmRegistry", sessionTable)],
            liveCols,
            liveObjs,
            []);

        var tbl = Assert.Single(report.Tables);
        Assert.True(tbl.IsAligned);
        Assert.Empty(tbl.ConstraintSuggestions);
    }

    [Fact]
    public void AnalyzeCore_OracleForeignKey_ReportsBothCSharpAndLiveOnActualMismatch()
    {
        var userTable = new TableSchema
        {
            EntityName = "Acm.User",
            Schema = "ACM",
            TableName = "USERS",
            PrimaryKey = new PrimaryKeySchema { Name = "PK_USERS", ColumnNames = ["ID"] },
            Columns = [new ColumnSchema { PropertyName = "Id", ColumnName = "ID", SqlType = "NUMBER(19)", IsNullable = false }]
        };

        var sessionTable = new TableSchema
        {
            EntityName = "Acm.UserSession",
            Schema = "ACM",
            TableName = "USER_SESSIONS",
            PrimaryKey = new PrimaryKeySchema { Name = "PK_USER_SESSIONS", ColumnNames = ["ID"] },
            Columns =
            [
                new ColumnSchema { PropertyName = "Id", ColumnName = "ID", SqlType = "NUMBER(19)", IsNullable = false },
                new ColumnSchema { PropertyName = "UserId", ColumnName = "USER_ID", SqlType = "NUMBER(19)", IsNullable = false }
            ],
            ForeignKeys =
            [
                new ForeignKeySchema
                {
                    Name = "FK_USER_USER_SESSION",
                    DependentColumns = ["USER_ID"],
                    PrincipalSchema = "ACM",
                    PrincipalTable = "USERS",
                    PrincipalColumns = ["ID"],
                    OnDelete = DbReferentialAction.Cascade
                }
            ]
        };

        var liveCols = new Dictionary<(string Schema, string Table), Dictionary<string, LiveColumnInfo>>(
            SchemaAdaptationAnalyzer.SchemaTableKeyComparer.Instance)
        {
            [("ACM", "USER_SESSIONS")] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["ID"] = new LiveColumnInfo(false, "NUMBER(19)"),
                ["USER_ID"] = new LiveColumnInfo(false, "NUMBER(19)")
            }
        };

        var liveObjects = new LiveTableObjects
        {
            PrimaryKey = new LivePrimaryKeyInfo("PK_USER_SESSIONS", ["ID"])
        };
        liveObjects.ForeignKeys["FK_USER_USER_SESSION"] = new LiveForeignKeyInfo(
            "FK_USER_USER_SESSION",
            ["USER_ID"],
            "ACM",
            "USERS",
            ["ID"],
            DbReferentialAction.NoAction,
            IsValidated: true);

        var liveObjs = new Dictionary<(string Schema, string Table), LiveTableObjects>(
            SchemaAdaptationAnalyzer.SchemaTableKeyComparer.Instance)
        {
            [("ACM", "USER_SESSIONS")] = liveObjects
        };

        var analyzer = new SchemaAdaptationAnalyzer(new DbMigratorOptions
        {
            Dialect = SqlDialect.Oracle,
            IdentifierCase = SqlIdentifierCase.UpperSnakeCase
        });

        var report = analyzer.AnalyzeCore(
            [("AcmRegistry", sessionTable)],
            [("AcmRegistry", userTable), ("AcmRegistry", sessionTable)],
            liveCols,
            liveObjs,
            []);

        var tbl = Assert.Single(report.Tables);
        var fkSuggestion = Assert.Single(tbl.ConstraintSuggestions, c => c.Kind == "ForeignKey");
        Assert.Contains("C#: ON DELETE Cascade", fkSuggestion.Summary, StringComparison.Ordinal);
        Assert.Contains("Live: ON DELETE NoAction", fkSuggestion.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void AnalyzeCore_ReportsColumnNameCaseMismatch_AndEmitsHasColumnNameSnippet()
    {
        var table = new TableSchema
        {
            EntityName = "Smm.GmtMachineStatus",
            Schema = "SMM",
            TableName = "GMT_MACHINE_STATUS",
            PrimaryKey = new PrimaryKeySchema { Name = "PK_GMT_MACHINE_STATUS", ColumnNames = ["ID"] },
            Columns =
            [
                new ColumnSchema { PropertyName = "Id", ColumnName = "ID", SqlType = "NUMBER(19)", IsNullable = false }
            ]
        };

        var liveCols = new Dictionary<(string Schema, string Table), Dictionary<string, LiveColumnInfo>>(
            SchemaAdaptationAnalyzer.SchemaTableKeyComparer.Instance)
        {
            [("SMM", "GMT_MACHINE_STATUS")] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = new LiveColumnInfo(false, "NUMBER(19)")
            }
        };

        var liveObjs = new Dictionary<(string Schema, string Table), LiveTableObjects>(
            SchemaAdaptationAnalyzer.SchemaTableKeyComparer.Instance)
        {
            [("SMM", "GMT_MACHINE_STATUS")] = new LiveTableObjects
            {
                PrimaryKey = new LivePrimaryKeyInfo("PK_GMT_MACHINE_STATUS", ["Id"])
            }
        };

        var analyzer = new SchemaAdaptationAnalyzer(new DbMigratorOptions
        {
            Dialect = SqlDialect.Oracle,
            IdentifierCase = SqlIdentifierCase.UpperSnakeCase
        });

        var report = analyzer.AnalyzeCore(
            [("SmmRegistry", table)],
            [("SmmRegistry", table)],
            liveCols,
            liveObjs,
            []);

        var tbl = Assert.Single(report.Tables);
        Assert.False(tbl.IsAligned);
        Assert.False(tbl.IsTableNameCaseMismatch);
        var col = Assert.Single(tbl.ColumnMismatches);
        Assert.True(col.IsNameCaseMismatch);
        Assert.False(col.IsTypeMismatch);
        Assert.False(col.IsNullabilityMismatch);
        Assert.Equal("ID", col.ColumnName);
        Assert.Equal("Id", col.LiveColumnName);
        Assert.Equal("""builder.Property(x => x.Id).HasColumnName("Id");""", col.ConfigSnippet);
    }

    [Fact]
    public void AnalyzeCore_ReportsTableNameCaseMismatch_WhenLiveTableDiffersOnlyInCase()
    {
        var table = new TableSchema
        {
            EntityName = "Smm.GmtMachineStatus",
            Schema = "SMM",
            TableName = "GMT_MACHINE_STATUS",
            PrimaryKey = new PrimaryKeySchema { Name = "PK_GMT_MACHINE_STATUS", ColumnNames = ["ID"] },
            Columns =
            [
                new ColumnSchema { PropertyName = "Id", ColumnName = "ID", SqlType = "NUMBER(19)", IsNullable = false }
            ]
        };

        var liveCols = new Dictionary<(string Schema, string Table), Dictionary<string, LiveColumnInfo>>(
            SchemaAdaptationAnalyzer.SchemaTableKeyComparer.Instance)
        {
            [("SMM", "Gmt_Machine_Status")] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["ID"] = new LiveColumnInfo(false, "NUMBER(19)")
            }
        };

        var liveObjs = new Dictionary<(string Schema, string Table), LiveTableObjects>(
            SchemaAdaptationAnalyzer.SchemaTableKeyComparer.Instance)
        {
            [("SMM", "Gmt_Machine_Status")] = new LiveTableObjects
            {
                PrimaryKey = new LivePrimaryKeyInfo("PK_GMT_MACHINE_STATUS", ["ID"])
            }
        };

        var analyzer = new SchemaAdaptationAnalyzer(new DbMigratorOptions
        {
            Dialect = SqlDialect.Oracle,
            IdentifierCase = SqlIdentifierCase.UpperSnakeCase
        });

        var report = analyzer.AnalyzeCore(
            [("SmmRegistry", table)],
            [("SmmRegistry", table)],
            liveCols,
            liveObjs,
            []);

        var tbl = Assert.Single(report.Tables);
        Assert.False(tbl.IsAligned);
        Assert.True(tbl.IsTableNameCaseMismatch);
        Assert.Equal("Gmt_Machine_Status", tbl.LiveTableName);
        Assert.Empty(tbl.ColumnMismatches);
    }

    [Fact]
    public void ResolveLiveQueryTables_RewritesOnlyCaseMismatchedTableNames()
    {
        var aligned = new TableSchema { EntityName = "Smm.Machine", Schema = "SMM", TableName = "GMT_MACHINE" };
        var mismatched = new TableSchema { EntityName = "Smm.GmtMachineStatus", Schema = "SMM", TableName = "GMT_MACHINE_STATUS" };
        var targets = new List<(string, TableSchema)>
        {
            ("SmmRegistry", aligned),
            ("SmmRegistry", mismatched)
        };

        var exactNames = new List<(string, string)> { ("SMM", "GMT_MACHINE"), ("SMM", "GMT_MACHINE_STATUS") };
        Assert.Same(targets, SchemaAdaptationAnalyzer.ResolveLiveQueryTables(targets, exactNames));

        var mixedNames = new List<(string, string)> { ("SMM", "GMT_MACHINE"), ("SMM", "Gmt_Machine_Status") };
        var resolved = SchemaAdaptationAnalyzer.ResolveLiveQueryTables(targets, mixedNames);
        Assert.Equal("GMT_MACHINE", resolved[0].Table.TableName);
        Assert.Equal("Gmt_Machine_Status", resolved[1].Table.TableName);
        Assert.Equal("SMM", resolved[1].Table.Schema);
    }
}
