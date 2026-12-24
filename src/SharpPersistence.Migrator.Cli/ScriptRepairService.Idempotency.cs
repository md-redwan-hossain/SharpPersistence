using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Cli.Ui;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Cli;

internal static partial class ScriptRepairService
{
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

    internal static bool IsAlreadyIdempotent(string sql, SqlDialect dialect)
    {
        var sanitized = SqlDdlPatterns.StripCommentsAndLiterals(sql, stripDollarQuoted: dialect != SqlDialect.PostgreSql).TrimStart();
        if (dialect == SqlDialect.PostgreSql)
        {
            if (sanitized.Contains("IF NOT EXISTS", StringComparison.OrdinalIgnoreCase) ||
                PgDropIfExistsRx().IsMatch(sanitized) ||
                PgNamedIdempotentArgRx().IsMatch(sanitized))
            {
                return true;
            }

            if (sanitized.StartsWith("DO ", StringComparison.OrdinalIgnoreCase) ||
                sanitized.StartsWith("DO$", StringComparison.OrdinalIgnoreCase) ||
                sanitized.StartsWith("DO\r", StringComparison.OrdinalIgnoreCase) ||
                sanitized.StartsWith("DO\n", StringComparison.OrdinalIgnoreCase))
            {
                return PgIdempotentGuardRx().IsMatch(sanitized);
            }

            return false;
        }

        if (sanitized.Contains("IF NOT EXISTS", StringComparison.OrdinalIgnoreCase) ||
            PgDropIfExistsRx().IsMatch(sanitized))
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

        var existsQuery = BuildPostgresExistsQuery(stmt.ObjectType, stmt.Schema, stmt.TableName, stmt.ObjectName);
        if (existsQuery is null)
        {
            return terminated;
        }

        var indented = IndentLines(terminated, "        ");
        var tag = ChooseDollarTag("sp_repair", indented, existsQuery);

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

        var countQuery = BuildOracleCountQuery(stmt.ObjectType, stmt.Schema, stmt.TableName, stmt.ObjectName, "v_count");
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

    internal static string EscapeSqlLiteral(string value) =>
        Dialects.SqlFormatHelper.EscapeLiteral(value);

    internal static string? BuildPostgresExistsQuery(string objectType, string? schema, string? tableName, string objectName)
    {
        static string PgMatch(string column, string rawValue)
        {
            var trimmed = rawValue.Trim();
            var lower = trimmed.ToLowerInvariant();
            return string.Equals(trimmed, lower, StringComparison.Ordinal)
                ? $"{column} = '{EscapeSqlLiteral(trimmed)}'"
                : $"{column} IN ('{EscapeSqlLiteral(trimmed)}', '{EscapeSqlLiteral(lower)}')";
        }

        var rawSchema = string.IsNullOrWhiteSpace(schema) ? "public" : schema.Trim();
        var rawTable = (tableName ?? string.Empty).Trim();
        var rawObj = objectName.Trim();

        return objectType switch
        {
            "Schema" =>
                $"SELECT 1 FROM information_schema.schemata WHERE {PgMatch("schema_name", rawObj)}",
            "Extension" =>
                $"SELECT 1 FROM pg_extension WHERE {PgMatch("extname", rawObj)}",
            "Table" =>
                $"SELECT 1 FROM information_schema.tables WHERE {PgMatch("table_schema", rawSchema)} AND {PgMatch("table_name", rawObj)}",
            "Column" =>
                $"SELECT 1 FROM information_schema.columns WHERE {PgMatch("table_schema", rawSchema)} AND {PgMatch("table_name", rawTable)} AND {PgMatch("column_name", rawObj)}",
            "Constraint" => string.IsNullOrEmpty(rawTable)
                ? $"SELECT 1 FROM pg_constraint c JOIN pg_namespace n ON n.oid = c.connamespace WHERE {PgMatch("n.nspname", rawSchema)} AND {PgMatch("c.conname", rawObj)}"
                : $"SELECT 1 FROM pg_constraint c JOIN pg_class cl ON cl.oid = c.conrelid JOIN pg_namespace n ON n.oid = cl.relnamespace WHERE {PgMatch("n.nspname", rawSchema)} AND {PgMatch("cl.relname", rawTable)} AND {PgMatch("c.conname", rawObj)}",
            "Index" =>
                $"SELECT 1 FROM pg_indexes WHERE {PgMatch("schemaname", rawSchema)} AND {PgMatch("indexname", rawObj)}",
            "Sequence" =>
                $"SELECT 1 FROM information_schema.sequences WHERE {PgMatch("sequence_schema", rawSchema)} AND {PgMatch("sequence_name", rawObj)}",
            "Type" =>
                $"SELECT 1 FROM pg_type t JOIN pg_namespace n ON n.oid = t.typnamespace WHERE {PgMatch("n.nspname", rawSchema)} AND {PgMatch("t.typname", rawObj)}",
            _ => null,
        };
    }

    internal static string? BuildOracleCountQuery(string objectType, string? schema, string? tableName, string objectName, string targetVar = "v_count")
    {
        static string OracleMatch(string column, string rawValue)
        {
            var trimmed = rawValue.Trim();
            var upper = trimmed.ToUpperInvariant();
            return string.Equals(trimmed, upper, StringComparison.Ordinal)
                ? $"{column} = '{EscapeSqlLiteral(trimmed)}'"
                : $"{column} IN ('{EscapeSqlLiteral(trimmed)}', '{EscapeSqlLiteral(upper)}')";
        }

        var rawSchema = schema?.Trim() ?? string.Empty;
        var rawTable = tableName?.Trim() ?? string.Empty;
        var rawObj = objectName.Trim();

        var ownerClause = string.IsNullOrEmpty(rawSchema) ? "OWNER = USER" : OracleMatch("OWNER", rawSchema);
        var seqOwnerClause = string.IsNullOrEmpty(rawSchema) ? "SEQUENCE_OWNER = USER" : OracleMatch("SEQUENCE_OWNER", rawSchema);

        return objectType switch
        {
            "Table" =>
                $"SELECT COUNT(*) INTO {targetVar} FROM ALL_TABLES WHERE {ownerClause} AND {OracleMatch("TABLE_NAME", rawObj)}",
            "Column" =>
                $"SELECT COUNT(*) INTO {targetVar} FROM ALL_TAB_COLUMNS WHERE {ownerClause} AND {OracleMatch("TABLE_NAME", rawTable)} AND {OracleMatch("COLUMN_NAME", rawObj)}",
            "Constraint" =>
                $"SELECT COUNT(*) INTO {targetVar} FROM ALL_CONSTRAINTS WHERE {ownerClause} AND {OracleMatch("CONSTRAINT_NAME", rawObj)}",
            "Index" =>
                $"SELECT COUNT(*) INTO {targetVar} FROM ALL_INDEXES WHERE {ownerClause} AND {OracleMatch("INDEX_NAME", rawObj)}",
            "Sequence" =>
                $"SELECT COUNT(*) INTO {targetVar} FROM ALL_SEQUENCES WHERE {seqOwnerClause} AND {OracleMatch("SEQUENCE_NAME", rawObj)}",
            "Type" =>
                $"SELECT COUNT(*) INTO {targetVar} FROM ALL_TYPES WHERE {ownerClause} AND {OracleMatch("TYPE_NAME", rawObj)}",
            _ => null,
        };
    }

    internal static string ChooseDollarTag(string prefix, params string[] contents)
    {
        var tag = "$$";
        var suffix = 0;
        while (contents.Any(c => c.Contains(tag, StringComparison.Ordinal)))
        {
            tag = suffix == 0 ? $"${prefix}$" : $"${prefix}_{suffix}$";
            suffix++;
        }

        return tag;
    }

    internal static string IndentLines(string text, string indent)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        return string.Join('\n', lines.Select(l => l.Length == 0 ? l : indent + l));
    }

    [GeneratedRegex(@"\A(?:\s|--[^\r\n]*(?:\r?\n|$)|/\*[\s\S]*?\*/)*CREATE\s+(?:UNIQUE\s+)?INDEX\s+CONCURRENTLY\s+", RegexOptions.IgnoreCase)]
    private static partial Regex CreateIndexConcurrentlyRx();

    [GeneratedRegex(@"\bDROP\s+(?:TABLE|INDEX(?:\s+CONCURRENTLY)?|SEQUENCE|TYPE|EXTENSION|SCHEMA|COLUMN|CONSTRAINT)\s+IF\s+EXISTS\b", RegexOptions.IgnoreCase)]
    private static partial Regex PgDropIfExistsRx();

    [GeneratedRegex(@"\b(?:if_not_exists|if_exists)\s*=>\s*TRUE\b", RegexOptions.IgnoreCase)]
    private static partial Regex PgNamedIdempotentArgRx();

    [GeneratedRegex(@"[^a-zA-Z0-9_\-]+")]
    private static partial Regex InvalidFileCharsRx();

    [GeneratedRegex(@"\b(?:pg_catalog|information_schema)\s*\.|\b(?:pg_class|pg_constraint|pg_type|exception)\b", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex PgIdempotentGuardRx();

    [GeneratedRegex(@"_+")]
    private static partial Regex MultiUnderscoreRx();
}
