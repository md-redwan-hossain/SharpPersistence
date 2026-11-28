using System.Text;
using SharpPersistence.Abstractions.ValueObjects;

namespace SharpPersistence.Parsers.Internals;

internal sealed class SqlParserEngine
{
    private static readonly string[] NewLineSeparators = ["\r\n", "\n", "\r"];
    private const string StartPrefix = "#start#";
    private const string EndPrefix = "#end#";
    private string _sqlSource = string.Empty;

    internal ParsedSqlStorage ParsedSqlStatements { get; } = new();
    internal List<string> ValidationErrors { get; } = [];

    internal void Parse(string source, string sqlSource)
    {
        _sqlSource = sqlSource;
        ArgumentNullException.ThrowIfNull(source);

        if (string.IsNullOrWhiteSpace(source))
        {
            return;
        }

        var lines = source.Split(NewLineSeparators, StringSplitOptions.None);
        var sqlBlocks = new Dictionary<string, SqlBlockInfo>(StringComparer.OrdinalIgnoreCase);
        string? activeTag = null;

        for (var i = 0; i < lines.Length; i++)
        {
            var lineText = lines[i];
            if (string.IsNullOrWhiteSpace(lineText))
            {
                continue;
            }

            var line = new SqlLine { Number = i + 1, Text = lineText };

            if (IsBlockTag(lineText, StartPrefix))
            {
                var uniqueTag = ExtractUniqueName(ref line, StartPrefix);
                if (!string.IsNullOrEmpty(uniqueTag))
                {
                    if (activeTag is not null)
                    {
                        ValidationErrors.Add(FormatParserExceptionMessage(
                            $"Nested or overlapping start tag '{{0}}' found before end tag '{activeTag}'.",
                            actualValue: uniqueTag,
                            lineNumber: line.Number,
                            column: GetColumnPosition(line.Text, StartPrefix),
                            sqlSource: _sqlSource));
                    }
                    else if (sqlBlocks.ContainsKey(uniqueTag))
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
            else if (IsBlockTag(lineText, EndPrefix))
            {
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
                        if (string.Equals(activeTag, uniqueTag, StringComparison.OrdinalIgnoreCase))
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
                var lineText = lines[i].Trim();
                if (!string.IsNullOrEmpty(lineText))
                {
                    sqlContent.AppendLine(lineText);
                }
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