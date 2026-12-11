using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using SharpPersistence.Migrator.Models;
using static SharpPersistence.Migrator.Dialects.SqlFormatHelper;

namespace SharpPersistence.Migrator.Dialects;

internal static class OracleInvalidRoutineReader
{
    internal const int DefaultPageSize = 50;
    internal const int MaxPageSize = 200;
    internal const int MaxErrorsDisplayedPerRoutine = 2;
    private const int ErrorFetchLimitPerRoutine = MaxErrorsDisplayedPerRoutine + 1;

    internal static readonly string[] SupportedObjectTypes =
    [
        "PROCEDURE",
        "FUNCTION",
        "PACKAGE",
        "PACKAGE BODY",
        "TRIGGER",
        "VIEW"
    ];

    private static readonly string AllSupportedTypesInList =
        string.Join(", ", SupportedObjectTypes.Select(static t => $"'{t}'"));

    private readonly record struct ResolvedScope(
        bool UseUserViews,
        IReadOnlyList<string> Owners);

    private readonly record struct RoutineKey(string Owner, string ObjectType, string ObjectName);

    private sealed class RoutineKeyComparer : IEqualityComparer<RoutineKey>
    {
        public static readonly RoutineKeyComparer Instance = new();

        public bool Equals(RoutineKey x, RoutineKey y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.Owner, y.Owner) &&
            StringComparer.OrdinalIgnoreCase.Equals(x.ObjectType, y.ObjectType) &&
            StringComparer.OrdinalIgnoreCase.Equals(x.ObjectName, y.ObjectName);

        public int GetHashCode(RoutineKey obj)
        {
            var hc = new HashCode();
            hc.Add(obj.Owner, StringComparer.OrdinalIgnoreCase);
            hc.Add(obj.ObjectType, StringComparer.OrdinalIgnoreCase);
            hc.Add(obj.ObjectName, StringComparer.OrdinalIgnoreCase);
            return hc.ToHashCode();
        }
    }

    public static async Task<InvalidRoutineSummary> CountInvalidRoutinesAsync(
        DbConnection conn,
        IReadOnlyList<string> schemas,
        CancellationToken ct)
    {
        var scope = await ResolveScopeAsync(conn, schemas, schemaFilter: null, ct).ConfigureAwait(false);
        return await ReadCountsAsync(conn, scope, ct).ConfigureAwait(false);
    }

    private static async Task<ResolvedScope> ResolveScopeAsync(
        DbConnection conn,
        IReadOnlyList<string> schemas,
        string? schemaFilter,
        CancellationToken ct)
    {
        var hasUnqualified = schemas.Count == 0 || schemas.Any(string.IsNullOrWhiteSpace);
        var explicitSchemas = schemas
            .Where(static s => !string.IsNullOrWhiteSpace(s))
            .Select(static s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (!string.IsNullOrWhiteSpace(schemaFilter))
        {
            return new ResolvedScope(UseUserViews: false, Owners: [schemaFilter.Trim()]);
        }

        if (explicitSchemas.Count == 0)
        {
            return new ResolvedScope(UseUserViews: true, Owners: []);
        }

        if (hasUnqualified)
        {
            var currentUser = await OracleLiveSchemaReader.ReadCurrentUserAsync(conn, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(currentUser) &&
                !explicitSchemas.Contains(currentUser, StringComparer.OrdinalIgnoreCase))
            {
                explicitSchemas.Insert(0, currentUser);
            }
        }

        return new ResolvedScope(UseUserViews: false, Owners: explicitSchemas);
    }

    private static async Task<InvalidRoutineSummary> ReadCountsAsync(
        DbConnection conn,
        ResolvedScope scope,
        CancellationToken ct)
    {
        var ownerPredicate = scope.UseUserViews ? null : BuildOwnerInPredicate(scope.Owners, "OWNER");
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = BuildCountsByTypeSql(scope.UseUserViews, ownerPredicate);

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var total = 0;

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var objectType = reader.GetString(0);
            var count = Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture);
            counts[objectType] = count;
            total += count;
        }

        return new InvalidRoutineSummary(total, counts, scope.Owners);
    }

    public static async Task<InvalidRoutinePage> ReadInvalidRoutinesPageAsync(
        DbConnection conn,
        IReadOnlyList<string> schemas,
        InvalidRoutineQuery query,
        CancellationToken ct)
    {
        var offset = Math.Max(0, query.Offset);
        var limit = Math.Clamp(query.Limit <= 0 ? DefaultPageSize : query.Limit, 1, MaxPageSize);

        var allScope = await ResolveScopeAsync(conn, schemas, schemaFilter: null, ct).ConfigureAwait(false);
        var activeScope = string.IsNullOrWhiteSpace(query.Schema)
            ? allScope
            : await ResolveScopeAsync(conn, schemas, query.Schema, ct).ConfigureAwait(false);

        var summary = await ReadCountsAsync(conn, activeScope, ct).ConfigureAwait(false);
        if (summary.TotalCount == 0)
        {
            return new InvalidRoutinePage(
                0, 0, offset, limit, summary.CountsByType, allScope.Owners, []);
        }

        string? normalizedType = null;
        if (!string.IsNullOrWhiteSpace(query.ObjectType) &&
            !string.Equals(query.ObjectType.Trim(), "ALL", StringComparison.OrdinalIgnoreCase))
        {
            normalizedType = SupportedObjectTypes.FirstOrDefault(
                t => string.Equals(t, query.ObjectType.Trim(), StringComparison.OrdinalIgnoreCase));
            if (normalizedType is null)
            {
                return new InvalidRoutinePage(
                    summary.TotalCount, 0, offset, limit, summary.CountsByType, allScope.Owners, []);
            }
        }

        var search = string.IsNullOrWhiteSpace(query.Search) ? null : query.Search.Trim();
        var ownerPredicate = activeScope.UseUserViews ? null : BuildOwnerInPredicate(activeScope.Owners, "OWNER");

        int filteredCount;
        if (search is not null)
        {
            filteredCount = await ReadFilteredCountAsync(conn, activeScope.UseUserViews, ownerPredicate, normalizedType, search, ct)
                .ConfigureAwait(false);
        }
        else if (normalizedType is not null)
        {
            filteredCount = summary.CountsByType.GetValueOrDefault(normalizedType, 0);
        }
        else
        {
            filteredCount = summary.TotalCount;
        }

        if (filteredCount == 0 || offset >= filteredCount)
        {
            return new InvalidRoutinePage(
                summary.TotalCount, filteredCount, offset, limit, summary.CountsByType, allScope.Owners, []);
        }

        var pageObjects = await ReadPageObjectsAsync(
            conn, activeScope.UseUserViews, ownerPredicate, normalizedType, search, offset, limit, ct)
            .ConfigureAwait(false);

        var errorsByKey = pageObjects.Count == 0
            ? new Dictionary<RoutineKey, List<InvalidRoutineErrorDetail>>(RoutineKeyComparer.Instance)
            : await ReadErrorsForPageAsync(conn, activeScope.UseUserViews, pageObjects, ct).ConfigureAwait(false);

        var items = new List<InvalidRoutineItem>(pageObjects.Count);
        foreach (var obj in pageObjects)
        {
            var hasErrors = errorsByKey.TryGetValue(obj, out var rawErrors) && rawErrors.Count > 0;
            var hasMoreErrors = hasErrors && rawErrors!.Count > MaxErrorsDisplayedPerRoutine;
            IReadOnlyList<InvalidRoutineErrorDetail> trimmedErrors = hasErrors
                ? rawErrors!.Take(MaxErrorsDisplayedPerRoutine).ToList()
                : [];

            var hint = BuildCompileHint(obj.Owner, obj.ObjectType, obj.ObjectName, activeScope.UseUserViews);
            items.Add(new InvalidRoutineItem(
                obj.Owner,
                obj.ObjectType,
                obj.ObjectName,
                activeScope.UseUserViews,
                trimmedErrors,
                hasMoreErrors,
                hint));
        }

        return new InvalidRoutinePage(
            summary.TotalCount,
            filteredCount,
            offset,
            limit,
            summary.CountsByType,
            allScope.Owners,
            items);
    }

    private static async Task<int> ReadFilteredCountAsync(
        DbConnection conn,
        bool useUserViews,
        string? ownerPredicate,
        string? objectTypeFilter,
        string search,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        OracleCommandHelper.EnableBindByName(cmd);
        cmd.CommandText = BuildFilteredCountSql(useUserViews, ownerPredicate, objectTypeFilter, hasSearch: true);
        AddSearchParameter(cmd, search);

        var scalar = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return scalar is null || scalar is DBNull ? 0 : Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
    }

    private static async Task<List<RoutineKey>> ReadPageObjectsAsync(
        DbConnection conn,
        bool useUserViews,
        string? ownerPredicate,
        string? objectTypeFilter,
        string? search,
        int offset,
        int limit,
        CancellationToken ct)
    {
        var result = new List<RoutineKey>(limit);
        await using var cmd = conn.CreateCommand();
        OracleCommandHelper.EnableBindByName(cmd);
        cmd.CommandText = BuildPageSql(useUserViews, ownerPredicate, objectTypeFilter, search is not null);

        if (search is not null)
        {
            AddSearchParameter(cmd, search);
        }

        AddIntParameter(cmd, "pOffset", offset);
        AddIntParameter(cmd, "pEndRow", offset + limit);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (useUserViews)
            {
                result.Add(new RoutineKey(string.Empty, reader.GetString(0), reader.GetString(1)));
            }
            else
            {
                result.Add(new RoutineKey(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
            }
        }

        return result;
    }

    private static async Task<Dictionary<RoutineKey, List<InvalidRoutineErrorDetail>>> ReadErrorsForPageAsync(
        DbConnection conn,
        bool useUserViews,
        IReadOnlyList<RoutineKey> pageObjects,
        CancellationToken ct)
    {
        var result = new Dictionary<RoutineKey, List<InvalidRoutineErrorDetail>>(RoutineKeyComparer.Instance);
        var distinctNames = pageObjects
            .Select(static o => o.ObjectName)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var namePredicate = $"NAME IN ({string.Join(", ", distinctNames.Select(static n => $"'{EscapeLiteral(n)}'"))})";
        var ownerPredicate = useUserViews
            ? null
            : BuildExactInPredicate(pageObjects.Select(static o => o.Owner).Distinct(StringComparer.Ordinal), "OWNER");

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = BuildErrorsSql(useUserViews, ownerPredicate, namePredicate);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var offset = useUserViews ? 0 : 1;
            var owner = useUserViews ? string.Empty : reader.GetString(0);
            var type = reader.GetString(offset);
            var name = reader.GetString(offset + 1);
            var seq = Convert.ToInt32(reader.GetValue(offset + 2), CultureInfo.InvariantCulture);
            var line = Convert.ToInt32(reader.GetValue(offset + 3), CultureInfo.InvariantCulture);
            var pos = Convert.ToInt32(reader.GetValue(offset + 4), CultureInfo.InvariantCulture);
            var text = NormalizeErrorText(reader.IsDBNull(offset + 5) ? string.Empty : reader.GetString(offset + 5));

            var key = new RoutineKey(owner, type, name);
            if (!result.TryGetValue(key, out var list))
            {
                list = [];
                result[key] = list;
            }

            list.Add(new InvalidRoutineErrorDetail(seq, line, pos, text));
        }

        return result;
    }

    internal static string BuildCountsByTypeSql(bool useUserViews, string? ownerPredicate)
    {
        var view = useUserViews ? "USER_OBJECTS" : "ALL_OBJECTS";
        var ownerClause = string.IsNullOrWhiteSpace(ownerPredicate) ? string.Empty : $"\n  AND {ownerPredicate}";
        return $"""
            SELECT OBJECT_TYPE, COUNT(*)
            FROM {view}
            WHERE STATUS = 'INVALID'
              AND OBJECT_TYPE IN ({AllSupportedTypesInList})
              AND SUBOBJECT_NAME IS NULL
              AND OBJECT_NAME NOT LIKE 'BIN$%'{ownerClause}
            GROUP BY OBJECT_TYPE
            """;
    }

    internal static string BuildFilteredCountSql(
        bool useUserViews,
        string? ownerPredicate,
        string? objectTypeFilter,
        bool hasSearch)
    {
        var view = useUserViews ? "USER_OBJECTS" : "ALL_OBJECTS";
        var typeClause = string.IsNullOrWhiteSpace(objectTypeFilter)
            ? $"OBJECT_TYPE IN ({AllSupportedTypesInList})"
            : $"OBJECT_TYPE = '{EscapeLiteral(objectTypeFilter)}'";
        var ownerClause = string.IsNullOrWhiteSpace(ownerPredicate) ? string.Empty : $"\n  AND {ownerPredicate}";
        var searchClause = hasSearch ? "\n  AND UPPER(OBJECT_NAME) LIKE :pSearch ESCAPE '\\'" : string.Empty;
        return $"""
            SELECT COUNT(*)
            FROM {view}
            WHERE STATUS = 'INVALID'
              AND {typeClause}
              AND SUBOBJECT_NAME IS NULL
              AND OBJECT_NAME NOT LIKE 'BIN$%'{ownerClause}{searchClause}
            """;
    }

    internal static string BuildPageSql(
        bool useUserViews,
        string? ownerPredicate,
        string? objectTypeFilter,
        bool hasSearch)
    {
        var view = useUserViews ? "USER_OBJECTS" : "ALL_OBJECTS";
        var selectCols = useUserViews ? "OBJECT_TYPE, OBJECT_NAME" : "OWNER, OBJECT_TYPE, OBJECT_NAME";
        var orderCols = useUserViews ? "OBJECT_TYPE, OBJECT_NAME" : "OWNER, OBJECT_TYPE, OBJECT_NAME";
        var typeClause = string.IsNullOrWhiteSpace(objectTypeFilter)
            ? $"OBJECT_TYPE IN ({AllSupportedTypesInList})"
            : $"OBJECT_TYPE = '{EscapeLiteral(objectTypeFilter)}'";
        var ownerClause = string.IsNullOrWhiteSpace(ownerPredicate) ? string.Empty : $"\n          AND {ownerPredicate}";
        var searchClause = hasSearch ? "\n          AND UPPER(OBJECT_NAME) LIKE :pSearch ESCAPE '\\'" : string.Empty;

        return $"""
            SELECT {selectCols}
            FROM (
                SELECT {selectCols},
                       ROW_NUMBER() OVER (ORDER BY {orderCols}) AS RN
                FROM {view}
                WHERE STATUS = 'INVALID'
                  AND {typeClause}
                  AND SUBOBJECT_NAME IS NULL
                  AND OBJECT_NAME NOT LIKE 'BIN$%'{ownerClause}{searchClause}
            )
            WHERE RN > :pOffset AND RN <= :pEndRow
            ORDER BY RN
            """;
    }

    internal static string BuildErrorsSql(
        bool useUserViews,
        string? ownerPredicate,
        string namePredicate)
    {
        var view = useUserViews ? "USER_ERRORS" : "ALL_ERRORS";
        var selectCols = useUserViews
            ? "TYPE, NAME, SEQUENCE, LINE, POSITION, TEXT"
            : "OWNER, TYPE, NAME, SEQUENCE, LINE, POSITION, TEXT";
        var partitionCols = useUserViews ? "TYPE, NAME" : "OWNER, TYPE, NAME";
        var orderCols = useUserViews ? "TYPE, NAME, SEQUENCE" : "OWNER, TYPE, NAME, SEQUENCE";
        var ownerClause = string.IsNullOrWhiteSpace(ownerPredicate) ? string.Empty : $"\n          AND {ownerPredicate}";

        return $"""
            SELECT {selectCols}
            FROM (
                SELECT {selectCols},
                       ROW_NUMBER() OVER (PARTITION BY {partitionCols} ORDER BY SEQUENCE) AS ERR_RN
                FROM {view}
                WHERE ATTRIBUTE = 'ERROR'
                  AND {namePredicate}{ownerClause}
            )
            WHERE ERR_RN <= {ErrorFetchLimitPerRoutine}
            ORDER BY {orderCols}
            """;
    }

    internal static string BuildCompileHint(
        string owner,
        string objectType,
        string objectName,
        bool isUnqualifiedOwner)
    {
        var formattedName = FormatOracleIdentifier(objectName);
        var target = isUnqualifiedOwner || string.IsNullOrWhiteSpace(owner)
            ? formattedName
            : $"{FormatOracleIdentifier(owner)}.{formattedName}";

        var upperType = objectType.Trim().ToUpperInvariant();
        return string.Equals(upperType, "PACKAGE BODY", StringComparison.Ordinal)
            ? $"ALTER PACKAGE {target} COMPILE BODY;"
            : $"ALTER {upperType} {target} COMPILE;";
    }

    internal static string FormatOracleIdentifier(string identifier)
    {
        if (string.IsNullOrEmpty(identifier))
        {
            return "\"\"";
        }

        if (IsSimpleUpperOracleIdentifier(identifier))
        {
            return identifier;
        }

        return $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    private static bool IsSimpleUpperOracleIdentifier(string identifier)
    {
        var first = identifier[0];
        if (first is < 'A' or > 'Z')
        {
            return false;
        }

        for (var i = 1; i < identifier.Length; i++)
        {
            var c = identifier[i];
            if (!((c is >= 'A' and <= 'Z') || (c is >= '0' and <= '9') || c is '_' or '$' or '#'))
            {
                return false;
            }
        }

        return true;
    }

    internal static string NormalizeErrorText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        var prevSpace = false;
        foreach (var ch in text.Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }
        }

        return sb.ToString();
    }

    internal static string EscapeLikePattern(string search) =>
        search
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    private static string BuildOwnerInPredicate(IEnumerable<string> values, string columnExpr)
    {
        var expanded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var v in values)
        {
            if (string.IsNullOrWhiteSpace(v))
            {
                continue;
            }

            expanded.Add(v);
            expanded.Add(v.ToUpperInvariant());
        }

        return BuildExactInPredicate(expanded, columnExpr);
    }

    private static string BuildExactInPredicate(IEnumerable<string> values, string columnExpr)
    {
        var list = values.Where(static v => !string.IsNullOrWhiteSpace(v)).Distinct(StringComparer.Ordinal).ToList();
        var clauses = new List<string>();
        foreach (var chunk in list.Chunk(OracleLiveSchemaReader.OracleInChunkSize))
        {
            clauses.Add($"{columnExpr} IN ({string.Join(", ", chunk.Select(static o => $"'{EscapeLiteral(o)}'"))})");
        }

        return clauses.Count switch
        {
            0 => "1 = 0",
            1 => clauses[0],
            _ => $"({string.Join(" OR ", clauses)})"
        };
    }

    private static void AddSearchParameter(DbCommand cmd, string search)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = "pSearch";
        p.DbType = DbType.String;
        p.Value = $"%{EscapeLikePattern(search.ToUpperInvariant())}%";
        cmd.Parameters.Add(p);
    }

    private static void AddIntParameter(DbCommand cmd, string name, int value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.DbType = DbType.Int32;
        p.Value = value;
        cmd.Parameters.Add(p);
    }
}
