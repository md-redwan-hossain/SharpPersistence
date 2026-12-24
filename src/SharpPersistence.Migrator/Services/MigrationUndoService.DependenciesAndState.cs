using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Services;

internal sealed partial class MigrationUndoService
{
    private async Task ValidateCrossScriptDependenciesAsync(
        IReadOnlyList<RunlistScriptEntry> effectiveOrder,
        HashSet<Guid> targetIds,
        List<(RunlistScriptEntry Entry, UndoSnapshotPatch Patch, string UndoSql, string UndoSqlPath, string PatchPath, List<string> Warnings)> loadedTargets,
        CancellationToken ct)
    {
        var defaultSchema = _dialect.NormalizeSchemaName(null);

        // Build table/object/column sets created by undone scripts and required by their undo SQL
        var undoneProvidedTables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var undoneProvidedObjects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var undoneProvidedColumns = new List<(string Table, string Column, string UndoneBy)>();
        var undoRequiredTables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var undoRequiredObjects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (entry, patch, undoSql, _, _, _) in loadedTargets)
        {
            var label = $"{entry.RegistryName}/{entry.ScriptName}";
            if (patch.RemoveTables is not null)
            {
                foreach (var t in patch.RemoveTables)
                {
                    undoneProvidedTables.TryAdd(t, label);
                }
            }

            if (patch.RemoveSequences is not null)
            {
                foreach (var s in patch.RemoveSequences)
                {
                    undoneProvidedObjects.TryAdd(s, label);
                }
            }

            if (patch.RemoveEnums is not null)
            {
                foreach (var e in patch.RemoveEnums)
                {
                    undoneProvidedObjects.TryAdd(e, label);
                }
            }

            if (patch.RemoveExtensions is not null)
            {
                foreach (var ext in patch.RemoveExtensions)
                {
                    undoneProvidedObjects.TryAdd(ext, label);
                }
            }

            if (File.Exists(entry.FullPath))
            {
                var upSql = await File.ReadAllTextAsync(entry.FullPath, ct).ConfigureAwait(false);
                var upProfile = SqlScriptDependencyAnalyzer.AnalyzeScript(upSql, out var sanitizedUpSql);

                // Detect tables/objects created in first-ever migration (snapshotExistedBefore == false)
                if (!patch.SnapshotExistedBefore)
                {
                    foreach (var t in upProfile.ProvidesTables)
                    {
                        undoneProvidedTables.TryAdd(t, label);
                    }

                    foreach (var obj in upProfile.ProvidesObjects)
                    {
                        undoneProvidedObjects.TryAdd(StripObjectPrefix(obj), label);
                    }
                }

                // Detect renamed tables provided under their new name
                foreach (Match m in AlterTableRenameRegex().Matches(sanitizedUpSql))
                {
                    var (schema, _) = SqlDdlPatterns.ParseQualified(m, 1, null);
                    var newTable = SqlDdlPatterns.FirstNonEmpty(m, 5, 6);
                    if (!string.IsNullOrWhiteSpace(newTable))
                    {
                        undoneProvidedTables.TryAdd(NormalizeMatchName(schema ?? string.Empty, newTable), label);
                    }
                }

                // Detect added columns on existing tables
                foreach (Match m in AlterTableAddColumnRegex().Matches(sanitizedUpSql))
                {
                    var (schema, tbl) = SqlDdlPatterns.ParseQualified(m, 1, null);
                    var col = SqlDdlPatterns.FirstNonEmpty(m, 5, 6);
                    if (!string.IsNullOrWhiteSpace(tbl) && !string.IsNullOrWhiteSpace(col))
                    {
                        undoneProvidedColumns.Add((NormalizeMatchName(schema ?? string.Empty, tbl), col, label));
                    }
                }
            }

            // Detect tables and custom types/enums referenced in sanitized undo SQL
            var undoProfile = SqlScriptDependencyAnalyzer.AnalyzeScript(undoSql, out var sanitizedUndoSql);
            foreach (var reqTable in undoProfile.RequiresTables)
            {
                undoRequiredTables.TryAdd(reqTable, label);
            }

            foreach (var reqObj in undoProfile.RequiresObjects)
            {
                undoRequiredObjects.TryAdd(StripObjectPrefix(reqObj), label);
            }

            foreach (Match m in AddColumnTypeRegex().Matches(sanitizedUndoSql))
            {
                var typeName = NormalizeMatchName(m.Groups[1].Value, m.Groups[2].Value);
                undoRequiredObjects.TryAdd(typeName, label);
            }

            foreach (Match m in AlterColumnTypeRegex().Matches(sanitizedUndoSql))
            {
                var typeName = NormalizeMatchName(m.Groups[1].Value, m.Groups[2].Value);
                undoRequiredObjects.TryAdd(typeName, label);
            }
        }

        // Inspect remaining scripts in the runlist that sit after any undone script using O(1) identifier lookup
        var seenAnyUndone = false;
        foreach (var script in effectiveOrder)
        {
            if (targetIds.Contains(script.Id))
            {
                seenAnyUndone = true;
                continue;
            }

            if (!seenAnyUndone || !File.Exists(script.FullPath))
            {
                continue;
            }

            var rawLaterSql = await File.ReadAllTextAsync(script.FullPath, ct).ConfigureAwait(false);
            var scriptLabel = $"{script.RegistryName}/{script.ScriptName}";
            var laterProfile = SqlScriptDependencyAnalyzer.AnalyzeScript(rawLaterSql, out var sanitizedSql);

            var needTables = undoneProvidedTables.Count > 0 || undoneProvidedColumns.Count > 0;
            var needObjects = undoneProvidedObjects.Count > 0;
            var (tableRefs, objectRefs) = (needTables || needObjects)
                ? ScanLaterScriptReferences(sanitizedSql, defaultSchema, needTables, needObjects)
                : (null, null);

            if (undoneProvidedTables.Count > 0)
            {
                foreach (var (table, undoneBy) in undoneProvidedTables)
                {
                    if (ContainsIdentifierReference(laterProfile.RequiresTables, table, defaultSchema) ||
                        ContainsIdentifierReference(tableRefs!, table, defaultSchema))
                    {
                        throw new InvalidOperationException(
                            $"Cannot undo '{undoneBy}': later script '{scriptLabel}' depends on table '{table}'. " +
                            $"Undo '{script.RegistryName}' first.");
                    }
                }
            }

            if (undoRequiredTables.Count > 0 && laterProfile.DropsTables.Count > 0)
            {
                foreach (var droppedTable in laterProfile.DropsTables)
                {
                    if (TryFindMatchingObject(undoRequiredTables, droppedTable, defaultSchema, out var undoneBy))
                    {
                        throw new InvalidOperationException(
                            $"Cannot undo '{undoneBy}': its undo script requires table '{droppedTable}', which was dropped by '{scriptLabel}'. " +
                            $"Undo '{script.RegistryName}' first.");
                    }
                }
            }

            if (undoneProvidedColumns.Count > 0)
            {
                string[]? laterStatements = null;
                foreach (var (table, col, undoneBy) in undoneProvidedColumns)
                {
                    var referencesTable =
                        ContainsIdentifierReference(laterProfile.RequiresTables, table, defaultSchema) ||
                        ContainsIdentifierReference(tableRefs!, table, defaultSchema);
                    if (!referencesTable)
                    {
                        continue;
                    }

                    laterStatements ??= sanitizedSql.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (LaterStatementsReferenceTableColumn(laterStatements, table, col, defaultSchema))
                    {
                        throw new InvalidOperationException(
                            $"Cannot undo '{undoneBy}': later script '{scriptLabel}' depends on column '{table}.{col}'. " +
                            $"Undo '{script.RegistryName}' first.");
                    }
                }
            }

            if (needObjects || undoRequiredObjects.Count > 0)
            {
                if (needObjects)
                {
                    foreach (var reqObj in laterProfile.RequiresObjects)
                    {
                        objectRefs!.Add(StripObjectPrefix(reqObj));
                    }

                    foreach (var (obj, undoneBy) in undoneProvidedObjects)
                    {
                        if (ContainsIdentifierReference(objectRefs!, obj, defaultSchema))
                        {
                            throw new InvalidOperationException(
                                $"Cannot undo '{undoneBy}': later script '{scriptLabel}' depends on object '{obj}'. " +
                                $"Undo '{script.RegistryName}' first.");
                        }
                    }
                }

                if (undoRequiredObjects.Count > 0)
                {
                    foreach (Match m in SqlDdlPatterns.TypeDdl().Matches(sanitizedSql))
                    {
                        if (!string.Equals(m.Groups[1].Value, "DROP", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var (schema, name) = SqlDdlPatterns.ParseQualified(m, 2, null);
                        var droppedType = NormalizeMatchName(schema ?? string.Empty, name);
                        if (TryFindMatchingObject(undoRequiredObjects, droppedType, defaultSchema, out var undoneBy))
                        {
                            throw new InvalidOperationException(
                                $"Cannot undo '{undoneBy}': its undo script requires type '{droppedType}', which was dropped by '{scriptLabel}'. " +
                                $"Undo '{script.RegistryName}' first.");
                        }
                    }
                }
            }
        }
    }

    private static string StripObjectPrefix(string obj) =>
        obj.StartsWith("seq:", StringComparison.Ordinal) ? obj[4..]
        : obj.StartsWith("type:", StringComparison.Ordinal) ? obj[5..]
        : obj;

    private static (HashSet<string>? TableRefs, HashSet<string>? ObjectRefs) ScanLaterScriptReferences(
        string sanitizedSql,
        string defaultSchema,
        bool needTables,
        bool needObjects)
    {
        var tableRefs = needTables ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;
        var objectRefs = needObjects ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;

        if (needTables)
        {
            foreach (Match m in DmlTableReferenceRegex().Matches(sanitizedSql))
            {
                var (schema, name) = SqlDdlPatterns.ParseQualified(m, 1, null);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    var normalized = NormalizeMatchName(schema ?? string.Empty, name);
                    tableRefs!.Add(normalized);
                    if (!string.IsNullOrWhiteSpace(defaultSchema) &&
                        string.Equals(schema, defaultSchema, StringComparison.OrdinalIgnoreCase))
                    {
                        tableRefs.Add(name.Trim().Trim('"'));
                    }
                }
            }
        }

        // Single pass over sanitizedSql for qualified (schema.obj / table.col) and DDL/sequence/type object references
        var i = 0;
        var len = sanitizedSql.Length;
        var prevWasTypeCast = false;
        var inDdlObjectContext = false;

        while (i < len)
        {
            if (char.IsWhiteSpace(sanitizedSql[i]))
            {
                i++;
                continue;
            }

            if (sanitizedSql[i] == ':' && i + 1 < len && sanitizedSql[i + 1] == ':')
            {
                prevWasTypeCast = true;
                i += 2;
                continue;
            }

            if (!TryReadIdentifierToken(sanitizedSql, ref i, out var first))
            {
                if (sanitizedSql[i] is ';' or ',' or '(' or ')')
                {
                    inDdlObjectContext = false;
                }

                prevWasTypeCast = false;
                i++;
                continue;
            }

            var j = i;
            while (j < len && char.IsWhiteSpace(sanitizedSql[j]))
            {
                j++;
            }

            if (j < len && sanitizedSql[j] == '.')
            {
                j++;
                while (j < len && char.IsWhiteSpace(sanitizedSql[j]))
                {
                    j++;
                }

                if (TryReadIdentifierToken(sanitizedSql, ref j, out var second))
                {
                    var qualified = $"{first}.{second}";
                    if (needTables)
                    {
                        tableRefs!.Add(first);
                        tableRefs.Add(qualified);
                    }

                    if (needObjects)
                    {
                        objectRefs!.Add(qualified);
                        if (!string.IsNullOrWhiteSpace(defaultSchema) &&
                            string.Equals(first, defaultSchema, StringComparison.OrdinalIgnoreCase))
                        {
                            objectRefs.Add(second);
                        }

                        if (string.Equals(second, "NEXTVAL", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(second, "CURRVAL", StringComparison.OrdinalIgnoreCase))
                        {
                            objectRefs.Add(first);
                        }
                    }

                    prevWasTypeCast = false;
                    inDdlObjectContext = false;
                    i = j;
                    continue;
                }
            }

            if (needObjects)
            {
                if (prevWasTypeCast)
                {
                    objectRefs!.Add(first);
                    prevWasTypeCast = false;
                    inDdlObjectContext = false;
                }
                else if (IsDdlObjectContextKeyword(first))
                {
                    inDdlObjectContext = true;
                }
                else if (inDdlObjectContext)
                {
                    if (!IsIfExistsModifier(first))
                    {
                        objectRefs!.Add(first);
                        inDdlObjectContext = false;
                    }
                }
            }
        }

        return (tableRefs, objectRefs);
    }

    private static bool IsDdlObjectContextKeyword(string token) =>
        string.Equals(token, "SEQUENCE", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(token, "TYPE", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(token, "DOMAIN", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(token, "EXTENSION", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(token, "RETURNS", StringComparison.OrdinalIgnoreCase);

    private static bool IsIfExistsModifier(string token) =>
        string.Equals(token, "IF", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(token, "NOT", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(token, "EXISTS", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex($"""\b(?:FROM|JOIN|INTO|UPDATE|TRUNCATE(?:\s+TABLE)?)\s+(?:ONLY\s+)?{SqlDdlPatterns.Qualified}""", RegexOptions.IgnoreCase)]
    private static partial Regex DmlTableReferenceRegex();

    private static bool TryReadIdentifierToken(string sql, ref int index, out string ident)
    {
        ident = string.Empty;
        var len = sql.Length;
        if (index >= len)
        {
            return false;
        }

        if (sql[index] == '"')
        {
            var start = index + 1;
            var cur = start;
            while (cur < len)
            {
                if (sql[cur] == '"')
                {
                    if (cur + 1 < len && sql[cur + 1] == '"')
                    {
                        cur += 2;
                        continue;
                    }

                    ident = sql[start..cur].Replace("\"\"", "\"", StringComparison.Ordinal);
                    index = cur + 1;
                    return ident.Length > 0;
                }

                cur++;
            }

            return false;
        }

        if (char.IsLetter(sql[index]) || sql[index] == '_')
        {
            var start = index;
            index++;
            while (index < len && (char.IsLetterOrDigit(sql[index]) || sql[index] is '_' or '$'))
            {
                index++;
            }

            ident = sql[start..index];
            return true;
        }

        return false;
    }

    private async Task<HashSet<Guid>> ReadAppliedIdsIfReachableAsync(bool allowOffline, CancellationToken ct)
    {
        if (allowOffline || _options.ConnectionFactory is null)
        {
            return [];
        }

        try
        {
            await using var conn = await new MigrationConnectionOpener(_options, _serviceProvider).OpenAsync(ct).ConfigureAwait(false);
            if (!await _historyStore.HistoryTableExistsAsync(conn, ct).ConfigureAwait(false))
            {
                return [];
            }

            var applied = await _historyStore.ReadAppliedAsync(conn, ct).ConfigureAwait(false);
            return applied.Select(a => a.ScriptId).ToHashSet();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new UndoDatabaseUnavailableException(ex.Message, ex);
        }
    }

    private static async Task<bool> IsSnapshotAlreadyRestoredAsync(
        UndoSnapshotPatch patch,
        UndoLockState lockState,
        string snapshotsDir,
        CancellationToken ct)
    {
        var targetName = !string.IsNullOrWhiteSpace(patch.RenamedFromSnapshot)
            ? patch.RenamedFromSnapshot
            : patch.SnapshotName;
        var targetPath = Path.Combine(snapshotsDir, $"{targetName}.json");
        var renamedOldStillExists = !string.IsNullOrWhiteSpace(patch.RenamedFromSnapshot) &&
                                    !string.Equals(patch.RenamedFromSnapshot, patch.SnapshotName, StringComparison.OrdinalIgnoreCase) &&
                                    File.Exists(Path.Combine(snapshotsDir, $"{patch.SnapshotName}.json"));

        if (renamedOldStillExists)
        {
            return false;
        }

        if (lockState.ExpectedRestoredSnapshotDeleted)
        {
            return !File.Exists(targetPath);
        }

        if (string.IsNullOrWhiteSpace(lockState.ExpectedRestoredSnapshotChecksum) || !File.Exists(targetPath))
        {
            return false;
        }

        var liveJson = await File.ReadAllTextAsync(targetPath, ct).ConfigureAwait(false);
        var liveChecksum = SnapshotJsonSerializer.ComputeSha256(liveJson);
        return string.Equals(liveChecksum, lockState.ExpectedRestoredSnapshotChecksum, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string?> VerifyLiveSnapshotChecksumAsync(
        UndoSnapshotPatch patch,
        string snapshotsDir,
        string scriptLabel,
        CancellationToken ct)
    {
        var snapshotPath = Path.Combine(snapshotsDir, $"{patch.SnapshotName}.json");
        if (string.IsNullOrWhiteSpace(patch.PostSnapshotChecksum))
        {
            return File.Exists(snapshotPath)
                ? await File.ReadAllTextAsync(snapshotPath, ct).ConfigureAwait(false)
                : null;
        }

        if (!File.Exists(snapshotPath))
        {
            throw new InvalidOperationException(
                $"Expected snapshot '{patch.SnapshotName}.json' is missing; cannot safely apply undo patch for '{scriptLabel}'.");
        }

        var liveJson = await File.ReadAllTextAsync(snapshotPath, ct).ConfigureAwait(false);
        var liveChecksum = SnapshotJsonSerializer.ComputeSha256(liveJson);
        if (!string.Equals(liveChecksum, patch.PostSnapshotChecksum, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Snapshot '{patch.SnapshotName}.json' has drifted from the state recorded by '{scriptLabel}' " +
                "(expected checksum mismatch). Restore the snapshot or resolve drift before undoing.");
        }

        return liveJson;
    }

    private static List<UndoQueuedStep>? BuildRemainingSteps(
        IReadOnlyList<UndoMigrationPlanItem> items,
        int startIndex)
    {
        if (startIndex >= items.Count)
        {
            return null;
        }

        var remaining = new List<UndoQueuedStep>(items.Count - startIndex);
        for (var j = startIndex; j < items.Count; j++)
        {
            var next = items[j];
            remaining.Add(new UndoQueuedStep
            {
                ScriptId = next.ScriptId.ToString("N"),
                Registry = next.RegistryName,
                SqlPath = next.SqlPath,
                UndoSqlPath = next.UndoSqlPath,
                PatchPath = next.PatchPath
            });
        }

        return remaining;
    }

    private static void CreateLockExclusive(string lockPath, UndoLockState state)
    {
        var dir = Path.GetDirectoryName(lockPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(state, SnapshotJsonSerializer.Options));
        using var stream = new FileStream(lockPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            stream.Write(jsonBytes, 0, jsonBytes.Length);
            stream.Flush(flushToDisk: true);
        }
        catch
        {
            stream.Dispose();
            DeleteFileIfExists(lockPath);
            throw;
        }
    }

    private static void UpdateLockState(string lockPath, UndoLockState state)
    {
        var json = JsonSerializer.Serialize(state, SnapshotJsonSerializer.Options);
        UndoSnapshotPatchBuilder.WriteAtomic(lockPath, json);
    }

    private static UndoLockState ReadLockState(string lockPath)
    {
        var json = File.ReadAllText(lockPath);
        return JsonSerializer.Deserialize<UndoLockState>(json, SnapshotJsonSerializer.Options)
            ?? throw new InvalidOperationException($"Unable to parse undo lock file '{lockPath}'.");
    }

    private static void DeleteFileIfExists(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static void CleanupEmptyDirectory(string? dir)
    {
        if (!string.IsNullOrWhiteSpace(dir) &&
            Directory.Exists(dir) &&
            !Directory.EnumerateFileSystemEntries(dir).Any())
        {
            Directory.Delete(dir);
        }
    }

    private static string NormalizeMatchName(string schema, string name)
    {
        var s = schema.Trim().Trim('"');
        var n = name.Trim().Trim('"');
        return string.IsNullOrWhiteSpace(s) ? n : $"{s}.{n}";
    }

    private static bool ContainsIdentifierReference(
        HashSet<string> referencedIds,
        string qualifiedOrBareName,
        string defaultSchema) =>
        referencedIds.Contains(qualifiedOrBareName) ||
        (!string.IsNullOrWhiteSpace(defaultSchema) &&
         qualifiedOrBareName.StartsWith($"{defaultSchema}.", StringComparison.OrdinalIgnoreCase) &&
         referencedIds.Contains(qualifiedOrBareName[(defaultSchema.Length + 1)..]));

    private static bool TryFindMatchingObject(
        Dictionary<string, string> objectsByName,
        string qualifiedOrBareName,
        string defaultSchema,
        out string undoneBy)
    {
        if (objectsByName.TryGetValue(qualifiedOrBareName, out undoneBy!))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(defaultSchema))
        {
            var prefix = $"{defaultSchema}.";
            if (qualifiedOrBareName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                if (objectsByName.TryGetValue(qualifiedOrBareName[prefix.Length..], out undoneBy!))
                {
                    return true;
                }
            }
            else if (!qualifiedOrBareName.Contains('.', StringComparison.Ordinal))
            {
                if (objectsByName.TryGetValue($"{defaultSchema}.{qualifiedOrBareName}", out undoneBy!))
                {
                    return true;
                }
            }
        }

        undoneBy = string.Empty;
        return false;
    }

    private static HashSet<string> CollectIdentifierTokens(string sanitizedSql)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var i = 0;
        var len = sanitizedSql.Length;
        while (i < len)
        {
            if (TryReadIdentifierToken(sanitizedSql, ref i, out var ident))
            {
                ids.Add(ident);
            }
            else
            {
                i++;
            }
        }

        return ids;
    }

    internal static bool LaterStatementsReferenceTableColumn(
        IReadOnlyList<string> statements,
        string table,
        string column,
        string defaultSchema)
    {
        var tableCandidates = BuildTableMatchCandidates(table, defaultSchema);
        var bareTable = table.IndexOf('.') is var dotIdx and >= 0 ? table[(dotIdx + 1)..] : table;

        foreach (var stmt in statements)
        {
            // 1. Direct table-targeting statements (ALTER TABLE, CREATE INDEX ON, INSERT INTO, UPDATE, DELETE FROM)
            var directTarget = DirectTableTargetRegex().Match(stmt);
            if (directTarget.Success)
            {
                var (s, t) = SqlDdlPatterns.ParseQualified(directTarget, 1, null);
                var normalized = NormalizeMatchName(s ?? string.Empty, t);
                if (tableCandidates.Contains(normalized) && CollectIdentifierTokens(stmt).Contains(column))
                {
                    return true;
                }
            }

            // 2. Foreign key REFERENCES <table> (<col_list>) clauses
            foreach (Match refMatch in ReferencesColumnsRegex().Matches(stmt))
            {
                var (s, t) = SqlDdlPatterns.ParseQualified(refMatch, 1, null);
                var normalized = NormalizeMatchName(s ?? string.Empty, t);
                if (tableCandidates.Contains(normalized) &&
                    CollectIdentifierTokens(refMatch.Groups[5].Value).Contains(column))
                {
                    return true;
                }
            }

            // 3. Qualified <table>.<col> reference (e.g. COMMENT ON COLUMN, SELECT/VIEW/TRIGGER)
            foreach (Match qualMatch in QualifiedColumnRefRegex().Matches(stmt))
            {
                var left = SqlDdlPatterns.FirstNonEmpty(qualMatch, 1, 2);
                var right = SqlDdlPatterns.FirstNonEmpty(qualMatch, 3, 4);
                if (string.Equals(left, bareTable, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(right, column, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static HashSet<string> BuildTableMatchCandidates(string table, string defaultSchema)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { table };
        var dotIdx = table.IndexOf('.');
        if (dotIdx >= 0)
        {
            var schema = table[..dotIdx];
            var bare = table[(dotIdx + 1)..];
            if (string.Equals(schema, defaultSchema, StringComparison.OrdinalIgnoreCase))
            {
                set.Add(bare);
            }
        }
        else if (!string.IsNullOrWhiteSpace(defaultSchema))
        {
            set.Add($"{defaultSchema}.{table}");
        }

        return set;
    }

    [GeneratedRegex($"""\bALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?{SqlDdlPatterns.Qualified}\s+RENAME\s+TO\s+{SqlDdlPatterns.Ident}""", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex AlterTableRenameRegex();

    [GeneratedRegex($"""\bALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?{SqlDdlPatterns.Qualified}\s+ADD\s+(?:COLUMN\s+)?(?:IF\s+NOT\s+EXISTS\s+)?\(?\s*{SqlDdlPatterns.Ident}\s+(?!CONSTRAINT\b|PRIMARY\b|FOREIGN\b|UNIQUE\b|CHECK\b|EXCLUDE\b)""", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex AlterTableAddColumnRegex();

    [GeneratedRegex($"""\b(?:ALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?|CREATE\s+(?:UNIQUE\s+)?INDEX\s+(?:CONCURRENTLY\s+)?(?:IF\s+NOT\s+EXISTS\s+)?(?:(?:"(?:[^"]|"")+"|[A-Za-z_][A-Za-z0-9_$]*)\s+)?ON\s+(?:ONLY\s+)?|INSERT\s+INTO\s+|UPDATE\s+(?:ONLY\s+)?|DELETE\s+FROM\s+(?:ONLY\s+)?){SqlDdlPatterns.Qualified}(?![A-Za-z0-9_$"])""", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex DirectTableTargetRegex();

    [GeneratedRegex($"""\bREFERENCES\s+{SqlDdlPatterns.Qualified}\s*\(([^)]*)\)""", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex ReferencesColumnsRegex();

    [GeneratedRegex($"""{SqlDdlPatterns.Ident}\s*\.\s*{SqlDdlPatterns.Ident}""", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex QualifiedColumnRefRegex();

    [GeneratedRegex(@"ADD\s+COLUMN\s+(?:IF\s+NOT\s+EXISTS\s+)?""?[^""\s]+""?\s+(?:""?([^""\s.(]+)""?\s*\.\s*)?""?([^""\s.(;]+)""?", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex AddColumnTypeRegex();

    [GeneratedRegex(@"ALTER\s+COLUMN\s+""?[^""\s]+""?\s+(?:SET\s+DATA\s+)?TYPE\s+(?:""?([^""\s.(]+)""?\s*\.\s*)?""?([^""\s.(;]+)""?", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex AlterColumnTypeRegex();
}

internal sealed class UndoDatabaseUnavailableException : InvalidOperationException
{
    public UndoDatabaseUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
