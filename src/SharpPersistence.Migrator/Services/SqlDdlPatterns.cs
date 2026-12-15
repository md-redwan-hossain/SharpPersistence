using System.Text;
using System.Text.RegularExpressions;

namespace SharpPersistence.Migrator.Services;

internal static partial class SqlDdlPatterns
{
    internal const string Ident = """(?:"((?:""|[^"])+)"|([A-Za-z_][A-Za-z0-9_$]*))""";
    internal const string Qualified = $"""(?:{Ident}\s*\.\s*)?{Ident}""";

    [GeneratedRegex("""EXECUTE\s+IMMEDIATE\s+'((?:''|[^'])*)'""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    internal static partial Regex ExecuteImmediate();

    [GeneratedRegex("""\bEXECUTE\s+IMMEDIATE\s+""", RegexOptions.IgnoreCase | RegexOptions.Compiled, matchTimeoutMilliseconds: 2000)]
    private static partial Regex ExecuteImmediatePrefix();

    [GeneratedRegex("""\bTO_CLOB\s*\(\s*'((?:''|[^'])*)'\s*\)""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    internal static partial Regex ToClobLiteral();

    [GeneratedRegex($"""\bCREATE\s+SCHEMA\s+(?:IF\s+NOT\s+EXISTS\s+)?{Ident}""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    internal static partial Regex CreateSchema();

    [GeneratedRegex($"""\bCREATE\s+(?:UNLOGGED\s+)?TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?{Qualified}""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    internal static partial Regex CreateTable();

    [GeneratedRegex($"""\bALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?{Qualified}""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    internal static partial Regex AlterTable();

    [GeneratedRegex($"""\bDROP\s+TABLE\s+(?:IF\s+EXISTS\s+)?{Qualified}""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    internal static partial Regex DropTable();

    [GeneratedRegex($"""\bCREATE\s+(?:OR\s+REPLACE\s+)?SEQUENCE\s+(?:IF\s+NOT\s+EXISTS\s+)?{Qualified}""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    internal static partial Regex CreateSequence();

    [GeneratedRegex($"""\bALTER\s+SEQUENCE\s+(?:IF\s+EXISTS\s+)?{Qualified}""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    internal static partial Regex AlterSequence();

    [GeneratedRegex($"""\bDROP\s+SEQUENCE\s+(?:IF\s+EXISTS\s+)?{Qualified}""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    internal static partial Regex DropSequence();

    [GeneratedRegex($"""\bCREATE\s+(?:UNIQUE\s+)?INDEX\s+(?:CONCURRENTLY\s+)?(?:IF\s+NOT\s+EXISTS\s+)?(?:{Qualified}\s+)?ON\s+(?:ONLY\s+)?{Qualified}""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    internal static partial Regex CreateIndex();

    [GeneratedRegex($"""\bDROP\s+INDEX\s+(?:CONCURRENTLY\s+)?(?:IF\s+EXISTS\s+)?{Qualified}""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    internal static partial Regex DropIndex();

    [GeneratedRegex($"""\b(CREATE|ALTER|DROP)\s+(?:OR\s+REPLACE\s+)?TYPE\s+(?:BODY\s+)?(?:IF\s+EXISTS\s+)?{Qualified}""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    internal static partial Regex TypeDdl();

    [GeneratedRegex("""\bGENERATED\s+(?:ALWAYS|BY\s+DEFAULT(?:\s+ON\s+NULL)?)\s+AS\s+IDENTITY\b""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    internal static partial Regex GeneratedIdentity();

    [GeneratedRegex($"""\b(CREATE|DROP)\s+(?:OR\s+REPLACE\s+)?(?:(?:NO\s+)?FORCE\s+)?(?:MATERIALIZED\s+)?VIEW\s+(?:IF\s+(?:NOT\s+)?EXISTS\s+)?{Qualified}""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    internal static partial Regex ViewDdl();

    [GeneratedRegex($"""\b(CREATE|ALTER|DROP)\s+(?:OR\s+REPLACE\s+)?(?:PROCEDURE|FUNCTION|PACKAGE(?:\s+BODY)?)\s+(?:IF\s+EXISTS\s+)?{Qualified}""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    internal static partial Regex ProcedureDdl();

    [GeneratedRegex($"""\b(CREATE|ALTER|DROP)\s+(?:OR\s+REPLACE\s+)?TRIGGER\s+(?:IF\s+EXISTS\s+)?{Qualified}""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    internal static partial Regex TriggerDdl();

    [GeneratedRegex($"""\b(CREATE|DROP)\s+(?:OR\s+REPLACE\s+)?SYNONYM\s+(?:IF\s+EXISTS\s+)?{Qualified}""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    internal static partial Regex SynonymDdl();

    [GeneratedRegex($"""\bINSERT\s+INTO\s+{Qualified}""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    internal static partial Regex InsertDml();

    [GeneratedRegex($"""(?<!ON\s+)\bUPDATE\s+(?:ONLY\s+)?{Qualified}\s+(?:[A-Za-z_][A-Za-z0-9_$]*\s+)?SET\b""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    internal static partial Regex UpdateDml();

    [GeneratedRegex($"""(?<!ON\s+)\bDELETE\s+FROM\s+(?:ONLY\s+)?{Qualified}""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    internal static partial Regex DeleteDml();

    [GeneratedRegex($"""\bMERGE\s+INTO\s+{Qualified}""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    internal static partial Regex MergeDml();

    [GeneratedRegex("""\b(?:THEN\s+DELETE|DELETE\s+WHERE)\b""", RegexOptions.IgnoreCase | RegexOptions.Compiled, matchTimeoutMilliseconds: 2000)]
    internal static partial Regex MergeDeleteClause();

    [GeneratedRegex($"""\bTRUNCATE\s+(?:TABLE\s+)?(?:ONLY\s+)?{Qualified}""", RegexOptions.IgnoreCase | RegexOptions.Compiled, matchTimeoutMilliseconds: 2000)]
    internal static partial Regex TruncateTable();

    [GeneratedRegex($"""\bCREATE\s+EXTENSION\s+(?:IF\s+NOT\s+EXISTS\s+)?{Ident}(?:\s+(?:WITH\s+)?SCHEMA\s+{Ident})?""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    internal static partial Regex CreateExtension();

    [GeneratedRegex($"""\bDROP\s+EXTENSION\s+(?:IF\s+EXISTS\s+)?{Ident}""", RegexOptions.IgnoreCase | RegexOptions.Compiled, matchTimeoutMilliseconds: 2000)]
    internal static partial Regex DropExtension();

    [GeneratedRegex($"""(?:\bCONSTRAINT\s+{Ident}\s+)?FOREIGN\s+KEY\s*\([^)]+\)\s*REFERENCES\s+{Qualified}""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    internal static partial Regex ForeignKeyReference();

    [GeneratedRegex(
        $"""\bGRANT\s+([A-Za-z_]+(?:\s+[A-Za-z_]+)*(?:\s*,\s*[A-Za-z_]+(?:\s+[A-Za-z_]+)*)*)\s+ON\s+{Qualified}\s+TO\s+{Ident}""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        matchTimeoutMilliseconds: 2000)]
    internal static partial Regex GrantObjectPrivilege();

    [GeneratedRegex($"""\bTABLESPACE\s+{Ident}""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    internal static partial Regex Tablespace();

    internal static string StripComments(string sql) =>
        SanitizeSql(sql, stripLiterals: false, stripDollarQuoted: false);

    internal static string StripCommentsAndLiterals(string sql, bool stripDollarQuoted = true) =>
        SanitizeSql(sql, stripLiterals: true, stripDollarQuoted: stripDollarQuoted);

    private static string SanitizeSql(string sql, bool stripLiterals, bool stripDollarQuoted)
    {
        if (string.IsNullOrEmpty(sql))
        {
            return sql;
        }

        var sb = new StringBuilder(sql.Length);
        var inSingleQuote = false;
        var inEscapeString = false;
        var inDoubleQuote = false;
        string? dollarTag = null;
        char? altQuoteEnd = null;

        for (var i = 0; i < sql.Length; i++)
        {
            var c = sql[i];

            if (altQuoteEnd is { } endDelim)
            {
                if (c == endDelim && i + 1 < sql.Length && sql[i + 1] == '\'')
                {
                    if (!stripLiterals)
                    {
                        sb.Append(c);
                        sb.Append('\'');
                    }
                    else
                    {
                        sb.Append("' '");
                    }

                    altQuoteEnd = null;
                    i++;
                    continue;
                }

                if (!stripLiterals || c is '\r' or '\n')
                {
                    sb.Append(c);
                }

                continue;
            }

            if (dollarTag is not null)
            {
                if (c == '$' && sql.AsSpan(i).StartsWith(dollarTag, StringComparison.Ordinal))
                {
                    if (!stripLiterals)
                    {
                        sb.Append(dollarTag);
                    }
                    else
                    {
                        sb.Append("' '");
                    }

                    i += dollarTag.Length - 1;
                    dollarTag = null;
                    continue;
                }

                if (!stripLiterals)
                {
                    sb.Append(c);
                }
                else if (c is '\r' or '\n')
                {
                    sb.Append(c);
                }

                continue;
            }

            if (inSingleQuote)
            {
                if (!stripLiterals)
                {
                    sb.Append(c);
                }

                if (inEscapeString && c == '\\' && i + 1 < sql.Length)
                {
                    if (!stripLiterals)
                    {
                        sb.Append(sql[i + 1]);
                    }

                    i++;
                    continue;
                }

                if (c == '\'')
                {
                    if (i + 1 < sql.Length && sql[i + 1] == '\'')
                    {
                        if (!stripLiterals)
                        {
                            sb.Append('\'');
                        }

                        i++;
                    }
                    else
                    {
                        if (stripLiterals)
                        {
                            sb.Append('\'');
                        }

                        inSingleQuote = false;
                        inEscapeString = false;
                    }
                }
                else if (stripLiterals && c is '\r' or '\n')
                {
                    sb.Append(c);
                }

                continue;
            }

            if (inDoubleQuote)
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
                        inDoubleQuote = false;
                    }
                }

                continue;
            }

            if ((!stripLiterals || stripDollarQuoted) && c == '$' && TryReadDollarTag(sql, i, out var tag))
            {
                dollarTag = tag;
                if (!stripLiterals)
                {
                    sb.Append(tag);
                }

                i += tag.Length - 1;
                continue;
            }

            if (TryReadOracleAltQuote(sql, i, out var altEnd, out var altLen))
            {
                altQuoteEnd = altEnd;
                if (!stripLiterals)
                {
                    sb.Append(sql, i, altLen);
                }

                i += altLen - 1;
                continue;
            }

            if (c is 'E' or 'e' &&
                i + 1 < sql.Length &&
                sql[i + 1] == '\'' &&
                (i == 0 || (!char.IsLetterOrDigit(sql[i - 1]) && sql[i - 1] != '_')))
            {
                inSingleQuote = true;
                inEscapeString = true;
                if (!stripLiterals)
                {
                    sb.Append(c);
                }

                sb.Append('\'');
                i++;
                continue;
            }

            if (c == '\'')
            {
                inSingleQuote = true;
                inEscapeString = false;
                sb.Append(c);
                continue;
            }

            if (c == '"')
            {
                inDoubleQuote = true;
                sb.Append(c);
                continue;
            }

            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                i += 2;
                while (i < sql.Length && sql[i] != '\n' && sql[i] != '\r')
                {
                    i++;
                }

                if (i < sql.Length)
                {
                    sb.Append(sql[i]);
                }

                continue;
            }

            if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                var depth = 1;
                i += 2;
                while (i < sql.Length && depth > 0)
                {
                    if (sql[i] == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
                    {
                        depth++;
                        i += 2;
                        continue;
                    }

                    if (sql[i] == '*' && i + 1 < sql.Length && sql[i + 1] == '/')
                    {
                        depth--;
                        i += 2;
                        continue;
                    }

                    if (sql[i] is '\r' or '\n')
                    {
                        sb.Append(sql[i]);
                    }

                    i++;
                }

                i--;
                sb.Append(' ');
                continue;
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    internal static bool TryReadDollarTag(string sql, int startIndex, out string tag)
    {
        if (startIndex + 1 < sql.Length && sql[startIndex] == '$')
        {
            if (sql[startIndex + 1] == '$')
            {
                tag = "$$";
                return true;
            }

            if (char.IsLetter(sql[startIndex + 1]) || sql[startIndex + 1] == '_')
            {
                var tagEnd = startIndex + 2;
                while (tagEnd < sql.Length && (char.IsLetterOrDigit(sql[tagEnd]) || sql[tagEnd] == '_'))
                {
                    tagEnd++;
                }

                if (tagEnd < sql.Length && sql[tagEnd] == '$')
                {
                    tag = sql[startIndex..(tagEnd + 1)];
                    return true;
                }
            }
        }

        tag = string.Empty;
        return false;
    }

    private static bool TryReadOracleAltQuote(string sql, int i, out char endDelim, out int prefixLength)
    {
        endDelim = '\0';
        prefixLength = 0;

        if (i > 0 && (char.IsLetterOrDigit(sql[i - 1]) || sql[i - 1] == '_'))
        {
            return false;
        }

        int qIdx;
        if (sql[i] is 'q' or 'Q')
        {
            qIdx = i;
        }
        else if (sql[i] is 'n' or 'N' && i + 1 < sql.Length && sql[i + 1] is 'q' or 'Q')
        {
            qIdx = i + 1;
        }
        else
        {
            return false;
        }

        if (qIdx + 2 >= sql.Length || sql[qIdx + 1] != '\'')
        {
            return false;
        }

        var openDelim = sql[qIdx + 2];
        if (char.IsWhiteSpace(openDelim))
        {
            return false;
        }

        endDelim = openDelim switch
        {
            '[' => ']',
            '{' => '}',
            '(' => ')',
            '<' => '>',
            _ => openDelim
        };
        prefixLength = (qIdx - i) + 3;
        return true;
    }

    internal static List<string> ExtractExecuteImmediateBodies(string noComments)
    {
        var results = new List<string>();
        foreach (Match m in ExecuteImmediatePrefix().Matches(noComments))
        {
            var pos = m.Index + m.Length;
            if (pos >= noComments.Length)
            {
                continue;
            }

            if (TryReadOracleAltQuote(noComments, pos, out var endDelim, out var prefixLen))
            {
                var bodyStart = pos + prefixLen;
                for (var i = bodyStart; i + 1 < noComments.Length; i++)
                {
                    if (noComments[i] == endDelim && noComments[i + 1] == '\'')
                    {
                        results.Add(noComments[bodyStart..i]);
                        break;
                    }
                }
            }
            else if (noComments[pos] == '\'')
            {
                var sb = new StringBuilder();
                for (var i = pos + 1; i < noComments.Length; i++)
                {
                    if (noComments[i] == '\'')
                    {
                        if (i + 1 < noComments.Length && noComments[i + 1] == '\'')
                        {
                            sb.Append('\'');
                            i++;
                        }
                        else
                        {
                            results.Add(sb.ToString());
                            break;
                        }
                    }
                    else
                    {
                        sb.Append(noComments[i]);
                    }
                }
            }
        }

        return results;
    }

    internal static IEnumerable<string> EnumerateSanitizedStatements(IEnumerable<string> statements)
    {
        foreach (var raw in statements)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var noComments = StripComments(raw);
            var execBodies = ExtractExecuteImmediateBodies(noComments);
            if (execBodies.Count > 0)
            {
                foreach (var inner in execBodies)
                {
                    var sanitizedInner = StripCommentsAndLiterals(inner, stripDollarQuoted: false);
                    if (!string.IsNullOrWhiteSpace(sanitizedInner))
                    {
                        yield return sanitizedInner;
                    }
                }

                var outerWithoutLiterals = StripCommentsAndLiterals(raw, stripDollarQuoted: false);
                if (!string.IsNullOrWhiteSpace(outerWithoutLiterals))
                {
                    yield return outerWithoutLiterals;
                }
            }
            else if (noComments.Contains("TO_CLOB", StringComparison.OrdinalIgnoreCase) &&
                     noComments.Contains("EXECUTE IMMEDIATE", StringComparison.OrdinalIgnoreCase))
            {
                var clobMatches = ToClobLiteral().Matches(noComments);
                if (clobMatches.Count > 0)
                {
                    var reconstructed = new StringBuilder();
                    foreach (Match m in clobMatches)
                    {
                        reconstructed.Append(m.Groups[1].Value.Replace("''", "'", StringComparison.Ordinal));
                    }

                    var sanitizedInner = StripCommentsAndLiterals(reconstructed.ToString(), stripDollarQuoted: false);
                    if (!string.IsNullOrWhiteSpace(sanitizedInner))
                    {
                        yield return sanitizedInner;
                    }
                }

                var outerWithoutLiterals = StripCommentsAndLiterals(raw, stripDollarQuoted: false);
                if (!string.IsNullOrWhiteSpace(outerWithoutLiterals))
                {
                    yield return outerWithoutLiterals;
                }
            }
            else
            {
                var sanitized = StripCommentsAndLiterals(raw, stripDollarQuoted: false);
                foreach (var part in SplitOutsideQuotesAndDollarQuotes(sanitized))
                {
                    yield return part;
                }
            }
        }
    }

    private static IEnumerable<string> SplitOutsideQuotesAndDollarQuotes(string sql)
    {
        var start = 0;
        var inSingle = false;
        var inDouble = false;
        string? dollarTag = null;

        for (var i = 0; i < sql.Length; i++)
        {
            var c = sql[i];
            if (dollarTag is not null)
            {
                if (c == '$' && sql.AsSpan(i).StartsWith(dollarTag, StringComparison.Ordinal))
                {
                    i += dollarTag.Length - 1;
                    dollarTag = null;
                }

                continue;
            }

            if (inSingle)
            {
                if (c == '\'' && i + 1 < sql.Length && sql[i + 1] == '\'')
                {
                    i++;
                }
                else if (c == '\'')
                {
                    inSingle = false;
                }

                continue;
            }

            if (inDouble)
            {
                if (c == '"' && i + 1 < sql.Length && sql[i + 1] == '"')
                {
                    i++;
                }
                else if (c == '"')
                {
                    inDouble = false;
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
            else if (c == '$' && TryReadDollarTag(sql, i, out var tag))
            {
                dollarTag = tag;
                i += tag.Length - 1;
            }
            else if (c == ';')
            {
                var segment = sql.AsSpan(start, i - start).Trim();
                if (!segment.IsEmpty)
                {
                    yield return segment.ToString();
                }

                start = i + 1;
            }
        }

        if (start < sql.Length)
        {
            var tail = sql.AsSpan(start).Trim();
            if (!tail.IsEmpty)
            {
                yield return tail.ToString();
            }
        }
    }

    internal static (string? Schema, string Name) ParseQualified(Match m, int startGroup, string? defaultSchema)
    {
        var part1 = FirstNonEmpty(m, startGroup, startGroup + 1);
        var part2 = FirstNonEmpty(m, startGroup + 2, startGroup + 3);
        if (!string.IsNullOrWhiteSpace(part1))
        {
            return (part1, part2);
        }

        return (string.IsNullOrWhiteSpace(defaultSchema) ? null : defaultSchema, part2);
    }

    internal static string FirstNonEmpty(Match m, int g1, int g2) =>
        m.Groups[g1].Success
            ? m.Groups[g1].Value.Replace("\"\"", "\"", StringComparison.Ordinal)
            : (m.Groups[g2].Success ? m.Groups[g2].Value : string.Empty);
}
