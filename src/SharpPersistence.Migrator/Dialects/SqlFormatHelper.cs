using System.Data.Common;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Dialects;

internal static class SqlFormatHelper
{
    public static string Quote(string identifier) =>
        "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    public static string Qualify(string? schema, string name) =>
        string.IsNullOrWhiteSpace(schema) ? Quote(name) : $"{Quote(schema)}.{Quote(name)}";

    public static string EscapeLiteral(string value) =>
        value.Replace("'", "''", StringComparison.Ordinal);

    public static string AddInParameters(
        DbCommand cmd,
        string prefix,
        IEnumerable<string> values,
        string markerPrefix = "@",
        int startIndex = 0,
        bool uppercaseValues = false)
    {
        var names = new List<string>();
        var idx = startIndex;
        foreach (var v in values)
        {
            var bareName = $"{prefix}{idx}";
            var p = cmd.CreateParameter();
            p.ParameterName = markerPrefix == ":" ? bareName : $"{markerPrefix}{bareName}";
            p.Value = uppercaseValues ? v.ToUpperInvariant() : v;
            cmd.Parameters.Add(p);
            names.Add(markerPrefix == ":" ? $":{bareName}" : p.ParameterName);
            idx++;
        }

        return string.Join(", ", names);
    }

    public const int OracleMaxInListSize = 1000;

    public static string BuildOracleChunkedInPredicate(
        DbCommand cmd,
        string columnExpression,
        string prefix,
        IReadOnlyCollection<string> values,
        bool uppercaseValues = true,
        int chunkSize = OracleMaxInListSize)
    {
        if (values.Count == 0)
        {
            return "1 = 0";
        }

        var parts = new List<string>();
        var offset = 0;
        foreach (var chunk in values.Chunk(chunkSize))
        {
            var placeholders = AddInParameters(
                cmd,
                prefix,
                chunk,
                markerPrefix: ":",
                startIndex: offset,
                uppercaseValues: uppercaseValues);
            parts.Add($"{columnExpression} IN ({placeholders})");
            offset += chunk.Length;
        }

        return parts.Count == 1
            ? parts[0]
            : $"({string.Join(" OR ", parts)})";
    }

    public static async Task<EfCoreHistoryReadResult> ReadEfCoreMigrationIdsCoreAsync(
        DbConnection conn,
        string discoverSql,
        string? schemaFilter,
        string? tableFilter,
        string paramPrefix,
        CancellationToken ct,
        Action<DbCommand>? configureCommand = null)
    {
        var historyTables = new List<(string Schema, string Table, string Column)>();
        await using (var discoverCmd = conn.CreateCommand())
        {
            configureCommand?.Invoke(discoverCmd);
            discoverCmd.CommandText = discoverSql;

            if (!string.IsNullOrWhiteSpace(schemaFilter))
            {
                var pSchema = discoverCmd.CreateParameter();
                pSchema.ParameterName = $"{paramPrefix}schemaFilter";
                pSchema.Value = schemaFilter.Trim();
                discoverCmd.Parameters.Add(pSchema);
            }

            if (!string.IsNullOrWhiteSpace(tableFilter))
            {
                var pTable = discoverCmd.CreateParameter();
                pTable.ParameterName = $"{paramPrefix}tableFilter";
                pTable.Value = tableFilter.Trim();
                discoverCmd.Parameters.Add(pTable);
            }

            await using var discoverReader = await discoverCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await discoverReader.ReadAsync(ct).ConfigureAwait(false))
            {
                historyTables.Add((
                    discoverReader.GetString(0),
                    discoverReader.GetString(1),
                    discoverReader.GetString(2)));
            }
        }

        if (historyTables.Count == 0)
        {
            return new EfCoreHistoryReadResult([], []);
        }

        var discoveredNames = historyTables
            .Select(t => $"{t.Schema}.{t.Table}")
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (schema, table, column) in historyTables)
        {
            await using var readCmd = conn.CreateCommand();
            var quotedCol = Quote(column);
            readCmd.CommandText = $"SELECT {quotedCol} FROM {Quote(schema)}.{Quote(table)} ORDER BY {quotedCol}";
            await using var reader = await readCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (!reader.IsDBNull(0))
                {
                    ids.Add(reader.GetString(0));
                }
            }
        }

        return new EfCoreHistoryReadResult(
            discoveredNames,
            ids.OrderBy(id => id, StringComparer.Ordinal).ToList());
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, System.Reflection.MethodInfo?> ClearPoolCache = new();

    public static void TryClearPool(DbConnection conn)
    {
        try
        {
            var method = ClearPoolCache.GetOrAdd(conn.GetType(), static type =>
                type.GetMethod("ClearPool", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static, [type]));
            method?.Invoke(null, [conn]);
        }
        catch
        {
            // Best-effort pool eviction.
        }
    }
}
