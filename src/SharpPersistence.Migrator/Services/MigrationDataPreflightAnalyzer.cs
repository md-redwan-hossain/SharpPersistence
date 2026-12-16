using System.Globalization;
using System.Text.RegularExpressions;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Services;

internal static partial class MigrationDataPreflightAnalyzer
{
    private const string IdentPattern = """(?:"(?<q>[^"]+)"|(?<u>[A-Za-z_][A-Za-z0-9_$]*))""";
    private const string QualTablePattern =
        """(?:(?:"(?<s1>[^"]+)"|(?<s2>[A-Za-z_][A-Za-z0-9_$]*))\s*\.\s*)?(?:"(?<t1>[^"]+)"|(?<t2>[A-Za-z_][A-Za-z0-9_$]*))""";

    [GeneratedRegex(@"/\*[\s\S]*?\*/", RegexOptions.CultureInvariant)]
    private static partial Regex BlockCommentRegex();

    [GeneratedRegex(@"--[^\r\n]*", RegexOptions.CultureInvariant)]
    private static partial Regex LineCommentRegex();

    [GeneratedRegex(@"^\s*DO\s+\$(?<tag>[A-Za-z0-9_]*)\$(?<body>[\s\S]*?)\$\k<tag>\$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PgDoBlockRegex();

    [GeneratedRegex(@"EXECUTE\s+IMMEDIATE\s+'(?<sql>(?:''|[^'])*)'", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OracleExecuteImmediateRegex();

    [GeneratedRegex(@"^\s*CREATE\s+(?:UNLOGGED\s+|GLOBAL\s+TEMPORARY\s+|TEMP(?:ORARY)?\s+)?TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?" + QualTablePattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreateTableRegex();

    [GeneratedRegex(@"^\s*(?:UPDATE\s+(?:ONLY\s+)?|DELETE\s+FROM\s+(?:ONLY\s+)?)" + QualTablePattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UpdateOrDeleteRegex();

    [GeneratedRegex(@"^\s*CREATE\s+UNIQUE\s+INDEX\s+(?:CONCURRENTLY\s+)?(?:IF\s+NOT\s+EXISTS\s+)?(?:(?:""[^""]+""|[A-Za-z_][A-Za-z0-9_$]*)\s*\.\s*)?(?:""[^""]+""|[A-Za-z_][A-Za-z0-9_$]*)\s+ON\s+(?:ONLY\s+)?" + QualTablePattern + @"\s*(?:USING\s+[A-Za-z_][A-Za-z0-9_]*\s*)?\((?<cols>[^)]+)\)(?<tail>.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex CreateUniqueIndexRegex();

    [GeneratedRegex(@"^\s*ALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?" + QualTablePattern + @"\s+(?<rest>[\s\S]+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AlterTableHeaderRegex();

    [GeneratedRegex(@"^\s*RENAME\s+TO\s+(?:""(?<nt1>[^""]+)""|(?<nt2>[A-Za-z_][A-Za-z0-9_$]*))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RenameActionRegex();

    [GeneratedRegex(@"^\s*ADD\s+(?:CONSTRAINT\s+(?:""[^""]+""|[A-Za-z_][A-Za-z0-9_$]*)\s+)?UNIQUE\s*\((?<cols>[^)]+)\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AddUniqueActionRegex();

    [GeneratedRegex(@"^\s*ADD\s+(?:COLUMN\s+)?(?:IF\s+NOT\s+EXISTS\s+)?(?<bodyStart>[\s\S]+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AddColumnActionRegex();

    [GeneratedRegex(@"^\s*(?:""(?<c1>[^""]+)""|(?<c2>[A-Za-z_][A-Za-z0-9_$]*))\s+(?<def>[\s\S]+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ColumnSpecRegex();

    [GeneratedRegex(@"^\s*ALTER\s+(?:COLUMN\s+)?(?:""(?<c1>[^""]+)""|(?<c2>[A-Za-z_][A-Za-z0-9_$]*))\s+SET\s+NOT\s+NULL\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PgSetNotNullActionRegex();

    [GeneratedRegex(@"^\s*ALTER\s+(?:COLUMN\s+)?(?:""(?<c1>[^""]+)""|(?<c2>[A-Za-z_][A-Za-z0-9_$]*))\s+(?:SET\s+DATA\s+)?TYPE\s+(?<type>[A-Za-z0-9_\s(),]+?)(?:\s+USING\b|\s+COLLATE\b|\s*;|\s*$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PgAlterTypeActionRegex();

    [GeneratedRegex(@"^\s*MODIFY\s*(?<bodyStart>[\s\S]+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OracleModifyActionRegex();

    [GeneratedRegex(@"^(?:character\s+varying|varchar|character|char)\s*\(\s*(?<len>\d+)\s*\)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PgStringTypeRegex();

    [GeneratedRegex(@"^(?:n?varchar2|n?char)\s*\(\s*(?<len>\d+)(?:\s+(?<unit>BYTE|CHAR))?\s*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OracleStringTypeRegex();

    [GeneratedRegex(@"^(?:(?<inttype>smallint|int2|integer|int4|int)|(?:numeric|decimal)\s*\(\s*(?<p>\d+)\s*(?:,\s*(?<s>\d+)\s*)?\))$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PgNumericTypeRegex();

    [GeneratedRegex(@"^number\s*\(\s*(?<p>\d+)\s*(?:,\s*(?<s>\d+)\s*)?\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OracleNumericTypeRegex();

    [GeneratedRegex(@"\bNOT\s+NULL\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NotNullKeywordRegex();

    [GeneratedRegex(@"\b(?:DEFAULT|GENERATED)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DefaultOrGeneratedRegex();

    [GeneratedRegex(@"\bWHERE\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WhereClauseRegex();

    [GeneratedRegex(@"^\s*" + IdentPattern + @"(?:\s+(?:ASC|DESC))?(?:\s+NULLS\s+(?:FIRST|LAST))?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IndexColRegex();

    public static IReadOnlyList<DataPreflightCheck> AnalyzeScripts(
        IReadOnlyList<(string ScriptName, string Sql)> scripts,
        IMigrationDialect dialect)
    {
        var results = new List<DataPreflightCheck>();
        var createdOrRenamedTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var modifiedDataTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (scriptName, rawSql) in scripts)
        {
            if (string.IsNullOrWhiteSpace(rawSql))
            {
                continue;
            }

            var statements = dialect.TryStripOuterTransaction(rawSql, out var innerSql)
                ? dialect.SplitScriptStatements(innerSql)
                : dialect.SplitScriptStatements(rawSql);

            var stmtNum = 0;
            foreach (var rawStmt in statements)
            {
                stmtNum++;
                var cleaned = StripComments(rawStmt).Trim();
                if (cleaned.Length == 0)
                {
                    continue;
                }

                foreach (var inner in ExtractInnerDdlStatements(cleaned, dialect.Dialect))
                {
                    AnalyzeStatement(
                        inner,
                        scriptName,
                        stmtNum,
                        dialect.Dialect,
                        createdOrRenamedTables,
                        modifiedDataTables,
                        results);
                }
            }
        }

        return results;
    }

    private static IEnumerable<string> ExtractInnerDdlStatements(string stmt, SqlDialect dialect)
    {
        if (dialect == SqlDialect.PostgreSql)
        {
            var doMatch = PgDoBlockRegex().Match(stmt);
            if (doMatch.Success)
            {
                var body = doMatch.Groups["body"].Value;
                foreach (var part in SplitSimpleStatements(body))
                {
                    var trimmed = TrimPlpgsqlPrefix(part);
                    if (trimmed.Length > 0)
                    {
                        yield return trimmed;
                    }
                }

                yield break;
            }
        }
        else if (dialect == SqlDialect.Oracle &&
                 (stmt.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase) ||
                  stmt.StartsWith("DECLARE", StringComparison.OrdinalIgnoreCase)))
        {
            var foundAny = false;
            foreach (Match m in OracleExecuteImmediateRegex().Matches(stmt))
            {
                var inner = m.Groups["sql"].Value.Replace("''", "'", StringComparison.Ordinal).Trim();
                if (inner.Length > 0)
                {
                    foundAny = true;
                    yield return inner;
                }
            }

            if (foundAny)
            {
                yield break;
            }
        }

        yield return stmt.TrimEnd(';', ' ', '\t', '\r', '\n');
    }

    private static IEnumerable<string> SplitSimpleStatements(string body)
    {
        foreach (var raw in body.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var t = raw.Trim();
            if (t.Length > 0)
            {
                yield return t;
            }
        }
    }

    private static string TrimPlpgsqlPrefix(string stmt)
    {
        var idx = FindFirstDdlKeyword(stmt);
        return idx >= 0 ? stmt[idx..].Trim() : stmt.Trim();
    }

    private static int FindFirstDdlKeyword(string stmt)
    {
        string[] keywords = ["ALTER TABLE", "CREATE UNIQUE INDEX", "CREATE TABLE", "UPDATE ", "DELETE FROM"];
        var best = -1;
        foreach (var kw in keywords)
        {
            var pos = stmt.IndexOf(kw, StringComparison.OrdinalIgnoreCase);
            if (pos >= 0 && (best < 0 || pos < best))
            {
                best = pos;
            }
        }

        return best;
    }

    private static void AnalyzeStatement(
        string stmt,
        string scriptName,
        int stmtNum,
        SqlDialect dialect,
        HashSet<string> createdOrRenamedTables,
        HashSet<string> modifiedDataTables,
        List<DataPreflightCheck> results)
    {
        var createMatch = CreateTableRegex().Match(stmt);
        if (createMatch.Success)
        {
            var (schema, table) = ExtractTable(createMatch, dialect);
            createdOrRenamedTables.Add(MakeTableKey(schema, table));
            return;
        }

        var dmlMatch = UpdateOrDeleteRegex().Match(stmt);
        if (dmlMatch.Success)
        {
            var (schema, table) = ExtractTable(dmlMatch, dialect);
            modifiedDataTables.Add(MakeTableKey(schema, table));
            return;
        }

        // 5. CREATE UNIQUE INDEX
        var uniqueIdxMatch = CreateUniqueIndexRegex().Match(stmt);
        if (uniqueIdxMatch.Success)
        {
            var tail = uniqueIdxMatch.Groups["tail"].Value;
            if (WhereClauseRegex().IsMatch(tail))
            {
                return;
            }

            var (schema, table) = ExtractTable(uniqueIdxMatch, dialect);
            if (createdOrRenamedTables.Contains(MakeTableKey(schema, table)))
            {
                return;
            }

            if (TryParseSimpleColumnList(uniqueIdxMatch.Groups["cols"].Value, dialect, out var cols))
            {
                results.Add(CreateCheck(
                    DataPreflightCheckKind.AddUniqueConstraint,
                    scriptName,
                    stmtNum,
                    schema,
                    table,
                    cols,
                    modifiedDataTables.Contains(MakeTableKey(schema, table))));
            }

            return;
        }

        var alterHeader = AlterTableHeaderRegex().Match(stmt);
        if (!alterHeader.Success)
        {
            return;
        }

        var (alterSchema, alterTable) = ExtractTable(alterHeader, dialect);
        var rest = alterHeader.Groups["rest"].Value.Trim();

        foreach (var action in SplitTopLevelCommas(rest))
        {
            AnalyzeAlterTableAction(
                action,
                scriptName,
                stmtNum,
                dialect,
                alterSchema,
                alterTable,
                createdOrRenamedTables,
                modifiedDataTables,
                results);
        }
    }

    private static void AnalyzeAlterTableAction(
        string action,
        string scriptName,
        int stmtNum,
        SqlDialect dialect,
        string? schema,
        string table,
        HashSet<string> createdOrRenamedTables,
        HashSet<string> modifiedDataTables,
        List<DataPreflightCheck> results)
    {
        var renameMatch = RenameActionRegex().Match(action);
        if (renameMatch.Success)
        {
            var newTable = ResolveIdentifier(renameMatch.Groups["nt1"].Value, renameMatch.Groups["nt2"].Value, dialect);
            createdOrRenamedTables.Add(MakeTableKey(schema, table));
            createdOrRenamedTables.Add(MakeTableKey(schema, newTable));
            return;
        }

        var tableKey = MakeTableKey(schema, table);
        if (createdOrRenamedTables.Contains(tableKey))
        {
            return;
        }

        var hasPriorDml = modifiedDataTables.Contains(tableKey);

        // 5b. ADD [CONSTRAINT ...] UNIQUE (...)
        var uniqueMatch = AddUniqueActionRegex().Match(action);
        if (uniqueMatch.Success)
        {
            if (TryParseSimpleColumnList(uniqueMatch.Groups["cols"].Value, dialect, out var cols))
            {
                results.Add(CreateCheck(
                    DataPreflightCheckKind.AddUniqueConstraint,
                    scriptName,
                    stmtNum,
                    schema,
                    table,
                    cols,
                    hasPriorDml));
            }

            return;
        }

        // 1. ADD [COLUMN] ... NOT NULL without DEFAULT/GENERATED (supports Oracle ADD (c1 ..., c2 ...))
        var addColMatch = AddColumnActionRegex().Match(action);
        if (addColMatch.Success)
        {
            var body = addColMatch.Groups["bodyStart"].Value.Trim();
            foreach (var colSpec in ExpandParenthesizedSpecs(body))
            {
                var specMatch = ColumnSpecRegex().Match(colSpec);
                if (!specMatch.Success)
                {
                    continue;
                }

                var col = ResolveIdentifier(specMatch.Groups["c1"].Value, specMatch.Groups["c2"].Value, dialect);
                var def = specMatch.Groups["def"].Value;
                if (!col.Equals("CONSTRAINT", StringComparison.OrdinalIgnoreCase) &&
                    !col.Equals("PRIMARY", StringComparison.OrdinalIgnoreCase) &&
                    !col.Equals("FOREIGN", StringComparison.OrdinalIgnoreCase) &&
                    !col.Equals("UNIQUE", StringComparison.OrdinalIgnoreCase) &&
                    !col.Equals("CHECK", StringComparison.OrdinalIgnoreCase) &&
                    NotNullKeywordRegex().IsMatch(def) &&
                    !DefaultOrGeneratedRegex().IsMatch(def))
                {
                    results.Add(CreateCheck(
                        DataPreflightCheckKind.AddNotNullColumnWithoutDefault,
                        scriptName,
                        stmtNum,
                        schema,
                        table,
                        [col],
                        hasPriorDml));
                }
            }

            return;
        }

        if (dialect == SqlDialect.PostgreSql)
        {
            // 2. PG SET NOT NULL
            var setNotNull = PgSetNotNullActionRegex().Match(action);
            if (setNotNull.Success)
            {
                var col = ResolveIdentifier(setNotNull.Groups["c1"].Value, setNotNull.Groups["c2"].Value, dialect);
                results.Add(CreateCheck(
                    DataPreflightCheckKind.SetColumnNotNull,
                    scriptName,
                    stmtNum,
                    schema,
                    table,
                    [col],
                    hasPriorDml));
                return;
            }

            // 3 & 4. PG ALTER COLUMN ... TYPE ...
            var alterType = PgAlterTypeActionRegex().Match(action);
            if (alterType.Success)
            {
                var col = ResolveIdentifier(alterType.Groups["c1"].Value, alterType.Groups["c2"].Value, dialect);
                var typeSpec = alterType.Groups["type"].Value.Trim();
                TryEmitPgTypeCheck(typeSpec, scriptName, stmtNum, schema, table, col, hasPriorDml, results);
            }
        }
        else if (dialect == SqlDialect.Oracle)
        {
            var modMatch = OracleModifyActionRegex().Match(action);
            if (modMatch.Success)
            {
                var body = modMatch.Groups["bodyStart"].Value.Trim();
                foreach (var colSpec in ExpandParenthesizedSpecs(body))
                {
                    var specMatch = ColumnSpecRegex().Match(colSpec);
                    if (!specMatch.Success)
                    {
                        continue;
                    }

                    var col = ResolveIdentifier(specMatch.Groups["c1"].Value, specMatch.Groups["c2"].Value, dialect);
                    var def = specMatch.Groups["def"].Value.Trim();

                    if (NotNullKeywordRegex().IsMatch(def))
                    {
                        results.Add(CreateCheck(
                            DataPreflightCheckKind.SetColumnNotNull,
                            scriptName,
                            stmtNum,
                            schema,
                            table,
                            [col],
                            hasPriorDml));
                    }

                    TryEmitOracleTypeCheck(def, scriptName, stmtNum, schema, table, col, hasPriorDml, results);
                }
            }
        }
    }

    private static IEnumerable<string> ExpandParenthesizedSpecs(string body)
    {
        if (body.Length >= 2 && body[0] == '(' && body[^1] == ')' && IsSingleOuterParenGroup(body))
        {
            foreach (var part in SplitTopLevelCommas(body[1..^1]))
            {
                yield return part;
            }

            yield break;
        }

        yield return body;
    }

    private static bool IsSingleOuterParenGroup(string text)
    {
        var depth = 0;
        var inSingle = false;
        var inDouble = false;

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inSingle)
            {
                if (c == '\'')
                {
                    if (i + 1 < text.Length && text[i + 1] == '\'')
                    {
                        i++;
                    }
                    else
                    {
                        inSingle = false;
                    }
                }

                continue;
            }

            if (inDouble)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        i++;
                    }
                    else
                    {
                        inDouble = false;
                    }
                }

                continue;
            }

            if (c == '\'')
            {
                inSingle = true;
            }
            else if (c == '"')
            {
                inDouble = true;
            }
            else if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
                if (depth == 0 && i < text.Length - 1)
                {
                    return false;
                }
            }
        }

        return depth == 0;
    }

    private static List<string> SplitTopLevelCommas(string text)
    {
        var parts = new List<string>();
        var depth = 0;
        var inSingle = false;
        var inDouble = false;
        var start = 0;

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inSingle)
            {
                if (c == '\'')
                {
                    if (i + 1 < text.Length && text[i + 1] == '\'')
                    {
                        i++;
                    }
                    else
                    {
                        inSingle = false;
                    }
                }

                continue;
            }

            if (inDouble)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        i++;
                    }
                    else
                    {
                        inDouble = false;
                    }
                }

                continue;
            }

            if (c == '\'')
            {
                inSingle = true;
            }
            else if (c == '"')
            {
                inDouble = true;
            }
            else if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                if (depth > 0)
                {
                    depth--;
                }
            }
            else if (c == ',' && depth == 0)
            {
                var seg = text[start..i].Trim();
                if (seg.Length > 0)
                {
                    parts.Add(seg);
                }

                start = i + 1;
            }
        }

        var last = text[start..].Trim();
        if (last.Length > 0)
        {
            parts.Add(last);
        }

        return parts;
    }

    private static void TryEmitPgTypeCheck(
        string typeSpec,
        string scriptName,
        int stmtNum,
        string? schema,
        string table,
        string col,
        bool hasPriorDml,
        List<DataPreflightCheck> results)
    {
        var strMatch = PgStringTypeRegex().Match(typeSpec);
        if (strMatch.Success &&
            int.TryParse(strMatch.Groups["len"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxLen) &&
            maxLen > 0)
        {
            results.Add(new DataPreflightCheck
            {
                Kind = DataPreflightCheckKind.ShrinkColumnLength,
                ScriptName = scriptName,
                StatementNumber = stmtNum,
                Schema = schema,
                TableName = table,
                ColumnNames = [col],
                TargetMaxLength = maxLen,
                TargetLengthIsBytes = false,
                TargetMinValue = null,
                TargetMaxValue = null,
                TargetAbsExclusiveLimit = null,
                TargetTypeLabel = typeSpec,
                HasPriorDataModificationOnTable = hasPriorDml
            });
            return;
        }

        var numMatch = PgNumericTypeRegex().Match(typeSpec);
        if (!numMatch.Success)
        {
            return;
        }

        var intType = numMatch.Groups["inttype"].Value;
        if (!string.IsNullOrEmpty(intType))
        {
            var isSmall = intType.Equals("smallint", StringComparison.OrdinalIgnoreCase) ||
                          intType.Equals("int2", StringComparison.OrdinalIgnoreCase);
            results.Add(new DataPreflightCheck
            {
                Kind = DataPreflightCheckKind.NarrowNumericType,
                ScriptName = scriptName,
                StatementNumber = stmtNum,
                Schema = schema,
                TableName = table,
                ColumnNames = [col],
                TargetMaxLength = null,
                TargetLengthIsBytes = false,
                TargetMinValue = isSmall ? short.MinValue : int.MinValue,
                TargetMaxValue = isSmall ? short.MaxValue : int.MaxValue,
                TargetAbsExclusiveLimit = null,
                TargetTypeLabel = typeSpec,
                HasPriorDataModificationOnTable = hasPriorDml
            });
            return;
        }

        if (TryComputeDecimalLimit(numMatch.Groups["p"].Value, numMatch.Groups["s"].Value, out var absLimit))
        {
            results.Add(new DataPreflightCheck
            {
                Kind = DataPreflightCheckKind.NarrowNumericType,
                ScriptName = scriptName,
                StatementNumber = stmtNum,
                Schema = schema,
                TableName = table,
                ColumnNames = [col],
                TargetMaxLength = null,
                TargetLengthIsBytes = false,
                TargetMinValue = null,
                TargetMaxValue = null,
                TargetAbsExclusiveLimit = absLimit,
                TargetTypeLabel = typeSpec,
                HasPriorDataModificationOnTable = hasPriorDml
            });
        }
    }

    private static void TryEmitOracleTypeCheck(
        string def,
        string scriptName,
        int stmtNum,
        string? schema,
        string table,
        string col,
        bool hasPriorDml,
        List<DataPreflightCheck> results)
    {
        var strMatch = OracleStringTypeRegex().Match(def);
        if (strMatch.Success &&
            int.TryParse(strMatch.Groups["len"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxLen) &&
            maxLen > 0)
        {
            var unit = strMatch.Groups["unit"].Value;
            var isNational = strMatch.Value.StartsWith("N", StringComparison.OrdinalIgnoreCase);
            var isBytes = !isNational && !unit.Equals("CHAR", StringComparison.OrdinalIgnoreCase);
            results.Add(new DataPreflightCheck
            {
                Kind = DataPreflightCheckKind.ShrinkColumnLength,
                ScriptName = scriptName,
                StatementNumber = stmtNum,
                Schema = schema,
                TableName = table,
                ColumnNames = [col],
                TargetMaxLength = maxLen,
                TargetLengthIsBytes = isBytes,
                TargetMinValue = null,
                TargetMaxValue = null,
                TargetAbsExclusiveLimit = null,
                TargetTypeLabel = strMatch.Value.Trim(),
                HasPriorDataModificationOnTable = hasPriorDml
            });
            return;
        }

        var numMatch = OracleNumericTypeRegex().Match(def);
        if (numMatch.Success &&
            TryComputeDecimalLimit(numMatch.Groups["p"].Value, numMatch.Groups["s"].Value, out var absLimit))
        {
            results.Add(new DataPreflightCheck
            {
                Kind = DataPreflightCheckKind.NarrowNumericType,
                ScriptName = scriptName,
                StatementNumber = stmtNum,
                Schema = schema,
                TableName = table,
                ColumnNames = [col],
                TargetMaxLength = null,
                TargetLengthIsBytes = false,
                TargetMinValue = null,
                TargetMaxValue = null,
                TargetAbsExclusiveLimit = absLimit,
                TargetTypeLabel = numMatch.Value.Trim(),
                HasPriorDataModificationOnTable = hasPriorDml
            });
        }
    }

    private static bool TryComputeDecimalLimit(string precisionText, string scaleText, out decimal absExclusiveLimit)
    {
        absExclusiveLimit = 0m;
        if (!int.TryParse(precisionText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p))
        {
            return false;
        }

        var s = 0;
        if (!string.IsNullOrEmpty(scaleText) &&
            !int.TryParse(scaleText, NumberStyles.Integer, CultureInfo.InvariantCulture, out s))
        {
            return false;
        }

        return DataPreflightHelper.TryComputePowerOfTen(p - s, out absExclusiveLimit);
    }

    private static bool TryParseSimpleColumnList(string rawCols, SqlDialect dialect, out List<string> cols)
    {
        cols = [];
        foreach (var part in rawCols.Split(','))
        {
            var m = IndexColRegex().Match(part);
            if (!m.Success)
            {
                cols.Clear();
                return false;
            }

            cols.Add(ResolveIdentifier(m.Groups["q"].Value, m.Groups["u"].Value, dialect));
        }

        return cols.Count > 0;
    }

    private static DataPreflightCheck CreateCheck(
        DataPreflightCheckKind kind,
        string scriptName,
        int stmtNum,
        string? schema,
        string table,
        IReadOnlyList<string> cols,
        bool hasPriorDml) =>
        new()
        {
            Kind = kind,
            ScriptName = scriptName,
            StatementNumber = stmtNum,
            Schema = schema,
            TableName = table,
            ColumnNames = cols,
            TargetMaxLength = null,
            TargetLengthIsBytes = false,
            TargetMinValue = null,
            TargetMaxValue = null,
            TargetAbsExclusiveLimit = null,
            TargetTypeLabel = string.Empty,
            HasPriorDataModificationOnTable = hasPriorDml
        };

    private static (string? Schema, string Table) ExtractTable(Match m, SqlDialect dialect)
    {
        var schema = ResolveIdentifier(m.Groups["s1"].Value, m.Groups["s2"].Value, dialect);
        var table = ResolveIdentifier(m.Groups["t1"].Value, m.Groups["t2"].Value, dialect);
        return (string.IsNullOrEmpty(schema) ? null : schema, table);
    }

    private static string ResolveIdentifier(string quoted, string unquoted, SqlDialect dialect)
    {
        if (!string.IsNullOrEmpty(quoted))
        {
            return quoted;
        }

        if (string.IsNullOrEmpty(unquoted))
        {
            return string.Empty;
        }

        return dialect switch
        {
            SqlDialect.PostgreSql => unquoted.ToLowerInvariant(),
            SqlDialect.Oracle => unquoted.ToUpperInvariant(),
            _ => unquoted
        };
    }

    private static string MakeTableKey(string? schema, string table) =>
        string.IsNullOrEmpty(schema) ? table : $"{schema}.{table}";

    private static string StripComments(string sql)
    {
        var noBlock = BlockCommentRegex().Replace(sql, " ");
        return LineCommentRegex().Replace(noBlock, " ");
    }
}
