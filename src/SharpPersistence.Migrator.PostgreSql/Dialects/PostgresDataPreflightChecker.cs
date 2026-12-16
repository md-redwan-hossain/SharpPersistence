using System.Data.Common;
using System.Globalization;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Dialects;

internal static class PostgresDataPreflightChecker
{
    private sealed record LiveColumnInfo(string Name, bool NotNull, string TypeName, int TypeMod);

    public static async Task<IReadOnlyList<DoctorCheckItem>> CheckAsync(
        DbConnection conn,
        IReadOnlyList<DataPreflightCheck> checks,
        CancellationToken ct)
    {
        if (checks.Count == 0)
        {
            return [];
        }

        var results = new List<DoctorCheckItem>();
        var tableCache = new Dictionary<string, Dictionary<string, LiveColumnInfo>?>(StringComparer.OrdinalIgnoreCase);

        foreach (var check in checks)
        {
            var tableKey = string.IsNullOrWhiteSpace(check.Schema)
                ? check.TableName
                : $"{check.Schema}.{check.TableName}";

            if (!tableCache.TryGetValue(tableKey, out var columns))
            {
                columns = await LoadTableColumnsAsync(conn, check.Schema, check.TableName, ct).ConfigureAwait(false);
                tableCache[tableKey] = columns;
            }

            if (columns is null)
            {
                continue;
            }

            var probeSql = BuildProbeSqlIfApplicable(check, columns);
            if (probeSql is null)
            {
                continue;
            }

            try
            {
                var hasViolation = await ExecuteExistsAsync(conn, probeSql, ct).ConfigureAwait(false);
                if (hasViolation)
                {
                    results.Add(DataPreflightHelper.BuildViolationItem(check, isOracle: false));
                }
            }
            catch (DbException ex) when (ex.SqlState == "57014")
            {
                results.Add(DataPreflightHelper.BuildTimeoutWarning(check));
            }
            catch (TimeoutException)
            {
                results.Add(DataPreflightHelper.BuildTimeoutWarning(check));
            }
        }

        return results;
    }

    private static async Task<Dictionary<string, LiveColumnInfo>?> LoadTableColumnsAsync(
        DbConnection conn,
        string? schema,
        string tableName,
        CancellationToken ct)
    {
        await using var colsCmd = conn.CreateCommand();
        colsCmd.CommandTimeout = DataPreflightHelper.QueryTimeoutSeconds;
        colsCmd.CommandText = string.IsNullOrWhiteSpace(schema)
            ? """
              SELECT a.attname, a.attnotnull, t.typname, a.atttypmod
              FROM pg_catalog.pg_class c
              JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
              JOIN pg_catalog.pg_attribute a ON a.attrelid = c.oid
              JOIN pg_catalog.pg_type t ON t.oid = a.atttypid
              WHERE n.nspname = current_schema()
                AND c.relname = @table
                AND c.relkind IN ('r', 'p')
                AND a.attnum > 0
                AND NOT a.attisdropped
              """
            : """
              SELECT a.attname, a.attnotnull, t.typname, a.atttypmod
              FROM pg_catalog.pg_class c
              JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
              JOIN pg_catalog.pg_attribute a ON a.attrelid = c.oid
              JOIN pg_catalog.pg_type t ON t.oid = a.atttypid
              WHERE n.nspname = @schema
                AND c.relname = @table
                AND c.relkind IN ('r', 'p')
                AND a.attnum > 0
                AND NOT a.attisdropped
              """;

        DataPreflightHelper.AddParam(colsCmd, "@table", tableName);
        if (!string.IsNullOrWhiteSpace(schema))
        {
            DataPreflightHelper.AddParam(colsCmd, "@schema", schema);
        }

        var map = new Dictionary<string, LiveColumnInfo>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await colsCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var name = reader.GetString(0);
            var notNull = reader.GetBoolean(1);
            var typeName = reader.GetString(2);
            var typeMod = reader.GetInt32(3);
            map[name] = new LiveColumnInfo(name, notNull, typeName, typeMod);
        }

        return map.Count == 0 ? null : map;
    }

    private static string? BuildProbeSqlIfApplicable(
        DataPreflightCheck check,
        Dictionary<string, LiveColumnInfo> columns)
    {
        var tableRef = DataPreflightHelper.FormatTableRef(check.Schema, check.TableName);

        switch (check.Kind)
        {
            case DataPreflightCheckKind.AddNotNullColumnWithoutDefault:
                if (check.ColumnNames.Count != 1 || columns.ContainsKey(check.ColumnNames[0]))
                {
                    return null;
                }

                return $"SELECT EXISTS (SELECT 1 FROM {tableRef});";

            case DataPreflightCheckKind.SetColumnNotNull:
                if (check.ColumnNames.Count != 1 ||
                    !columns.TryGetValue(check.ColumnNames[0], out var nnCol) ||
                    nnCol.NotNull)
                {
                    return null;
                }

                return $"SELECT EXISTS (SELECT 1 FROM {tableRef} WHERE {DataPreflightHelper.QuoteIdent(nnCol.Name)} IS NULL);";

            case DataPreflightCheckKind.ShrinkColumnLength:
                if (check.ColumnNames.Count != 1 ||
                    check.TargetMaxLength is not { } targetLen ||
                    !columns.TryGetValue(check.ColumnNames[0], out var strCol))
                {
                    return null;
                }

                if ((strCol.TypeName is "varchar" or "bpchar") &&
                    strCol.TypeMod > 4 &&
                    (strCol.TypeMod - 4) <= targetLen)
                {
                    return null;
                }

                return $"SELECT EXISTS (SELECT 1 FROM {tableRef} WHERE char_length({DataPreflightHelper.QuoteIdent(strCol.Name)}::text) > {targetLen.ToString(CultureInfo.InvariantCulture)});";

            case DataPreflightCheckKind.NarrowNumericType:
                if (check.ColumnNames.Count != 1 ||
                    !columns.TryGetValue(check.ColumnNames[0], out var numCol))
                {
                    return null;
                }

                if (!IsNumericPotentiallyNarrowed(numCol, check))
                {
                    return null;
                }

                var colRef = DataPreflightHelper.QuoteIdent(numCol.Name);
                if (check.TargetMinValue is { } minVal && check.TargetMaxValue is { } maxVal)
                {
                    return $"SELECT EXISTS (SELECT 1 FROM {tableRef} WHERE {colRef} < {minVal.ToString(CultureInfo.InvariantCulture)} OR {colRef} > {maxVal.ToString(CultureInfo.InvariantCulture)});";
                }

                if (check.TargetAbsExclusiveLimit is { } absLimit)
                {
                    return $"SELECT EXISTS (SELECT 1 FROM {tableRef} WHERE abs({colRef}) >= {absLimit.ToString(CultureInfo.InvariantCulture)});";
                }

                return null;

            case DataPreflightCheckKind.AddUniqueConstraint:
                if (check.ColumnNames.Count == 0)
                {
                    return null;
                }

                var quotedCols = new List<string>(check.ColumnNames.Count);
                foreach (var c in check.ColumnNames)
                {
                    if (!columns.TryGetValue(c, out var liveCol))
                    {
                        return null;
                    }

                    quotedCols.Add(DataPreflightHelper.QuoteIdent(liveCol.Name));
                }

                var notNullFilter = string.Join(" AND ", quotedCols.Select(static c => $"{c} IS NOT NULL"));
                var groupBy = string.Join(", ", quotedCols);
                return $"SELECT EXISTS (SELECT 1 FROM {tableRef} WHERE {notNullFilter} GROUP BY {groupBy} HAVING COUNT(*) > 1);";

            default:
                return null;
        }
    }

    private static bool IsNumericPotentiallyNarrowed(LiveColumnInfo liveCol, DataPreflightCheck check)
    {
        if (liveCol.TypeName is not ("int2" or "int4" or "int8" or "numeric" or "float4" or "float8"))
        {
            return false;
        }

        if (check.TargetMaxValue is { } maxVal)
        {
            if (liveCol.TypeName == "int2")
            {
                return false;
            }

            if (liveCol.TypeName == "int4" && maxVal >= int.MaxValue)
            {
                return false;
            }
        }

        if (check.TargetAbsExclusiveLimit is { } absLimit &&
            liveCol.TypeName == "numeric" &&
            liveCol.TypeMod > 4)
        {
            var packed = liveCol.TypeMod - 4;
            var curPrecision = packed >> 16;
            var curScale = packed & 0xFFFF;
            if (DataPreflightHelper.TryComputePowerOfTen(curPrecision - curScale, out var curLimit) &&
                curLimit <= absLimit)
            {
                return false;
            }
        }

        return true;
    }

    private static async Task<bool> ExecuteExistsAsync(DbConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = DataPreflightHelper.QueryTimeoutSeconds;
        cmd.CommandText = sql;
        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result is bool b && b;
    }
}
