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
    public static IReadOnlyList<SurvivingDdlEntry> ComputeSurvivingStatements(
        IReadOnlyList<AppliedScriptInput> appliedScripts,
        SqlDialect dialect,
        string? registryFilter = null)
    {
        var surviving = new Dictionary<string, SurvivingDdlEntry>(StringComparer.Ordinal);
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
        Dictionary<string, SurvivingDdlEntry> surviving,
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
                if (!surviving.Remove(key) &&
                    string.Equals(stmt.Action, "DROP", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(stmt.ObjectType, "Index", StringComparison.OrdinalIgnoreCase) &&
                    string.IsNullOrWhiteSpace(stmt.Schema))
                {
                    var normObj = NormalizeName(stmt.ObjectName, dialect);
                    var matchingKeys = surviving
                        .Where(kv =>
                            string.Equals(kv.Value.Statement.ObjectType, "Index", StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(NormalizeName(kv.Value.Statement.ObjectName, dialect), normObj, StringComparison.Ordinal))
                        .Select(kv => kv.Key)
                        .ToList();
                    if (matchingKeys.Count == 1)
                    {
                        surviving.Remove(matchingKeys[0]);
                    }
                }

                if (string.Equals(stmt.ObjectType, "Table", StringComparison.OrdinalIgnoreCase))
                {
                    var normSchema = NormalizeSchema(stmt.Schema, dialect);
                    var normTable = NormalizeName(stmt.ObjectName, dialect);
                    var toRemove = surviving
                        .Where(kv =>
                            (string.Equals(kv.Value.Statement.ObjectType, "Column", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(kv.Value.Statement.ObjectType, "Constraint", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(kv.Value.Statement.ObjectType, "Index", StringComparison.OrdinalIgnoreCase)) &&
                            string.Equals(NormalizeSchema(kv.Value.Statement.Schema, dialect), normSchema, StringComparison.Ordinal) &&
                            string.Equals(NormalizeName(kv.Value.Statement.TableName, dialect), normTable, StringComparison.Ordinal))
                        .Select(kv => kv.Key)
                        .ToList();
                    foreach (var k in toRemove)
                    {
                        surviving.Remove(k);
                    }
                }
                else if (string.Equals(stmt.ObjectType, "Schema", StringComparison.OrdinalIgnoreCase))
                {
                    var normSchema = NormalizeName(stmt.ObjectName, dialect);
                    var toRemove = surviving
                        .Where(kv => string.Equals(NormalizeSchema(kv.Value.Statement.Schema, dialect), normSchema, StringComparison.Ordinal))
                        .Select(kv => kv.Key)
                        .ToList();
                    foreach (var k in toRemove)
                    {
                        surviving.Remove(k);
                    }
                }

                continue;
            }

            surviving[key] = new SurvivingDdlEntry(
                scriptId,
                registryName,
                scriptName,
                appliedAt,
                stmt,
                order++);
        }
    }

    private static List<SurvivingDdlEntry> FinalizeSurvivingList(
        Dictionary<string, SurvivingDdlEntry> surviving,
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

            var survivingMap = new Dictionary<string, SurvivingDdlEntry>(StringComparer.Ordinal);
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
        var sanitized = SqlDdlPatterns.StripCommentsAndLiterals(sql).TrimStart();
        if (dialect == SqlDialect.PostgreSql)
        {
            if (sanitized.StartsWith("DO ", StringComparison.OrdinalIgnoreCase) ||
                sanitized.StartsWith("DO$", StringComparison.OrdinalIgnoreCase) ||
                sanitized.StartsWith("DO\r", StringComparison.OrdinalIgnoreCase) ||
                sanitized.StartsWith("DO\n", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return sanitized.Contains("IF NOT EXISTS", StringComparison.OrdinalIgnoreCase);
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
                   sanitized.Contains("IF ", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static string EnsureTerminator(string sql, SqlDialect dialect)
    {
        var trimmed = sql.TrimEnd();
        if (dialect == SqlDialect.Oracle)
        {
            var noComments = SqlDdlPatterns.StripComments(trimmed).TrimStart();
            var isPlSql = noComments.StartsWith("DECLARE", StringComparison.OrdinalIgnoreCase) ||
                          noComments.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase);
            if (isPlSql && !trimmed.EndsWith("/", StringComparison.Ordinal))
            {
                return trimmed + "\n/";
            }

            return trimmed;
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

    private static string WrapOracleIdempotent(UiDdlStatementDto stmt, string rawSql)
    {
        var trimmed = rawSql.TrimEnd();
        var sanitizedHead = SqlDdlPatterns.StripComments(trimmed).TrimStart();
        var isPlSql = sanitizedHead.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase) ||
                      sanitizedHead.StartsWith("DECLARE", StringComparison.OrdinalIgnoreCase);
        var inner = isPlSql
            ? trimmed.TrimEnd('/').TrimEnd()
            : trimmed.TrimEnd(';').TrimEnd();
        var escapedInner = EscapeSqlLiteral(inner);
        var schema = EscapeSqlLiteral((stmt.Schema ?? string.Empty).Trim());
        var table = EscapeSqlLiteral((stmt.TableName ?? string.Empty).Trim());
        var obj = EscapeSqlLiteral(stmt.ObjectName.Trim());

        var ownerClause = string.IsNullOrEmpty(schema)
            ? "OWNER = USER"
            : $"OWNER = '{schema}'";

        var countQuery = stmt.ObjectType switch
        {
            "Table" =>
                $"SELECT COUNT(*) INTO v_count FROM ALL_TABLES WHERE {ownerClause} AND TABLE_NAME = '{obj}'",
            "Column" =>
                $"SELECT COUNT(*) INTO v_count FROM ALL_TAB_COLUMNS WHERE {ownerClause} AND TABLE_NAME = '{table}' AND COLUMN_NAME = '{obj}'",
            "Constraint" =>
                $"SELECT COUNT(*) INTO v_count FROM ALL_CONSTRAINTS WHERE {ownerClause} AND CONSTRAINT_NAME = '{obj}'",
            "Index" =>
                $"SELECT COUNT(*) INTO v_count FROM ALL_INDEXES WHERE {ownerClause} AND INDEX_NAME = '{obj}'",
            "Sequence" =>
                $"SELECT COUNT(*) INTO v_count FROM ALL_SEQUENCES WHERE {(string.IsNullOrEmpty(schema) ? "SEQUENCE_OWNER = USER" : $"SEQUENCE_OWNER = '{schema}'")} AND SEQUENCE_NAME = '{obj}'",
            "Type" =>
                $"SELECT COUNT(*) INTO v_count FROM ALL_TYPES WHERE {ownerClause} AND TYPE_NAME = '{obj}'",
            _ => null,
        };

        if (countQuery is null)
        {
            return EnsureTerminator(rawSql, SqlDialect.Oracle);
        }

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
