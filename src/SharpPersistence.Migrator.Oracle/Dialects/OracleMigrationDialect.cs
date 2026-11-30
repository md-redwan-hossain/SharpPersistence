using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;
using static SharpPersistence.Migrator.Dialects.SqlFormatHelper;

namespace SharpPersistence.Migrator.Dialects;

internal sealed class OracleMigrationDialect(OracleDbCompatibility compatibility = OracleDbCompatibility.Oracle19)
    : IMigrationDialect
{
    public SqlDialect Dialect => SqlDialect.Oracle;
    public string PingSql => "SELECT 1 FROM DUAL";
    public bool SupportsGlobalExtensionsAndEnums => false;
    public bool SupportsComputedStorageMode => false;
    public bool SupportsTransactionalDdl => false;

    public ISqlDialectGenerator CreateDdlGenerator() => new OracleDialectGenerator(compatibility);

    public string NormalizeSchemaName(string? schema) =>
        string.IsNullOrWhiteSpace(schema) ? string.Empty : schema.Trim();

    public async Task<Dictionary<(string Schema, string Table), LiveTableObjects>> ReadLiveTableObjectsAsync(
        DbConnection conn,
        IReadOnlyList<(string RegistryName, TableSchema Table)> expectedTables,
        CancellationToken ct)
    {
        var result = new Dictionary<(string Schema, string Table), LiveTableObjects>();
        var explicitSchemas = expectedTables
            .Where(t => !string.IsNullOrWhiteSpace(t.Table.Schema))
            .Select(t => t.Table.Schema!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var hasUnqualified = expectedTables.Any(t => string.IsNullOrWhiteSpace(t.Table.Schema));

        string currentUser = string.Empty;
        if (hasUnqualified)
        {
            await using var userCmd = conn.CreateCommand();
            userCmd.CommandText = "SELECT USER FROM DUAL";
            currentUser = Convert.ToString(await userCmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture) ?? string.Empty;
        }

        var owners = new List<string>(explicitSchemas);
        if (hasUnqualified && !string.IsNullOrWhiteSpace(currentUser) && !owners.Contains(currentUser, StringComparer.OrdinalIgnoreCase))
        {
            owners.Add(currentUser);
        }

        if (owners.Count == 0)
        {
            return result;
        }

        var ownerFilter = $"c.OWNER IN ({string.Join(", ", owners.Select(o => $"'{EscapeLiteral(o)}'"))})";
        string NormalizeOwner(string owner) =>
            hasUnqualified && string.Equals(owner, currentUser, StringComparison.OrdinalIgnoreCase) &&
            !explicitSchemas.Contains(owner, StringComparer.Ordinal)
                ? string.Empty
                : owner;

        static LiveTableObjects GetOrAdd(Dictionary<(string, string), LiveTableObjects> map, string schema, string table)
        {
            var key = (schema, table);
            if (!map.TryGetValue(key, out var objs))
            {
                objs = new LiveTableObjects();
                map[key] = objs;
            }
            return objs;
        }

        // 1. Primary keys
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT c.OWNER, c.TABLE_NAME, c.CONSTRAINT_NAME, cc.COLUMN_NAME
                FROM ALL_CONSTRAINTS c
                JOIN ALL_CONS_COLUMNS cc ON cc.OWNER = c.OWNER AND cc.CONSTRAINT_NAME = c.CONSTRAINT_NAME
                WHERE c.CONSTRAINT_TYPE = 'P'
                  AND {ownerFilter}
                ORDER BY c.OWNER, c.TABLE_NAME, cc.POSITION
                """;
            var pkCols = new Dictionary<(string Schema, string Table, string Name), List<string>>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var key = (NormalizeOwner(reader.GetString(0)), reader.GetString(1), reader.GetString(2));
                if (!pkCols.TryGetValue(key, out var cols))
                {
                    cols = [];
                    pkCols[key] = cols;
                }
                cols.Add(reader.GetString(3));
            }
            foreach (var ((schema, table, name), cols) in pkCols)
            {
                GetOrAdd(result, schema, table).PrimaryKey = new LivePrimaryKeyInfo(name, cols);
            }
        }

        // 2. Foreign keys
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT c.OWNER, c.TABLE_NAME, c.CONSTRAINT_NAME, cc.COLUMN_NAME,
                       r.OWNER, r.TABLE_NAME, rcc.COLUMN_NAME,
                       c.DELETE_RULE, c.VALIDATED
                FROM ALL_CONSTRAINTS c
                JOIN ALL_CONS_COLUMNS cc ON cc.OWNER = c.OWNER AND cc.CONSTRAINT_NAME = c.CONSTRAINT_NAME
                JOIN ALL_CONSTRAINTS r ON r.OWNER = c.R_OWNER AND r.CONSTRAINT_NAME = c.R_CONSTRAINT_NAME
                JOIN ALL_CONS_COLUMNS rcc ON rcc.OWNER = r.OWNER AND rcc.CONSTRAINT_NAME = r.CONSTRAINT_NAME AND rcc.POSITION = cc.POSITION
                WHERE c.CONSTRAINT_TYPE = 'R'
                  AND {ownerFilter}
                ORDER BY c.OWNER, c.TABLE_NAME, c.CONSTRAINT_NAME, cc.POSITION
                """;
            var fkMap = new Dictionary<(string Schema, string Table, string Name), (List<string> DepCols, string PrinSchema, string PrinTable, List<string> PrinCols, DbReferentialAction OnDelete, bool Validated)>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var key = (NormalizeOwner(reader.GetString(0)), reader.GetString(1), reader.GetString(2));
                if (!fkMap.TryGetValue(key, out var entry))
                {
                    var delRule = reader.IsDBNull(7) ? "NO ACTION" : reader.GetString(7);
                    var onDelete = delRule.ToUpperInvariant() switch
                    {
                        "CASCADE" => DbReferentialAction.Cascade,
                        "SET NULL" => DbReferentialAction.SetNull,
                        _ => DbReferentialAction.NoAction
                    };
                    var validated = !reader.IsDBNull(8) && string.Equals(reader.GetString(8), "VALIDATED", StringComparison.OrdinalIgnoreCase);
                    entry = ([], NormalizeOwner(reader.GetString(4)), reader.GetString(5), [], onDelete, validated);
                    fkMap[key] = entry;
                }
                entry.DepCols.Add(reader.GetString(3));
                entry.PrinCols.Add(reader.GetString(6));
            }
            foreach (var ((schema, table, name), entry) in fkMap)
            {
                GetOrAdd(result, schema, table).ForeignKeys[name] = new LiveForeignKeyInfo(
                    name, entry.DepCols, entry.PrinSchema, entry.PrinTable, entry.PrinCols, entry.OnDelete, entry.Validated);
            }
        }

        // 3. Indexes (excluding primary-key and LOB indexes)
        await using (var cmd = conn.CreateCommand())
        {
            var idxOwnerFilter = $"i.TABLE_OWNER IN ({string.Join(", ", owners.Select(o => $"'{EscapeLiteral(o)}'"))})";
            cmd.CommandText = $"""
                SELECT i.TABLE_OWNER, i.TABLE_NAME, i.INDEX_NAME, i.UNIQUENESS, ic.COLUMN_NAME
                FROM ALL_INDEXES i
                JOIN ALL_IND_COLUMNS ic ON ic.INDEX_OWNER = i.OWNER AND ic.INDEX_NAME = i.INDEX_NAME
                WHERE i.INDEX_TYPE <> 'LOB'
                  AND {idxOwnerFilter}
                  AND NOT EXISTS (
                      SELECT 1 FROM ALL_CONSTRAINTS pk
                      WHERE pk.OWNER = i.TABLE_OWNER
                        AND pk.TABLE_NAME = i.TABLE_NAME
                        AND pk.CONSTRAINT_TYPE = 'P'
                        AND pk.INDEX_NAME = i.INDEX_NAME
                  )
                ORDER BY i.TABLE_OWNER, i.TABLE_NAME, i.INDEX_NAME, ic.COLUMN_POSITION
                """;
            var idxMap = new Dictionary<(string Schema, string Table, string Name), (bool IsUnique, List<string> Cols)>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var key = (NormalizeOwner(reader.GetString(0)), reader.GetString(1), reader.GetString(2));
                if (!idxMap.TryGetValue(key, out var entry))
                {
                    var isUnique = string.Equals(reader.GetString(3), "UNIQUE", StringComparison.OrdinalIgnoreCase);
                    entry = (isUnique, []);
                    idxMap[key] = entry;
                }
                entry.Cols.Add(reader.GetString(4));
            }
            foreach (var ((schema, table, name), entry) in idxMap)
            {
                GetOrAdd(result, schema, table).Indexes[name] = new LiveIndexInfo(name, entry.Cols, entry.IsUnique, false);
            }
        }

        // 4. User-defined check constraints (excluding system-generated NOT NULL constraints)
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT c.OWNER, c.TABLE_NAME, c.CONSTRAINT_NAME, c.VALIDATED
                FROM ALL_CONSTRAINTS c
                WHERE c.CONSTRAINT_TYPE = 'C'
                  AND c.GENERATED = 'USER NAME'
                  AND {ownerFilter}
                """;
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var objs = GetOrAdd(result, NormalizeOwner(reader.GetString(0)), reader.GetString(1));
                var ckName = reader.GetString(2);
                var validated = !reader.IsDBNull(3) && string.Equals(reader.GetString(3), "VALIDATED", StringComparison.OrdinalIgnoreCase);
                objs.CheckConstraints[ckName] = new LiveCheckConstraintInfo(ckName, validated);
            }
        }

        return result;
    }
    public bool AreSqlTypesCompatible(string depSqlType, string prinSqlType) =>
        string.Equals(depSqlType, prinSqlType, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(NormalizeTypeName(depSqlType), NormalizeTypeName(prinSqlType), StringComparison.OrdinalIgnoreCase);

    internal static string NormalizeTypeName(string sqlType)
    {
        var normalized = sqlType.Trim().ToUpperInvariant()
            .Replace(", ", ",", StringComparison.Ordinal)
            .Replace(" CHAR)", ")", StringComparison.Ordinal)
            .Replace(" BYTE)", ")", StringComparison.Ordinal);

        if (normalized.EndsWith(",0)", StringComparison.Ordinal) &&
            normalized.StartsWith("NUMBER(", StringComparison.Ordinal))
        {
            normalized = normalized[..^3] + ")";
        }

        return normalized switch
        {
            "INT" or "INTEGER" => "NUMBER(38)",
            _ => normalized
        };
    }

    public string ResolveSequenceSqlType(Type clrType) => "NUMBER";

    public IEnumerable<string> SplitScriptStatements(string sql) =>
        SplitStatements(sql);

    public string FormatEmptyMigration(string migrationName) =>
        $"-- Empty migration: {migrationName}{Environment.NewLine}-- Add custom SQL here{Environment.NewLine}";

    public bool TryStripOuterTransaction(string sql, out string innerSql)
    {
        innerSql = sql;
        return false;
    }

    internal static IEnumerable<string> SplitStatements(string sql)
    {
        using var reader = new StringReader(sql);
        var current = new StringBuilder();
        var inPlSqlBlock = false;
        var inSingleQuote = false;
        var inBlockComment = false;

        while (reader.ReadLine() is { } rawLine)
        {
            var trimmed = rawLine.Trim();
            if (!inSingleQuote && !inBlockComment && (trimmed.StartsWith("--", StringComparison.Ordinal) || string.IsNullOrEmpty(trimmed)))
            {
                if (inPlSqlBlock)
                {
                    current.AppendLine(rawLine);
                }

                continue;
            }

            if (!inPlSqlBlock && !inSingleQuote && !inBlockComment && IsPlSqlBlockStart(current, trimmed))
            {
                inPlSqlBlock = true;
            }

            if (inPlSqlBlock)
            {
                if (!inSingleQuote && !inBlockComment && trimmed == "/")
                {
                    var block = current.ToString().Trim();
                    current.Clear();
                    inPlSqlBlock = false;
                    if (!string.IsNullOrWhiteSpace(block))
                    {
                        yield return block;
                    }
                }
                else
                {
                    UpdateQuoteAndCommentState(rawLine, ref inSingleQuote, ref inBlockComment);
                    current.AppendLine(rawLine);
                }
            }
            else
            {
                foreach (var completed in ConsumeNonPlSqlLine(rawLine, current, ref inSingleQuote, ref inBlockComment))
                {
                    yield return completed;
                }
            }
        }

        var tail = current.ToString().Trim();
        if (!string.IsNullOrWhiteSpace(tail))
        {
            yield return inPlSqlBlock ? tail : tail.TrimEnd(';').Trim();
        }
    }

    private static IEnumerable<string> ConsumeNonPlSqlLine(
        string line,
        StringBuilder current,
        ref bool inSingleQuote,
        ref bool inBlockComment)
    {
        var completed = new List<string>();
        var segmentStart = 0;

        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];

            if (inBlockComment)
            {
                if (c == '*' && i + 1 < line.Length && line[i + 1] == '/')
                {
                    inBlockComment = false;
                    i++;
                }

                continue;
            }

            if (inSingleQuote)
            {
                if (c == '\'')
                {
                    if (i + 1 < line.Length && line[i + 1] == '\'')
                    {
                        i++;
                    }
                    else
                    {
                        inSingleQuote = false;
                    }
                }

                continue;
            }

            if (c == '\'')
            {
                inSingleQuote = true;
            }
            else if (c == '-' && i + 1 < line.Length && line[i + 1] == '-')
            {
                current.Append(line, segmentStart, i - segmentStart);
                segmentStart = line.Length;
                break;
            }
            else if (c == '/' && i + 1 < line.Length && line[i + 1] == '*')
            {
                inBlockComment = true;
                i++;
            }
            else if (c == ';')
            {
                current.Append(line, segmentStart, i - segmentStart);
                var stmt = current.ToString().Trim();
                current.Clear();
                if (!string.IsNullOrWhiteSpace(stmt))
                {
                    completed.Add(stmt);
                }

                segmentStart = i + 1;
            }
        }

        if (segmentStart < line.Length)
        {
            current.Append(line, segmentStart, line.Length - segmentStart);
        }

        if (!inSingleQuote && !inBlockComment && string.IsNullOrWhiteSpace(current.ToString()))
        {
            current.Clear();
        }
        else if (current.Length > 0)
        {
            current.AppendLine();
        }

        return completed;
    }

    private static void UpdateQuoteAndCommentState(string line, ref bool inSingleQuote, ref bool inBlockComment)
    {
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];

            if (inBlockComment)
            {
                if (c == '*' && i + 1 < line.Length && line[i + 1] == '/')
                {
                    inBlockComment = false;
                    i++;
                }

                continue;
            }

            if (inSingleQuote)
            {
                if (c == '\'')
                {
                    if (i + 1 < line.Length && line[i + 1] == '\'')
                    {
                        i++;
                    }
                    else
                    {
                        inSingleQuote = false;
                    }
                }

                continue;
            }

            if (c == '\'')
            {
                inSingleQuote = true;
            }
            else if (c == '-' && i + 1 < line.Length && line[i + 1] == '-')
            {
                break;
            }
            else if (c == '/' && i + 1 < line.Length && line[i + 1] == '*')
            {
                inBlockComment = true;
                i++;
            }
        }
    }

    private static bool IsPlSqlBlockStart(StringBuilder current, string trimmedLine)
    {
        var rawCombined = current.Length == 0
            ? trimmedLine
            : $"{current} {trimmedLine}".Trim();
        var combined = Services.SqlDdlPatterns.StripComments(rawCombined).TrimStart();

        if (StartsWithKeyword(combined, "BEGIN") || StartsWithKeyword(combined, "DECLARE"))
        {
            return true;
        }

        if (!TryConsumeKeyword(combined, "CREATE", out var rest))
        {
            return false;
        }

        if (TryConsumeKeyword(rest, "OR", out var afterOr) &&
            TryConsumeKeyword(afterOr, "REPLACE", out var afterReplace))
        {
            rest = afterReplace;
        }

        return StartsWithKeyword(rest, "PROCEDURE") ||
               StartsWithKeyword(rest, "FUNCTION") ||
               StartsWithKeyword(rest, "TRIGGER") ||
               StartsWithKeyword(rest, "PACKAGE");
    }

    private static bool StartsWithKeyword(string text, string keyword) =>
        TryConsumeKeyword(text, keyword, out _);

    private static bool TryConsumeKeyword(string text, string keyword, out string rest)
    {
        if (text.StartsWith(keyword, StringComparison.OrdinalIgnoreCase) &&
            (text.Length == keyword.Length || !IsIdentifierChar(text[keyword.Length])))
        {
            rest = text[keyword.Length..].TrimStart();
            return true;
        }

        rest = text;
        return false;
    }

    private static bool IsIdentifierChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '$';

    public async Task<IAsyncDisposable?> AcquireLockAsync(
        DbConnection conn,
        DbMigratorOptions options,
        CancellationToken ct)
    {
        var lockId = ComputeLockId(options);
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(5);

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            await using var cmd = conn.CreateCommand();
            OracleCommandHelper.EnableBindByName(cmd);
            cmd.CommandText = """
                DECLARE
                    v_res INTEGER;
                BEGIN
                    v_res := DBMS_LOCK.REQUEST(
                        id                => :lockId,
                        lockmode          => 6,
                        timeout           => 1,
                        release_on_commit => FALSE
                    );
                    :res := v_res;
                END;
                """;

            var pId = cmd.CreateParameter();
            pId.ParameterName = "lockId";
            pId.DbType = DbType.Int32;
            pId.Value = lockId;
            cmd.Parameters.Add(pId);

            var pRes = cmd.CreateParameter();
            pRes.ParameterName = "res";
            pRes.DbType = DbType.Int32;
            pRes.Direction = ParameterDirection.Output;
            cmd.Parameters.Add(pRes);

            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            var res = Convert.ToInt32(pRes.Value, CultureInfo.InvariantCulture);
            switch (res)
            {
                case 0:
                case 4:
                    return new MigrationDialectRegistry.AsyncDisposableLock(() => ReleaseLockAsync(conn, lockId));
                case 1:
                    if (DateTimeOffset.UtcNow >= deadline)
                    {
                        throw new TimeoutException($"Timed out waiting for Oracle migration lock (id={lockId}).");
                    }

                    await Task.Delay(500, ct).ConfigureAwait(false);
                    break;
                case 2:
                    throw new InvalidOperationException($"Deadlock detected acquiring Oracle migration lock (id={lockId}).");
                default:
                    throw new InvalidOperationException($"DBMS_LOCK.REQUEST failed with code {res} (id={lockId}).");
            }
        }
    }

    public async Task EnsureHistoryTableAsync(
        DbConnection conn,
        DbMigratorOptions options,
        CancellationToken ct)
    {
        var table = Qualify(options.HistorySchema, DbMigratorConsts.HistoryTableName);
        var createSql = $"""
            CREATE TABLE {table} (
                "script_id" VARCHAR2(36) NOT NULL,
                "script_name" NVARCHAR2(512) NOT NULL,
                "checksum_sha256" VARCHAR2(64) NOT NULL,
                "applied_at" TIMESTAMP(7) WITH TIME ZONE DEFAULT SYSTIMESTAMP NOT NULL,
                CONSTRAINT "pk_{DbMigratorConsts.HistoryTableName}" PRIMARY KEY ("script_id")
            )
            """;

        await using var oracleCmd = conn.CreateCommand();
        oracleCmd.CommandText =
            $"BEGIN EXECUTE IMMEDIATE '{EscapeLiteral(createSql)}'; EXCEPTION WHEN OTHERS THEN IF SQLCODE != -955 THEN RAISE; END IF; END;";
        await oracleCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> HistoryTableExistsAsync(
        DbConnection conn,
        DbMigratorOptions options,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = string.IsNullOrWhiteSpace(options.HistorySchema)
            ? $"SELECT COUNT(*) FROM USER_TABLES WHERE TABLE_NAME = '{EscapeLiteral(DbMigratorConsts.HistoryTableName)}'"
            : $"SELECT COUNT(*) FROM ALL_TABLES WHERE OWNER = '{EscapeLiteral(options.HistorySchema)}' AND TABLE_NAME = '{EscapeLiteral(DbMigratorConsts.HistoryTableName)}'";

        var count = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        return count > 0;
    }

    public async Task RecordAppliedAsync(
        DbConnection conn,
        DbMigratorOptions options,
        Guid scriptId,
        string scriptName,
        string checksum,
        CancellationToken ct,
        DbTransaction? transaction = null)
    {
        var table = Qualify(options.HistorySchema, DbMigratorConsts.HistoryTableName);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        OracleCommandHelper.EnableBindByName(cmd);
        cmd.CommandText = $"""
            MERGE INTO {table} t
            USING (SELECT :id AS "script_id", :script AS "script_name", :sum AS "checksum_sha256" FROM DUAL) s
            ON (t."script_id" = s."script_id")
            WHEN NOT MATCHED THEN INSERT ("script_id", "script_name", "checksum_sha256")
            VALUES (s."script_id", s."script_name", s."checksum_sha256")
            """;

        var p1 = cmd.CreateParameter();
        p1.ParameterName = "id";
        p1.Value = scriptId.ToString("N");
        cmd.Parameters.Add(p1);

        var p2 = cmd.CreateParameter();
        p2.ParameterName = "script";
        p2.Value = scriptName;
        cmd.Parameters.Add(p2);

        var p3 = cmd.CreateParameter();
        p3.ParameterName = "sum";
        p3.Value = checksum;
        cmd.Parameters.Add(p3);

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<EfCoreHistoryReadResult> ReadEfCoreMigrationIdsAsync(
        DbConnection conn,
        string? schemaFilter,
        string? tableFilter,
        CancellationToken ct)
    {
        var historyTables = new List<(string Owner, string Table, string Column)>();
        await using (var discoverCmd = conn.CreateCommand())
        {
            var schemaPredicate = string.IsNullOrWhiteSpace(schemaFilter)
                ? "1 = 1"
                : "UPPER(t.OWNER) = UPPER(:schemaFilter)";
            var tablePredicate = string.IsNullOrWhiteSpace(tableFilter)
                ? "UPPER(t.TABLE_NAME) IN ('__EFMIGRATIONSHISTORY', '__EF_MIGRATIONS_HISTORY')"
                : "UPPER(t.TABLE_NAME) = UPPER(:tableFilter)";

            discoverCmd.CommandText = $"""
                SELECT t.OWNER, t.TABLE_NAME, c.COLUMN_NAME
                FROM ALL_TABLES t
                INNER JOIN ALL_TAB_COLUMNS c
                    ON c.OWNER = t.OWNER
                   AND c.TABLE_NAME = t.TABLE_NAME
                WHERE {schemaPredicate}
                  AND {tablePredicate}
                  AND UPPER(c.COLUMN_NAME) IN ('MIGRATIONID', 'MIGRATION_ID')
                ORDER BY t.OWNER, t.TABLE_NAME
                """;

            if (!string.IsNullOrWhiteSpace(schemaFilter))
            {
                var pSchema = discoverCmd.CreateParameter();
                pSchema.ParameterName = "schemaFilter";
                pSchema.Value = schemaFilter.Trim();
                discoverCmd.Parameters.Add(pSchema);
            }

            if (!string.IsNullOrWhiteSpace(tableFilter))
            {
                var pTable = discoverCmd.CreateParameter();
                pTable.ParameterName = "tableFilter";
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
            .Select(t => $"{t.Owner}.{t.Table}")
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (owner, table, column) in historyTables)
        {
            await using var readCmd = conn.CreateCommand();
            var quotedOwner = $"\"{owner.Replace("\"", "\"\"")}\"";
            var quotedTable = $"\"{table.Replace("\"", "\"\"")}\"";
            var quotedCol = $"\"{column.Replace("\"", "\"\"")}\"";
            readCmd.CommandText = $"SELECT {quotedCol} FROM {quotedOwner}.{quotedTable} ORDER BY {quotedCol}";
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
    public async Task<Dictionary<(string Schema, string Table), Dictionary<string, LiveColumnInfo>>> ReadLiveColumnsAsync(
        DbConnection conn,
        IReadOnlyList<(string RegistryName, TableSchema Table)> expectedTables,
        CancellationToken ct)
    {
        var result = new Dictionary<(string Schema, string Table), Dictionary<string, LiveColumnInfo>>();
        var hasUnqualified = expectedTables.Any(t => string.IsNullOrWhiteSpace(t.Table.Schema));
        var explicitSchemas = expectedTables
            .Where(t => !string.IsNullOrWhiteSpace(t.Table.Schema))
            .Select(t => t.Table.Schema!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (hasUnqualified)
        {
            var unqualifiedTables = expectedTables
                .Where(t => string.IsNullOrWhiteSpace(t.Table.Schema))
                .Select(t => t.Table.TableName)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = unqualifiedTables.Count is > 0 and <= 1000
                ? $"SELECT TABLE_NAME, COLUMN_NAME, NULLABLE, DATA_TYPE, CHAR_LENGTH, DATA_PRECISION, DATA_SCALE, DATA_LENGTH FROM USER_TAB_COLUMNS WHERE TABLE_NAME IN ({string.Join(", ", unqualifiedTables.Select(t => $"'{EscapeLiteral(t)}'"))})"
                : "SELECT TABLE_NAME, COLUMN_NAME, NULLABLE, DATA_TYPE, CHAR_LENGTH, DATA_PRECISION, DATA_SCALE, DATA_LENGTH FROM USER_TAB_COLUMNS";
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                MigrationDialectRegistry.AddLiveColumn(
                    result,
                    string.Empty,
                    reader.GetString(0),
                    reader.GetString(1),
                    string.Equals(reader.GetString(2), "Y", StringComparison.OrdinalIgnoreCase),
                    FormatOracleLiveType(reader, 3));
            }
        }

        foreach (var owner in explicitSchemas)
        {
            await using var cmd = conn.CreateCommand();
            OracleCommandHelper.EnableBindByName(cmd);
            cmd.CommandText = "SELECT OWNER, TABLE_NAME, COLUMN_NAME, NULLABLE, DATA_TYPE, CHAR_LENGTH, DATA_PRECISION, DATA_SCALE, DATA_LENGTH FROM ALL_TAB_COLUMNS WHERE OWNER = :owner";
            var p = cmd.CreateParameter();
            p.ParameterName = "owner";
            p.Value = owner;
            cmd.Parameters.Add(p);

            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                MigrationDialectRegistry.AddLiveColumn(
                    result,
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    string.Equals(reader.GetString(3), "Y", StringComparison.OrdinalIgnoreCase),
                    FormatOracleLiveType(reader, 4));
            }
        }

        return result;
    }

    private static string FormatOracleLiveType(DbDataReader reader, int dataTypeOrdinal)
    {
        var dataType = reader.GetString(dataTypeOrdinal);
        var charLen = reader.IsDBNull(dataTypeOrdinal + 1) ? (int?)null : Convert.ToInt32(reader.GetValue(dataTypeOrdinal + 1));
        var precision = reader.IsDBNull(dataTypeOrdinal + 2) ? (int?)null : Convert.ToInt32(reader.GetValue(dataTypeOrdinal + 2));
        var scale = reader.IsDBNull(dataTypeOrdinal + 3) ? (int?)null : Convert.ToInt32(reader.GetValue(dataTypeOrdinal + 3));
        var dataLen = reader.IsDBNull(dataTypeOrdinal + 4) ? (int?)null : Convert.ToInt32(reader.GetValue(dataTypeOrdinal + 4));

        if (dataType is "VARCHAR2" or "NVARCHAR2" or "CHAR" or "NCHAR" && charLen is > 0)
        {
            return $"{dataType}({charLen.Value})";
        }

        if (string.Equals(dataType, "RAW", StringComparison.OrdinalIgnoreCase) && dataLen is > 0)
        {
            return $"RAW({dataLen.Value})";
        }

        if (string.Equals(dataType, "NUMBER", StringComparison.OrdinalIgnoreCase) && precision.HasValue)
        {
            return scale is > 0
                ? $"NUMBER({precision.Value},{scale.Value})"
                : $"NUMBER({precision.Value})";
        }

        return dataType;
    }

    private static int ComputeLockId(DbMigratorOptions options)
    {
        var key = $"SharpPersistence.Migrator:{options.HistorySchema ?? "default"}.{DbMigratorConsts.HistoryTableName}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return BitConverter.ToInt32(hash, 0) & 0x3FFFFFFF;
    }

    public async Task<IAsyncDisposable?> ApplySessionTimeoutsAsync(
        DbConnection conn,
        MigrationExecutionOptions execution,
        bool isConcurrentStatement,
        CancellationToken ct)
    {
        if (execution.LockWaitTimeout is not { } lockTimeout)
        {
            return null;
        }

        var seconds = Math.Clamp((int)Math.Ceiling(lockTimeout.TotalSeconds), 1, 1_000_000);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"ALTER SESSION SET DDL_LOCK_TIMEOUT = {seconds.ToString(CultureInfo.InvariantCulture)}";
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return new AsyncDisposableAction(async () =>
        {
            try
            {
                await using var resetCmd = conn.CreateCommand();
                resetCmd.CommandText = "ALTER SESSION SET DDL_LOCK_TIMEOUT = 0";
                await resetCmd.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Session setting clears when the connection closes.
            }
        });
    }

    public bool IsLockTimeoutException(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current.Message.Contains("ORA-00054", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public Task<IReadOnlyList<DoctorCheckItem>> CheckPermissionsAsync(
        DbConnection conn,
        DatabasePermissionRequirements requirements,
        CancellationToken ct) =>
        OraclePermissionChecker.CheckAsync(conn, requirements, ct);

    public async Task<IReadOnlyList<DoctorCheckItem>> CheckServerFeatureCompatibilityAsync(
        DbConnection conn,
        IReadOnlyList<(IEntityRegistry Registry, DatabaseModel Model)> models,
        CancellationToken ct)
    {
        var items = new List<DoctorCheckItem>();
        string? compatibleParam = null;
        string? maxStringSize = null;

        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT NAME, VALUE FROM V$PARAMETER WHERE NAME IN ('compatible', 'max_string_size')";
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var name = reader.IsDBNull(0) ? null : reader.GetString(0);
                var val = reader.IsDBNull(1) ? null : reader.GetString(1);
                if (string.Equals(name, "compatible", StringComparison.OrdinalIgnoreCase))
                {
                    compatibleParam = val;
                }
                else if (string.Equals(name, "max_string_size", StringComparison.OrdinalIgnoreCase))
                {
                    maxStringSize = val;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (OraclePermissionChecker.IsPrivilegeOrMissingViewError(ex))
            {
                items.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    $"Unable to read Oracle V$PARAMETER ('compatible', 'max_string_size'): {ex.Message}",
                    Hint: """Grant SELECT ON SYS.V_$PARAMETER to the migration user: GRANT SELECT ON SYS.V_$PARAMETER TO "<user>";"""));
            }
            else
            {
                items.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    $"Failed to query Oracle V$PARAMETER ('compatible', 'max_string_size'): {ex.Message}"));
            }
        }

        items.AddRange(EvaluateServerFeatureCompatibility(
            compatibility,
            conn.ServerVersion,
            compatibleParam,
            maxStringSize,
            models));

        return items;
    }

    internal static IReadOnlyList<DoctorCheckItem> EvaluateServerFeatureCompatibility(
        OracleDbCompatibility configuredCompatibility,
        string? serverVersion,
        string? compatibleParameter,
        string? maxStringSize,
        IReadOnlyList<(IEntityRegistry Registry, DatabaseModel Model)> models)
    {
        var items = new List<DoctorCheckItem>();

        var hasServer = TryParseMajorMinor(serverVersion, out var serverMajor, out var serverMinor);
        var hasCompat = TryParseMajorMinor(compatibleParameter, out var compatMajor, out var compatMinor);

        int effectiveMajor;
        int effectiveMinor;
        if (hasServer && hasCompat)
        {
            if (compatMajor < serverMajor || (compatMajor == serverMajor && compatMinor < serverMinor))
            {
                effectiveMajor = compatMajor;
                effectiveMinor = compatMinor;
            }
            else
            {
                effectiveMajor = serverMajor;
                effectiveMinor = serverMinor;
            }
        }
        else if (hasCompat)
        {
            effectiveMajor = compatMajor;
            effectiveMinor = compatMinor;
        }
        else if (hasServer)
        {
            effectiveMajor = serverMajor;
            effectiveMinor = serverMinor;
        }
        else
        {
            effectiveMajor = 0;
            effectiveMinor = 0;
        }

        var versionSummary = BuildVersionSummary(serverVersion, compatibleParameter);

        if (effectiveMajor > 0)
        {
            var requiredMajor = configuredCompatibility switch
            {
                OracleDbCompatibility.Oracle19 => 19,
                OracleDbCompatibility.Oracle21 => 21,
                OracleDbCompatibility.Oracle23 => 23,
                _ => 19
            };

            if (effectiveMajor < requiredMajor)
            {
                var suggestedCompat = effectiveMajor >= 21
                    ? nameof(OracleDbCompatibility.Oracle21)
                    : nameof(OracleDbCompatibility.Oracle19);
                items.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    $"Configured Oracle compatibility is {configuredCompatibility} (requires Oracle {requiredMajor}+), but the connected database effective version is {effectiveMajor}.{effectiveMinor} ({versionSummary}).",
                    Hint: $"Use .UseSqlCompatibility(OracleDbCompatibility.{suggestedCompat}) or upgrade the Oracle database and its COMPATIBLE parameter to {requiredMajor}.0.0+."));
            }
        }

        var isStandardStringSize = string.Equals(maxStringSize?.Trim(), "STANDARD", StringComparison.OrdinalIgnoreCase);
        var maxIdentifierBytes = effectiveMajor > 0 && (effectiveMajor < 12 || (effectiveMajor == 12 && effectiveMinor < 2))
            ? 30
            : 128;

        foreach (var (registry, model) in models)
        {
            var regName = registry.GetType().Name;
            if (model.Sequences is not null)
            {
                foreach (var seq in model.Sequences)
                {
                    CheckIdentifierLength(regName, "Sequence", seq.Name, seq.Name, maxIdentifierBytes, versionSummary, items);
                }
            }

            foreach (var table in model.Tables)
            {
                CheckIdentifierLength(regName, "Table", table.TableName, table.QualifiedName, maxIdentifierBytes, versionSummary, items);

                if (table.PrimaryKey is not null)
                {
                    CheckIdentifierLength(regName, "Primary key", table.PrimaryKey.Name, $"{table.QualifiedName}.{table.PrimaryKey.Name}", maxIdentifierBytes, versionSummary, items);
                }

                foreach (var col in table.Columns)
                {
                    CheckIdentifierLength(regName, "Column", col.ColumnName, $"{table.QualifiedName}.{col.ColumnName}", maxIdentifierBytes, versionSummary, items);

                    var sqlType = col.SqlType?.Trim() ?? string.Empty;
                    if (effectiveMajor > 0)
                    {
                        if (effectiveMajor < 21 && string.Equals(sqlType, "JSON", StringComparison.OrdinalIgnoreCase))
                        {
                            items.Add(new DoctorCheckItem(
                                DoctorSeverity.Error,
                                $"[{regName}] Column '{table.QualifiedName}.{col.ColumnName}' uses native Oracle JSON type, which requires Oracle 21c+ ({versionSummary}).",
                                Hint: "Use CLOB/BLOB/VARCHAR2 with an IS JSON check constraint on Oracle 19c, or upgrade to Oracle 21c+."));
                        }

                        if (effectiveMajor < 23 && string.Equals(sqlType, "BOOLEAN", StringComparison.OrdinalIgnoreCase))
                        {
                            items.Add(new DoctorCheckItem(
                                DoctorSeverity.Error,
                                $"[{regName}] Column '{table.QualifiedName}.{col.ColumnName}' uses native Oracle BOOLEAN type, which requires Oracle 23ai+ ({versionSummary}).",
                                Hint: "Use NUMBER(1) on Oracle 19c/21c, or upgrade to Oracle 23ai+."));
                        }
                    }

                    if (isStandardStringSize && TryParseOracleTypeLength(sqlType, out var baseType, out var declaredLength))
                    {
                        if (string.Equals(baseType, "VARCHAR2", StringComparison.OrdinalIgnoreCase) && declaredLength > 4000)
                        {
                            items.Add(new DoctorCheckItem(
                                DoctorSeverity.Error,
                                $"[{regName}] Column '{table.QualifiedName}.{col.ColumnName}' declares {sqlType}, which exceeds the 4000-byte limit when MAX_STRING_SIZE = STANDARD (will fail with ORA-00910).",
                                Hint: "Use CLOB, reduce length to <= 4000, or enable MAX_STRING_SIZE = EXTENDED on the Oracle database."));
                        }
                        else if (string.Equals(baseType, "NVARCHAR2", StringComparison.OrdinalIgnoreCase) && declaredLength > 2000)
                        {
                            items.Add(new DoctorCheckItem(
                                DoctorSeverity.Error,
                                $"[{regName}] Column '{table.QualifiedName}.{col.ColumnName}' declares {sqlType}, which exceeds the 2000-character (4000-byte AL16UTF16) limit when MAX_STRING_SIZE = STANDARD (will fail with ORA-00910).",
                                Hint: "Use NCLOB, reduce length to <= 2000, or enable MAX_STRING_SIZE = EXTENDED on the Oracle database."));
                        }
                        else if (string.Equals(baseType, "RAW", StringComparison.OrdinalIgnoreCase) && declaredLength > 2000)
                        {
                            items.Add(new DoctorCheckItem(
                                DoctorSeverity.Error,
                                $"[{regName}] Column '{table.QualifiedName}.{col.ColumnName}' declares {sqlType}, which exceeds the 2000-byte limit when MAX_STRING_SIZE = STANDARD (will fail with ORA-00910).",
                                Hint: "Use BLOB, reduce length to <= 2000, or enable MAX_STRING_SIZE = EXTENDED on the Oracle database."));
                        }
                    }
                }

                foreach (var ix in table.Indexes)
                {
                    CheckIdentifierLength(regName, "Index", ix.Name, $"{table.QualifiedName}.{ix.Name}", maxIdentifierBytes, versionSummary, items);
                }

                foreach (var fk in table.ForeignKeys)
                {
                    CheckIdentifierLength(regName, "Foreign key", fk.Name, $"{table.QualifiedName}.{fk.Name}", maxIdentifierBytes, versionSummary, items);
                }

                foreach (var ck in table.CheckConstraints)
                {
                    CheckIdentifierLength(regName, "Check constraint", ck.Name, $"{table.QualifiedName}.{ck.Name}", maxIdentifierBytes, versionSummary, items);
                }
            }
        }

        return items;
    }

    private static void CheckIdentifierLength(
        string regName,
        string objectKind,
        string identifier,
        string displayLocation,
        int maxBytes,
        string versionSummary,
        List<DoctorCheckItem> items)
    {
        if (string.IsNullOrEmpty(identifier))
        {
            return;
        }

        var byteCount = Encoding.UTF8.GetByteCount(identifier);
        if (byteCount > maxBytes)
        {
            items.Add(new DoctorCheckItem(
                DoctorSeverity.Error,
                $"[{regName}] {objectKind} '{displayLocation}' is {byteCount} bytes, exceeding Oracle's {maxBytes}-byte identifier limit ({versionSummary}).",
                Hint: maxBytes == 30
                    ? "Shorten the identifier to <= 30 bytes or raise Oracle COMPATIBLE to 12.2.0+."
                    : "Shorten the identifier to <= 128 bytes."));
        }
    }

    private static string BuildVersionSummary(string? serverVersion, string? compatibleParameter)
    {
        var parts = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(serverVersion))
        {
            parts.Add($"server: {serverVersion.Trim()}");
        }

        if (!string.IsNullOrWhiteSpace(compatibleParameter))
        {
            parts.Add($"COMPATIBLE: {compatibleParameter.Trim()}");
        }

        return parts.Count > 0 ? string.Join(", ", parts) : "version unknown";
    }

    private static bool TryParseMajorMinor(string? versionText, out int major, out int minor)
    {
        major = 0;
        minor = 0;
        if (string.IsNullOrWhiteSpace(versionText))
        {
            return false;
        }

        var span = versionText.AsSpan().Trim();
        var i = 0;
        while (i < span.Length && !char.IsDigit(span[i]))
        {
            i++;
        }

        var startMajor = i;
        while (i < span.Length && char.IsDigit(span[i]))
        {
            i++;
        }

        if (i == startMajor || !int.TryParse(span[startMajor..i], NumberStyles.None, CultureInfo.InvariantCulture, out major))
        {
            return false;
        }

        if (i < span.Length && span[i] == '.')
        {
            i++;
            var startMinor = i;
            while (i < span.Length && char.IsDigit(span[i]))
            {
                i++;
            }

            if (i > startMinor)
            {
                int.TryParse(span[startMinor..i], NumberStyles.None, CultureInfo.InvariantCulture, out minor);
            }
        }

        return true;
    }

    private static bool TryParseOracleTypeLength(string sqlType, out string baseType, out int length)
    {
        baseType = string.Empty;
        length = 0;
        var openParen = sqlType.IndexOf('(');
        var closeParen = sqlType.IndexOf(')', openParen + 1);
        if (openParen <= 0 || closeParen <= openParen + 1)
        {
            return false;
        }

        baseType = sqlType[..openParen].Trim();
        var inner = sqlType[(openParen + 1)..closeParen].Trim();
        var spaceIdx = inner.IndexOf(' ');
        var numSpan = spaceIdx > 0 ? inner.AsSpan(0, spaceIdx) : inner.AsSpan();
        return int.TryParse(numSpan, NumberStyles.None, CultureInfo.InvariantCulture, out length);
    }

    private static async Task ReleaseLockAsync(DbConnection conn, int lockId)
    {
        try
        {
            await using var cmd = conn.CreateCommand();
            OracleCommandHelper.EnableBindByName(cmd);
            cmd.CommandText = """
                DECLARE
                    v_res INTEGER;
                BEGIN
                    v_res := DBMS_LOCK.RELEASE(id => :lockId);
                END;
                """;

            var pId = cmd.CreateParameter();
            pId.ParameterName = "lockId";
            pId.DbType = DbType.Int32;
            pId.Value = lockId;
            cmd.Parameters.Add(pId);

            await cmd.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Lock is automatically released when the Oracle session closes.
        }
    }
}

internal static class OracleCommandHelper
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, System.Reflection.PropertyInfo?> BindByNameCache = new();

    public static void EnableBindByName(DbCommand cmd)
    {
        var prop = BindByNameCache.GetOrAdd(cmd.GetType(), static type =>
        {
            var p = type.GetProperty("BindByName", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            return p is not null && p.CanWrite && p.PropertyType == typeof(bool) ? p : null;
        });

        prop?.SetValue(cmd, true);
    }
}
