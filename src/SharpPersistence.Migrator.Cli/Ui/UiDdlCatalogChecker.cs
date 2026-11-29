using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Cli.Ui;

internal static partial class UiDdlCatalogChecker
{
    public static IReadOnlyList<UiDdlStatementDto> ParseScriptDdls(string sql, SqlDialect dialect)
    {
        if (string.IsNullOrWhiteSpace(sql))
            return [];

        var statements = SplitTopLevelStatements(sql, dialect);
        var result = new List<UiDdlStatementDto>();

        foreach (var rawStmt in statements)
        {
            var trimmed = rawStmt.Trim();
            if (trimmed.Length == 0)
                continue;

            var noComments = SqlDdlPatterns.StripComments(trimmed).Trim();
            if (noComments.Length == 0 ||
                noComments.Equals("BEGIN", StringComparison.OrdinalIgnoreCase) ||
                noComments.Equals("BEGIN;", StringComparison.OrdinalIgnoreCase) ||
                noComments.Equals("COMMIT", StringComparison.OrdinalIgnoreCase) ||
                noComments.Equals("COMMIT;", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var execMatches = SqlDdlPatterns.ExecuteImmediate().Matches(noComments);
            if (execMatches.Count > 0)
            {
                foreach (Match em in execMatches)
                {
                    var innerRaw = em.Groups[1].Value.Replace("''", "'", StringComparison.Ordinal);
                    var innerSanitized = SqlDdlPatterns.StripCommentsAndLiterals(innerRaw).Trim();
                    if (innerSanitized.Length > 0 && TryParseDdl(innerSanitized, trimmed, result.Count, out var innerDto))
                    {
                        result.Add(innerDto);
                    }
                }

                continue;
            }

            if (TryExtractDoBlockBody(noComments, out var doBody))
            {
                var doSanitized = SqlDdlPatterns.StripCommentsAndLiterals(doBody, stripDollarQuoted: false);
                foreach (var part in doSanitized.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var candidate = StripPlPgSqlLeadIn(part);
                    if (candidate.Length > 0 && TryParseDdl(candidate, trimmed, result.Count, out var innerDto))
                    {
                        result.Add(innerDto);
                    }
                }

                continue;
            }

            var sanitized = SqlDdlPatterns.StripCommentsAndLiterals(noComments).Trim();
            if (sanitized.Length > 0 && TryParseDdl(sanitized, trimmed, result.Count, out var dto))
            {
                result.Add(dto);
            }
        }

        return result;
    }

    private static bool TryExtractDoBlockBody(string sql, out string body)
    {
        body = string.Empty;
        var span = sql.AsSpan().TrimStart();
        if (!span.StartsWith("DO", StringComparison.OrdinalIgnoreCase) ||
            span.Length < 4 ||
            !char.IsWhiteSpace(span[2]))
        {
            return false;
        }

        var rest = span[2..].TrimStart();
        if (rest.Length < 2 || rest[0] != '$')
        {
            return false;
        }

        var tagEnd = 1;
        while (tagEnd < rest.Length && rest[tagEnd] != '$')
        {
            var c = rest[tagEnd];
            if (!char.IsLetterOrDigit(c) && c != '_')
            {
                return false;
            }

            tagEnd++;
        }

        if (tagEnd >= rest.Length)
        {
            return false;
        }

        var tag = rest[..(tagEnd + 1)];
        var afterOpen = rest[(tagEnd + 1)..];
        var closeIdx = afterOpen.LastIndexOf(tag, StringComparison.Ordinal);
        if (closeIdx < 0)
        {
            return false;
        }

        body = afterOpen[..closeIdx].ToString();
        return true;
    }

    private static string StripPlPgSqlLeadIn(string statement)
    {
        var current = statement.Trim();
        while (current.Length > 0)
        {
            if (current.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase) &&
                current.Length > 5 && char.IsWhiteSpace(current[5]))
            {
                current = current[5..].TrimStart();
                continue;
            }

            if (current.StartsWith("IF ", StringComparison.OrdinalIgnoreCase) ||
                current.StartsWith("IF\t", StringComparison.OrdinalIgnoreCase) ||
                current.StartsWith("IF\r", StringComparison.OrdinalIgnoreCase) ||
                current.StartsWith("IF\n", StringComparison.OrdinalIgnoreCase))
            {
                var thenIdx = current.IndexOf("THEN", StringComparison.OrdinalIgnoreCase);
                if (thenIdx >= 0)
                {
                    current = current[(thenIdx + 4)..].TrimStart();
                    continue;
                }
            }

            if (current.StartsWith("ELSE", StringComparison.OrdinalIgnoreCase) &&
                current.Length > 4 && char.IsWhiteSpace(current[4]))
            {
                current = current[4..].TrimStart();
                continue;
            }

            if (current.StartsWith("END IF", StringComparison.OrdinalIgnoreCase))
            {
                current = current[6..].TrimStart();
                continue;
            }

            break;
        }

        return current;
    }

    private static bool TryParseDdl(string clean, string originalSql, int index, [NotNullWhen(true)] out UiDdlStatementDto? dto)
    {
        dto = null;
        Match m;

        if ((m = CreateSchemaRx().Match(clean)).Success)
        {
            var schemaName = Unquote(m.Groups[1].Value);
            dto = new UiDdlStatementDto(index, "CREATE", "Schema", schemaName, null, schemaName, schemaName, originalSql);
            return true;
        }

        if ((m = DropSchemaRx().Match(clean)).Success)
        {
            var schemaName = Unquote(m.Groups[1].Value);
            dto = new UiDdlStatementDto(index, "DROP", "Schema", schemaName, null, schemaName, schemaName, originalSql);
            return true;
        }

        if ((m = CreateTableRx().Match(clean)).Success)
        {
            var (schema, name) = SplitQualified(m.Groups[1].Value);
            dto = new UiDdlStatementDto(index, "CREATE", "Table", schema, name, name, FormatTarget(schema, name), originalSql);
            return true;
        }

        if ((m = DropTableRx().Match(clean)).Success)
        {
            var (schema, name) = SplitQualified(m.Groups[1].Value);
            dto = new UiDdlStatementDto(index, "DROP", "Table", schema, name, name, FormatTarget(schema, name), originalSql);
            return true;
        }

        if ((m = AddConstraintRx().Match(clean)).Success)
        {
            var (schema, table) = SplitQualified(m.Groups[1].Value);
            var con = Unquote(m.Groups[2].Value);
            dto = new UiDdlStatementDto(index, "ADD", "Constraint", schema, table, con, con, originalSql);
            return true;
        }

        if ((m = DropConstraintRx().Match(clean)).Success)
        {
            var (schema, table) = SplitQualified(m.Groups[1].Value);
            var con = Unquote(m.Groups[2].Value);
            dto = new UiDdlStatementDto(index, "DROP", "Constraint", schema, table, con, con, originalSql);
            return true;
        }

        if ((m = AddColumnRx().Match(clean)).Success)
        {
            var (schema, table) = SplitQualified(m.Groups[1].Value);
            var col = Unquote(m.Groups[2].Value);
            dto = new UiDdlStatementDto(index, "ADD", "Column", schema, table, col, $"{FormatTarget(schema, table)}.{col}", originalSql);
            return true;
        }

        if ((m = DropColumnRx().Match(clean)).Success)
        {
            var (schema, table) = SplitQualified(m.Groups[1].Value);
            var col = Unquote(m.Groups[2].Value);
            dto = new UiDdlStatementDto(index, "DROP", "Column", schema, table, col, $"{FormatTarget(schema, table)}.{col}", originalSql);
            return true;
        }

        if ((m = CreateIndexRx().Match(clean)).Success)
        {
            var (ixSchema, idx) = SplitQualified(m.Groups[1].Value);
            var (schema, table) = SplitQualified(m.Groups[2].Value);
            dto = new UiDdlStatementDto(index, "CREATE", "Index", ixSchema ?? schema, table, idx, idx, originalSql);
            return true;
        }

        if ((m = DropIndexRx().Match(clean)).Success)
        {
            var (schema, idx) = SplitQualified(m.Groups[1].Value);
            dto = new UiDdlStatementDto(index, "DROP", "Index", schema, null, idx, FormatTarget(schema, idx), originalSql);
            return true;
        }

        if ((m = CreateSequenceRx().Match(clean)).Success)
        {
            var (schema, seq) = SplitQualified(m.Groups[1].Value);
            dto = new UiDdlStatementDto(index, "CREATE", "Sequence", schema, null, seq, FormatTarget(schema, seq), originalSql);
            return true;
        }

        if ((m = DropSequenceRx().Match(clean)).Success)
        {
            var (schema, seq) = SplitQualified(m.Groups[1].Value);
            dto = new UiDdlStatementDto(index, "DROP", "Sequence", schema, null, seq, FormatTarget(schema, seq), originalSql);
            return true;
        }

        if ((m = CreateExtensionRx().Match(clean)).Success)
        {
            var ext = Unquote(m.Groups[1].Value);
            dto = new UiDdlStatementDto(index, "CREATE", "Extension", null, null, ext, ext, originalSql);
            return true;
        }

        if ((m = DropExtensionRx().Match(clean)).Success)
        {
            var ext = Unquote(m.Groups[1].Value);
            dto = new UiDdlStatementDto(index, "DROP", "Extension", null, null, ext, ext, originalSql);
            return true;
        }

        if ((m = CreateTypeRx().Match(clean)).Success)
        {
            var (schema, typeName) = SplitQualified(m.Groups[1].Value);
            dto = new UiDdlStatementDto(index, "CREATE", "Type", schema, null, typeName, FormatTarget(schema, typeName), originalSql);
            return true;
        }

        if ((m = DropTypeRx().Match(clean)).Success)
        {
            var (schema, typeName) = SplitQualified(m.Groups[1].Value);
            dto = new UiDdlStatementDto(index, "DROP", "Type", schema, null, typeName, FormatTarget(schema, typeName), originalSql);
            return true;
        }

        return false;
    }

    public static async Task<UiDdlCheckResultDto> CheckSingleAsync(
        DbMigratorOptions options,
        MigrationConnectionOpener opener,
        UiDdlCheckRequestDto req,
        CancellationToken ct)
    {
        DbConnection? conn = null;

        try
        {
            conn = await opener.OpenAsync(ct).ConfigureAwait(false);
            return await EvaluateObjectAsync(conn, options.Dialect, req, null, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var root = MigrationDoctor.UnwrapException(ex);
            return new UiDdlCheckResultDto(null, req.Target, false, false, root.Message, root.Message);
        }
        finally
        {
            if (conn is not null)
                await conn.DisposeAsync().ConfigureAwait(false);
        }
    }

    public static async Task<UiScriptLiveCheckDto> CheckScriptAsync(
        DbMigratorOptions options,
        MigrationConnectionOpener opener,
        string scriptId,
        string sql,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var statements = ParseScriptDdls(sql, options.Dialect);
        var historyStore = new MigrationHistoryStore(options);

        DbConnection? conn = null;

        try
        {
            conn = await opener.OpenAsync(ct).ConfigureAwait(false);

            bool? isApplied = null;
            if (Guid.TryParse(scriptId, out var parsedId) &&
                await historyStore.HistoryTableExistsAsync(conn, ct).ConfigureAwait(false))
            {
                isApplied = await CheckScriptAppliedAsync(conn, options, parsedId, ct).ConfigureAwait(false);
            }

            List<UiDdlCheckResultDto> results;
            if (options.Dialect == SqlDialect.PostgreSql && statements.Count > 1)
            {
                results = await EvaluatePostgresBatchAsync(conn, statements, ct).ConfigureAwait(false);
            }
            else if (options.Dialect == SqlDialect.Oracle && statements.Count > 1)
            {
                results = await EvaluateOracleBatchAsync(conn, statements, ct).ConfigureAwait(false);
            }
            else
            {
                results = new List<UiDdlCheckResultDto>(statements.Count);
                foreach (var stmt in statements)
                {
                    var req = new UiDdlCheckRequestDto(stmt.Action, stmt.ObjectType, stmt.Schema, stmt.TableName, stmt.ObjectName, stmt.Target);
                    results.Add(await EvaluateObjectAsync(conn, options.Dialect, req, stmt.Index, ct).ConfigureAwait(false));
                }
            }

            sw.Stop();
            return new UiScriptLiveCheckDto(scriptId, true, isApplied, sw.ElapsedMilliseconds, null, results);
        }
        catch (Exception ex)
        {
            sw.Stop();
            var root = MigrationDoctor.UnwrapException(ex);
            return new UiScriptLiveCheckDto(scriptId, false, null, sw.ElapsedMilliseconds, root.Message, []);
        }
        finally
        {
            if (conn is not null)
                await conn.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<bool> CheckScriptAppliedAsync(
        DbConnection conn,
        DbMigratorOptions options,
        Guid scriptId,
        CancellationToken ct)
    {
        var table = SqlFormatHelper.Qualify(options.HistorySchema, DbMigratorConsts.HistoryTableName);
        await using var cmd = conn.CreateCommand();
        if (options.Dialect == SqlDialect.Oracle)
        {
            OracleCommandHelper.EnableBindByName(cmd);
            cmd.CommandText = $"""SELECT COUNT(*) FROM {table} WHERE "script_id" = :id""";
            AddParam(cmd, "id", scriptId.ToString("N"));
            var count = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
            return count > 0;
        }

        cmd.CommandText = $"""SELECT EXISTS (SELECT 1 FROM {table} WHERE "script_id" = @id)""";
        AddParam(cmd, "@id", scriptId);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
    }

    private static async Task<UiDdlCheckResultDto> EvaluateObjectAsync(
        DbConnection conn,
        SqlDialect dialect,
        UiDdlCheckRequestDto req,
        int? index,
        CancellationToken ct)
    {
        var exists = dialect == SqlDialect.Oracle
            ? await CheckOracleExistsAsync(conn, req, ct).ConfigureAwait(false)
            : await CheckPostgresExistsAsync(conn, req, ct).ConfigureAwait(false);

        var isDrop = string.Equals(req.Action, "DROP", StringComparison.OrdinalIgnoreCase);
        var passed = isDrop ? !exists : exists;
        var detail = exists
            ? $"{req.ObjectType} '{req.Target}' exists in database."
            : $"{req.ObjectType} '{req.Target}' does not exist in database.";

        return new UiDdlCheckResultDto(index, req.Target, passed, exists, detail, null);
    }

    private static async Task<bool> CheckPostgresExistsAsync(DbConnection conn, UiDdlCheckRequestDto req, CancellationToken ct)
    {
        var schema = string.IsNullOrWhiteSpace(req.Schema) ? "public" : req.Schema;
        await using var cmd = conn.CreateCommand();

        switch (req.ObjectType)
        {
            case "Schema":
                cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_namespace WHERE nspname = @n)";
                AddParam(cmd, "@n", req.ObjectName);
                break;
            case "Table":
                cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @s AND c.relname = @n AND c.relkind IN ('r','p'))";
                AddParam(cmd, "@s", schema);
                AddParam(cmd, "@n", req.ObjectName);
                break;
            case "Column":
                cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_attribute a JOIN pg_catalog.pg_class c ON c.oid = a.attrelid JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @s AND c.relname = @t AND a.attname = @n AND a.attnum > 0 AND NOT a.attisdropped)";
                AddParam(cmd, "@s", schema);
                AddParam(cmd, "@t", req.TableName ?? string.Empty);
                AddParam(cmd, "@n", req.ObjectName);
                break;
            case "Index":
                cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @s AND c.relname = @n AND c.relkind IN ('i','I'))";
                AddParam(cmd, "@s", schema);
                AddParam(cmd, "@n", req.ObjectName);
                break;
            case "Constraint":
                cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_constraint con JOIN pg_catalog.pg_class c ON c.oid = con.conrelid JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @s AND c.relname = @t AND con.conname = @n)";
                AddParam(cmd, "@s", schema);
                AddParam(cmd, "@t", req.TableName ?? string.Empty);
                AddParam(cmd, "@n", req.ObjectName);
                break;
            case "Sequence":
                cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @s AND c.relname = @n AND c.relkind = 'S')";
                AddParam(cmd, "@s", schema);
                AddParam(cmd, "@n", req.ObjectName);
                break;
            case "Extension":
                cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_extension WHERE extname = @n)";
                AddParam(cmd, "@n", req.ObjectName);
                break;
            case "Type":
                cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_type t JOIN pg_catalog.pg_namespace n ON n.oid = t.typnamespace WHERE n.nspname = @s AND t.typname = @n)";
                AddParam(cmd, "@s", schema);
                AddParam(cmd, "@n", req.ObjectName);
                break;
            default:
                return false;
        }

        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
    }

    private static async Task<bool> CheckOracleExistsAsync(DbConnection conn, UiDdlCheckRequestDto req, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        OracleCommandHelper.EnableBindByName(cmd);
        var hasSchema = !string.IsNullOrWhiteSpace(req.Schema);

        switch (req.ObjectType)
        {
            case "Schema":
                cmd.CommandText = "SELECT COUNT(*) FROM ALL_USERS WHERE USERNAME = :n";
                AddParam(cmd, "n", req.ObjectName);
                break;
            case "Table":
                cmd.CommandText = hasSchema
                    ? "SELECT COUNT(*) FROM ALL_TABLES WHERE OWNER = :s AND TABLE_NAME = :n"
                    : "SELECT COUNT(*) FROM USER_TABLES WHERE TABLE_NAME = :n";
                if (hasSchema) AddParam(cmd, "s", req.Schema!);
                AddParam(cmd, "n", req.ObjectName);
                break;
            case "Column":
                cmd.CommandText = hasSchema
                    ? "SELECT COUNT(*) FROM ALL_TAB_COLUMNS WHERE OWNER = :s AND TABLE_NAME = :t AND COLUMN_NAME = :n"
                    : "SELECT COUNT(*) FROM USER_TAB_COLUMNS WHERE TABLE_NAME = :t AND COLUMN_NAME = :n";
                if (hasSchema) AddParam(cmd, "s", req.Schema!);
                AddParam(cmd, "t", req.TableName ?? string.Empty);
                AddParam(cmd, "n", req.ObjectName);
                break;
            case "Index":
                cmd.CommandText = hasSchema
                    ? "SELECT COUNT(*) FROM ALL_INDEXES WHERE OWNER = :s AND INDEX_NAME = :n"
                    : "SELECT COUNT(*) FROM USER_INDEXES WHERE INDEX_NAME = :n";
                if (hasSchema) AddParam(cmd, "s", req.Schema!);
                AddParam(cmd, "n", req.ObjectName);
                break;
            case "Constraint":
                cmd.CommandText = hasSchema
                    ? "SELECT COUNT(*) FROM ALL_CONSTRAINTS WHERE OWNER = :s AND TABLE_NAME = :t AND CONSTRAINT_NAME = :n"
                    : "SELECT COUNT(*) FROM USER_CONSTRAINTS WHERE TABLE_NAME = :t AND CONSTRAINT_NAME = :n";
                if (hasSchema) AddParam(cmd, "s", req.Schema!);
                AddParam(cmd, "t", req.TableName ?? string.Empty);
                AddParam(cmd, "n", req.ObjectName);
                break;
            case "Sequence":
                cmd.CommandText = hasSchema
                    ? "SELECT COUNT(*) FROM ALL_SEQUENCES WHERE SEQUENCE_OWNER = :s AND SEQUENCE_NAME = :n"
                    : "SELECT COUNT(*) FROM USER_SEQUENCES WHERE SEQUENCE_NAME = :n";
                if (hasSchema) AddParam(cmd, "s", req.Schema!);
                AddParam(cmd, "n", req.ObjectName);
                break;
            default:
                return false;
        }

        var count = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        return count > 0;
    }

    private static void AddParam(DbCommand cmd, string name, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }

    private static IEnumerable<string> SplitTopLevelStatements(string sql, SqlDialect dialect)
    {
        if (dialect == SqlDialect.Oracle)
        {
            foreach (var stmt in OracleMigrationDialect.SplitStatements(sql))
                yield return stmt;
            yield break;
        }

        // PostgreSQL: split on ';' outside single/double quotes (incl. E'...' escapes), comments, and $tag$ dollar-quoted blocks
        var sb = new StringBuilder();
        var inSingle = false;
        var isEscapeString = false;
        var inDouble = false;
        var inBlockComment = false;
        string? dollarTag = null;

        for (var i = 0; i < sql.Length; i++)
        {
            var c = sql[i];

            if (inBlockComment)
            {
                sb.Append(c);
                if (c == '*' && i + 1 < sql.Length && sql[i + 1] == '/')
                {
                    sb.Append('/');
                    inBlockComment = false;
                    i++;
                }

                continue;
            }

            if (dollarTag is not null)
            {
                if (c == '$' && sql.AsSpan(i).StartsWith(dollarTag, StringComparison.Ordinal))
                {
                    sb.Append(dollarTag);
                    i += dollarTag.Length - 1;
                    dollarTag = null;
                    continue;
                }

                sb.Append(c);
                continue;
            }

            if (inSingle)
            {
                sb.Append(c);
                if (isEscapeString && c == '\\' && i + 1 < sql.Length)
                {
                    sb.Append(sql[++i]);
                }
                else if (c == '\'')
                {
                    if (i + 1 < sql.Length && sql[i + 1] == '\'')
                    {
                        sb.Append('\'');
                        i++;
                    }
                    else
                    {
                        inSingle = false;
                        isEscapeString = false;
                    }
                }

                continue;
            }

            if (inDouble)
            {
                sb.Append(c);
                if (c == '"')
                {
                    if (i + 1 < sql.Length && sql[i + 1] == '"')
                    {
                        sb.Append('"');
                        i++;
                    }
                    else
                    {
                        inDouble = false;
                    }
                }

                continue;
            }

            if (c == '$')
            {
                var tagEnd = i + 1;
                while (tagEnd < sql.Length && (char.IsLetterOrDigit(sql[tagEnd]) || sql[tagEnd] == '_'))
                {
                    tagEnd++;
                }

                if (tagEnd < sql.Length && sql[tagEnd] == '$')
                {
                    dollarTag = sql[i..(tagEnd + 1)];
                    sb.Append(dollarTag);
                    i = tagEnd;
                    continue;
                }
            }

            if (c == '\'')
            {
                isEscapeString = i > 0 &&
                                 sql[i - 1] is 'e' or 'E' &&
                                 (i == 1 || !(char.IsLetterOrDigit(sql[i - 2]) || sql[i - 2] == '_'));
                inSingle = true;
                sb.Append(c);
                continue;
            }

            if (c == '"')
            {
                inDouble = true;
                sb.Append(c);
                continue;
            }

            if (!inSingle && !inDouble && c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                while (i < sql.Length && sql[i] != '\n')
                    sb.Append(sql[i++]);
                if (i < sql.Length) sb.Append(sql[i]);
                continue;
            }

            if (!inSingle && !inDouble && c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                inBlockComment = true;
                sb.Append("/*");
                i++;
                continue;
            }

            sb.Append(c);
            if (!inSingle && !inDouble && c == ';')
            {
                yield return sb.ToString();
                sb.Clear();
            }
        }

        if (sb.Length > 0)
            yield return sb.ToString();
    }

    private static (string? Schema, string Name) SplitQualified(string raw)
    {
        var inQuotes = false;
        for (var i = 0; i < raw.Length; i++)
        {
            var c = raw[i];
            if (c == '"')
            {
                if (inQuotes && i + 1 < raw.Length && raw[i + 1] == '"')
                {
                    i++;
                    continue;
                }

                inQuotes = !inQuotes;
            }
            else if (c == '.' && !inQuotes)
            {
                return (Unquote(raw[..i]), Unquote(raw[(i + 1)..]));
            }
        }

        return (null, Unquote(raw));
    }

    private static string Unquote(string raw)
    {
        var t = raw.Trim();
        return t.Length >= 2 && t[0] == '"' && t[^1] == '"'
            ? t[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal)
            : t;
    }

    private static async Task<List<UiDdlCheckResultDto>> EvaluatePostgresBatchAsync(
        DbConnection conn,
        IReadOnlyList<UiDdlStatementDto> statements,
        CancellationToken ct)
    {
        var schemaArr = statements
            .Select(s => string.IsNullOrWhiteSpace(s.Schema) ? "public" : s.Schema)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var existingSchemas = new HashSet<string>(StringComparer.Ordinal);
        var existingRelations = new HashSet<(string Schema, string Name, string Kind)>();
        var existingColumns = new HashSet<(string Schema, string Table, string Col)>();
        var existingConstraints = new HashSet<(string Schema, string Table, string Name)>();
        var existingExtensions = new HashSet<string>(StringComparer.Ordinal);
        var existingTypes = new HashSet<(string Schema, string Name)>();

        var schemaNames = statements.Where(s => s.ObjectType == "Schema").Select(s => s.ObjectName).Distinct(StringComparer.Ordinal).ToArray();
        if (schemaNames.Length > 0)
        {
            await using var cmd = conn.CreateCommand();
            AddParam(cmd, "@sn", schemaNames);
            cmd.CommandText = "SELECT nspname FROM pg_catalog.pg_namespace WHERE nspname = ANY(@sn)";
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) existingSchemas.Add(r.GetString(0));
        }

        var relNames = statements.Where(s => s.ObjectType is "Table" or "Index" or "Sequence").Select(s => s.ObjectName).Distinct(StringComparer.Ordinal).ToArray();
        if (relNames.Length > 0)
        {
            await using var cmd = conn.CreateCommand();
            AddParam(cmd, "@sc", schemaArr);
            AddParam(cmd, "@rl", relNames);
            cmd.CommandText = "SELECT n.nspname, c.relname, c.relkind::text FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = ANY(@sc) AND c.relname = ANY(@rl) AND c.relkind IN ('r','p','i','I','S')";
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) existingRelations.Add((r.GetString(0), r.GetString(1), r.GetString(2)));
        }

        var colStmts = statements.Where(s => s.ObjectType == "Column").ToList();
        if (colStmts.Count > 0)
        {
            await using var cmd = conn.CreateCommand();
            AddParam(cmd, "@sc", schemaArr);
            AddParam(cmd, "@tb", colStmts.Select(s => s.TableName ?? string.Empty).Distinct(StringComparer.Ordinal).ToArray());
            AddParam(cmd, "@cl", colStmts.Select(s => s.ObjectName).Distinct(StringComparer.Ordinal).ToArray());
            cmd.CommandText = "SELECT n.nspname, c.relname, a.attname FROM pg_catalog.pg_attribute a JOIN pg_catalog.pg_class c ON c.oid = a.attrelid JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = ANY(@sc) AND c.relname = ANY(@tb) AND a.attname = ANY(@cl) AND a.attnum > 0 AND NOT a.attisdropped";
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) existingColumns.Add((r.GetString(0), r.GetString(1), r.GetString(2)));
        }

        var conNames = statements.Where(s => s.ObjectType == "Constraint").Select(s => s.ObjectName).Distinct(StringComparer.Ordinal).ToArray();
        if (conNames.Length > 0)
        {
            await using var cmd = conn.CreateCommand();
            AddParam(cmd, "@sc", schemaArr);
            AddParam(cmd, "@cn", conNames);
            cmd.CommandText = "SELECT n.nspname, c.relname, con.conname FROM pg_catalog.pg_constraint con JOIN pg_catalog.pg_class c ON c.oid = con.conrelid JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = ANY(@sc) AND con.conname = ANY(@cn)";
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) existingConstraints.Add((r.GetString(0), r.GetString(1), r.GetString(2)));
        }

        var extNames = statements.Where(s => s.ObjectType == "Extension").Select(s => s.ObjectName).Distinct(StringComparer.Ordinal).ToArray();
        if (extNames.Length > 0)
        {
            await using var cmd = conn.CreateCommand();
            AddParam(cmd, "@ex", extNames);
            cmd.CommandText = "SELECT extname FROM pg_catalog.pg_extension WHERE extname = ANY(@ex)";
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) existingExtensions.Add(r.GetString(0));
        }

        var typeNames = statements.Where(s => s.ObjectType == "Type").Select(s => s.ObjectName).Distinct(StringComparer.Ordinal).ToArray();
        if (typeNames.Length > 0)
        {
            await using var cmd = conn.CreateCommand();
            AddParam(cmd, "@sc", schemaArr);
            AddParam(cmd, "@ty", typeNames);
            cmd.CommandText = "SELECT n.nspname, t.typname FROM pg_catalog.pg_type t JOIN pg_catalog.pg_namespace n ON n.oid = t.typnamespace WHERE n.nspname = ANY(@sc) AND t.typname = ANY(@ty)";
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) existingTypes.Add((r.GetString(0), r.GetString(1)));
        }

        var results = new List<UiDdlCheckResultDto>(statements.Count);
        foreach (var s in statements)
        {
            var sc = string.IsNullOrWhiteSpace(s.Schema) ? "public" : s.Schema;
            var exists = s.ObjectType switch
            {
                "Schema" => existingSchemas.Contains(s.ObjectName),
                "Table" => existingRelations.Contains((sc, s.ObjectName, "r")) || existingRelations.Contains((sc, s.ObjectName, "p")),
                "Index" => existingRelations.Contains((sc, s.ObjectName, "i")) || existingRelations.Contains((sc, s.ObjectName, "I")),
                "Sequence" => existingRelations.Contains((sc, s.ObjectName, "S")),
                "Column" => existingColumns.Contains((sc, s.TableName ?? string.Empty, s.ObjectName)),
                "Constraint" => existingConstraints.Contains((sc, s.TableName ?? string.Empty, s.ObjectName)),
                "Extension" => existingExtensions.Contains(s.ObjectName),
                "Type" => existingTypes.Contains((sc, s.ObjectName)),
                _ => false
            };

            results.Add(BuildCheckResult(s, exists));
        }

        return results;
    }

    private static async Task<List<UiDdlCheckResultDto>> EvaluateOracleBatchAsync(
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
                AddParam(cmd, pName, values[i]);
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
                _ => false
            };

            results.Add(BuildCheckResult(s, exists));
        }

        return results;
    }

    private static UiDdlCheckResultDto BuildCheckResult(UiDdlStatementDto s, bool exists)
    {
        var isDrop = string.Equals(s.Action, "DROP", StringComparison.OrdinalIgnoreCase);
        var passed = isDrop ? !exists : exists;
        var detail = exists
            ? $"{s.ObjectType} '{s.Target}' exists in database."
            : $"{s.ObjectType} '{s.Target}' does not exist in database.";
        return new UiDdlCheckResultDto(s.Index, s.Target, passed, exists, detail, null);
    }

    private static string FormatTarget(string? schema, string name) =>
        string.IsNullOrWhiteSpace(schema) ? name : $"{schema}.{name}";

    [GeneratedRegex(@"\A\s*CREATE\s+SCHEMA\s+(?:IF\s+NOT\s+EXISTS\s+)?(""(?:[^""]|"""")+""|\w+)", RegexOptions.IgnoreCase)]
    private static partial Regex CreateSchemaRx();

    [GeneratedRegex(@"\A\s*DROP\s+SCHEMA\s+(?:IF\s+EXISTS\s+)?(""(?:[^""]|"""")+""|\w+)", RegexOptions.IgnoreCase)]
    private static partial Regex DropSchemaRx();

    [GeneratedRegex(@"\A\s*CREATE\s+(?:UNLOGGED\s+)?TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?((?:""(?:[^""]|"""")+""|\w+)(?:\s*\.\s*(?:""(?:[^""]|"""")+""|\w+))?)", RegexOptions.IgnoreCase)]
    private static partial Regex CreateTableRx();

    [GeneratedRegex(@"\A\s*DROP\s+TABLE\s+(?:IF\s+EXISTS\s+)?((?:""(?:[^""]|"""")+""|\w+)(?:\s*\.\s*(?:""(?:[^""]|"""")+""|\w+))?)", RegexOptions.IgnoreCase)]
    private static partial Regex DropTableRx();

    [GeneratedRegex(@"\A\s*ALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?((?:""(?:[^""]|"""")+""|\w+)(?:\s*\.\s*(?:""(?:[^""]|"""")+""|\w+))?)\s+ADD\s+(?:COLUMN\s+(?:IF\s+NOT\s+EXISTS\s+)?|(?!(?:CONSTRAINT|PRIMARY|FOREIGN|UNIQUE|CHECK|EXCLUDE|SUPPLEMENTAL|PERIOD)\b)(?:IF\s+NOT\s+EXISTS\s+)?)(?:\(\s*)?(""(?:[^""]|"""")+""|\w+)", RegexOptions.IgnoreCase)]
    private static partial Regex AddColumnRx();

    [GeneratedRegex(@"\A\s*ALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?((?:""(?:[^""]|"""")+""|\w+)(?:\s*\.\s*(?:""(?:[^""]|"""")+""|\w+))?)\s+DROP\s+(?:COLUMN\s+)?(?:IF\s+EXISTS\s+)?(""(?:[^""]|"""")+""|\w+)", RegexOptions.IgnoreCase)]
    private static partial Regex DropColumnRx();

    [GeneratedRegex(@"\A\s*ALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?((?:""(?:[^""]|"""")+""|\w+)(?:\s*\.\s*(?:""(?:[^""]|"""")+""|\w+))?)\s+ADD\s+CONSTRAINT\s+(""(?:[^""]|"""")+""|\w+)", RegexOptions.IgnoreCase)]
    private static partial Regex AddConstraintRx();

    [GeneratedRegex(@"\A\s*ALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?((?:""(?:[^""]|"""")+""|\w+)(?:\s*\.\s*(?:""(?:[^""]|"""")+""|\w+))?)\s+DROP\s+CONSTRAINT\s+(?:IF\s+EXISTS\s+)?(""(?:[^""]|"""")+""|\w+)", RegexOptions.IgnoreCase)]
    private static partial Regex DropConstraintRx();

    [GeneratedRegex(@"\A\s*CREATE\s+(?:UNIQUE\s+)?INDEX\s+(?:CONCURRENTLY\s+)?(?:IF\s+NOT\s+EXISTS\s+)?((?:""(?:[^""]|"""")+""|\w+)(?:\s*\.\s*(?:""(?:[^""]|"""")+""|\w+))?)\s+ON\s+((?:""(?:[^""]|"""")+""|\w+)(?:\s*\.\s*(?:""(?:[^""]|"""")+""|\w+))?)", RegexOptions.IgnoreCase)]
    private static partial Regex CreateIndexRx();

    [GeneratedRegex(@"\A\s*DROP\s+INDEX\s+(?:CONCURRENTLY\s+)?(?:IF\s+EXISTS\s+)?((?:""(?:[^""]|"""")+""|\w+)(?:\s*\.\s*(?:""(?:[^""]|"""")+""|\w+))?)", RegexOptions.IgnoreCase)]
    private static partial Regex DropIndexRx();

    [GeneratedRegex(@"\A\s*CREATE\s+(?:OR\s+REPLACE\s+)?SEQUENCE\s+(?:IF\s+NOT\s+EXISTS\s+)?((?:""(?:[^""]|"""")+""|\w+)(?:\s*\.\s*(?:""(?:[^""]|"""")+""|\w+))?)", RegexOptions.IgnoreCase)]
    private static partial Regex CreateSequenceRx();

    [GeneratedRegex(@"\A\s*DROP\s+SEQUENCE\s+(?:IF\s+EXISTS\s+)?((?:""(?:[^""]|"""")+""|\w+)(?:\s*\.\s*(?:""(?:[^""]|"""")+""|\w+))?)", RegexOptions.IgnoreCase)]
    private static partial Regex DropSequenceRx();

    [GeneratedRegex(@"\A\s*CREATE\s+EXTENSION\s+(?:IF\s+NOT\s+EXISTS\s+)?(""(?:[^""]|"""")+""|\w+)", RegexOptions.IgnoreCase)]
    private static partial Regex CreateExtensionRx();

    [GeneratedRegex(@"\A\s*DROP\s+EXTENSION\s+(?:IF\s+EXISTS\s+)?(""(?:[^""]|"""")+""|\w+)", RegexOptions.IgnoreCase)]
    private static partial Regex DropExtensionRx();

    [GeneratedRegex(@"\A\s*CREATE\s+TYPE\s+((?:""(?:[^""]|"""")+""|\w+)(?:\s*\.\s*(?:""(?:[^""]|"""")+""|\w+))?)", RegexOptions.IgnoreCase)]
    private static partial Regex CreateTypeRx();

    [GeneratedRegex(@"\A\s*DROP\s+TYPE\s+(?:IF\s+EXISTS\s+)?((?:""(?:[^""]|"""")+""|\w+)(?:\s*\.\s*(?:""(?:[^""]|"""")+""|\w+))?)", RegexOptions.IgnoreCase)]
    private static partial Regex DropTypeRx();
}
