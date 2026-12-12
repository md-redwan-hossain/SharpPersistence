using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Cli.Ui;

internal static class UiDoctorIssuesHelper
{
    internal static string? ClassifyLocation(UiDoctorItemDto item)
    {
        var actual = item.Actual?.Trim().ToLowerInvariant() ?? string.Empty;
        var expected = item.Expected?.Trim().ToLowerInvariant() ?? string.Empty;
        if (actual == "missing" || actual.Contains("missing in db", StringComparison.Ordinal) || actual.Contains("not found in db", StringComparison.Ordinal))
            return "db";
        if (expected == "not mapped" || expected == "missing" || expected.Contains("not mapped", StringComparison.Ordinal))
            return "model";
        if (actual.Length > 0 && expected.Length > 0)
            return "mismatch";

        var msg = item.Message.ToLowerInvariant();
        if (msg.Contains("missing in db", StringComparison.Ordinal) || msg.Contains("missing in database", StringComparison.Ordinal))
            return "db";
        if (msg.Contains("not mapped in c#", StringComparison.Ordinal) || msg.Contains("missing in model", StringComparison.Ordinal))
            return "model";
        return null;
    }

    internal static string ClassifyIssueType(UiDoctorItemDto item)
    {
        var target = item.ColumnName?.Trim() ?? string.Empty;
        if (target.Length == 0)
            return !string.IsNullOrWhiteSpace(item.EntityName) || !string.IsNullOrWhiteSpace(item.TableName) ? "table" : "other";
        if (target.StartsWith("FK:", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("FOREIGN KEY:", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("FOREIGNKEY:", StringComparison.OrdinalIgnoreCase))
            return "foreign-key";
        if (target.StartsWith("IX:", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("INDEX:", StringComparison.OrdinalIgnoreCase))
            return "index";
        if (target.StartsWith("CK:", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("CHECK:", StringComparison.OrdinalIgnoreCase))
            return "check";
        if (target.StartsWith("PK:", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("PRIMARY KEY:", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("PRIMARYKEY:", StringComparison.OrdinalIgnoreCase))
            return "primary-key";
        if (target.StartsWith("UNIQUE:", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("UQ:", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("EXCLUSION:", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("SEQUENCE:", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("TRIGGER:", StringComparison.OrdinalIgnoreCase))
            return "other";
        return "column";
    }

    internal static UiDoctorIssuesPageDto BuildPage(
        string registryName,
        IReadOnlyList<UiDoctorItemDto> allRegistryItems,
        string? severity,
        string? issueType,
        string? location,
        string? search,
        int offset,
        int limit)
    {
        var effOffset = Math.Max(0, offset);
        var effLimit = Math.Clamp(limit <= 0 ? 50 : limit, 1, 200);
        var normSev = string.IsNullOrWhiteSpace(severity) || string.Equals(severity, "all", StringComparison.OrdinalIgnoreCase) ? null : severity.Trim();
        var normType = string.IsNullOrWhiteSpace(issueType) || string.Equals(issueType, "all", StringComparison.OrdinalIgnoreCase) ? null : issueType.Trim().ToLowerInvariant();
        var normLoc = string.IsNullOrWhiteSpace(location) || string.Equals(location, "all", StringComparison.OrdinalIgnoreCase) ? null : location.Trim().ToLowerInvariant();
        var trimmedSearch = string.IsNullOrWhiteSpace(search) ? null : search.Trim();

        var sevCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["Error"] = 0, ["Warning"] = 0, ["Info"] = 0 };
        var typeCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["table"] = 0, ["column"] = 0, ["foreign-key"] = 0, ["index"] = 0, ["check"] = 0, ["primary-key"] = 0, ["other"] = 0
        };
        var locCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["db"] = 0, ["model"] = 0, ["mismatch"] = 0 };

        var filtered = new List<UiDoctorItemDto>();
        var allEntityKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in allRegistryItems)
        {
            var entityKey = item.EntityName ?? item.TableName;
            if (!string.IsNullOrWhiteSpace(entityKey))
            {
                allEntityKeys.Add(entityKey);
            }

            if (sevCounts.ContainsKey(item.Severity)) sevCounts[item.Severity]++;
            if (normSev is not null && !string.Equals(item.Severity, normSev, StringComparison.OrdinalIgnoreCase)) continue;

            var t = ClassifyIssueType(item);
            if (typeCounts.ContainsKey(t)) typeCounts[t]++;
            var loc = ClassifyLocation(item);
            if (loc is not null && locCounts.ContainsKey(loc)) locCounts[loc]++;

            if (normType is not null && !string.Equals(t, normType, StringComparison.OrdinalIgnoreCase)) continue;
            if (normLoc is not null && !string.Equals(loc, normLoc, StringComparison.OrdinalIgnoreCase)) continue;
            if (trimmedSearch is not null && !MatchesSearch(item, trimmedSearch)) continue;
            filtered.Add(item);
        }

        var totalEntityGroups = allEntityKeys.Count;
        var (ungrouped, filteredEntityGroupCount, pagedGroups) = GroupItemsPage(filtered, effOffset, effLimit);
        var pageUngrouped = effOffset == 0 ? ungrouped : [];

        return new UiDoctorIssuesPageDto(
            registryName, effOffset, effLimit, totalEntityGroups, filteredEntityGroupCount, allRegistryItems.Count,
            sevCounts, typeCounts, locCounts, pageUngrouped, pagedGroups);
    }

    private static (List<UiDoctorItemDto> Ungrouped, int TotalGroupCount, List<UiDoctorEntityGroupDto> PageGroups) GroupItemsPage(
        IReadOnlyList<UiDoctorItemDto> items,
        int offset,
        int limit)
    {
        var ungrouped = new List<UiDoctorItemDto>();
        var byEntity = new Dictionary<string, EntityAccumulator>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            var key = item.EntityName ?? item.TableName;
            if (string.IsNullOrWhiteSpace(key)) { ungrouped.Add(item); continue; }
            if (!byEntity.TryGetValue(key, out var entry))
            {
                entry = new EntityAccumulator(item.TableName);
                byEntity[key] = entry;
            }
            else if (string.IsNullOrWhiteSpace(entry.TableName) && !string.IsNullOrWhiteSpace(item.TableName))
            {
                entry.TableName = item.TableName;
            }

            if (string.IsNullOrWhiteSpace(item.ColumnName))
            {
                entry.TableItems.Add(item);
            }
            else
            {
                if (!entry.Cols.TryGetValue(item.ColumnName, out var colEntry))
                {
                    colEntry = new ColumnAccumulator(item.PropertyName);
                    entry.Cols[item.ColumnName] = colEntry;
                }
                else if (string.IsNullOrWhiteSpace(colEntry.PropertyName) && !string.IsNullOrWhiteSpace(item.PropertyName))
                {
                    colEntry.PropertyName = item.PropertyName;
                }
                colEntry.Items.Add(item);
            }
        }

        var orderedKeys = byEntity.Keys.OrderBy(static k => k, StringComparer.OrdinalIgnoreCase).ToList();
        var groups = orderedKeys
            .Skip(offset)
            .Take(limit)
            .Select(k => new KeyValuePair<string, EntityAccumulator>(k, byEntity[k]))
            .Select(static kv =>
            {
                var cols = kv.Value.Cols
                    .OrderBy(static c => c.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(static c => new UiDoctorColumnGroupDto(c.Key, c.Value.PropertyName, c.Value.Items))
                    .ToList();
                var all = kv.Value.TableItems.Concat(cols.SelectMany(static c => c.Items));
                var total = kv.Value.TableItems.Count + cols.Sum(static c => c.Items.Count);
                return new UiDoctorEntityGroupDto(
                    kv.Key, kv.Value.TableName, kv.Value.TableItems, cols, total,
                    all.Any(static i => i.Severity == "Error"),
                    all.Any(static i => i.Severity == "Warning"));
            })
            .ToList();

        return (ungrouped, orderedKeys.Count, groups);
    }

    private sealed class EntityAccumulator(string? tableName)
    {
        public string? TableName { get; set; } = tableName;
        public List<UiDoctorItemDto> TableItems { get; } = [];
        public Dictionary<string, ColumnAccumulator> Cols { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class ColumnAccumulator(string? propertyName)
    {
        public string? PropertyName { get; set; } = propertyName;
        public List<UiDoctorItemDto> Items { get; } = [];
    }

    private static bool MatchesSearch(UiDoctorItemDto item, string search) =>
        item.Message.Contains(search, StringComparison.OrdinalIgnoreCase) ||
        (item.EntityName?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
        (item.TableName?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
        (item.ColumnName?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
        (item.PropertyName?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
        (item.Hint?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false);
}
