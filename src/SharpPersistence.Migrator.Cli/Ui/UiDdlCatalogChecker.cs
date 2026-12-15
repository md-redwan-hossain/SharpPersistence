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
    public static IReadOnlyList<UiDdlStatementDto> ParseScriptDdls(
        string sql,
        SqlDialect dialect,
        bool includeRenames = false)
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
                var useInnerSql = execMatches.Count > 1;
                foreach (Match em in execMatches)
                {
                    var innerRaw = em.Groups[1].Value.Replace("''", "'", StringComparison.Ordinal).Trim();
                    var innerSanitized = SqlDdlPatterns.StripCommentsAndLiterals(innerRaw).Trim();
                    if (innerSanitized.Length > 0)
                    {
                        var orig = useInnerSql ? innerRaw : trimmed;
                        AppendParsedDdls(innerSanitized, orig, result, includeRenames, dialect);
                    }
                }

                continue;
            }

            if (TryExtractDoBlockBody(noComments, out var doBody))
            {
                var doParts = SplitDoBodyStatements(doBody);
                var innerMatches = new List<(string Sanitized, string Raw)>();
                foreach (var rawPart in doParts)
                {
                    var sanitizedPart = SqlDdlPatterns.StripCommentsAndLiterals(rawPart, stripDollarQuoted: false).Trim();
                    var candidate = StripPlPgSqlLeadIn(sanitizedPart);
                    var rawCandidate = StripPlPgSqlLeadIn(rawPart);
                    if (candidate.Length > 0)
                    {
                        innerMatches.Add((candidate, rawCandidate.Length > 0 ? rawCandidate : trimmed));
                    }
                }

                var useInnerSql = innerMatches.Count > 1;
                foreach (var (candidate, rawCandidate) in innerMatches)
                {
                    AppendParsedDdls(candidate, useInnerSql ? rawCandidate : trimmed, result, includeRenames, dialect);
                }

                continue;
            }

            var sanitized = SqlDdlPatterns.StripCommentsAndLiterals(noComments).Trim();
            if (sanitized.Length > 0)
            {
                AppendParsedDdls(sanitized, trimmed, result, includeRenames, dialect);
            }
        }

        return result;
    }

    private static List<string> SplitDoBodyStatements(string body)
    {
        var results = new List<string>();
        var current = new StringBuilder();
        var depth = 0;
        var inSingle = false;
        var inDouble = false;
        var inLineComment = false;
        var blockCommentDepth = 0;
        for (var i = 0; i < body.Length; i++)
        {
            var c = body[i];
            if (inLineComment)
            {
                if (c == '\n')
                {
                    inLineComment = false;
                    current.Append(c);
                }
                continue;
            }

            if (blockCommentDepth > 0)
            {
                if (c == '/' && i + 1 < body.Length && body[i + 1] == '*')
                {
                    blockCommentDepth++;
                    i++;
                }
                else if (c == '*' && i + 1 < body.Length && body[i + 1] == '/')
                {
                    blockCommentDepth--;
                    i++;
                    if (blockCommentDepth == 0) current.Append(' ');
                }
                continue;
            }

            if (inSingle)
            {
                current.Append(c);
                if (c == '\'' && (i + 1 >= body.Length || body[i + 1] != '\'')) inSingle = false;
                else if (c == '\'') current.Append(body[++i]);
                continue;
            }

            if (inDouble)
            {
                current.Append(c);
                if (c == '"' && (i + 1 >= body.Length || body[i + 1] != '"')) inDouble = false;
                else if (c == '"') current.Append(body[++i]);
                continue;
            }

            if (c == '-' && i + 1 < body.Length && body[i + 1] == '-')
            {
                inLineComment = true;
                i++;
                continue;
            }

            if (c == '/' && i + 1 < body.Length && body[i + 1] == '*')
            {
                blockCommentDepth = 1;
                i++;
                continue;
            }

            if (c == '\'') { inSingle = true; current.Append(c); continue; }
            if (c == '"') { inDouble = true; current.Append(c); continue; }
            if (c == '(') { depth++; current.Append(c); continue; }
            if (c == ')') { depth = Math.Max(0, depth - 1); current.Append(c); continue; }

            if (c == ';' && depth == 0)
            {
                var stmt = current.ToString().Trim();
                current.Clear();
                if (stmt.Length > 0) results.Add(stmt);
                continue;
            }

            current.Append(c);
        }

        var tail = current.ToString().Trim();
        if (tail.Length > 0) results.Add(tail);
        return results;
    }

    private static void AppendParsedDdls(
        string clean,
        string originalSql,
        List<UiDdlStatementDto> output,
        bool includeRenames,
        SqlDialect dialect)
    {
        if (TryAppendAlterTableClauses(clean, originalSql, output, dialect))
        {
            return;
        }

        if (TryParseDdl(clean, originalSql, output.Count, includeRenames, dialect, out var single))
        {
            output.Add(single);
        }
    }

    private static bool TryAppendAlterTableClauses(
        string clean,
        string originalSql,
        List<UiDdlStatementDto> output,
        SqlDialect dialect)
    {
        var alterMatch = AlterTableHeaderRx().Match(clean);
        if (!alterMatch.Success)
        {
            return false;
        }

        var (schema, table) = SplitQualified(alterMatch.Groups[1].Value, dialect);
        var remainder = clean[alterMatch.Length..].Trim();
        if (remainder.Length == 0)
        {
            return false;
        }

        var header = clean[..alterMatch.Length].TrimEnd();
        var rawClauses = SplitTopLevelCommas(remainder);
        var hasMultipleClauses = rawClauses.Count > 1;
        var initialCount = output.Count;
        foreach (var rawClause in rawClauses)
        {
            var clause = rawClause.Trim();
            if (clause.Length == 0)
            {
                continue;
            }

            var clauseSql = hasMultipleClauses ? $"{header} {clause.TrimEnd(';')};" : originalSql;

            if (AlterAddConstraintClauseRx().Match(clause) is { Success: true } addConMatch)
            {
                var con = Unquote(addConMatch.Groups[1].Value, dialect);
                output.Add(new UiDdlStatementDto(output.Count, "ADD", "Constraint", schema, table, con, con, clauseSql));
                continue;
            }

            if (AlterDropConstraintClauseRx().Match(clause) is { Success: true } dropConMatch)
            {
                var con = Unquote(dropConMatch.Groups[1].Value, dialect);
                output.Add(new UiDdlStatementDto(output.Count, "DROP", "Constraint", schema, table, con, con, clauseSql));
                continue;
            }

            if (AlterAddParenClauseRx().IsMatch(clause))
            {
                AppendParenthesizedColumns(header, clause, "ADD", schema, table, clauseSql, output, dialect);
                continue;
            }

            if (MultiAddClauseRx().Match(clause) is { Success: true } addColMatch)
            {
                var col = Unquote(addColMatch.Groups[1].Value, dialect);
                if (!IsConstraintKeyword(col))
                {
                    output.Add(new UiDdlStatementDto(
                        output.Count,
                        "ADD",
                        "Column",
                        schema,
                        table,
                        col,
                        $"{FormatTarget(schema, table)}.{col}",
                        clauseSql));
                }

                continue;
            }

            if (AlterDropParenClauseRx().IsMatch(clause))
            {
                AppendParenthesizedColumns(header, clause, "DROP", schema, table, clauseSql, output, dialect);
                continue;
            }

            if (AlterDropColumnClauseRx().Match(clause) is { Success: true } dropColMatch)
            {
                var col = Unquote(dropColMatch.Groups[1].Value, dialect);
                if (!IsConstraintKeyword(col))
                {
                    output.Add(new UiDdlStatementDto(
                        output.Count,
                        "DROP",
                        "Column",
                        schema,
                        table,
                        col,
                        $"{FormatTarget(schema, table)}.{col}",
                        clauseSql));
                }
            }
        }

        return output.Count > initialCount;
    }

    private static void AppendParenthesizedColumns(
        string alterHeader,
        string clause,
        string action,
        string? schema,
        string table,
        string originalSql,
        List<UiDdlStatementDto> output,
        SqlDialect dialect)
    {
        var openParen = clause.IndexOf('(');
        if (openParen < 0)
        {
            return;
        }

        var closeParen = FindMatchingParen(clause, openParen);
        if (closeParen <= openParen + 1)
        {
            return;
        }

        var items = SplitTopLevelCommas(clause[(openParen + 1)..closeParen]);
        var hasMultipleItems = items.Count > 1;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var nameMatch = LeadingIdentRx().Match(item);
            if (!nameMatch.Success)
            {
                continue;
            }

            var col = Unquote(nameMatch.Groups[1].Value, dialect);
            if (!IsConstraintKeyword(col) && seen.Add(col))
            {
                var itemSql = hasMultipleItems ? $"{alterHeader} {action} ({item.Trim()});" : originalSql;
                output.Add(new UiDdlStatementDto(
                    output.Count,
                    action,
                    "Column",
                    schema,
                    table,
                    col,
                    $"{FormatTarget(schema, table)}.{col}",
                    itemSql));
            }
        }
    }

    private static bool IsConstraintKeyword(string ident) =>
        ident.Equals("CONSTRAINT", StringComparison.OrdinalIgnoreCase) ||
        ident.Equals("PRIMARY", StringComparison.OrdinalIgnoreCase) ||
        ident.Equals("FOREIGN", StringComparison.OrdinalIgnoreCase) ||
        ident.Equals("UNIQUE", StringComparison.OrdinalIgnoreCase) ||
        ident.Equals("CHECK", StringComparison.OrdinalIgnoreCase) ||
        ident.Equals("EXCLUDE", StringComparison.OrdinalIgnoreCase) ||
        ident.Equals("SUPPLEMENTAL", StringComparison.OrdinalIgnoreCase) ||
        ident.Equals("PERIOD", StringComparison.OrdinalIgnoreCase);

    private static int FindMatchingParen(string text, int openIndex)
    {
        var depth = 0;
        var inDouble = false;
        for (var i = openIndex; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '"') { inDouble = !inDouble; continue; }
            if (inDouble) continue;
            if (c == '(') depth++;
            else if (c == ')')
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }

    private static List<string> SplitTopLevelCommas(string text)
    {
        var list = new List<string>();
        var depth = 0;
        var inDouble = false;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '"') { inDouble = !inDouble; continue; }
            if (inDouble) continue;
            if (c == '(') depth++;
            else if (c == ')') depth = Math.Max(0, depth - 1);
            else if (c == ',' && depth == 0)
            {
                list.Add(text[start..i].Trim());
                start = i + 1;
            }
        }
        if (start < text.Length)
        {
            list.Add(text[start..].Trim());
        }
        return list;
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
                var thenMatch = ThenKeywordRx().Match(current);
                if (thenMatch.Success)
                {
                    current = current[(thenMatch.Index + thenMatch.Length)..].TrimStart();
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

    private static bool TryParseDdl(
        string clean,
        string originalSql,
        int index,
        bool includeRenames,
        SqlDialect dialect,
        [NotNullWhen(true)] out UiDdlStatementDto? dto)
    {
        dto = null;
        Match m;

        if ((m = CreateSchemaRx().Match(clean)).Success)
        {
            var schemaName = Unquote(m.Groups[1].Value, dialect);
            dto = new UiDdlStatementDto(index, "CREATE", "Schema", schemaName, null, schemaName, schemaName, originalSql);
            return true;
        }

        if ((m = DropSchemaRx().Match(clean)).Success)
        {
            var schemaName = Unquote(m.Groups[1].Value, dialect);
            dto = new UiDdlStatementDto(index, "DROP", "Schema", schemaName, null, schemaName, schemaName, originalSql);
            return true;
        }

        if ((m = CreateTableRx().Match(clean)).Success)
        {
            var (schema, name) = SplitQualified(m.Groups[1].Value, dialect);
            dto = new UiDdlStatementDto(index, "CREATE", "Table", schema, name, name, FormatTarget(schema, name), originalSql);
            return true;
        }

        if ((m = DropTableRx().Match(clean)).Success)
        {
            var (schema, name) = SplitQualified(m.Groups[1].Value, dialect);
            dto = new UiDdlStatementDto(index, "DROP", "Table", schema, name, name, FormatTarget(schema, name), originalSql);
            return true;
        }

        if ((m = AddConstraintRx().Match(clean)).Success)
        {
            var (schema, table) = SplitQualified(m.Groups[1].Value, dialect);
            var con = Unquote(m.Groups[2].Value, dialect);
            dto = new UiDdlStatementDto(index, "ADD", "Constraint", schema, table, con, con, originalSql);
            return true;
        }

        if ((m = DropConstraintRx().Match(clean)).Success)
        {
            var (schema, table) = SplitQualified(m.Groups[1].Value, dialect);
            var con = Unquote(m.Groups[2].Value, dialect);
            dto = new UiDdlStatementDto(index, "DROP", "Constraint", schema, table, con, con, originalSql);
            return true;
        }

        if ((m = DropColumnRx().Match(clean)).Success)
        {
            var (schema, table) = SplitQualified(m.Groups[1].Value, dialect);
            var col = Unquote(m.Groups[2].Value, dialect);
            dto = new UiDdlStatementDto(index, "DROP", "Column", schema, table, col, $"{FormatTarget(schema, table)}.{col}", originalSql);
            return true;
        }

        if ((m = CreateIndexRx().Match(clean)).Success)
        {
            var (ixSchema, idx) = SplitQualified(m.Groups[1].Value, dialect);
            var (schema, table) = SplitQualified(m.Groups[2].Value, dialect);
            dto = new UiDdlStatementDto(index, "CREATE", "Index", ixSchema ?? schema, table, idx, idx, originalSql);
            return true;
        }

        if ((m = DropIndexRx().Match(clean)).Success)
        {
            var (schema, idx) = SplitQualified(m.Groups[1].Value, dialect);
            dto = new UiDdlStatementDto(index, "DROP", "Index", schema, null, idx, FormatTarget(schema, idx), originalSql);
            return true;
        }

        if ((m = CreateSequenceRx().Match(clean)).Success)
        {
            var (schema, seq) = SplitQualified(m.Groups[1].Value, dialect);
            dto = new UiDdlStatementDto(index, "CREATE", "Sequence", schema, null, seq, FormatTarget(schema, seq), originalSql);
            return true;
        }

        if ((m = DropSequenceRx().Match(clean)).Success)
        {
            var (schema, seq) = SplitQualified(m.Groups[1].Value, dialect);
            dto = new UiDdlStatementDto(index, "DROP", "Sequence", schema, null, seq, FormatTarget(schema, seq), originalSql);
            return true;
        }

        if ((m = CreateExtensionRx().Match(clean)).Success)
        {
            var ext = Unquote(m.Groups[1].Value, dialect);
            dto = new UiDdlStatementDto(index, "CREATE", "Extension", null, null, ext, ext, originalSql);
            return true;
        }

        if ((m = DropExtensionRx().Match(clean)).Success)
        {
            var ext = Unquote(m.Groups[1].Value, dialect);
            dto = new UiDdlStatementDto(index, "DROP", "Extension", null, null, ext, ext, originalSql);
            return true;
        }

        if ((m = CreateTypeRx().Match(clean)).Success)
        {
            var (schema, typeName) = SplitQualified(m.Groups[1].Value, dialect);
            dto = new UiDdlStatementDto(index, "CREATE", "Type", schema, null, typeName, FormatTarget(schema, typeName), originalSql);
            return true;
        }

        if ((m = DropTypeRx().Match(clean)).Success)
        {
            var (schema, typeName) = SplitQualified(m.Groups[1].Value, dialect);
            dto = new UiDdlStatementDto(index, "DROP", "Type", schema, null, typeName, FormatTarget(schema, typeName), originalSql);
            return true;
        }

        if (includeRenames)
        {
            if ((m = RenameColumnRx().Match(clean)).Success)
            {
                var (schema, table) = SplitQualified(m.Groups[1].Value, dialect);
                var oldCol = Unquote(m.Groups[2].Value, dialect);
                var newCol = Unquote(m.Groups[3].Value, dialect);
                dto = new UiDdlStatementDto(index, "RENAME", "Column", schema, table, oldCol, $"{FormatTarget(schema, table)}.{oldCol}", originalSql, newCol);
                return true;
            }

            if ((m = RenameConstraintRx().Match(clean)).Success)
            {
                var (schema, table) = SplitQualified(m.Groups[1].Value, dialect);
                var oldCon = Unquote(m.Groups[2].Value, dialect);
                var newCon = Unquote(m.Groups[3].Value, dialect);
                dto = new UiDdlStatementDto(index, "RENAME", "Constraint", schema, table, oldCon, oldCon, originalSql, newCon);
                return true;
            }

            if ((m = RenameTableRx().Match(clean)).Success)
            {
                var (schema, oldTable) = SplitQualified(m.Groups[1].Value, dialect);
                var newTable = Unquote(m.Groups[2].Value, dialect);
                dto = new UiDdlStatementDto(index, "RENAME", "Table", schema, oldTable, oldTable, FormatTarget(schema, oldTable), originalSql, newTable);
                return true;
            }

            if ((m = RenameIndexRx().Match(clean)).Success)
            {
                var (schema, oldIdx) = SplitQualified(m.Groups[1].Value, dialect);
                var newIdx = Unquote(m.Groups[2].Value, dialect);
                dto = new UiDdlStatementDto(index, "RENAME", "Index", schema, null, oldIdx, FormatTarget(schema, oldIdx), originalSql, newIdx);
                return true;
            }

            if ((m = RenameSequenceRx().Match(clean)).Success)
            {
                var (schema, oldSeq) = SplitQualified(m.Groups[1].Value, dialect);
                var newSeq = Unquote(m.Groups[2].Value, dialect);
                dto = new UiDdlStatementDto(index, "RENAME", "Sequence", schema, null, oldSeq, FormatTarget(schema, oldSeq), originalSql, newSeq);
                return true;
            }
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
        catch (Exception ex) when (ex is not OperationCanceledException)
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
                results = await PostgresDdlCatalogReader.EvaluateBatchAsync(conn, statements, ct).ConfigureAwait(false);
            }
            else if (options.Dialect == SqlDialect.Oracle && statements.Count > 1)
            {
                results = await OracleDdlCatalogReader.EvaluateBatchAsync(conn, statements, ct).ConfigureAwait(false);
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
        catch (Exception ex) when (ex is not OperationCanceledException)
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

    internal static async Task<bool> CheckScriptAppliedAsync(
        DbConnection conn,
        DbMigratorOptions options,
        Guid scriptId,
        CancellationToken ct)
    {
        var dialect = MigrationDialectRegistry.Get(options);
        var schema = dialect.NormalizeSchemaName(options.HistorySchema);
        var table = SqlFormatHelper.Qualify(schema, DbMigratorConsts.HistoryTableName);
        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = options.CommandTimeoutSeconds;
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
            ? await OracleDdlCatalogReader.CheckExistsAsync(conn, req, ct).ConfigureAwait(false)
            : await PostgresDdlCatalogReader.CheckExistsAsync(conn, req, ct).ConfigureAwait(false);

        var isDrop = string.Equals(req.Action, "DROP", StringComparison.OrdinalIgnoreCase);
        var passed = isDrop ? !exists : exists;
        var detail = exists
            ? $"{req.ObjectType} '{req.Target}' exists in database."
            : $"{req.ObjectType} '{req.Target}' does not exist in database.";

        return new UiDdlCheckResultDto(index, req.Target, passed, exists, detail, null);
    }

    internal const int CatalogCommandTimeoutSeconds = 120;

    internal static void ApplyCatalogCommandTimeout(DbCommand cmd) => MigrationConnectionOpener.ApplyCatalogCommandTimeout(cmd, overrideZero: true);

    internal static void AddParam(DbCommand cmd, string name, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }

    private static IEnumerable<string> SplitTopLevelStatements(string sql, SqlDialect dialect) =>
        dialect == SqlDialect.Oracle
            ? OracleMigrationDialect.SplitStatements(sql)
            : PostgresMigrationDialect.SplitStatements(sql);

    private static (string? Schema, string Name) SplitQualified(string raw, SqlDialect dialect)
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
                return (Unquote(raw[..i], dialect), Unquote(raw[(i + 1)..], dialect));
            }
        }

        return (null, Unquote(raw, dialect));
    }

    private static string Unquote(string raw, SqlDialect dialect)
    {
        var t = raw.Trim();
        if (t.Length >= 2 && t[0] == '"' && t[^1] == '"')
        {
            return t[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal);
        }

        return dialect switch
        {
            SqlDialect.Oracle => t.ToUpperInvariant(),
            SqlDialect.PostgreSql => t.ToLowerInvariant(),
            _ => t
        };
    }

    internal static UiDdlCheckResultDto BuildCheckResult(UiDdlStatementDto s, bool exists)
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

    [GeneratedRegex(@"\A\s*ALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?((?:""(?:[^""]|"""")+""|\w+)(?:\s*\.\s*(?:""(?:[^""]|"""")+""|\w+))?)\s+", RegexOptions.IgnoreCase)]
    private static partial Regex AlterTableHeaderRx();

    [GeneratedRegex(@"\A\s*ADD\s+CONSTRAINT\s+(""(?:[^""]|"""")+""|\w+)", RegexOptions.IgnoreCase)]
    private static partial Regex AlterAddConstraintClauseRx();

    [GeneratedRegex(@"\A\s*DROP\s+CONSTRAINT\s+(?:IF\s+EXISTS\s+)?(""(?:[^""]|"""")+""|\w+)", RegexOptions.IgnoreCase)]
    private static partial Regex AlterDropConstraintClauseRx();

    [GeneratedRegex(@"\A\s*ADD\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex AlterAddParenClauseRx();

    [GeneratedRegex(@"\A\s*DROP\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex AlterDropParenClauseRx();

    [GeneratedRegex(@"\A\s*DROP\s+(?:COLUMN\s+(?:IF\s+EXISTS\s+)?|(?!(?:CONSTRAINT|PRIMARY|FOREIGN|UNIQUE|CHECK|EXCLUDE|SUPPLEMENTAL|PERIOD)\b)(?:IF\s+EXISTS\s+)?)(""(?:[^""]|"""")+""|\w+)", RegexOptions.IgnoreCase)]
    private static partial Regex AlterDropColumnClauseRx();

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

    [GeneratedRegex("""\A\s*ALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?((?:"(?:[^"]|"")+"|\w+)(?:\s*\.\s*(?:"(?:[^"]|"")+"|\w+))?)\s+RENAME\s+COLUMN\s+("(?:[^"]|"")+"|\w+)\s+TO\s+("(?:[^"]|"")+"|\w+)""", RegexOptions.IgnoreCase)]
    private static partial Regex RenameColumnRx();

    [GeneratedRegex("""\A\s*ALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?((?:"(?:[^"]|"")+"|\w+)(?:\s*\.\s*(?:"(?:[^"]|"")+"|\w+))?)\s+RENAME\s+CONSTRAINT\s+("(?:[^"]|"")+"|\w+)\s+TO\s+("(?:[^"]|"")+"|\w+)""", RegexOptions.IgnoreCase)]
    private static partial Regex RenameConstraintRx();

    [GeneratedRegex("""\A\s*ALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?((?:"(?:[^"]|"")+"|\w+)(?:\s*\.\s*(?:"(?:[^"]|"")+"|\w+))?)\s+RENAME\s+TO\s+("(?:[^"]|"")+"|\w+)""", RegexOptions.IgnoreCase)]
    private static partial Regex RenameTableRx();

    [GeneratedRegex("""\A\s*ALTER\s+INDEX\s+(?:IF\s+EXISTS\s+)?((?:"(?:[^"]|"")+"|\w+)(?:\s*\.\s*(?:"(?:[^"]|"")+"|\w+))?)\s+RENAME\s+TO\s+("(?:[^"]|"")+"|\w+)""", RegexOptions.IgnoreCase)]
    private static partial Regex RenameIndexRx();

    [GeneratedRegex("""\A\s*ALTER\s+SEQUENCE\s+(?:IF\s+EXISTS\s+)?((?:"(?:[^"]|"")+"|\w+)(?:\s*\.\s*(?:"(?:[^"]|"")+"|\w+))?)\s+RENAME\s+TO\s+("(?:[^"]|"")+"|\w+)""", RegexOptions.IgnoreCase)]
    private static partial Regex RenameSequenceRx();

    [GeneratedRegex(@"\bTHEN\b", RegexOptions.IgnoreCase)]
    private static partial Regex ThenKeywordRx();

    [GeneratedRegex(@"\A\s*(""(?:[^""]|"""")+""|\w+)", RegexOptions.IgnoreCase)]
    private static partial Regex LeadingIdentRx();

    [GeneratedRegex(@"\A\s*ADD\s+(?:COLUMN\s+(?:IF\s+NOT\s+EXISTS\s+)?|(?!(?:CONSTRAINT|PRIMARY|FOREIGN|UNIQUE|CHECK|EXCLUDE|SUPPLEMENTAL|PERIOD)\b)(?:IF\s+NOT\s+EXISTS\s+)?)(""(?:[^""]|"""")+""|\w+)", RegexOptions.IgnoreCase)]
    private static partial Regex MultiAddClauseRx();
}
