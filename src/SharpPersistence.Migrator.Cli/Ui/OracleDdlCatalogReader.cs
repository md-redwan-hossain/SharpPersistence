using System.Data.Common;
using System.Globalization;
using SharpPersistence.Migrator.Dialects;

namespace SharpPersistence.Migrator.Cli.Ui;

internal static class OracleDdlCatalogReader
{
    public static async Task<bool> CheckExistsAsync(DbConnection conn, UiDdlCheckRequestDto req, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        OracleCommandHelper.EnableBindByName(cmd);
        var hasSchema = !string.IsNullOrWhiteSpace(req.Schema);

        switch (req.ObjectType)
        {
            case "Schema":
                cmd.CommandText = "SELECT COUNT(*) FROM ALL_USERS WHERE USERNAME = :n";
                UiDdlCatalogChecker.AddParam(cmd, "n", req.ObjectName);
                break;
            case "Table":
                cmd.CommandText = hasSchema
                    ? "SELECT COUNT(*) FROM ALL_TABLES WHERE OWNER = :s AND TABLE_NAME = :n"
                    : "SELECT COUNT(*) FROM USER_TABLES WHERE TABLE_NAME = :n";
                if (hasSchema) UiDdlCatalogChecker.AddParam(cmd, "s", req.Schema!);
                UiDdlCatalogChecker.AddParam(cmd, "n", req.ObjectName);
                break;
            case "Column":
                cmd.CommandText = hasSchema
                    ? "SELECT COUNT(*) FROM ALL_TAB_COLUMNS WHERE OWNER = :s AND TABLE_NAME = :t AND COLUMN_NAME = :n"
                    : "SELECT COUNT(*) FROM USER_TAB_COLUMNS WHERE TABLE_NAME = :t AND COLUMN_NAME = :n";
                if (hasSchema) UiDdlCatalogChecker.AddParam(cmd, "s", req.Schema!);
                UiDdlCatalogChecker.AddParam(cmd, "t", req.TableName ?? string.Empty);
                UiDdlCatalogChecker.AddParam(cmd, "n", req.ObjectName);
                break;
            case "Index":
                cmd.CommandText = hasSchema
                    ? "SELECT COUNT(*) FROM ALL_INDEXES WHERE OWNER = :s AND INDEX_NAME = :n"
                    : "SELECT COUNT(*) FROM USER_INDEXES WHERE INDEX_NAME = :n";
                if (hasSchema) UiDdlCatalogChecker.AddParam(cmd, "s", req.Schema!);
                UiDdlCatalogChecker.AddParam(cmd, "n", req.ObjectName);
                break;
            case "Constraint":
                cmd.CommandText = hasSchema
                    ? "SELECT COUNT(*) FROM ALL_CONSTRAINTS WHERE OWNER = :s AND TABLE_NAME = :t AND CONSTRAINT_NAME = :n"
                    : "SELECT COUNT(*) FROM USER_CONSTRAINTS WHERE TABLE_NAME = :t AND CONSTRAINT_NAME = :n";
                if (hasSchema) UiDdlCatalogChecker.AddParam(cmd, "s", req.Schema!);
                UiDdlCatalogChecker.AddParam(cmd, "t", req.TableName ?? string.Empty);
                UiDdlCatalogChecker.AddParam(cmd, "n", req.ObjectName);
                break;
            case "Sequence":
                cmd.CommandText = hasSchema
                    ? "SELECT COUNT(*) FROM ALL_SEQUENCES WHERE SEQUENCE_OWNER = :s AND SEQUENCE_NAME = :n"
                    : "SELECT COUNT(*) FROM USER_SEQUENCES WHERE SEQUENCE_NAME = :n";
                if (hasSchema) UiDdlCatalogChecker.AddParam(cmd, "s", req.Schema!);
                UiDdlCatalogChecker.AddParam(cmd, "n", req.ObjectName);
                break;
            case "Type":
                cmd.CommandText = hasSchema
                    ? "SELECT COUNT(*) FROM ALL_TYPES WHERE OWNER = :s AND TYPE_NAME = :n"
                    : "SELECT COUNT(*) FROM USER_TYPES WHERE TYPE_NAME = :n";
                if (hasSchema) UiDdlCatalogChecker.AddParam(cmd, "s", req.Schema!);
                UiDdlCatalogChecker.AddParam(cmd, "n", req.ObjectName);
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
                OracleCommandHelper.EnableBindByName(cmd);
                var inClause = AddInParams(cmd, "k", chunk);
                cmd.CommandText = sqlFactory(inClause);
                await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false)) onRow(r);
            }
        }

        async Task QueryOwnerAndKeyChunksAsync(
            IEnumerable<UiDdlStatementDto> group,
            Func<string, string, string> sqlFactory,
            Action<DbDataReader> onRow)
        {
            var owners = group.Select(s => s.Schema!).Distinct(StringComparer.Ordinal).ToList();
            var names = group.Select(s => s.ObjectName).Distinct(StringComparer.Ordinal).ToList();
            foreach (var ownerChunk in owners.Chunk(OracleInChunkSize))
            {
                foreach (var nameChunk in names.Chunk(OracleInChunkSize))
                {
                    await using var cmd = conn.CreateCommand();
                    OracleCommandHelper.EnableBindByName(cmd);
                    var oIn = AddInParams(cmd, "o", ownerChunk);
                    var nIn = AddInParams(cmd, "n", nameChunk);
                    cmd.CommandText = sqlFactory(oIn, nIn);
                    await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    while (await r.ReadAsync(ct).ConfigureAwait(false)) onRow(r);
                }
            }
        }

        var schemaNames = statements.Where(s => s.ObjectType == "Schema").Select(s => s.ObjectName);
        await QuerySingleKeyChunksAsync(
            schemaNames,
            inClause => $"SELECT USERNAME FROM ALL_USERS WHERE USERNAME IN ({inClause})",
            r => existingSchemas.Add(r.GetString(0))).ConfigureAwait(false);

        var tablesWithSchema = statements.Where(s => s.ObjectType == "Table" && !string.IsNullOrWhiteSpace(s.Schema)).ToList();
        await QueryOwnerAndKeyChunksAsync(
            tablesWithSchema,
            (o, n) => $"SELECT OWNER, TABLE_NAME FROM ALL_TABLES WHERE OWNER IN ({o}) AND TABLE_NAME IN ({n})",
            r => existingAllTables.Add((r.GetString(0), r.GetString(1)))).ConfigureAwait(false);

        await QuerySingleKeyChunksAsync(
            statements.Where(s => s.ObjectType == "Table" && string.IsNullOrWhiteSpace(s.Schema)).Select(s => s.ObjectName),
            inClause => $"SELECT TABLE_NAME FROM USER_TABLES WHERE TABLE_NAME IN ({inClause})",
            r => existingUserTables.Add(r.GetString(0))).ConfigureAwait(false);

        var colsWithSchema = statements.Where(s => s.ObjectType == "Column" && !string.IsNullOrWhiteSpace(s.Schema)).ToList();
        if (colsWithSchema.Count > 0)
        {
            foreach (var ownerChunk in colsWithSchema.Select(s => s.Schema!).Distinct(StringComparer.Ordinal).Chunk(OracleInChunkSize))
            {
                foreach (var tableChunk in colsWithSchema.Select(s => s.TableName ?? string.Empty).Distinct(StringComparer.Ordinal).Chunk(OracleInChunkSize))
                {
                    foreach (var colChunk in colsWithSchema.Select(s => s.ObjectName).Distinct(StringComparer.Ordinal).Chunk(OracleInChunkSize))
                    {
                        await using var cmd = conn.CreateCommand();
                        OracleCommandHelper.EnableBindByName(cmd);
                        var oIn = AddInParams(cmd, "o", ownerChunk);
                        var tIn = AddInParams(cmd, "t", tableChunk);
                        var cIn = AddInParams(cmd, "c", colChunk);
                        cmd.CommandText = $"SELECT OWNER, TABLE_NAME, COLUMN_NAME FROM ALL_TAB_COLUMNS WHERE OWNER IN ({oIn}) AND TABLE_NAME IN ({tIn}) AND COLUMN_NAME IN ({cIn})";
                        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                        while (await r.ReadAsync(ct).ConfigureAwait(false)) existingAllColumns.Add((r.GetString(0), r.GetString(1), r.GetString(2)));
                    }
                }
            }
        }

        var colsNoSchema = statements.Where(s => s.ObjectType == "Column" && string.IsNullOrWhiteSpace(s.Schema)).ToList();
        if (colsNoSchema.Count > 0)
        {
            foreach (var tableChunk in colsNoSchema.Select(s => s.TableName ?? string.Empty).Distinct(StringComparer.Ordinal).Chunk(OracleInChunkSize))
            {
                foreach (var colChunk in colsNoSchema.Select(s => s.ObjectName).Distinct(StringComparer.Ordinal).Chunk(OracleInChunkSize))
                {
                    await using var cmd = conn.CreateCommand();
                    OracleCommandHelper.EnableBindByName(cmd);
                    var tIn = AddInParams(cmd, "t", tableChunk);
                    var cIn = AddInParams(cmd, "c", colChunk);
                    cmd.CommandText = $"SELECT TABLE_NAME, COLUMN_NAME FROM USER_TAB_COLUMNS WHERE TABLE_NAME IN ({tIn}) AND COLUMN_NAME IN ({cIn})";
                    await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    while (await r.ReadAsync(ct).ConfigureAwait(false)) existingUserColumns.Add((r.GetString(0), r.GetString(1)));
                }
            }
        }

        await QueryOwnerAndKeyChunksAsync(
            statements.Where(s => s.ObjectType == "Index" && !string.IsNullOrWhiteSpace(s.Schema)),
            (o, n) => $"SELECT OWNER, INDEX_NAME FROM ALL_INDEXES WHERE OWNER IN ({o}) AND INDEX_NAME IN ({n})",
            r => existingAllIndexes.Add((r.GetString(0), r.GetString(1)))).ConfigureAwait(false);

        await QuerySingleKeyChunksAsync(
            statements.Where(s => s.ObjectType == "Index" && string.IsNullOrWhiteSpace(s.Schema)).Select(s => s.ObjectName),
            inClause => $"SELECT INDEX_NAME FROM USER_INDEXES WHERE INDEX_NAME IN ({inClause})",
            r => existingUserIndexes.Add(r.GetString(0))).ConfigureAwait(false);

        var consWithSchema = statements.Where(s => s.ObjectType == "Constraint" && !string.IsNullOrWhiteSpace(s.Schema)).ToList();
        if (consWithSchema.Count > 0)
        {
            foreach (var ownerChunk in consWithSchema.Select(s => s.Schema!).Distinct(StringComparer.Ordinal).Chunk(OracleInChunkSize))
            {
                foreach (var tableChunk in consWithSchema.Select(s => s.TableName ?? string.Empty).Distinct(StringComparer.Ordinal).Chunk(OracleInChunkSize))
                {
                    foreach (var nameChunk in consWithSchema.Select(s => s.ObjectName).Distinct(StringComparer.Ordinal).Chunk(OracleInChunkSize))
                    {
                        await using var cmd = conn.CreateCommand();
                        OracleCommandHelper.EnableBindByName(cmd);
                        var oIn = AddInParams(cmd, "o", ownerChunk);
                        var tIn = AddInParams(cmd, "t", tableChunk);
                        var nIn = AddInParams(cmd, "n", nameChunk);
                        cmd.CommandText = $"SELECT OWNER, TABLE_NAME, CONSTRAINT_NAME FROM ALL_CONSTRAINTS WHERE OWNER IN ({oIn}) AND TABLE_NAME IN ({tIn}) AND CONSTRAINT_NAME IN ({nIn})";
                        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                        while (await r.ReadAsync(ct).ConfigureAwait(false)) existingAllConstraints.Add((r.GetString(0), r.GetString(1), r.GetString(2)));
                    }
                }
            }
        }

        var consNoSchema = statements.Where(s => s.ObjectType == "Constraint" && string.IsNullOrWhiteSpace(s.Schema)).ToList();
        if (consNoSchema.Count > 0)
        {
            foreach (var tableChunk in consNoSchema.Select(s => s.TableName ?? string.Empty).Distinct(StringComparer.Ordinal).Chunk(OracleInChunkSize))
            {
                foreach (var nameChunk in consNoSchema.Select(s => s.ObjectName).Distinct(StringComparer.Ordinal).Chunk(OracleInChunkSize))
                {
                    await using var cmd = conn.CreateCommand();
                    OracleCommandHelper.EnableBindByName(cmd);
                    var tIn = AddInParams(cmd, "t", tableChunk);
                    var nIn = AddInParams(cmd, "n", nameChunk);
                    cmd.CommandText = $"SELECT TABLE_NAME, CONSTRAINT_NAME FROM USER_CONSTRAINTS WHERE TABLE_NAME IN ({tIn}) AND CONSTRAINT_NAME IN ({nIn})";
                    await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    while (await r.ReadAsync(ct).ConfigureAwait(false)) existingUserConstraints.Add((r.GetString(0), r.GetString(1)));
                }
            }
        }

        await QueryOwnerAndKeyChunksAsync(
            statements.Where(s => s.ObjectType == "Sequence" && !string.IsNullOrWhiteSpace(s.Schema)),
            (o, n) => $"SELECT SEQUENCE_OWNER, SEQUENCE_NAME FROM ALL_SEQUENCES WHERE SEQUENCE_OWNER IN ({o}) AND SEQUENCE_NAME IN ({n})",
            r => existingAllSequences.Add((r.GetString(0), r.GetString(1)))).ConfigureAwait(false);

        await QuerySingleKeyChunksAsync(
            statements.Where(s => s.ObjectType == "Sequence" && string.IsNullOrWhiteSpace(s.Schema)).Select(s => s.ObjectName),
            inClause => $"SELECT SEQUENCE_NAME FROM USER_SEQUENCES WHERE SEQUENCE_NAME IN ({inClause})",
            r => existingUserSequences.Add(r.GetString(0))).ConfigureAwait(false);

        await QueryOwnerAndKeyChunksAsync(
            statements.Where(s => s.ObjectType == "Type" && !string.IsNullOrWhiteSpace(s.Schema)),
            (o, n) => $"SELECT OWNER, TYPE_NAME FROM ALL_TYPES WHERE OWNER IN ({o}) AND TYPE_NAME IN ({n})",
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
