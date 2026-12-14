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
using static SharpPersistence.Migrator.Dialects.SqlFormatHelper;

namespace SharpPersistence.Migrator.Dialects;

internal sealed partial class OracleMigrationDialect
{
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
        var inDoubleQuote = false;
        var inBlockComment = false;
        char? altQuoteEnd = null;

        while (reader.ReadLine() is { } rawLine)
        {
            var trimmed = rawLine.Trim();
            if (!inSingleQuote && !inDoubleQuote && !inBlockComment && altQuoteEnd is null &&
                (trimmed.StartsWith("--", StringComparison.Ordinal) || string.IsNullOrEmpty(trimmed)))
            {
                if (inPlSqlBlock)
                {
                    current.AppendLine(rawLine);
                }

                continue;
            }

            if (!inPlSqlBlock && !inSingleQuote && !inDoubleQuote && !inBlockComment && altQuoteEnd is null &&
                IsPlSqlBlockStart(current, trimmed))
            {
                inPlSqlBlock = true;
            }

            if (inPlSqlBlock)
            {
                if (!inSingleQuote && !inDoubleQuote && !inBlockComment && altQuoteEnd is null && IsSlashTerminator(trimmed))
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
                    UpdateQuoteAndCommentState(rawLine, ref inSingleQuote, ref inDoubleQuote, ref inBlockComment, ref altQuoteEnd);
                    current.AppendLine(rawLine);
                }
            }
            else
            {
                if (!inSingleQuote && !inDoubleQuote && !inBlockComment && altQuoteEnd is null &&
                    IsSlashTerminator(trimmed) && current.Length == 0)
                {
                    continue;
                }

                var completed = ConsumeNonPlSqlLine(
                    rawLine,
                    current,
                    ref inSingleQuote,
                    ref inDoubleQuote,
                    ref inBlockComment,
                    ref altQuoteEnd,
                    out var startedPlSqlRemainder);

                foreach (var stmt in completed)
                {
                    yield return stmt;
                }

                if (startedPlSqlRemainder is not null)
                {
                    inPlSqlBlock = true;
                    UpdateQuoteAndCommentState(startedPlSqlRemainder, ref inSingleQuote, ref inDoubleQuote, ref inBlockComment, ref altQuoteEnd);
                    current.AppendLine(startedPlSqlRemainder);
                }
            }
        }

        var tail = current.ToString().Trim();
        if (!string.IsNullOrWhiteSpace(tail))
        {
            yield return inPlSqlBlock ? tail : tail.TrimEnd(';').Trim();
        }
    }

    private static bool IsSlashTerminator(string trimmed)
    {
        if (trimmed == "/")
        {
            return true;
        }

        if (trimmed.Length > 1 && trimmed[0] == '/')
        {
            var rest = trimmed[1..].TrimStart();
            return rest.StartsWith("--", StringComparison.Ordinal);
        }

        return false;
    }

    private static List<string> ConsumeNonPlSqlLine(
        string line,
        StringBuilder current,
        ref bool inSingleQuote,
        ref bool inDoubleQuote,
        ref bool inBlockComment,
        ref char? altQuoteEnd,
        out string? startedPlSqlRemainder)
    {
        startedPlSqlRemainder = null;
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
                    if (string.IsNullOrWhiteSpace(Services.SqlDdlPatterns.StripComments(current.ToString())) &&
                        i + 1 < line.Length &&
                        IsPlSqlBlockStart(current, line[(i + 1)..].Trim()))
                    {
                        current.Append(line, segmentStart, i + 1 - segmentStart);
                        startedPlSqlRemainder = line[(i + 1)..];
                        return completed;
                    }
                }

                continue;
            }

            if (altQuoteEnd is { } endDelim)
            {
                if (c == endDelim && i + 1 < line.Length && line[i + 1] == '\'')
                {
                    altQuoteEnd = null;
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

            if (inDoubleQuote)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        i++;
                    }
                    else
                    {
                        inDoubleQuote = false;
                    }
                }

                continue;
            }

            if (IsAltQuoteStart(line, i, out var closingDelim))
            {
                altQuoteEnd = closingDelim;
                i += 2;
            }
            else if (c == '\'')
            {
                inSingleQuote = true;
            }
            else if (c == '"')
            {
                inDoubleQuote = true;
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
                if (segmentStart < line.Length)
                {
                    var afterSemi = line[segmentStart..].Trim();
                    if (IsSlashTerminator(afterSemi))
                    {
                        segmentStart = line.Length;
                        break;
                    }

                    if (IsPlSqlBlockStart(current, afterSemi))
                    {
                        startedPlSqlRemainder = line[segmentStart..];
                        return completed;
                    }
                }
            }
        }

        if (segmentStart < line.Length)
        {
            current.Append(line, segmentStart, line.Length - segmentStart);
        }

        if (!inSingleQuote && !inDoubleQuote && !inBlockComment && altQuoteEnd is null && string.IsNullOrWhiteSpace(current.ToString()))
        {
            current.Clear();
        }
        else if (current.Length > 0)
        {
            current.AppendLine();
        }

        return completed;
    }

    private static void UpdateQuoteAndCommentState(
        string line,
        ref bool inSingleQuote,
        ref bool inDoubleQuote,
        ref bool inBlockComment,
        ref char? altQuoteEnd)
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

            if (altQuoteEnd is { } endDelim)
            {
                if (c == endDelim && i + 1 < line.Length && line[i + 1] == '\'')
                {
                    altQuoteEnd = null;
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

            if (inDoubleQuote)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        i++;
                    }
                    else
                    {
                        inDoubleQuote = false;
                    }
                }

                continue;
            }

            if (IsAltQuoteStart(line, i, out var closingDelim))
            {
                altQuoteEnd = closingDelim;
                i += 2;
            }
            else if (c == '\'')
            {
                inSingleQuote = true;
            }
            else if (c == '"')
            {
                inDoubleQuote = true;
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

    private static bool IsAltQuoteStart(string line, int index, out char closingDelimiter)
    {
        closingDelimiter = default;
        if (index + 2 >= line.Length)
        {
            return false;
        }

        if (line[index] is not ('q' or 'Q') || line[index + 1] != '\'')
        {
            return false;
        }

        if (index > 0)
        {
            var prev = line[index - 1];
            if (prev is 'n' or 'N')
            {
                if (index > 1 && IsIdentifierChar(line[index - 2]))
                {
                    return false;
                }
            }
            else if (IsIdentifierChar(prev))
            {
                return false;
            }
        }

        var open = line[index + 2];
        closingDelimiter = open switch
        {
            '[' => ']',
            '{' => '}',
            '(' => ')',
            '<' => '>',
            _ => open
        };
        return true;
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

        if (TryConsumeKeyword(rest, "EDITIONABLE", out var afterEd))
        {
            rest = afterEd;
        }
        else if (TryConsumeKeyword(rest, "NONEDITIONABLE", out var afterNonEd))
        {
            rest = afterNonEd;
        }

        if (StartsWithKeyword(rest, "PROCEDURE") ||
            StartsWithKeyword(rest, "FUNCTION") ||
            StartsWithKeyword(rest, "TRIGGER") ||
            StartsWithKeyword(rest, "PACKAGE"))
        {
            return true;
        }

        return TryConsumeKeyword(rest, "TYPE", out var afterType) &&
               StartsWithKeyword(afterType, "BODY");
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

}
