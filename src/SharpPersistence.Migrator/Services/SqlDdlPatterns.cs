using System.Text;
using System.Text.RegularExpressions;

namespace SharpPersistence.Migrator.Services;

internal static partial class SqlDdlPatterns
{
    internal const string Ident = """(?:"([^"]+)"|([A-Za-z_][A-Za-z0-9_$]*))""";
    internal const string Qualified = $"""(?:{Ident}\s*\.\s*)?{Ident}""";

    [GeneratedRegex("""EXECUTE\s+IMMEDIATE\s+'((?:''|[^'])*)'""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    internal static partial Regex ExecuteImmediate();

    [GeneratedRegex($"""\bCREATE\s+SCHEMA\s+(?:IF\s+NOT\s+EXISTS\s+)?{Ident}""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    internal static partial Regex CreateSchema();

    [GeneratedRegex($"""\bDROP\s+SCHEMA\s+(?:IF\s+EXISTS\s+)?{Ident}""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    internal static partial Regex DropSchema();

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

    [GeneratedRegex($"""\b(CREATE|ALTER|DROP)\s+TYPE\s+(?:IF\s+EXISTS\s+)?{Qualified}""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    internal static partial Regex TypeDdl();

    [GeneratedRegex($"""\bCREATE\s+EXTENSION\s+(?:IF\s+NOT\s+EXISTS\s+)?{Ident}(?:\s+(?:WITH\s+)?SCHEMA\s+{Ident})?""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    internal static partial Regex CreateExtension();

    [GeneratedRegex($"""(?:\bCONSTRAINT\s+{Ident}\s+)?FOREIGN\s+KEY\s*\([^)]+\)\s*REFERENCES\s+{Qualified}""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    internal static partial Regex ForeignKeyReference();

    [GeneratedRegex($"""\bGRANT\s+([A-Za-z_,\s]+?)\s+ON\s+{Qualified}\s+TO\s+{Ident}""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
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

        for (var i = 0; i < sql.Length; i++)
        {
            var c = sql[i];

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

    internal static IEnumerable<string> EnumerateSanitizedStatements(IEnumerable<string> statements)
    {
        foreach (var raw in statements)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var noComments = StripComments(raw);
            var execMatches = ExecuteImmediate().Matches(noComments);
            if (execMatches.Count > 0)
            {
                foreach (Match m in execMatches)
                {
                    var inner = m.Groups[1].Value.Replace("''", "'", StringComparison.Ordinal);
                    var sanitizedInner = StripCommentsAndLiterals(inner);
                    if (!string.IsNullOrWhiteSpace(sanitizedInner))
                    {
                        yield return sanitizedInner;
                    }
                }

                var outerWithoutLiterals = StripCommentsAndLiterals(raw);
                if (!string.IsNullOrWhiteSpace(outerWithoutLiterals))
                {
                    yield return outerWithoutLiterals;
                }
            }
            else
            {
                var sanitized = StripCommentsAndLiterals(raw);
                foreach (var part in sanitized.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    yield return part;
                }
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
        m.Groups[g1].Success ? m.Groups[g1].Value : (m.Groups[g2].Success ? m.Groups[g2].Value : string.Empty);
}
