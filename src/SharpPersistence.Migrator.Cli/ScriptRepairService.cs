using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Cli.Ui;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Cli;

internal sealed record AppliedScriptInput(
    Guid ScriptId,
    string RegistryName,
    string ScriptName,
    DateTimeOffset AppliedAt,
    string Sql);

internal sealed record SurvivingDdlEntry(
    Guid ScriptId,
    string RegistryName,
    string ScriptName,
    DateTimeOffset AppliedAt,
    UiDdlStatementDto Statement,
    int Order);

internal sealed record MissingDdlEntry(
    Guid ScriptId,
    string RegistryName,
    string ScriptName,
    string DisplayMigrationName,
    DateTimeOffset TimestampUtc,
    UiDdlStatementDto Statement,
    string IdempotentSql);

internal sealed record ScriptRepairScanResult(
    bool Connected,
    int AppliedScriptsScanned,
    int PendingScriptsCount,
    int SurvivingObjectsChecked,
    long ElapsedMs,
    string? Error,
    IReadOnlyList<string> AllRegistries,
    IReadOnlyList<MissingDdlEntry> MissingEntries,
    string RepairSql);

internal static partial class ScriptRepairService
{
    private sealed class SurvivingDdlIndex
    {
        private readonly Dictionary<string, SurvivingDdlEntry> _byKey = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _bySchema = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Schema, string Table), HashSet<string>> _byTableChildren = new();
        private readonly Dictionary<string, HashSet<string>> _indexKeysByName = new(StringComparer.Ordinal);

        public IReadOnlyCollection<SurvivingDdlEntry> Values => _byKey.Values;

        public void Set(string key, SurvivingDdlEntry entry, SqlDialect dialect)
        {
            if (!_byKey.ContainsKey(key))
            {
                var stmt = entry.Statement;
                var normSchema = NormalizeSchema(stmt.Schema, dialect);
                AddToBucket(_bySchema, normSchema, key);

                if (IsTableChild(stmt.ObjectType))
                {
                    var normTable = NormalizeName(stmt.TableName, dialect);
                    AddToBucket(_byTableChildren, (normSchema, normTable), key);
                }

                if (string.Equals(stmt.ObjectType, "Index", StringComparison.OrdinalIgnoreCase))
                {
                    var normObj = NormalizeName(stmt.ObjectName, dialect);
                    AddToBucket(_indexKeysByName, normObj, key);
                }
            }

            _byKey[key] = entry;
        }

        public bool Remove(string key, SqlDialect dialect) =>
            TryRemove(key, dialect, out _);

        public bool TryRemove(string key, SqlDialect dialect, out SurvivingDdlEntry? removed)
        {
            if (!_byKey.Remove(key, out removed))
            {
                return false;
            }

            var stmt = removed.Statement;
            var normSchema = NormalizeSchema(stmt.Schema, dialect);
            RemoveFromBucket(_bySchema, normSchema, key);

            if (IsTableChild(stmt.ObjectType))
            {
                var normTable = NormalizeName(stmt.TableName, dialect);
                RemoveFromBucket(_byTableChildren, (normSchema, normTable), key);
            }

            if (string.Equals(stmt.ObjectType, "Index", StringComparison.OrdinalIgnoreCase))
            {
                var normObj = NormalizeName(stmt.ObjectName, dialect);
                RemoveFromBucket(_indexKeysByName, normObj, key);
            }

            return true;
        }

        public bool TryRemoveUnqualifiedIndex(string objectName, SqlDialect dialect, out SurvivingDdlEntry? removed)
        {
            var normObj = NormalizeName(objectName, dialect);
            if (_indexKeysByName.TryGetValue(normObj, out var matches) && matches.Count == 1)
            {
                foreach (var singleKey in matches)
                {
                    return TryRemove(singleKey, dialect, out removed);
                }
            }

            removed = null;
            return false;
        }

        public void RemoveUnqualifiedIndex(string objectName, SqlDialect dialect) =>
            TryRemoveUnqualifiedIndex(objectName, dialect, out _);

        public void RenameTableChildren(string? schema, string oldTableName, string newTableName, SqlDialect dialect)
        {
            var normSchema = NormalizeSchema(schema, dialect);
            var normOldTable = NormalizeName(oldTableName, dialect);
            if (!_byTableChildren.TryGetValue((normSchema, normOldTable), out var childKeys))
            {
                return;
            }

            foreach (var k in childKeys.ToArray())
            {
                if (!TryRemove(k, dialect, out var child) || child is null)
                {
                    continue;
                }

                var oldStmt = child.Statement;
                var newTarget = string.Equals(oldStmt.ObjectType, "Column", StringComparison.OrdinalIgnoreCase)
                    ? $"{FormatQualifiedTarget(oldStmt.Schema, newTableName)}.{oldStmt.ObjectName}"
                    : oldStmt.Target;
                var rewrittenSql = RewriteRenamedIdentifierInSql(oldStmt.Sql, oldTableName, newTableName, "Table");
                var updatedStmt = oldStmt with { TableName = newTableName, Target = newTarget, Sql = rewrittenSql };
                var newKey = BuildObjectKey(updatedStmt, dialect);
                Set(newKey, child with { Statement = updatedStmt }, dialect);
            }
        }

        public void RenameTableColumnReferences(string? schema, string? tableName, string oldColumnName, string newColumnName, SqlDialect dialect)
        {
            if (string.IsNullOrWhiteSpace(tableName))
            {
                return;
            }

            var normSchema = NormalizeSchema(schema, dialect);
            var normTable = NormalizeName(tableName, dialect);

            var tableKey = $"TABLE|{normSchema}|{normTable}";
            if (!_byKey.TryGetValue(tableKey, out var tableEntry) &&
                dialect == SqlDialect.Oracle &&
                !string.IsNullOrEmpty(normSchema))
            {
                tableKey = $"TABLE||{normTable}";
                _byKey.TryGetValue(tableKey, out tableEntry);
            }

            if (tableEntry is not null &&
                string.Equals(tableEntry.Statement.ObjectType, "Table", StringComparison.OrdinalIgnoreCase))
            {
                var rewrittenTableSql = RewriteRenamedColumnInParentheses(
                    tableEntry.Statement.Sql,
                    oldColumnName,
                    newColumnName,
                    isCreateTable: true);
                if (!string.Equals(rewrittenTableSql, tableEntry.Statement.Sql, StringComparison.Ordinal))
                {
                    _byKey[tableKey] = tableEntry with { Statement = tableEntry.Statement with { Sql = rewrittenTableSql } };
                }
            }

            if (!_byTableChildren.TryGetValue((normSchema, normTable), out var childKeys))
            {
                return;
            }

            foreach (var k in childKeys.ToArray())
            {
                if (!_byKey.TryGetValue(k, out var child))
                {
                    continue;
                }

                var oldStmt = child.Statement;
                if (!string.Equals(oldStmt.ObjectType, "Index", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(oldStmt.ObjectType, "Constraint", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var rewrittenSql = RewriteRenamedColumnInParentheses(oldStmt.Sql, oldColumnName, newColumnName);
                if (!string.Equals(rewrittenSql, oldStmt.Sql, StringComparison.Ordinal))
                {
                    _byKey[k] = child with { Statement = oldStmt with { Sql = rewrittenSql } };
                }
            }
        }

        public void RemoveTableChildren(string? schema, string tableName, SqlDialect dialect)
        {
            var normSchema = NormalizeSchema(schema, dialect);
            var normTable = NormalizeName(tableName, dialect);
            if (_byTableChildren.TryGetValue((normSchema, normTable), out var childKeys))
            {
                foreach (var k in childKeys.ToArray())
                {
                    Remove(k, dialect);
                }
            }
        }

        public void RemoveSchemaObjects(string schemaName, SqlDialect dialect)
        {
            var normSchema = NormalizeName(schemaName, dialect);
            if (_bySchema.TryGetValue(normSchema, out var schemaKeys))
            {
                foreach (var k in schemaKeys.ToArray())
                {
                    Remove(k, dialect);
                }
            }
        }

        private static bool IsTableChild(string objectType) =>
            string.Equals(objectType, "Column", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(objectType, "Constraint", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(objectType, "Index", StringComparison.OrdinalIgnoreCase);

        private static void AddToBucket<TKey>(Dictionary<TKey, HashSet<string>> dict, TKey bucketKey, string value)
            where TKey : notnull
        {
            if (!dict.TryGetValue(bucketKey, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                dict[bucketKey] = set;
            }

            set.Add(value);
        }

        private static void RemoveFromBucket<TKey>(Dictionary<TKey, HashSet<string>> dict, TKey bucketKey, string value)
            where TKey : notnull
        {
            if (dict.TryGetValue(bucketKey, out var set))
            {
                set.Remove(value);
                if (set.Count == 0)
                {
                    dict.Remove(bucketKey);
                }
            }
        }
    }

    public static IReadOnlyList<SurvivingDdlEntry> ComputeSurvivingStatements(
        IReadOnlyList<AppliedScriptInput> appliedScripts,
        SqlDialect dialect,
        string? registryFilter = null)
    {
        var surviving = new SurvivingDdlIndex();
        var order = 0;

        foreach (var script in appliedScripts)
        {
            ApplyScriptToSurvivingMap(
                surviving,
                script.ScriptId,
                script.RegistryName,
                script.ScriptName,
                script.AppliedAt,
                script.Sql,
                dialect,
                ref order);
        }

        return FinalizeSurvivingList(surviving, registryFilter);
    }

    private static void ApplyScriptToSurvivingMap(
        SurvivingDdlIndex surviving,
        Guid scriptId,
        string registryName,
        string scriptName,
        DateTimeOffset appliedAt,
        string sql,
        SqlDialect dialect,
        ref int order)
    {
        var statements = UiDdlCatalogChecker.ParseScriptDdls(sql, dialect, includeRenames: true);
        foreach (var stmt in statements)
        {
            var key = BuildObjectKey(stmt, dialect);
            if (string.Equals(stmt.Action, "DROP", StringComparison.OrdinalIgnoreCase))
            {
                if (!surviving.Remove(key, dialect))
                {
                    if (string.Equals(stmt.ObjectType, "Index", StringComparison.OrdinalIgnoreCase) &&
                        string.IsNullOrWhiteSpace(stmt.Schema))
                    {
                        surviving.RemoveUnqualifiedIndex(stmt.ObjectName, dialect);
                    }
                    else if (dialect == SqlDialect.Oracle && !string.IsNullOrWhiteSpace(stmt.Schema))
                    {
                        var unqualifiedStmt = stmt with { Schema = null };
                        surviving.Remove(BuildObjectKey(unqualifiedStmt, dialect), dialect);
                    }
                }

                if (string.Equals(stmt.ObjectType, "Table", StringComparison.OrdinalIgnoreCase))
                {
                    surviving.RemoveTableChildren(stmt.Schema, stmt.ObjectName, dialect);
                }
                else if (string.Equals(stmt.ObjectType, "Schema", StringComparison.OrdinalIgnoreCase))
                {
                    surviving.RemoveSchemaObjects(stmt.ObjectName, dialect);
                }

                continue;
            }

            if (string.Equals(stmt.Action, "RENAME", StringComparison.OrdinalIgnoreCase))
            {
                if (!surviving.TryRemove(key, dialect, out var removed))
                {
                    if (string.Equals(stmt.ObjectType, "Index", StringComparison.OrdinalIgnoreCase) &&
                        string.IsNullOrWhiteSpace(stmt.Schema))
                    {
                        surviving.TryRemoveUnqualifiedIndex(stmt.ObjectName, dialect, out removed);
                    }
                    else if (dialect == SqlDialect.Oracle && !string.IsNullOrWhiteSpace(stmt.Schema))
                    {
                        var unqualifiedStmt = stmt with { Schema = null };
                        surviving.TryRemove(BuildObjectKey(unqualifiedStmt, dialect), dialect, out removed);
                    }
                }

                if (!string.IsNullOrWhiteSpace(stmt.NewName))
                {
                    var newName = stmt.NewName;
                    if (removed is not null)
                    {
                        var oldStmt = removed.Statement;
                        var isTable = string.Equals(oldStmt.ObjectType, "Table", StringComparison.OrdinalIgnoreCase);
                        var isColumn = string.Equals(oldStmt.ObjectType, "Column", StringComparison.OrdinalIgnoreCase);
                        var isConstraint = string.Equals(oldStmt.ObjectType, "Constraint", StringComparison.OrdinalIgnoreCase);
                        var updatedTableName = isTable ? newName : oldStmt.TableName;
                        var updatedTarget = isColumn
                            ? $"{FormatQualifiedTarget(oldStmt.Schema, updatedTableName)}.{newName}"
                            : isConstraint
                                ? newName
                                : FormatQualifiedTarget(oldStmt.Schema, newName);
                        var rewrittenSql = RewriteRenamedIdentifierInSql(oldStmt.Sql, oldStmt.ObjectName, newName, oldStmt.ObjectType);
                        var updatedStmt = oldStmt with
                        {
                            TableName = updatedTableName,
                            ObjectName = newName,
                            Target = updatedTarget,
                            Sql = rewrittenSql
                        };
                        var newKey = BuildObjectKey(updatedStmt, dialect);
                        surviving.Set(newKey, removed with { Statement = updatedStmt }, dialect);
                    }

                    if (string.Equals(stmt.ObjectType, "Table", StringComparison.OrdinalIgnoreCase))
                    {
                        surviving.RenameTableChildren(stmt.Schema, stmt.ObjectName, newName, dialect);
                    }
                    else if (string.Equals(stmt.ObjectType, "Column", StringComparison.OrdinalIgnoreCase))
                    {
                        surviving.RenameTableColumnReferences(stmt.Schema, stmt.TableName, stmt.ObjectName, newName, dialect);
                    }
                }
                else if (string.Equals(stmt.ObjectType, "Table", StringComparison.OrdinalIgnoreCase))
                {
                    surviving.RemoveTableChildren(stmt.Schema, stmt.ObjectName, dialect);
                }

                continue;
            }

            surviving.Set(
                key,
                new SurvivingDdlEntry(
                    scriptId,
                    registryName,
                    scriptName,
                    appliedAt,
                    stmt,
                    order++),
                dialect);
        }
    }

    private static List<SurvivingDdlEntry> FinalizeSurvivingList(
        SurvivingDdlIndex surviving,
        string? registryFilter)
    {
        IEnumerable<SurvivingDdlEntry> query = surviving.Values;
        if (!string.IsNullOrWhiteSpace(registryFilter))
        {
            query = query.Where(e => string.Equals(e.RegistryName, registryFilter, StringComparison.OrdinalIgnoreCase));
        }

        return query
            .OrderBy(e => GetDependencyRank(e.Statement.ObjectType))
            .ThenBy(e => e.Order)
            .ToList();
    }

    public static async Task<ScriptRepairScanResult> ScanLiveAsync(
        DbMigrator manager,
        string? registryFilter,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var options = manager.Options;
        var scriptStore = new MigrationScriptStore(options);
        var runlistManager = new MigrationRunlistManager(options, scriptStore);
        var historyStore = new MigrationHistoryStore(options);
        var opener = manager.ConnectionOpener;

        IReadOnlyList<RunlistScriptEntry> effectiveOrder;
        try
        {
            effectiveOrder = runlistManager.ResolveEffectiveOrder();
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new ScriptRepairScanResult(
                false, 0, 0, 0, sw.ElapsedMilliseconds, ex.Message, [], [], string.Empty);
        }

        var allRegistries = effectiveOrder
            .Select(e => e.RegistryName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(r => r, StringComparer.OrdinalIgnoreCase)
            .ToList();

        DbConnection? conn = null;
        try
        {
            conn = await opener.OpenAsync(ct).ConfigureAwait(false);
            var historyExists = await historyStore.HistoryTableExistsAsync(conn, ct).ConfigureAwait(false);
            if (!historyExists)
            {
                sw.Stop();
                return new ScriptRepairScanResult(
                    true, 0, effectiveOrder.Count, 0, sw.ElapsedMilliseconds, null, allRegistries, [], string.Empty);
            }

            var appliedRecords = await historyStore.ReadAppliedAsync(conn, ct).ConfigureAwait(false);
            var appliedById = new Dictionary<Guid, DateTimeOffset>(appliedRecords.Count);
            foreach (var record in appliedRecords)
            {
                if (!appliedById.TryGetValue(record.ScriptId, out var existingAppliedAt) ||
                    record.AppliedAt > existingAppliedAt)
                {
                    appliedById[record.ScriptId] = record.AppliedAt;
                }
            }

            var survivingMap = new SurvivingDdlIndex();
            var order = 0;
            var appliedCount = 0;
            var pendingCount = 0;

            foreach (var entry in effectiveOrder)
            {
                if (!appliedById.TryGetValue(entry.Id, out var appliedAt))
                {
                    pendingCount++;
                    continue;
                }

                appliedCount++;
                var sql = await File.ReadAllTextAsync(entry.FullPath, ct).ConfigureAwait(false);
                ApplyScriptToSurvivingMap(
                    survivingMap,
                    entry.Id,
                    entry.RegistryName,
                    entry.ScriptName,
                    appliedAt,
                    sql,
                    options.Dialect,
                    ref order);
            }

            var surviving = FinalizeSurvivingList(survivingMap, registryFilter);
            if (surviving.Count == 0)
            {
                sw.Stop();
                return new ScriptRepairScanResult(
                    true, appliedCount, pendingCount, 0, sw.ElapsedMilliseconds, null, allRegistries, [], string.Empty);
            }

            var indexedStatements = surviving
                .Select((e, i) => e.Statement with { Index = i })
                .ToList();

            List<UiDdlCheckResultDto> results;
            if (options.Dialect == SqlDialect.PostgreSql)
            {
                results = await PostgresDdlCatalogReader.EvaluateBatchAsync(conn, indexedStatements, ct).ConfigureAwait(false);
            }
            else
            {
                results = await OracleDdlCatalogReader.EvaluateBatchAsync(conn, indexedStatements, ct).ConfigureAwait(false);
            }

            var missing = new List<MissingDdlEntry>();
            for (var i = 0; i < surviving.Count && i < results.Count; i++)
            {
                if (results[i].ExistsInDb)
                {
                    continue;
                }

                var entry = surviving[i];
                var (displayName, tsUtc) = ExtractDisplayMetadata(entry.ScriptName, entry.ScriptId, entry.AppliedAt);
                var idempotentSql = EnsureIdempotentSql(entry.Statement, options.Dialect);
                missing.Add(new MissingDdlEntry(
                    entry.ScriptId,
                    entry.RegistryName,
                    entry.ScriptName,
                    displayName,
                    tsUtc,
                    entry.Statement,
                    idempotentSql));
            }

            var repairSql = FormatRepairSql(missing);
            sw.Stop();
            return new ScriptRepairScanResult(
                true,
                appliedCount,
                pendingCount,
                surviving.Count,
                sw.ElapsedMilliseconds,
                null,
                allRegistries,
                missing,
                repairSql);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            var root = MigrationDoctor.UnwrapException(ex);
            return new ScriptRepairScanResult(
                false, 0, 0, 0, sw.ElapsedMilliseconds, root.Message, allRegistries, [], string.Empty);
        }
        finally
        {
            if (conn is not null)
            {
                await conn.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public static string FormatRepairSql(IReadOnlyList<MissingDdlEntry> missingEntries)
    {
        if (missingEntries.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        for (var i = 0; i < missingEntries.Count; i++)
        {
            if (i > 0)
            {
                sb.AppendLine();
            }

            var entry = missingEntries[i];
            sb.Append("-- ").AppendLine(entry.ScriptId.ToString("N"));
            sb.Append("-- ")
                .Append(entry.RegistryName)
                .Append(" [")
                .Append(entry.DisplayMigrationName)
                .Append("] [")
                .Append(entry.TimestampUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
                .AppendLine(" UTC]");
            sb.AppendLine(entry.IdempotentSql.TrimEnd());
        }

        return sb.ToString();
    }

    public static string BuildRepairFileName(string? name, string repairSql, DateTimeOffset utcNow)
    {
        var timestamp = utcNow.ToUniversalTime().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var hash8 = MigrationScriptStore.ComputeSha256(repairSql)[..8];
        var sanitized = SanitizeOptionalName(name);
        return string.IsNullOrEmpty(sanitized)
            ? $"{timestamp}_{hash8}.sql"
            : $"{timestamp}_{sanitized}_{hash8}.sql";
    }

    public static string ResolveRepairsDirectory(DbMigrator manager) =>
        Path.Combine(manager.ResolveMigrationsDirectory(), DbMigratorConsts.RepairsDirectoryName);

}
