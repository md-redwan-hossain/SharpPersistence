using SharpPersistence.Migrator.Cli.Ui;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Tests;

public sealed class UiPaginationHelpersTests
{
    [Fact]
    public void ClassifyIssueType_RequiresColonForObjectPrefixes_AndMatchesObjectTargetRules()
    {
        static UiDoctorItemDto Item(string? col, string? entity = "Order", string? table = "ORDERS") =>
            new("Error", "msg", null, entity, "Sales", table, col);

        Assert.Equal("column", UiDoctorIssuesHelper.ClassifyIssueType(Item("INDEX_NAME")));
        Assert.Equal("column", UiDoctorIssuesHelper.ClassifyIssueType(Item("CHECK_DATE")));
        Assert.Equal("column", UiDoctorIssuesHelper.ClassifyIssueType(Item("PRIMARY_KEY_ID")));
        Assert.Equal("table", UiDoctorIssuesHelper.ClassifyIssueType(Item(null, "Order")));
        Assert.Equal("other", UiDoctorIssuesHelper.ClassifyIssueType(Item(null, null, null)));

        Assert.Equal("foreign-key", UiDoctorIssuesHelper.ClassifyIssueType(Item("FK:FK_ORDERS_USER")));
        Assert.Equal("foreign-key", UiDoctorIssuesHelper.ClassifyIssueType(Item("FOREIGNKEY:FK_1")));
        Assert.Equal("index", UiDoctorIssuesHelper.ClassifyIssueType(Item("IX:IX_ORDERS_DATE")));
        Assert.Equal("index", UiDoctorIssuesHelper.ClassifyIssueType(Item("INDEX:IDX_1")));
        Assert.Equal("check", UiDoctorIssuesHelper.ClassifyIssueType(Item("CK:CK_TOTAL")));
        Assert.Equal("primary-key", UiDoctorIssuesHelper.ClassifyIssueType(Item("PK:PK_ORDERS")));
        Assert.Equal("primary-key", UiDoctorIssuesHelper.ClassifyIssueType(Item("PRIMARYKEY:PK_1")));
        Assert.Equal("other", UiDoctorIssuesHelper.ClassifyIssueType(Item("UQ:UQ_CODE")));
        Assert.Equal("other", UiDoctorIssuesHelper.ClassifyIssueType(Item("UNIQUE:UQ_CODE")));
        Assert.Equal("other", UiDoctorIssuesHelper.ClassifyIssueType(Item("TRIGGER:TRG_AUDIT")));
    }

    [Fact]
    public void BuildPage_ScopesFacetCountsToSeverity_BackfillsLabels_AndPaginatesGroups()
    {
        var items = new List<UiDoctorItemDto>
        {
            new("Error", "Missing in DB", null, "Alpha", "Reg", null, "COL_A", Expected: "int", Actual: "missing", PropertyName: null),
            new("Error", "Nullability mismatch", null, "Alpha", "Reg", "ALPHA_TBL", "COL_A", Expected: "NOT NULL", Actual: "NULL", PropertyName: "ColA"),
            new("Warning", "Unmapped column", null, "Beta", "Reg", "BETA_TBL", "COL_B", Expected: "not mapped", Actual: "varchar"),
            new("Info", "General note", null, null, "Reg", null, null)
        };

        var errorPage = UiDoctorIssuesHelper.BuildPage("Reg", items, severity: "Error", issueType: null, location: null, search: null, offset: 0, limit: 1);

        Assert.Equal(2, errorPage.SeverityCounts["Error"]);
        Assert.Equal(1, errorPage.SeverityCounts["Warning"]);
        Assert.Equal(1, errorPage.SeverityCounts["Info"]);
        Assert.Equal(2, errorPage.IssueTypeCounts["column"]);
        Assert.Equal(1, errorPage.LocationCounts["db"]);
        Assert.Equal(1, errorPage.LocationCounts["mismatch"]);
        Assert.Equal(0, errorPage.LocationCounts["model"]);

        var alpha = Assert.Single(errorPage.EntityGroups);
        Assert.Equal("ALPHA_TBL", alpha.TableName);
        Assert.Equal("ColA", Assert.Single(alpha.Columns).PropertyName);

        var page2 = UiDoctorIssuesHelper.BuildPage("Reg", items, severity: null, issueType: null, location: null, search: null, offset: 1, limit: 1);
        Assert.Empty(page2.UngroupedItems);
        Assert.Equal(2, page2.FilteredEntityGroups);
        Assert.Equal("Beta", Assert.Single(page2.EntityGroups).EntityKey);
    }

    [Fact]
    public void AdaptQueryHelper_CountsOccurrences_FiltersByModeIssueTypeSearch_AndPaginates()
    {
        var tables = new List<UiAdaptTableDto>
        {
            new("Reg", "Order", "public", "orders", "public.orders", false,
                [
                    new("Total", "total", "numeric", false, "decimal", true, true, true, "cfg1"),
                    new("Code", "code", "text", false, "varchar", false, true, false, "cfg2")
                ],
                [new("legacy_flag", "LegacyFlag", "bool", true, "prop", null)],
                [new("ForeignKey", "fk_orders_user", "FK summary", "fkCfg", null)]),
            new("Reg", "Invoice", "public", "invoices", "public.invoices", false,
                [], [], [new("Index", "ix_invoices_num", "IX summary", "ixCfg", null)]),
            new("Reg", "AuditLog", "public", "audit_logs", "public.audit_logs", true, [], [], [])
        };

        var counts = UiAdaptQueryHelper.CountIssueTypes(tables);
        Assert.Equal(2, counts["mismatch"]);
        Assert.Equal(1, counts["unmapped-col"]);
        Assert.Equal(1, counts["foreign-key"]);
        Assert.Equal(1, counts["index"]);

        var (fkPage, fkTotal) = UiAdaptQueryHelper.SliceMappedTables(tables, "needs-alignment", "foreign-key", null, 0, 10);
        Assert.Equal(1, fkTotal);
        var fkTable = Assert.Single(fkPage);
        Assert.Equal("Order", fkTable.EntityName);
        Assert.Empty(fkTable.ColumnMismatches);
        Assert.Single(fkTable.ConstraintSuggestions);

        var (alignedPage, alignedTotal) = UiAdaptQueryHelper.SliceMappedTables(tables, "aligned", "all", "audit", 0, 10);
        Assert.Equal(1, alignedTotal);
        Assert.Equal("AuditLog", Assert.Single(alignedPage).EntityName);
    }

    [Fact]
    public void SliceOtherTables_FiltersBySearch_AndPaginatesAcrossSchemas()
    {
        var other = new List<OtherSchemaTables>
        {
            new("app", ["alpha", "beta", "gamma"]),
            new("legacy", ["delta", "alpha_old"])
        };

        var (page, filtered) = UiAdaptQueryHelper.SliceOtherTables(other, "alpha", offset: 1, limit: 1);
        Assert.Equal(2, filtered);
        var group = Assert.Single(page);
        Assert.Equal("legacy", group.Schema);
        Assert.Equal(["alpha_old"], group.TableNames);
    }
}
