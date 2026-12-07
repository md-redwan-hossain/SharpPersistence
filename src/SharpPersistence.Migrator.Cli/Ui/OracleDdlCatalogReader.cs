using System.Data.Common;
using System.Globalization;
using SharpPersistence.Migrator.Dialects;

namespace SharpPersistence.Migrator.Cli.Ui;

internal static class OracleDdlCatalogReader
{
    private static string AddOracleMatchPredicate(DbCommand cmd, string columnExpr, string paramPrefix, string value)
    {
        UiDdlCatalogChecker.AddParam(cmd, paramPrefix, value);
        return $"{columnExpr} = :{paramPrefix}";
    }

    public static async Task<bool> CheckExistsAsync(DbConnection conn, UiDdlCheckRequestDto req, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        UiDdlCatalogChecker.ApplyCatalogCommandTimeout(cmd);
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

        async Task QuerySingleKeyChunksAsync(
            IEnumerable<string> values,
            Func<string, string> sqlFactory,
            Action<DbDataReader> onRow)
        {
            foreach (var chunk in values.Distinct(StringComparer.Ordinal).Chunk(OracleInChunkSize))
            {
                await using var cmd = conn.CreateCommand();
                UiDdlCatalogChecker.ApplyCatalogCommandTimeout(cmd);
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
            foreach (var chunk in pairs.Distinct().Chunk(Tuple2ChunkSize))
            {
                await using var cmd = conn.CreateCommand();
                UiDdlCatalogChecker.ApplyCatalogCommandTimeout(cmd);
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
            foreach (var chunk in triples.Distinct().Chunk(Tuple3ChunkSize))
            {
                await using var cmd = conn.CreateCommand();
                UiDdlCatalogChecker.ApplyCatalogCommandTimeout(cmd);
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

        var results = new List<UiDdlCheckResultDto>(statements.Count);
        foreach (var s in statements)
        {
            var hasSchema = !string.IsNullOrWhiteSpace(s.Schema);
            var exists = s.ObjectType switch
            {
                "Schema" => existingSchemas.Contains(s.ObjectName),
                "Table" => hasSchema ? existingAllTables.Contains((s.Schema!, s.ObjectName)) : existingUserTables.Contains(s.ObjectName),
                "Column" => hasSchema ? existingAllColumns.Contains((s.Schema!, s.TableName ?? string.Empty, s.ObjectName)) : existingUserColumns.Contains((s.TableName ?? string.Empty, s.ObjectName)),
                "Index" => hasSchema ? existingAllIndexes.Contains((s.Schema!, s.ObjectName)) : existingUserIndexes.Contains(s.ObjectName),
                "Constraint" => hasSchema ? existingAllConstraints.Contains((s.Schema!, s.TableName ?? string.Empty, s.ObjectName)) : existingUserConstraints.Contains((s.TableName ?? string.Empty, s.ObjectName)),
                "Sequence" => hasSchema ? existingAllSequences.Contains((s.Schema!, s.ObjectName)) : existingUserSequences.Contains(s.ObjectName),
                "Type" => hasSchema ? existingAllTypes.Contains((s.Schema!, s.ObjectName)) : existingUserTypes.Contains(s.ObjectName),
                _ => false
            };

            results.Add(UiDdlCatalogChecker.BuildCheckResult(s, exists));
        }

        return results;
    }

}
