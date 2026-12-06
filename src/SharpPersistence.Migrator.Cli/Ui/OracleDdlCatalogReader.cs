using System.Data.Common;
using System.Globalization;
using SharpPersistence.Migrator.Dialects;

namespace SharpPersistence.Migrator.Cli.Ui;

internal static class OracleDdlCatalogReader
{
    private const int CatalogCommandTimeoutSeconds = 120;

    private static void ApplyCatalogCommandTimeout(DbCommand cmd)
    {
        if (cmd.CommandTimeout > 0 && cmd.CommandTimeout < CatalogCommandTimeoutSeconds)
        {
            cmd.CommandTimeout = CatalogCommandTimeoutSeconds;
        }
    }

    private static string AddOracleMatchPredicate(DbCommand cmd, string columnExpr, string paramPrefix, string value)
    {
        var upper = value.ToUpperInvariant();
        if (string.Equals(value, upper, StringComparison.Ordinal))
        {
            UiDdlCatalogChecker.AddParam(cmd, paramPrefix, value);
            return $"{columnExpr} = :{paramPrefix}";
        }

        UiDdlCatalogChecker.AddParam(cmd, $"{paramPrefix}0", value);
        UiDdlCatalogChecker.AddParam(cmd, $"{paramPrefix}1", upper);
        return $"{columnExpr} IN (:{paramPrefix}0, :{paramPrefix}1)";
    }

    public static async Task<bool> CheckExistsAsync(DbConnection conn, UiDdlCheckRequestDto req, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        ApplyCatalogCommandTimeout(cmd);
        OracleCommandHelper.EnableBindByName(cmd);
        var hasSchema = !string.IsNullOrWhiteSpace(req.Schema);

        switch (req.ObjectType)
        {
            case "Schema":
                cmd.CommandText = $"SELECT COUNT(*) FROM ALL_USERS WHERE {AddOracleMatchPredicate(cmd, "USERNAME", "n", req.ObjectName)}";
                break;
            case "Table":
                cmd.CommandText = hasSchema
                    ? $"SELECT COUNT(*) FROM ALL_TABLES WHERE {AddOracleMatchPredicate(cmd, "OWNER", "s", req.Schema!)} AND {AddOracleMatchPredicate(cmd, "TABLE_NAME", "n", req.ObjectName)}"
                    : $"SELECT COUNT(*) FROM USER_TABLES WHERE {AddOracleMatchPredicate(cmd, "TABLE_NAME", "n", req.ObjectName)}";
                break;
            case "Column":
                cmd.CommandText = hasSchema
                    ? $"SELECT COUNT(*) FROM ALL_TAB_COLUMNS WHERE {AddOracleMatchPredicate(cmd, "OWNER", "s", req.Schema!)} AND {AddOracleMatchPredicate(cmd, "TABLE_NAME", "t", req.TableName ?? string.Empty)} AND {AddOracleMatchPredicate(cmd, "COLUMN_NAME", "n", req.ObjectName)}"
                    : $"SELECT COUNT(*) FROM USER_TAB_COLUMNS WHERE {AddOracleMatchPredicate(cmd, "TABLE_NAME", "t", req.TableName ?? string.Empty)} AND {AddOracleMatchPredicate(cmd, "COLUMN_NAME", "n", req.ObjectName)}";
                break;
            case "Index":
                cmd.CommandText = hasSchema
                    ? $"SELECT COUNT(*) FROM ALL_INDEXES WHERE {AddOracleMatchPredicate(cmd, "OWNER", "s", req.Schema!)} AND {AddOracleMatchPredicate(cmd, "INDEX_NAME", "n", req.ObjectName)}"
                    : $"SELECT COUNT(*) FROM USER_INDEXES WHERE {AddOracleMatchPredicate(cmd, "INDEX_NAME", "n", req.ObjectName)}";
                break;
            case "Constraint":
                cmd.CommandText = hasSchema
                    ? $"SELECT COUNT(*) FROM ALL_CONSTRAINTS WHERE {AddOracleMatchPredicate(cmd, "OWNER", "s", req.Schema!)} AND {AddOracleMatchPredicate(cmd, "TABLE_NAME", "t", req.TableName ?? string.Empty)} AND {AddOracleMatchPredicate(cmd, "CONSTRAINT_NAME", "n", req.ObjectName)}"
                    : $"SELECT COUNT(*) FROM USER_CONSTRAINTS WHERE {AddOracleMatchPredicate(cmd, "TABLE_NAME", "t", req.TableName ?? string.Empty)} AND {AddOracleMatchPredicate(cmd, "CONSTRAINT_NAME", "n", req.ObjectName)}";
                break;
            case "Sequence":
                cmd.CommandText = hasSchema
                    ? $"SELECT COUNT(*) FROM ALL_SEQUENCES WHERE {AddOracleMatchPredicate(cmd, "SEQUENCE_OWNER", "s", req.Schema!)} AND {AddOracleMatchPredicate(cmd, "SEQUENCE_NAME", "n", req.ObjectName)}"
                    : $"SELECT COUNT(*) FROM USER_SEQUENCES WHERE {AddOracleMatchPredicate(cmd, "SEQUENCE_NAME", "n", req.ObjectName)}";
                break;
            case "Type":
                cmd.CommandText = hasSchema
                    ? $"SELECT COUNT(*) FROM ALL_TYPES WHERE {AddOracleMatchPredicate(cmd, "OWNER", "s", req.Schema!)} AND {AddOracleMatchPredicate(cmd, "TYPE_NAME", "n", req.ObjectName)}"
                    : $"SELECT COUNT(*) FROM USER_TYPES WHERE {AddOracleMatchPredicate(cmd, "TYPE_NAME", "n", req.ObjectName)}";
                break;
            default:
                return false;
        }

        var count = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        return count > 0;
    }


    public static async Task<List<UiDdlCheckResultDto>> EvaluateBatchAsync(
        DbConnection conn,
        IReadOnlyList<UiDdlStatementDto> statements,
        CancellationToken ct)
    {
        const int OracleInChunkSize = 900;

        static string AddInParams(DbCommand cmd, string prefix, IReadOnlyList<string> values)
        {
            var names = new List<string>(values.Count);
            for (var i = 0; i < values.Count; i++)
            {
                var pName = $"{prefix}{i}";
                UiDdlCatalogChecker.AddParam(cmd, pName, values[i]);
                names.Add($":{pName}");
            }

            return string.Join(", ", names);
        }

        var existingSchemas = new HashSet<string>(StringComparer.Ordinal);
        var existingAllTables = new HashSet<(string Owner, string Name)>();
        var existingUserTables = new HashSet<string>(StringComparer.Ordinal);
        var existingAllColumns = new HashSet<(string Owner, string Table, string Col)>();
        var existingUserColumns = new HashSet<(string Table, string Col)>();
        var existingAllIndexes = new HashSet<(string Owner, string Name)>();
        var existingUserIndexes = new HashSet<string>(StringComparer.Ordinal);
        var existingAllConstraints = new HashSet<(string Owner, string Table, string Name)>();
        var existingUserConstraints = new HashSet<(string Table, string Name)>();
        var existingAllSequences = new HashSet<(string Owner, string Name)>();
        var existingUserSequences = new HashSet<string>(StringComparer.Ordinal);
        var existingAllTypes = new HashSet<(string Owner, string Name)>();
        var existingUserTypes = new HashSet<string>(StringComparer.Ordinal);

        static IEnumerable<string> Expand1(IEnumerable<string> values)
        {
            foreach (var v in values)
            {
                yield return v;
                var u = v.ToUpperInvariant();
                if (!string.Equals(v, u, StringComparison.Ordinal)) yield return u;
            }
        }

        static IEnumerable<(string K1, string K2)> Expand2(IEnumerable<(string K1, string K2)> pairs)
        {
            foreach (var (k1, k2) in pairs)
            {
                var u1 = k1.ToUpperInvariant();
                var u2 = k2.ToUpperInvariant();
                yield return (k1, k2);
                if (!string.Equals(k1, u1, StringComparison.Ordinal)) yield return (u1, k2);
                if (!string.Equals(k2, u2, StringComparison.Ordinal)) yield return (k1, u2);
                if (!string.Equals(k1, u1, StringComparison.Ordinal) && !string.Equals(k2, u2, StringComparison.Ordinal))
                    yield return (u1, u2);
            }
        }

        static IEnumerable<(string K1, string K2, string K3)> Expand3(IEnumerable<(string K1, string K2, string K3)> triples)
        {
            foreach (var (k1, k2, k3) in triples)
            {
                var u1 = k1.ToUpperInvariant();
                var u2 = k2.ToUpperInvariant();
                var u3 = k3.ToUpperInvariant();
                var d1 = !string.Equals(k1, u1, StringComparison.Ordinal);
                var d2 = !string.Equals(k2, u2, StringComparison.Ordinal);
                var d3 = !string.Equals(k3, u3, StringComparison.Ordinal);
                yield return (k1, k2, k3);
                if (d1) yield return (u1, k2, k3);
                if (d2) yield return (k1, u2, k3);
                if (d3) yield return (k1, k2, u3);
                if (d1 && d2) yield return (u1, u2, k3);
                if (d1 && d3) yield return (u1, k2, u3);
                if (d2 && d3) yield return (k1, u2, u3);
                if (d1 && d2 && d3) yield return (u1, u2, u3);
            }
        }

        async Task QuerySingleKeyChunksAsync(
            IEnumerable<string> values,
            Func<string, string> sqlFactory,
            Action<DbDataReader> onRow)
        {
            foreach (var chunk in Expand1(values).Distinct(StringComparer.Ordinal).Chunk(OracleInChunkSize))
            {
                await using var cmd = conn.CreateCommand();
                ApplyCatalogCommandTimeout(cmd);
                OracleCommandHelper.EnableBindByName(cmd);
                var inClause = AddInParams(cmd, "k", chunk);
                cmd.CommandText = sqlFactory(inClause);
                await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false)) onRow(r);
            }
        }

        async Task QueryTuple2ChunksAsync(
            IEnumerable<(string K1, string K2)> pairs,
            Func<string, string> sqlFactory,
            Action<DbDataReader> onRow)
        {
            const int Tuple2ChunkSize = OracleInChunkSize / 2;
            foreach (var chunk in Expand2(pairs).Distinct().Chunk(Tuple2ChunkSize))
            {
                await using var cmd = conn.CreateCommand();
                ApplyCatalogCommandTimeout(cmd);
                OracleCommandHelper.EnableBindByName(cmd);
                var tuples = new List<string>(chunk.Length);
                for (var i = 0; i < chunk.Length; i++)
                {
                    UiDdlCatalogChecker.AddParam(cmd, $"k1_{i}", chunk[i].K1);
                    UiDdlCatalogChecker.AddParam(cmd, $"k2_{i}", chunk[i].K2);
                    tuples.Add($"(:k1_{i}, :k2_{i})");
                }

                cmd.CommandText = sqlFactory(string.Join(", ", tuples));
                await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false)) onRow(r);
            }
        }

        async Task QueryTuple3ChunksAsync(
            IEnumerable<(string K1, string K2, string K3)> triples,
            Func<string, string> sqlFactory,
            Action<DbDataReader> onRow)
        {
            const int Tuple3ChunkSize = OracleInChunkSize / 3;
            foreach (var chunk in Expand3(triples).Distinct().Chunk(Tuple3ChunkSize))
            {
                await using var cmd = conn.CreateCommand();
                ApplyCatalogCommandTimeout(cmd);
                OracleCommandHelper.EnableBindByName(cmd);
                var tuples = new List<string>(chunk.Length);
                for (var i = 0; i < chunk.Length; i++)
                {
                    UiDdlCatalogChecker.AddParam(cmd, $"k1_{i}", chunk[i].K1);
                    UiDdlCatalogChecker.AddParam(cmd, $"k2_{i}", chunk[i].K2);
                    UiDdlCatalogChecker.AddParam(cmd, $"k3_{i}", chunk[i].K3);
                    tuples.Add($"(:k1_{i}, :k2_{i}, :k3_{i})");
                }

                cmd.CommandText = sqlFactory(string.Join(", ", tuples));
                await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false)) onRow(r);
            }
        }

        var schemaNames = statements.Where(s => s.ObjectType == "Schema").Select(s => s.ObjectName);
        await QuerySingleKeyChunksAsync(
            schemaNames,
            inClause => $"SELECT USERNAME FROM ALL_USERS WHERE USERNAME IN ({inClause})",
            r => existingSchemas.Add(r.GetString(0))).ConfigureAwait(false);

        await QueryTuple2ChunksAsync(
            statements
                .Where(s => s.ObjectType == "Table" && !string.IsNullOrWhiteSpace(s.Schema))
                .Select(s => (s.Schema!, s.ObjectName)),
            inClause => $"SELECT OWNER, TABLE_NAME FROM ALL_TABLES WHERE (OWNER, TABLE_NAME) IN ({inClause})",
            r => existingAllTables.Add((r.GetString(0), r.GetString(1)))).ConfigureAwait(false);

        await QuerySingleKeyChunksAsync(
            statements.Where(s => s.ObjectType == "Table" && string.IsNullOrWhiteSpace(s.Schema)).Select(s => s.ObjectName),
            inClause => $"SELECT TABLE_NAME FROM USER_TABLES WHERE TABLE_NAME IN ({inClause})",
            r => existingUserTables.Add(r.GetString(0))).ConfigureAwait(false);

        await QueryTuple3ChunksAsync(
            statements
                .Where(s => s.ObjectType == "Column" && !string.IsNullOrWhiteSpace(s.Schema))
                .Select(s => (s.Schema!, s.TableName ?? string.Empty, s.ObjectName)),
            inClause => $"SELECT OWNER, TABLE_NAME, COLUMN_NAME FROM ALL_TAB_COLUMNS WHERE (OWNER, TABLE_NAME, COLUMN_NAME) IN ({inClause})",
            r => existingAllColumns.Add((r.GetString(0), r.GetString(1), r.GetString(2)))).ConfigureAwait(false);

        await QueryTuple2ChunksAsync(
            statements
                .Where(s => s.ObjectType == "Column" && string.IsNullOrWhiteSpace(s.Schema))
                .Select(s => (s.TableName ?? string.Empty, s.ObjectName)),
            inClause => $"SELECT TABLE_NAME, COLUMN_NAME FROM USER_TAB_COLUMNS WHERE (TABLE_NAME, COLUMN_NAME) IN ({inClause})",
            r => existingUserColumns.Add((r.GetString(0), r.GetString(1)))).ConfigureAwait(false);

        await QueryTuple2ChunksAsync(
            statements
                .Where(s => s.ObjectType == "Index" && !string.IsNullOrWhiteSpace(s.Schema))
                .Select(s => (s.Schema!, s.ObjectName)),
            inClause => $"SELECT OWNER, INDEX_NAME FROM ALL_INDEXES WHERE (OWNER, INDEX_NAME) IN ({inClause})",
            r => existingAllIndexes.Add((r.GetString(0), r.GetString(1)))).ConfigureAwait(false);

        await QuerySingleKeyChunksAsync(
            statements.Where(s => s.ObjectType == "Index" && string.IsNullOrWhiteSpace(s.Schema)).Select(s => s.ObjectName),
            inClause => $"SELECT INDEX_NAME FROM USER_INDEXES WHERE INDEX_NAME IN ({inClause})",
            r => existingUserIndexes.Add(r.GetString(0))).ConfigureAwait(false);

        await QueryTuple3ChunksAsync(
            statements
                .Where(s => s.ObjectType == "Constraint" && !string.IsNullOrWhiteSpace(s.Schema))
                .Select(s => (s.Schema!, s.TableName ?? string.Empty, s.ObjectName)),
            inClause => $"SELECT OWNER, TABLE_NAME, CONSTRAINT_NAME FROM ALL_CONSTRAINTS WHERE (OWNER, TABLE_NAME, CONSTRAINT_NAME) IN ({inClause})",
            r => existingAllConstraints.Add((r.GetString(0), r.GetString(1), r.GetString(2)))).ConfigureAwait(false);

        await QueryTuple2ChunksAsync(
            statements
                .Where(s => s.ObjectType == "Constraint" && string.IsNullOrWhiteSpace(s.Schema))
                .Select(s => (s.TableName ?? string.Empty, s.ObjectName)),
            inClause => $"SELECT TABLE_NAME, CONSTRAINT_NAME FROM USER_CONSTRAINTS WHERE (TABLE_NAME, CONSTRAINT_NAME) IN ({inClause})",
            r => existingUserConstraints.Add((r.GetString(0), r.GetString(1)))).ConfigureAwait(false);

        await QueryTuple2ChunksAsync(
            statements
                .Where(s => s.ObjectType == "Sequence" && !string.IsNullOrWhiteSpace(s.Schema))
                .Select(s => (s.Schema!, s.ObjectName)),
            inClause => $"SELECT SEQUENCE_OWNER, SEQUENCE_NAME FROM ALL_SEQUENCES WHERE (SEQUENCE_OWNER, SEQUENCE_NAME) IN ({inClause})",
            r => existingAllSequences.Add((r.GetString(0), r.GetString(1)))).ConfigureAwait(false);

        await QuerySingleKeyChunksAsync(
            statements.Where(s => s.ObjectType == "Sequence" && string.IsNullOrWhiteSpace(s.Schema)).Select(s => s.ObjectName),
            inClause => $"SELECT SEQUENCE_NAME FROM USER_SEQUENCES WHERE SEQUENCE_NAME IN ({inClause})",
            r => existingUserSequences.Add(r.GetString(0))).ConfigureAwait(false);

        await QueryTuple2ChunksAsync(
            statements
                .Where(s => s.ObjectType == "Type" && !string.IsNullOrWhiteSpace(s.Schema))
                .Select(s => (s.Schema!, s.ObjectName)),
            inClause => $"SELECT OWNER, TYPE_NAME FROM ALL_TYPES WHERE (OWNER, TYPE_NAME) IN ({inClause})",
            r => existingAllTypes.Add((r.GetString(0), r.GetString(1)))).ConfigureAwait(false);

        await QuerySingleKeyChunksAsync(
            statements.Where(s => s.ObjectType == "Type" && string.IsNullOrWhiteSpace(s.Schema)).Select(s => s.ObjectName),
            inClause => $"SELECT TYPE_NAME FROM USER_TYPES WHERE TYPE_NAME IN ({inClause})",
            r => existingUserTypes.Add(r.GetString(0))).ConfigureAwait(false);

        static bool Has1(HashSet<string> set, string a) =>
            set.Contains(a) || set.Contains(a.ToUpperInvariant());

        static bool Has2(HashSet<(string, string)> set, string a, string b)
        {
            var ua = a.ToUpperInvariant();
            var ub = b.ToUpperInvariant();
            return set.Contains((a, b)) || set.Contains((ua, b)) || set.Contains((a, ub)) || set.Contains((ua, ub));
        }

        static bool Has3(HashSet<(string, string, string)> set, string a, string b, string c)
        {
            var ua = a.ToUpperInvariant();
            var ub = b.ToUpperInvariant();
            var uc = c.ToUpperInvariant();
            return set.Contains((a, b, c)) ||
                   set.Contains((ua, b, c)) ||
                   set.Contains((a, ub, c)) ||
                   set.Contains((a, b, uc)) ||
                   set.Contains((ua, ub, c)) ||
                   set.Contains((ua, b, uc)) ||
                   set.Contains((a, ub, uc)) ||
                   set.Contains((ua, ub, uc));
        }

        var results = new List<UiDdlCheckResultDto>(statements.Count);
        foreach (var s in statements)
        {
            var hasSchema = !string.IsNullOrWhiteSpace(s.Schema);
            var exists = s.ObjectType switch
            {
                "Schema" => Has1(existingSchemas, s.ObjectName),
                "Table" => hasSchema ? Has2(existingAllTables, s.Schema!, s.ObjectName) : Has1(existingUserTables, s.ObjectName),
                "Column" => hasSchema ? Has3(existingAllColumns, s.Schema!, s.TableName ?? string.Empty, s.ObjectName) : Has2(existingUserColumns, s.TableName ?? string.Empty, s.ObjectName),
                "Index" => hasSchema ? Has2(existingAllIndexes, s.Schema!, s.ObjectName) : Has1(existingUserIndexes, s.ObjectName),
                "Constraint" => hasSchema ? Has3(existingAllConstraints, s.Schema!, s.TableName ?? string.Empty, s.ObjectName) : Has2(existingUserConstraints, s.TableName ?? string.Empty, s.ObjectName),
                "Sequence" => hasSchema ? Has2(existingAllSequences, s.Schema!, s.ObjectName) : Has1(existingUserSequences, s.ObjectName),
                "Type" => hasSchema ? Has2(existingAllTypes, s.Schema!, s.ObjectName) : Has1(existingUserTypes, s.ObjectName),
                _ => false
            };

            results.Add(UiDdlCatalogChecker.BuildCheckResult(s, exists));
        }

        return results;
    }

}
