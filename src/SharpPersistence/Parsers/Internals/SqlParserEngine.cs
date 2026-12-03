using System.Text;
using SharpPersistence.Abstractions.ValueObjects;

namespace SharpPersistence.Parsers.Internals;

internal sealed class SqlParserEngine
{
    private const string StartPrefix = "#start#";
    private const string EndPrefix = "#end#";
    private string _sqlSource = string.Empty;

    internal ParsedSqlStorage ParsedSqlStatements { get; } = new();
    internal List<string> ValidationErrors { get; } = [];

    internal void Parse(string source, string sqlSource)
    {
        _sqlSource = sqlSource;
        ArgumentNullException.ThrowIfNull(source);

        if (source.StartsWith('\uFEFF'))
        {
            source = source[1..];
        }

        if (string.IsNullOrWhiteSpace(source))
        {
            return;
        }

        var lineRanges = SplitLineRanges(source);
        var sqlBlocks = new Dictionary<string, SqlBlockInfo>(StringComparer.OrdinalIgnoreCase);
        string? activeTag = null;
        var inSingleQuote = false;
        var inDoubleQuote = false;
        var inBacktickQuote = false;
        var inBracketQuote = false;
        var inBlockComment = false;

        for (var i = 0; i < lineRanges.Count; i++)
        {
            var (start, length) = lineRanges[i];
            var lineSpan = source.AsSpan(start, length);
            var wasInsideMultiLineToken = inSingleQuote || inDoubleQuote || inBacktickQuote || inBracketQuote || inBlockComment;
            AdvanceSqlLexicalState(lineSpan, ref inSingleQuote, ref inDoubleQuote, ref inBacktickQuote, ref inBracketQuote, ref inBlockComment);

            if (wasInsideMultiLineToken || lineSpan.IsWhiteSpace())
            {
                continue;
            }

            if (IsBlockTag(lineSpan, StartPrefix))
            {
                var line = new SqlLine { Number = i + 1, Text = source.Substring(start, length) };
                var uniqueTag = ExtractUniqueName(ref line, StartPrefix);
                if (!string.IsNullOrEmpty(uniqueTag))
                {
                    if (activeTag is not null)
                    {
                        ValidationErrors.Add(FormatParserExceptionMessage(
                            $"Nested or overlapping start tag '{uniqueTag}' found before end tag '{activeTag}'.",
                            lineNumber: line.Number,
                            column: GetColumnPosition(line.Text, StartPrefix),
                            sqlSource: _sqlSource));
                    }

                    if (sqlBlocks.ContainsKey(uniqueTag))
                    {
                        ValidationErrors.Add(FormatParserExceptionMessage(
                            "Duplicate tag '{0}' found. Each tag must be unique.",
                            actualValue: uniqueTag,
                            lineNumber: line.Number,
                            column: GetColumnPosition(line.Text, StartPrefix),
                            sqlSource: _sqlSource));
                    }
                    else
                    {
                        sqlBlocks[uniqueTag] = new SqlBlockInfo
                        {
                            StartLine = line.Number,
                            StartFound = true
                        };
                        activeTag = uniqueTag;
                    }
                }
            }
            else if (IsBlockTag(lineSpan, EndPrefix))
            {
                var line = new SqlLine { Number = i + 1, Text = source.Substring(start, length) };
                var uniqueTag = ExtractUniqueName(ref line, EndPrefix);
                switch (string.IsNullOrEmpty(uniqueTag))
                {
                    case false when sqlBlocks.TryGetValue(uniqueTag, out var existingBlock) && existingBlock.EndFound:
                        ValidationErrors.Add(FormatParserExceptionMessage(
                            "Duplicate end tag '{0}' found. Each tag must have a single end tag.",
                            actualValue: uniqueTag,
                            lineNumber: line.Number,
                            column: GetColumnPosition(line.Text, EndPrefix),
                            sqlSource: _sqlSource));
                        break;
                    case false when sqlBlocks.TryGetValue(uniqueTag, out var openBlock):
                        sqlBlocks[uniqueTag] = openBlock with { EndLine = line.Number, EndFound = true };
                        if (activeTag is not null &&
                            string.Equals(activeTag, uniqueTag, StringComparison.OrdinalIgnoreCase))
                        {
                            activeTag = null;
                        }
                        break;
                    case false:
                        ValidationErrors.Add(FormatParserExceptionMessage(
                            "End tag '{0}' found without corresponding start tag.",
                            actualValue: uniqueTag,
                            lineNumber: line.Number,
                            column: GetColumnPosition(line.Text, EndPrefix),
                            sqlSource: _sqlSource));
                        break;
                }
            }
        }

        foreach (var (key, blockInfo) in sqlBlocks)
        {
            if (!blockInfo.EndFound)
            {
                ValidationErrors.Add(FormatParserExceptionMessage(
                    "End tag '{0}' is missing.",
                    actualValue: key,
                    lineNumber: blockInfo.StartLine,
                    sqlSource: _sqlSource));
            }
        }

        foreach (var (uniqueTag, blockInfo) in sqlBlocks.Where(b => b.Value is { StartFound: true, EndFound: true }))
        {
            var sqlContent = new StringBuilder();

            for (var i = blockInfo.StartLine; i < blockInfo.EndLine - 1; i++)
            {
                var (lineStart, lineLen) = lineRanges[i];
                sqlContent.Append(source.AsSpan(lineStart, lineLen)).AppendLine();
            }

            var finalSql = sqlContent.ToString().Trim();
            if (string.IsNullOrEmpty(finalSql))
            {
                ValidationErrors.Add(FormatParserExceptionMessage(
                    "SQL block '{0}' is empty.",
                    actualValue: uniqueTag,
                    lineNumber: blockInfo.StartLine,
                    sqlSource: _sqlSource));
            }
            else if (!ParsedSqlStatements.TryAdd(uniqueTag, finalSql))
            {
                ValidationErrors.Add(FormatParserExceptionMessage(
                    "Duplicate tag '{0}' found across SQL sources. Each tag must be unique.",
                    actualValue: uniqueTag,
                    lineNumber: blockInfo.StartLine,
                    sqlSource: _sqlSource));
            }
        }
    }

    private static List<(int Start, int Length)> SplitLineRanges(string source)
    {
        var ranges = new List<(int Start, int Length)>();
        var pos = 0;
        for (var i = 0; i < source.Length; i++)
        {
            var c = source[i];
            if (c == '\r' || c == '\n')
            {
                ranges.Add((pos, i - pos));
                if (c == '\r' && i + 1 < source.Length && source[i + 1] == '\n')
                {
                    i++;
                }

                pos = i + 1;
            }
        }

        ranges.Add((pos, source.Length - pos));
        return ranges;
    }

    private static void AdvanceSqlLexicalState(
        ReadOnlySpan<char> line,
        ref bool inSingleQuote,
        ref bool inDoubleQuote,
        ref bool inBacktickQuote,
        ref bool inBracketQuote,
        ref bool inBlockComment)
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

            if (inBacktickQuote)
            {
                if (c == '`')
                {
                    if (i + 1 < line.Length && line[i + 1] == '`')
                    {
                        i++;
                    }
                    else
                    {
                        inBacktickQuote = false;
                    }
                }

                continue;
            }

            if (inBracketQuote)
            {
                if (c == '\'')
                {
                    inSingleQuote = true;
                }
                else if (c == ']')
                {
                    if (i + 1 < line.Length && line[i + 1] == ']')
                    {
                        i++;
                    }
                    else
                    {
                        inBracketQuote = false;
                    }
                }

                continue;
            }

            if (c == '\'')
            {
                inSingleQuote = true;
            }
            else if (c == '"')
            {
                inDoubleQuote = true;
            }
            else if (c == '`')
            {
                inBacktickQuote = true;
            }
            else if (c == '[')
            {
                inBracketQuote = true;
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

    private static bool IsBlockTag(ReadOnlySpan<char> lineText, ReadOnlySpan<char> prefix)
    {
        var trimmed = lineText.TrimStart();
        if (!trimmed.StartsWith("--", StringComparison.Ordinal))
        {
            return false;
        }

        trimmed = trimmed[2..].TrimStart();
        return trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private string ExtractUniqueName(ref SqlLine sqlLine, string prefix)
    {
        // find the prefix and extract everything after it
        var trimmedLine = sqlLine.Text.Trim();
        var prefixIndex = trimmedLine.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);

        if (prefixIndex == -1)
        {
            ValidationErrors.Add(FormatParserExceptionMessage(
                "Invalid {0} tag format. Expected format: -- {0} uniqueTag",
                actualValue: prefix,
                lineNumber: sqlLine.Number,
                column: 1,
                sqlSource: _sqlSource));
            return string.Empty;
        }

        // Extract everything after the prefix
        var startIndex = prefixIndex + prefix.Length;
        var extractedTag = startIndex < trimmedLine.Length
            ? trimmedLine[startIndex..].Trim()
            : string.Empty;

        if (string.IsNullOrWhiteSpace(extractedTag))
        {
            ValidationErrors.Add(FormatParserExceptionMessage(
                "The tag name is empty in {0} declaration.",
                actualValue: prefix,
                lineNumber: sqlLine.Number,
                column: GetColumnPosition(sqlLine.Text, prefix),
                sqlSource: _sqlSource));

            return string.Empty;
        }

        return extractedTag;
    }

    private static int GetColumnPosition(string lineText, string prefix)
    {
        var index = lineText.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        return index >= 0 ? index + prefix.Length + 1 : 1;
    }

    private static string FormatParserExceptionMessage(string message, object? actualValue = null,
        int? lineNumber = null, int? column = null, string? sqlSource = null)
    {
        var formattedMessage = actualValue is not null ? string.Format(message, actualValue) : message;

        if (sqlSource is not null && lineNumber is not null && column is not null)
        {
            return $"{sqlSource}:(line {lineNumber}, col {column}): error: {formattedMessage}";
        }

        if (lineNumber is not null && column is not null)
        {
            return $"Parsing error (line {lineNumber}, col {column}): error: {formattedMessage}";
        }

        if (sqlSource is not null && lineNumber is not null)
        {
            return $"{sqlSource}:(line {lineNumber}): error: {formattedMessage}";
        }

        if (lineNumber is not null)
        {
            return $"Parsing error (line {lineNumber}): error: {formattedMessage}";
        }

        if (sqlSource is not null)
        {
            return $"{sqlSource}: error: {formattedMessage}";
        }

        return $"Parsing error: {formattedMessage}";
    }
}