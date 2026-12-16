using System.Data.Common;
using System.Globalization;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Dialects;

internal static class OracleDataPreflightChecker
{
    internal sealed record LiveOracleColumnInfo(
        string Name,
        bool Nullable,
        string DataType,
        int? CharLength,
        int? DataLength,
        int? DataPrecision,
        int? DataScale);

    internal sealed record LiveOracleTableInfo(
        string Owner,
        string TableName,
        Dictionary<string, LiveOracleColumnInfo> Columns);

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
        var tableCache = new Dictionary<string, LiveOracleTableInfo?>(StringComparer.OrdinalIgnoreCase);

        foreach (var check in checks)
        {
            var tableKey = string.IsNullOrWhiteSpace(check.Schema)
                ? check.TableName
                : $"{check.Schema}.{check.TableName}";

            if (!tableCache.TryGetValue(tableKey, out var tableInfo))
            {
                tableInfo = await LoadTableInfoAsync(conn, check.Schema, check.TableName, ct).ConfigureAwait(false);
                tableCache[tableKey] = tableInfo;
            }

            if (tableInfo is null)
            {
                continue;
            }

            var liveSchema = string.IsNullOrWhiteSpace(check.Schema) ? null : tableInfo.Owner;
            var probeSql = BuildProbeSqlIfApplicable(check, tableInfo.Columns, liveSchema, tableInfo.TableName);
            if (probeSql is null)
            {
                continue;
            }

            try
            {
                var hasViolation = await ExecuteRowExistsAsync(conn, probeSql, ct).ConfigureAwait(false);
                if (hasViolation)
                {
                    results.Add(DataPreflightHelper.BuildViolationItem(check, isOracle: true));
                }
            }
            catch (TimeoutException)
            {
                results.Add(DataPreflightHelper.BuildTimeoutWarning(check));
            }
            catch (DbException ex) when (ex.Message.Contains("ORA-01013", StringComparison.OrdinalIgnoreCase))
            {
                results.Add(DataPreflightHelper.BuildTimeoutWarning(check));
            }
        }

        return results;
    }

    private static async Task<LiveOracleTableInfo?> LoadTableInfoAsync(
        DbConnection conn,
        string? schema,
        string tableName,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        OracleCommandHelper.EnableBindByName(cmd);
        cmd.CommandTimeout = DataPreflightHelper.QueryTimeoutSeconds;
        cmd.CommandText = string.IsNullOrWhiteSpace(schema)
            ? """
              SELECT OWNER, TABLE_NAME, COLUMN_NAME, NULLABLE, DATA_TYPE, CHAR_LENGTH, DATA_LENGTH, DATA_PRECISION, DATA_SCALE
              FROM ALL_TAB_COLUMNS
              WHERE OWNER = SYS_CONTEXT('USERENV', 'CURRENT_SCHEMA')
                AND UPPER(TABLE_NAME) = UPPER(:tableName)
              """
            : """
              SELECT OWNER, TABLE_NAME, COLUMN_NAME, NULLABLE, DATA_TYPE, CHAR_LENGTH, DATA_LENGTH, DATA_PRECISION, DATA_SCALE
              FROM ALL_TAB_COLUMNS
              WHERE UPPER(OWNER) = UPPER(:ownerName)
                AND UPPER(TABLE_NAME) = UPPER(:tableName)
              """;

        if (!string.IsNullOrWhiteSpace(schema))
        {
            DataPreflightHelper.AddParam(cmd, "ownerName", schema);
        }

        DataPreflightHelper.AddParam(cmd, "tableName", tableName);

        var map = new Dictionary<string, LiveOracleColumnInfo>(StringComparer.OrdinalIgnoreCase);
        string? liveOwner = null;
        string? liveTable = null;
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            liveOwner ??= reader.GetString(0);
            liveTable ??= reader.GetString(1);
            var name = reader.GetString(2);
            var nullable = string.Equals(reader.GetString(3), "Y", StringComparison.OrdinalIgnoreCase);
            var dataType = reader.GetString(4);
            int? charLen = reader.IsDBNull(5) ? null : Convert.ToInt32(reader.GetValue(5), CultureInfo.InvariantCulture);
            int? dataLen = reader.IsDBNull(6) ? null : Convert.ToInt32(reader.GetValue(6), CultureInfo.InvariantCulture);
            int? precision = reader.IsDBNull(7) ? null : Convert.ToInt32(reader.GetValue(7), CultureInfo.InvariantCulture);
            int? scale = reader.IsDBNull(8) ? null : Convert.ToInt32(reader.GetValue(8), CultureInfo.InvariantCulture);
            map[name] = new LiveOracleColumnInfo(name, nullable, dataType, charLen, dataLen, precision, scale);
        }

        return map.Count == 0 || liveOwner is null || liveTable is null
            ? null
            : new LiveOracleTableInfo(liveOwner, liveTable, map);
    }

    internal static string? BuildProbeSqlIfApplicable(
        DataPreflightCheck check,
        IReadOnlyDictionary<string, LiveOracleColumnInfo> columns,
        string? resolvedSchema = null,
        string? resolvedTableName = null)
    {
        var tableRef = DataPreflightHelper.FormatTableRef(
            resolvedSchema ?? check.Schema,
            resolvedTableName ?? check.TableName);

        switch (check.Kind)
        {
            case DataPreflightCheckKind.AddNotNullColumnWithoutDefault:
                if (check.ColumnNames.Count != 1 || columns.ContainsKey(check.ColumnNames[0]))
                {
                    return null;
                }

                return $"SELECT 1 FROM {tableRef} WHERE ROWNUM = 1";

            case DataPreflightCheckKind.SetColumnNotNull:
                if (check.ColumnNames.Count != 1 ||
                    !columns.TryGetValue(check.ColumnNames[0], out var nnCol) ||
                    !nnCol.Nullable)
                {
                    return null;
                }

                return $"SELECT 1 FROM {tableRef} WHERE {DataPreflightHelper.QuoteIdent(nnCol.Name)} IS NULL AND ROWNUM = 1";

            case DataPreflightCheckKind.ShrinkColumnLength:
                if (check.ColumnNames.Count != 1 ||
                    check.TargetMaxLength is not { } targetLen ||
                    !columns.TryGetValue(check.ColumnNames[0], out var strCol))
                {
                    return null;
                }

                var currentLen = check.TargetLengthIsBytes ? strCol.DataLength : strCol.CharLength;
                if (currentLen is { } cl && cl > 0 && cl <= targetLen)
                {
                    return null;
                }

                var lenFn = check.TargetLengthIsBytes ? "LENGTHB" : "LENGTH";
                return $"SELECT 1 FROM {tableRef} WHERE {lenFn}({DataPreflightHelper.QuoteIdent(strCol.Name)}) > {targetLen.ToString(CultureInfo.InvariantCulture)} AND ROWNUM = 1";

            case DataPreflightCheckKind.NarrowNumericType:
                if (check.ColumnNames.Count != 1 ||
                    !columns.TryGetValue(check.ColumnNames[0], out var numCol))
                {
                    return null;
                }

                if (!numCol.DataType.StartsWith("NUMBER", StringComparison.OrdinalIgnoreCase) &&
                    !numCol.DataType.StartsWith("FLOAT", StringComparison.OrdinalIgnoreCase) &&
                    !numCol.DataType.StartsWith("BINARY_", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                if (check.TargetAbsExclusiveLimit is { } absLimit)
                {
                    if (numCol.DataPrecision is { } curP)
                    {
                        var curS = numCol.DataScale ?? 0;
                        if (DataPreflightHelper.TryComputePowerOfTen(curP - curS, out var curLimit) &&
                            curLimit <= absLimit)
                        {
                            return null;
                        }
                    }

                    return $"SELECT 1 FROM {tableRef} WHERE ABS({DataPreflightHelper.QuoteIdent(numCol.Name)}) >= {absLimit.ToString(CultureInfo.InvariantCulture)} AND ROWNUM = 1";
                }

                if (check.TargetMinValue is { } minVal && check.TargetMaxValue is { } maxVal)
                {
                    var colRef = DataPreflightHelper.QuoteIdent(numCol.Name);
                    return $"SELECT 1 FROM {tableRef} WHERE ({colRef} < {minVal.ToString(CultureInfo.InvariantCulture)} OR {colRef} > {maxVal.ToString(CultureInfo.InvariantCulture)}) AND ROWNUM = 1";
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
                return $"SELECT 1 FROM (SELECT 1 FROM {tableRef} WHERE {notNullFilter} GROUP BY {groupBy} HAVING COUNT(*) > 1) WHERE ROWNUM = 1";

            default:
                return null;
        }
    }

    private static async Task<bool> ExecuteRowExistsAsync(DbConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = DataPreflightHelper.QueryTimeoutSeconds;
        cmd.CommandText = sql;
        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result is not null && result != DBNull.Value;
    }
}
