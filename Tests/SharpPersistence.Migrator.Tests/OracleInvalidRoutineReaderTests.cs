using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;
using Xunit;

namespace SharpPersistence.Migrator.Tests;

public sealed class OracleInvalidRoutineReaderTests
{
    [Fact]
    public void BuildCompileHint_CoversAllSixTypes_AndQuoting()
    {
        Assert.Equal("ALTER PROCEDURE HR.CALC_TAX COMPILE;", OracleInvalidRoutineReader.BuildCompileHint("HR", "PROCEDURE", "CALC_TAX", false));
        Assert.Equal("ALTER FUNCTION HR.GET_RATE COMPILE;", OracleInvalidRoutineReader.BuildCompileHint("HR", "FUNCTION", "GET_RATE", false));
        Assert.Equal("ALTER PACKAGE HR.PKG_PAYROLL COMPILE;", OracleInvalidRoutineReader.BuildCompileHint("HR", "PACKAGE", "PKG_PAYROLL", false));
        Assert.Equal("ALTER PACKAGE HR.PKG_PAYROLL COMPILE BODY;", OracleInvalidRoutineReader.BuildCompileHint("HR", "PACKAGE BODY", "PKG_PAYROLL", false));
        Assert.Equal("ALTER TRIGGER HR.TRG_AUDIT COMPILE;", OracleInvalidRoutineReader.BuildCompileHint("HR", "TRIGGER", "TRG_AUDIT", false));
        Assert.Equal("ALTER VIEW HR.V_ACTIVE_ORDERS COMPILE;", OracleInvalidRoutineReader.BuildCompileHint("HR", "VIEW", "V_ACTIVE_ORDERS", false));

        Assert.Equal("ALTER PROCEDURE CALC_TAX COMPILE;", OracleInvalidRoutineReader.BuildCompileHint("HR", "PROCEDURE", "CALC_TAX", true));
        Assert.Equal("ALTER PROCEDURE \"MySchema\".\"my\"\"Proc\" COMPILE;", OracleInvalidRoutineReader.BuildCompileHint("MySchema", "PROCEDURE", "my\"Proc", false));
    }

    [Fact]
    public void NormalizeErrorText_And_EscapeLikePattern_WorkCorrectly()
    {
        var normalized = OracleInvalidRoutineReader.NormalizeErrorText("  PLS-00201:\r\n\tidentifier 'FOO'   must be declared \n");
        Assert.Equal("PLS-00201: identifier 'FOO' must be declared", normalized);

        var escaped = OracleInvalidRoutineReader.EscapeLikePattern(@"A_B%C\D");
        Assert.Equal(@"A\_B\%C\\D", escaped);
    }

    [Fact]
    public void SqlBuilders_UseIndexedViews_RowNumberPagination_AndErrorFiltering()
    {
        var countSql = OracleInvalidRoutineReader.BuildCountsByTypeSql(useUserViews: true, ownerPredicate: null);
        Assert.Contains("FROM USER_OBJECTS", countSql);
        Assert.Contains("STATUS = 'INVALID'", countSql);
        Assert.Contains("SUBOBJECT_NAME IS NULL", countSql);
        Assert.Contains("OBJECT_NAME NOT LIKE 'BIN$%'", countSql);
        Assert.Contains("'PACKAGE BODY'", countSql);
        Assert.Contains("'TRIGGER'", countSql);
        Assert.Contains("'VIEW'", countSql);

        var pageSql = OracleInvalidRoutineReader.BuildPageSql(
            useUserViews: false,
            ownerPredicate: "OWNER IN ('HR')",
            objectTypeFilter: "PROCEDURE",
            hasSearch: true);
        Assert.Contains("FROM ALL_OBJECTS", pageSql);
        Assert.Contains("ROW_NUMBER() OVER (ORDER BY OWNER, OBJECT_TYPE, OBJECT_NAME) AS RN", pageSql);
        Assert.Contains("WHERE RN > :pOffset AND RN <= :pEndRow", pageSql);
        Assert.Contains("OBJECT_TYPE = 'PROCEDURE'", pageSql);
        Assert.Contains("UPPER(OBJECT_NAME) LIKE :pSearch ESCAPE '\\'", pageSql);

        var errorsSql = OracleInvalidRoutineReader.BuildErrorsSql(
            useUserViews: false,
            ownerPredicate: "OWNER IN ('HR')",
            namePredicate: "NAME IN ('CALC_TAX')");
        Assert.Contains("FROM ALL_ERRORS", errorsSql);
        Assert.Contains("ATTRIBUTE = 'ERROR'", errorsSql);
        Assert.Contains("ROW_NUMBER() OVER (PARTITION BY OWNER, TYPE, NAME ORDER BY SEQUENCE) AS ERR_RN", errorsSql);
        Assert.Contains("WHERE ERR_RN <= 3", errorsSql);
    }

    [Fact]
    public void DoctorFormatting_HandlesSummaryBreakdown_AndStaleVsCompileErrors()
    {
        var breakdown = DoctorDatabaseValidator.FormatSummaryBreakdown(new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["PROCEDURE"] = 1,
            ["PACKAGE BODY"] = 2,
            ["VIEW"] = 4,
        });
        Assert.Equal("1 procedure, 2 package bodies, 4 views", breakdown);

        var staleItem = new InvalidRoutineItem(
            Owner: "HR",
            ObjectType: "VIEW",
            ObjectName: "V_ORDERS",
            IsUnqualifiedOwner: false,
            Errors: [],
            HasMoreErrors: false,
            CompileHint: "ALTER VIEW HR.V_ORDERS COMPILE;");
        var staleCheck = DoctorDatabaseValidator.FormatInvalidRoutineDetailItem(staleItem);
        Assert.Equal(DoctorSeverity.Warning, staleCheck.Severity);
        Assert.Contains("[VIEW] HR.V_ORDERS: INVALID", staleCheck.Message);
        Assert.Equal("ALTER VIEW HR.V_ORDERS COMPILE;", staleCheck.Hint);

        var brokenItem = new InvalidRoutineItem(
            Owner: "",
            ObjectType: "PACKAGE BODY",
            ObjectName: "PKG_BILLING",
            IsUnqualifiedOwner: true,
            Errors: [new InvalidRoutineErrorDetail(1, 42, 8, "PLS-00201: identifier 'X' must be declared")],
            HasMoreErrors: true,
            CompileHint: "ALTER PACKAGE PKG_BILLING COMPILE BODY;");
        var brokenCheck = DoctorDatabaseValidator.FormatInvalidRoutineDetailItem(brokenItem);
        Assert.Equal(DoctorSeverity.Error, brokenCheck.Severity);
        Assert.Contains("[PACKAGE BODY] PKG_BILLING: L42:8 PLS-00201", brokenCheck.Message);
        Assert.Contains("(+more errors)", brokenCheck.Message);
        Assert.Equal("ALTER PACKAGE PKG_BILLING COMPILE BODY;", brokenCheck.Hint);
    }
}
