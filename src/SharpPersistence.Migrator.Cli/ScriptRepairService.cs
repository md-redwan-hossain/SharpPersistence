using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Cli.Ui;
using SharpPersistence.Migrator.Configuration;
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

        public bool Remove(string key, SqlDialect dialect)
        {
            if (!_byKey.Remove(key, out var removed))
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

        public void RemoveUnqualifiedIndex(string objectName, SqlDialect dialect)
        {
            var normObj = NormalizeName(objectName, dialect);
            if (_indexKeysByName.TryGetValue(normObj, out var matches) && matches.Count == 1)
            {
                foreach (var singleKey in matches)
                {
                    Remove(singleKey, dialect);
                    break;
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
            if (string.Equals(stmt.Action, "DROP", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(stmt.Action, "RENAME", StringComparison.OrdinalIgnoreCase))
            {
                if (!surviving.Remove(key, dialect))
                {
                    if (string.Equals(stmt.Action, "DROP", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(stmt.ObjectType, "Index", StringComparison.OrdinalIgnoreCase) &&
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
            var appliedById = appliedRecords.ToDictionary(r => r.ScriptId, r => r);

            var survivingMap = new SurvivingDdlIndex();
            var order = 0;
            var appliedCount = 0;
            var pendingCount = 0;

            foreach (var entry in effectiveOrder)
            {
                if (!appliedById.TryGetValue(entry.Id, out var applied))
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
                    applied.AppliedAt,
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
        catch (Exception ex)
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

    public static string EnsureIdempotentSql(UiDdlStatementDto stmt, SqlDialect dialect)
    {
        var raw = stmt.Sql.Trim();
        if (raw.Length == 0)
        {
            return raw;
        }

        if (IsAlreadyIdempotent(raw, dialect))
        {
            return EnsureTerminator(raw, dialect);
        }

        return dialect == SqlDialect.PostgreSql
            ? WrapPostgresIdempotent(stmt, raw)
            : WrapOracleIdempotent(stmt, raw);
    }

    internal static (string DisplayName, DateTimeOffset TimestampUtc) ExtractDisplayMetadata(
        string scriptName,
        Guid scriptId,
        DateTimeOffset fallbackTimestamp)
    {
        var fileName = Path.GetFileNameWithoutExtension(scriptName);
        var rest = fileName;

        var idPrefix = scriptId.ToString("N") + "_";
        if (rest.StartsWith(idPrefix, StringComparison.OrdinalIgnoreCase))
        {
            rest = rest[idPrefix.Length..];
        }
        else if (rest.Length > 33 && rest[32] == '_' && Guid.TryParseExact(rest[..32], "N", out _))
        {
            rest = rest[33..];
        }

        DateTimeOffset? parsedTs = null;
        if (rest.Length > 15 && rest[14] == '_' &&
            DateTimeOffset.TryParseExact(
                rest[..14],
                "yyyyMMddHHmmss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var fileTs))
        {
            parsedTs = fileTs;
            rest = rest[15..];
        }

        var displayName = string.IsNullOrWhiteSpace(rest) ? fileName : rest;
        var timestamp = parsedTs ?? TryExtractUuidV7Timestamp(scriptId) ?? fallbackTimestamp.ToUniversalTime();
        return (displayName, timestamp);
    }

    private static DateTimeOffset? TryExtractUuidV7Timestamp(Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        if (!id.TryWriteBytes(bytes, bigEndian: true, out _))
        {
            return null;
        }

        var version = (bytes[6] & 0xF0) >> 4;
        if (version != 7)
        {
            return null;
        }

        long ms = ((long)bytes[0] << 40)
            | ((long)bytes[1] << 32)
            | ((long)bytes[2] << 24)
            | ((long)bytes[3] << 16)
            | ((long)bytes[4] << 8)
            | bytes[5];

        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(ms);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static bool IsAlreadyIdempotent(string sql, SqlDialect dialect)
    {
        var sanitized = SqlDdlPatterns.StripCommentsAndLiterals(sql, stripDollarQuoted: dialect != SqlDialect.PostgreSql).TrimStart();
        if (dialect == SqlDialect.PostgreSql)
        {
            if (sanitized.Contains("IF NOT EXISTS", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (sanitized.StartsWith("DO ", StringComparison.OrdinalIgnoreCase) ||
                sanitized.StartsWith("DO$", StringComparison.OrdinalIgnoreCase) ||
                sanitized.StartsWith("DO\r", StringComparison.OrdinalIgnoreCase) ||
                sanitized.StartsWith("DO\n", StringComparison.OrdinalIgnoreCase))
            {
                return sanitized.Contains("pg_catalog.", StringComparison.OrdinalIgnoreCase) ||
                       sanitized.Contains("information_schema.", StringComparison.OrdinalIgnoreCase) ||
                       sanitized.Contains("pg_class", StringComparison.OrdinalIgnoreCase) ||
                       sanitized.Contains("pg_constraint", StringComparison.OrdinalIgnoreCase) ||
                       sanitized.Contains("pg_type", StringComparison.OrdinalIgnoreCase) ||
                       sanitized.Contains("EXCEPTION", StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        if (sanitized.Contains("IF NOT EXISTS", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (sanitized.StartsWith("DECLARE", StringComparison.OrdinalIgnoreCase) ||
            sanitized.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase))
        {
            return sanitized.Contains("EXCEPTION", StringComparison.OrdinalIgnoreCase) ||
                   sanitized.Contains("COUNT(*)", StringComparison.OrdinalIgnoreCase) ||
                   sanitized.Contains("ALL_TABLES", StringComparison.OrdinalIgnoreCase) ||
                   sanitized.Contains("USER_TABLES", StringComparison.OrdinalIgnoreCase) ||
                   sanitized.Contains("ALL_TAB_COLUMNS", StringComparison.OrdinalIgnoreCase) ||
                   sanitized.Contains("USER_TAB_COLUMNS", StringComparison.OrdinalIgnoreCase) ||
                   sanitized.Contains("ALL_CONSTRAINTS", StringComparison.OrdinalIgnoreCase) ||
                   sanitized.Contains("USER_CONSTRAINTS", StringComparison.OrdinalIgnoreCase) ||
                   sanitized.Contains("ALL_INDEXES", StringComparison.OrdinalIgnoreCase) ||
                   sanitized.Contains("USER_INDEXES", StringComparison.OrdinalIgnoreCase) ||
                   sanitized.Contains("ALL_SEQUENCES", StringComparison.OrdinalIgnoreCase) ||
                   sanitized.Contains("ALL_TYPES", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    internal static string EnsureTerminator(string sql, SqlDialect dialect)
    {
        var trimmed = sql.TrimEnd();
        if (dialect == SqlDialect.Oracle)
        {
            var noComments = SqlDdlPatterns.StripComments(trimmed).TrimStart();
            var isPlSql = noComments.StartsWith("DECLARE", StringComparison.OrdinalIgnoreCase) ||
                          noComments.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase);
            if (isPlSql)
            {
                return Translators.EfCoreMigrationTranslator.HasStandaloneSlashTerminator(trimmed)
                    ? trimmed
                    : trimmed + "\n/";
            }

            return trimmed.EndsWith(';') ? trimmed : trimmed + ";";
        }

        return trimmed.EndsWith(';') ? trimmed : trimmed + ";";
    }

    private static string WrapPostgresIdempotent(UiDdlStatementDto stmt, string rawSql)
    {
        var terminated = rawSql.EndsWith(';') ? rawSql : rawSql + ";";

        if (string.Equals(stmt.ObjectType, "Index", StringComparison.OrdinalIgnoreCase))
        {
            var concurrentMatch = CreateIndexConcurrentlyRx().Match(terminated);
            if (concurrentMatch.Success)
            {
                return string.Concat(
                    terminated.AsSpan(0, concurrentMatch.Length),
                    "IF NOT EXISTS ",
                    terminated.AsSpan(concurrentMatch.Length));
            }
        }

        var schema = EscapeSqlLiteral(string.IsNullOrWhiteSpace(stmt.Schema) ? "public" : stmt.Schema.Trim());
        var table = EscapeSqlLiteral((stmt.TableName ?? string.Empty).Trim());
        var obj = EscapeSqlLiteral(stmt.ObjectName.Trim());

        var existsQuery = stmt.ObjectType switch
        {
            "Schema" =>
                $"SELECT 1 FROM information_schema.schemata WHERE schema_name = '{obj}'",
            "Extension" =>
                $"SELECT 1 FROM pg_extension WHERE extname = '{obj}'",
            "Table" =>
                $"SELECT 1 FROM information_schema.tables WHERE table_schema = '{schema}' AND table_name = '{obj}'",
            "Column" =>
                $"SELECT 1 FROM information_schema.columns WHERE table_schema = '{schema}' AND table_name = '{table}' AND column_name = '{obj}'",
            "Constraint" => string.IsNullOrEmpty(table)
                ? $"SELECT 1 FROM pg_constraint c JOIN pg_namespace n ON n.oid = c.connamespace WHERE n.nspname = '{schema}' AND c.conname = '{obj}'"
                : $"SELECT 1 FROM pg_constraint c JOIN pg_class cl ON cl.oid = c.conrelid JOIN pg_namespace n ON n.oid = cl.relnamespace WHERE n.nspname = '{schema}' AND cl.relname = '{table}' AND c.conname = '{obj}'",
            "Index" =>
                $"SELECT 1 FROM pg_indexes WHERE schemaname = '{schema}' AND indexname = '{obj}'",
            "Sequence" =>
                $"SELECT 1 FROM information_schema.sequences WHERE sequence_schema = '{schema}' AND sequence_name = '{obj}'",
            "Type" =>
                $"SELECT 1 FROM pg_type t JOIN pg_namespace n ON n.oid = t.typnamespace WHERE n.nspname = '{schema}' AND t.typname = '{obj}'",
            _ => null,
        };

        if (existsQuery is null)
        {
            return terminated;
        }

        var indented = IndentLines(terminated, "        ");
        var tag = "$$";
        if (indented.Contains(tag, StringComparison.Ordinal) || existsQuery.Contains(tag, StringComparison.Ordinal))
        {
            var suffix = 0;
            do
            {
                tag = suffix == 0 ? "$sp_repair$" : $"$sp_repair_{suffix}$";
                suffix++;
            }
            while (indented.Contains(tag, StringComparison.Ordinal) || existsQuery.Contains(tag, StringComparison.Ordinal));
        }

        return $$"""
            DO {{tag}}
            BEGIN
                IF NOT EXISTS (
                    {{existsQuery}}
                ) THEN
            {{indented}}
                END IF;
            END {{tag}};
            """;
    }

    internal static string WrapOracleIdempotent(UiDdlStatementDto stmt, string rawSql)
    {
        var trimmed = rawSql.TrimEnd();
        var sanitizedHead = SqlDdlPatterns.StripComments(trimmed).TrimStart();
        var isPlSql = sanitizedHead.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase) ||
                      sanitizedHead.StartsWith("DECLARE", StringComparison.OrdinalIgnoreCase);
        var inner = isPlSql
            ? (Translators.EfCoreMigrationTranslator.HasStandaloneSlashTerminator(trimmed)
                ? trimmed[..^1].TrimEnd()
                : trimmed)
            : trimmed.TrimEnd(';').TrimEnd();
        var escapedInner = EscapeSqlLiteral(inner);
        static string OracleMatch(string column, string rawValue)
        {
            var trimmed = rawValue.Trim();
            var upper = trimmed.ToUpperInvariant();
            if (string.Equals(trimmed, upper, StringComparison.Ordinal))
            {
                return $"{column} = '{EscapeSqlLiteral(trimmed)}'";
            }

            return $"{column} IN ('{EscapeSqlLiteral(trimmed)}', '{EscapeSqlLiteral(upper)}')";
        }

        var rawSchema = stmt.Schema?.Trim() ?? string.Empty;
        var rawTable = stmt.TableName?.Trim() ?? string.Empty;
        var rawObj = stmt.ObjectName.Trim();

        var ownerClause = string.IsNullOrEmpty(rawSchema)
            ? "OWNER = USER"
            : OracleMatch("OWNER", rawSchema);
        var seqOwnerClause = string.IsNullOrEmpty(rawSchema)
            ? "SEQUENCE_OWNER = USER"
            : OracleMatch("SEQUENCE_OWNER", rawSchema);

        var countQuery = stmt.ObjectType switch
        {
            "Table" =>
                $"SELECT COUNT(*) INTO v_count FROM ALL_TABLES WHERE {ownerClause} AND {OracleMatch("TABLE_NAME", rawObj)}",
            "Column" =>
                $"SELECT COUNT(*) INTO v_count FROM ALL_TAB_COLUMNS WHERE {ownerClause} AND {OracleMatch("TABLE_NAME", rawTable)} AND {OracleMatch("COLUMN_NAME", rawObj)}",
            "Constraint" =>
                $"SELECT COUNT(*) INTO v_count FROM ALL_CONSTRAINTS WHERE {ownerClause} AND {OracleMatch("CONSTRAINT_NAME", rawObj)}",
            "Index" =>
                $"SELECT COUNT(*) INTO v_count FROM ALL_INDEXES WHERE {ownerClause} AND {OracleMatch("INDEX_NAME", rawObj)}",
            "Sequence" =>
                $"SELECT COUNT(*) INTO v_count FROM ALL_SEQUENCES WHERE {seqOwnerClause} AND {OracleMatch("SEQUENCE_NAME", rawObj)}",
            "Type" =>
                $"SELECT COUNT(*) INTO v_count FROM ALL_TYPES WHERE {ownerClause} AND {OracleMatch("TYPE_NAME", rawObj)}",
            _ => null,
        };

        if (countQuery is null)
        {
            return EnsureTerminator(rawSql, SqlDialect.Oracle);
        }

        if (Encoding.UTF8.GetByteCount(escapedInner) <= 30000)
        {
            return $$"""
                DECLARE
                    v_count NUMBER;
                BEGIN
                    {{countQuery}};
                    IF v_count = 0 THEN
                        EXECUTE IMMEDIATE '{{escapedInner}}';
                    END IF;
                END;
                /
                """;
        }

        // Chunk >30 KB UTF-8 DDL via CLOB to stay under Oracle's 32,767-byte PLS-00172 string literal limit.
        var sb = new StringBuilder();
        sb.AppendLine("DECLARE");
        sb.AppendLine("    v_count NUMBER;");
        sb.AppendLine("    v_sql CLOB := EMPTY_CLOB();");
        sb.AppendLine("BEGIN");
        sb.Append("    ").Append(countQuery).AppendLine(";");
        sb.AppendLine("    IF v_count = 0 THEN");
        var raw = inner;
        const int maxChunkChars = 7500; // Worst-case 4 UTF-8 bytes/char = 30,000 bytes < 32,767
        for (var offset = 0; offset < raw.Length;)
        {
            var len = Math.Min(maxChunkChars, raw.Length - offset);
            if (offset + len < raw.Length && char.IsHighSurrogate(raw[offset + len - 1]))
            {
                len--;
            }

            if (len <= 0)
            {
                len = 1;
            }

            var chunk = raw.Substring(offset, len).Replace("'", "''");
            sb.Append("        v_sql := v_sql || TO_CLOB('").Append(chunk).AppendLine("');");
            offset += len;
        }

        sb.AppendLine("        EXECUTE IMMEDIATE v_sql;");
        sb.AppendLine("    END IF;");
        sb.AppendLine("END;");
        sb.Append('/');
        return sb.ToString();
    }

    private static string BuildObjectKey(UiDdlStatementDto stmt, SqlDialect dialect)
    {
        var type = stmt.ObjectType.ToUpperInvariant();
        var schema = NormalizeSchema(stmt.Schema, dialect);
        var table = NormalizeName(stmt.TableName, dialect);
        var obj = NormalizeName(stmt.ObjectName, dialect);

        return type switch
        {
            "SCHEMA" or "EXTENSION" => $"{type}|{obj}",
            "COLUMN" or "CONSTRAINT" => $"{type}|{schema}|{table}|{obj}",
            _ => $"{type}|{schema}|{obj}",
        };
    }

    private static string NormalizeSchema(string? schema, SqlDialect dialect)
    {
        if (string.IsNullOrWhiteSpace(schema))
        {
            return dialect == SqlDialect.PostgreSql ? "public" : string.Empty;
        }

        return NormalizeName(schema, dialect);
    }

    private static string NormalizeName(string? name, SqlDialect dialect)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var trimmed = name.Trim().Trim('"');
        return dialect == SqlDialect.Oracle
            ? trimmed.ToUpperInvariant()
            : trimmed.ToLowerInvariant();
    }

    private static int GetDependencyRank(string objectType) =>
        objectType.ToUpperInvariant() switch
        {
            "SCHEMA" => 0,
            "EXTENSION" => 1,
            "TYPE" => 2,
            "SEQUENCE" => 3,
            "TABLE" => 4,
            "COLUMN" => 5,
            "INDEX" => 6,
            "CONSTRAINT" => 7,
            _ => 8,
        };

    private static string SanitizeOptionalName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var cleaned = InvalidFileCharsRx().Replace(name.Trim(), "_");
        cleaned = MultiUnderscoreRx().Replace(cleaned, "_").Trim('_');
        return cleaned;
    }

    private static string EscapeSqlLiteral(string value) =>
        Dialects.SqlFormatHelper.EscapeLiteral(value);

    private static string IndentLines(string text, string indent)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        return string.Join('\n', lines.Select(l => l.Length == 0 ? l : indent + l));
    }

    [GeneratedRegex(@"\A(?:\s|--[^\r\n]*(?:\r?\n|$)|/\*[\s\S]*?\*/)*CREATE\s+(?:UNIQUE\s+)?INDEX\s+CONCURRENTLY\s+", RegexOptions.IgnoreCase)]
    private static partial Regex CreateIndexConcurrentlyRx();

    [GeneratedRegex(@"[^a-zA-Z0-9_\-]+")]
    private static partial Regex InvalidFileCharsRx();

    [GeneratedRegex(@"_+")]
    private static partial Regex MultiUnderscoreRx();
}
