using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Cli.Ui;

internal static class UiAdaptQueryHelper
{
    internal static string GetConstraintFilterKey(string kind) => kind switch
    {
        "ForeignKey" => "foreign-key",
        "Index" => "index",
        "PrimaryKey" => "primary-key",
        _ => "other"
    };

    internal static Dictionary<string, int> CountIssueTypes(IReadOnlyList<UiAdaptTableDto> tables)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["mismatch"] = 0,
            ["unmapped-col"] = 0,
            ["foreign-key"] = 0,
            ["index"] = 0,
            ["primary-key"] = 0,
            ["other"] = 0
        };

        foreach (var t in tables)
        {
            if (t.IsAligned) continue;
            counts["mismatch"] += t.ColumnMismatches.Count;
            counts["unmapped-col"] += t.UnmappedColumns.Count;
            foreach (var c in t.ConstraintSuggestions)
            {
                counts[GetConstraintFilterKey(c.Kind)]++;
            }
        }

        return counts;
    }

    internal static (List<UiAdaptOtherSchemaTablesDto> Page, int FilteredCount) SliceOtherTables(
        IReadOnlyList<OtherSchemaTables> otherTablesBySchema,
        string? search,
        int offset,
        int limit)
    {
        var flattened = otherTablesBySchema
            .SelectMany(s => s.TableNames
                .Where(name => search is null ||
                               name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                               s.Schema.Contains(search, StringComparison.OrdinalIgnoreCase))
                .Select(name => (s.Schema, TableName: name)))
            .ToList();

        var page = flattened
            .Skip(offset)
            .Take(limit)
            .GroupBy(static x => x.Schema, StringComparer.OrdinalIgnoreCase)
            .Select(static g => new UiAdaptOtherSchemaTablesDto(g.Key, g.Select(static x => x.TableName).ToList()))
            .ToList();

        return (page, flattened.Count);
    }

    internal static (List<UiAdaptTableDto> Page, int FilteredCount) SliceMappedTables(
        IReadOnlyList<UiAdaptTableDto> sortedTables,
        string mode,
        string issueType,
        string? search,
        int offset,
        int limit)
    {
        var hasTypeFilter = mode == "needs-alignment" && issueType != "all";
        var matched = new List<UiAdaptTableDto>();

        foreach (var t in sortedTables)
        {
            if (mode == "needs-alignment" && t.IsAligned) continue;
            if (mode == "aligned" && !t.IsAligned) continue;

            var dto = hasTypeFilter ? FilterTableByIssueType(t, issueType) : t;
            if (hasTypeFilter &&
                dto.ColumnMismatches.Count == 0 &&
                dto.UnmappedColumns.Count == 0 &&
                dto.ConstraintSuggestions.Count == 0)
            {
                continue;
            }

            if (search is not null && !MatchesTableSearch(dto, search)) continue;
            matched.Add(dto);
        }

        return (matched.Skip(offset).Take(limit).ToList(), matched.Count);
    }

    internal static UiAdaptTableDto MapTable(
        AdaptedTableReport t,
        IReadOnlyList<UiAdaptConstraintSuggestionDto> allConstraints) =>
        new(
            t.RegistryName,
            t.EntityName,
            t.Schema,
            t.TableName,
            t.QualifiedName,
            t.IsAligned,
            t.ColumnMismatches.Select(static m => new UiAdaptColumnMismatchDto(
                m.PropertyName,
                m.IsNameCaseMismatch && !string.IsNullOrWhiteSpace(m.LiveColumnName)
                    ? $"{m.ColumnName} -> \"{m.LiveColumnName}\""
                    : m.ColumnName,
                m.CSharpSqlType, m.CSharpIsNullable, m.LiveSqlType, m.LiveIsNullable,
                m.IsTypeMismatch, m.IsNullabilityMismatch, m.ConfigSnippet)).ToList(),
            t.UnmappedColumns.Select(static u => new UiAdaptUnmappedColumnDto(
                u.ColumnName, u.SuggestedPropertyName, u.LiveSqlType, u.LiveIsNullable,
                u.PropertySnippet, u.ConfigSnippet)).ToList(),
            allConstraints);

    private static UiAdaptTableDto FilterTableByIssueType(UiAdaptTableDto t, string issueType) =>
        t with
        {
            ColumnMismatches = issueType == "mismatch" ? t.ColumnMismatches : [],
            UnmappedColumns = issueType == "unmapped-col" ? t.UnmappedColumns : [],
            ConstraintSuggestions = t.ConstraintSuggestions
                .Where(c => GetConstraintFilterKey(c.Kind) == issueType)
                .ToList()
        };

    private static bool MatchesTableSearch(UiAdaptTableDto t, string search) =>
        t.EntityName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
        t.TableName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
        t.QualifiedName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
        t.ColumnMismatches.Any(m =>
            m.ColumnName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            m.PropertyName.Contains(search, StringComparison.OrdinalIgnoreCase)) ||
        t.UnmappedColumns.Any(u => u.ColumnName.Contains(search, StringComparison.OrdinalIgnoreCase)) ||
        t.ConstraintSuggestions.Any(c => c.Name.Contains(search, StringComparison.OrdinalIgnoreCase));
}
