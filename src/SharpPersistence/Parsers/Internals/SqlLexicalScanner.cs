namespace SharpPersistence.Parsers.Internals;

internal static class SqlLexicalScanner
{
    private const string EscapeStringTag = "E'";
    private const string BracketIdentifierTag = "]";

    internal static void Advance(
        string source,
        int start,
        int length,
        ref bool inSingleQuote,
        ref bool inDoubleQuote,
        ref bool inBacktickQuote,
        ref int bracketDepth,
        ref int blockCommentDepth,
        ref string? dollarTag,
        bool allowNestedBlockComments = false,
        bool allowBackslashEscapes = false)
    {
        var prevLineEndedWithArrayOrExpr = false;
        Advance(
            source,
            start,
            length,
            ref inSingleQuote,
            ref inDoubleQuote,
            ref inBacktickQuote,
            ref bracketDepth,
            ref blockCommentDepth,
            ref dollarTag,
            ref prevLineEndedWithArrayOrExpr,
            allowNestedBlockComments,
            allowBackslashEscapes);
    }

    internal static void Advance(
        string source,
        int start,
        int length,
        ref bool inSingleQuote,
        ref bool inDoubleQuote,
        ref bool inBacktickQuote,
        ref int bracketDepth,
        ref int blockCommentDepth,
        ref string? dollarTag,
        ref bool prevLineEndedWithArrayOrExpr,
        bool allowNestedBlockComments = false,
        bool allowBackslashEscapes = false)
    {
        var end = start + length;
        var lastTokenEnd = -1;
        for (var i = start; i < end; i++)
        {
            var c = source[i];

            if (blockCommentDepth > 0)
            {
                if (allowNestedBlockComments && c == '/' && i + 1 < end && source[i + 1] == '*')
                {
                    blockCommentDepth++;
                    i++;
                }
                else if (c == '*' && i + 1 < end && source[i + 1] == '/')
                {
                    blockCommentDepth--;
                    i++;
                }

                continue;
            }

            if (dollarTag is not null)
            {
                if (ReferenceEquals(dollarTag, EscapeStringTag) || dollarTag == EscapeStringTag)
                {
                    if (c == '\\' && i + 1 < end)
                    {
                        i++;
                    }
                    else if (c == '\'')
                    {
                        if (i + 1 < end && source[i + 1] == '\'')
                        {
                            i++;
                        }
                        else
                        {
                            dollarTag = null;
                        }
                    }

                    continue;
                }

                if (ReferenceEquals(dollarTag, BracketIdentifierTag) || dollarTag == BracketIdentifierTag)
                {
                    if (c == ']')
                    {
                        if (i + 1 < end && source[i + 1] == ']')
                        {
                            i++;
                        }
                        else
                        {
                            dollarTag = null;
                        }
                    }

                    continue;
                }

                if (dollarTag.Length == 3 && dollarTag[0] == 'Q')
                {
                    if (c == dollarTag[1] && i + 1 < end && source[i + 1] == '\'')
                    {
                        i++;
                        dollarTag = null;
                    }

                    continue;
                }

                if (c == '$' &&
                    i + dollarTag.Length <= end &&
                    string.CompareOrdinal(source, i, dollarTag, 0, dollarTag.Length) == 0)
                {
                    i += dollarTag.Length - 1;
                    dollarTag = null;
                }

                continue;
            }

            if (inSingleQuote)
            {
                if (allowBackslashEscapes && c == '\\' && i + 1 < end)
                {
                    i++;
                }
                else if (c == '\'')
                {
                    if (i + 1 < end && source[i + 1] == '\'')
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
                if (allowBackslashEscapes && c == '\\' && i + 1 < end)
                {
                    i++;
                }
                else if (c == '"')
                {
                    if (i + 1 < end && source[i + 1] == '"')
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
                    if (i + 1 < end && source[i + 1] == '`')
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

            if (bracketDepth > 0)
            {
                if (c == '-' && i + 1 < end && source[i + 1] == '-')
                {
                    break;
                }
                else if (c == '/' && i + 1 < end && source[i + 1] == '*')
                {
                    blockCommentDepth = 1;
                    i++;
                }
                else if (TryStartEscapeOrOracleQString(source, start, i, end, out var nestedTag, out var advanceBy))
                {
                    dollarTag = nestedTag;
                    i += advanceBy;
                }
                else if (c == '\'' && (i == start ||
                         source[i - 1] is '[' or ',' or '(' or '|' or '+' or '-' or '*' or '/' or '%' or '=' or ':' or '<' or '>' or '!' or '&' or '~' or '?' or '^' or '@' ||
                         char.IsWhiteSpace(source[i - 1]) ||
                         (source[i - 1] is 'N' or 'n' or 'B' or 'b' or 'X' or 'x' &&
                          (i - 1 == start || !IsIdentifierChar(source[i - 2])))))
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
                else if (c == '$' &&
                         (i == start || !IsIdentifierChar(source[i - 1])) &&
                         TryReadDollarTag(source, i, end, out var nestedDollarTag))
                {
                    dollarTag = nestedDollarTag;
                    i += nestedDollarTag.Length - 1;
                }
                else if (c == '[')
                {
                    bracketDepth++;
                }
                else if (c == ']')
                {
                    bracketDepth--;
                }

                continue;
            }

            if (TryStartEscapeOrOracleQString(source, start, i, end, out var specialTag, out var specialAdvance))
            {
                dollarTag = specialTag;
                i += specialAdvance;
            }
            else if (c == '\'')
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
                if (IsSubscriptOrArrayStart(source, start, i, prevLineEndedWithArrayOrExpr))
                {
                    bracketDepth = 1;
                }
                else
                {
                    dollarTag = BracketIdentifierTag;
                }

                lastTokenEnd = i;
            }
            else if (c == '$' &&
                     (i == start || !IsIdentifierChar(source[i - 1])) &&
                     TryReadDollarTag(source, i, end, out var tag))
            {
                dollarTag = tag;
                i += tag.Length - 1;
                lastTokenEnd = i;
            }
            else if (c == '-' && i + 1 < end && source[i + 1] == '-')
            {
                break;
            }
            else if (c == '/' && i + 1 < end && source[i + 1] == '*')
            {
                blockCommentDepth = 1;
                i++;
            }
            else if (!char.IsWhiteSpace(c))
            {
                lastTokenEnd = i;
            }
        }

        if (lastTokenEnd >= start &&
            !inSingleQuote &&
            !inDoubleQuote &&
            !inBacktickQuote &&
            blockCommentDepth == 0 &&
            dollarTag is null)
        {
            prevLineEndedWithArrayOrExpr = EndsWithArrayOrSubscriptTarget(source, start, lastTokenEnd);
        }
    }

    private static bool TryStartEscapeOrOracleQString(
        string source,
        int start,
        int index,
        int end,
        out string tag,
        out int advanceBy)
    {
        var c = source[index];

        // PostgreSQL escape string literal: E'...' or e'...'
        if ((c is 'e' or 'E') &&
            index + 1 < end &&
            source[index + 1] == '\'' &&
            (index == start || !IsIdentifierChar(source[index - 1])))
        {
            tag = EscapeStringTag;
            advanceBy = 1;
            return true;
        }

        // Oracle alternative quoting: q'<delim>...<close>' or nq'<delim>...<close>'
        if ((c is 'q' or 'Q') &&
            index + 2 < end &&
            source[index + 1] == '\'' &&
            !char.IsWhiteSpace(source[index + 2]) &&
            IsValidOracleQPrefix(source, start, index))
        {
            var closeDelim = source[index + 2] switch
            {
                '[' => ']',
                '(' => ')',
                '{' => '}',
                '<' => '>',
                var other => other
            };

            tag = closeDelim switch
            {
                ']' => "Q]'",
                ')' => "Q)'",
                '}' => "Q}'",
                '>' => "Q>'",
                _ => string.Concat("Q", closeDelim, "'")
            };
            advanceBy = 2;
            return true;
        }

        tag = string.Empty;
        advanceBy = 0;
        return false;
    }

    private static bool IsValidOracleQPrefix(string source, int start, int qIndex)
    {
        if (qIndex == start || !IsIdentifierChar(source[qIndex - 1]))
        {
            return true;
        }

        return source[qIndex - 1] is 'n' or 'N' &&
               (qIndex - 1 == start || !IsIdentifierChar(source[qIndex - 2]));
    }

    private static bool IsSubscriptOrArrayStart(
        string source,
        int start,
        int bracketIndex,
        bool prevLineEndedWithArrayOrExpr)
    {
        if (bracketIndex <= start)
        {
            return prevLineEndedWithArrayOrExpr;
        }

        var prev = source[bracketIndex - 1];
        if (prev is ')' or ']')
        {
            return true;
        }

        if (IsIdentifierChar(prev))
        {
            var prevWordEnd = bracketIndex - 1;
            var k = prevWordEnd;
            while (k >= start && IsIdentifierChar(source[k]))
            {
                k--;
            }

            var word = source.AsSpan(k + 1, prevWordEnd - k);
            if (IsSqlKeywordBeforeBracketIdentifier(word))
            {
                return false;
            }

            return true;
        }

        if (!char.IsWhiteSpace(prev))
        {
            return false;
        }

        var j = bracketIndex - 1;
        while (j >= start && char.IsWhiteSpace(source[j]))
        {
            j--;
        }

        if (j < start)
        {
            return prevLineEndedWithArrayOrExpr;
        }

        return EndsWithArrayOrSubscriptTarget(source, start, j);
    }

    private static bool EndsWithArrayOrSubscriptTarget(string source, int start, int lastNonWhitespaceIndex)
    {
        if (source[lastNonWhitespaceIndex] is ']' or ')')
        {
            return true;
        }

        // PostgreSQL: ARRAY [ ... ] (including across line breaks)
        var j = lastNonWhitespaceIndex;
        while (j >= start && IsIdentifierChar(source[j]))
        {
            j--;
        }

        var wordStart = j + 1;
        return lastNonWhitespaceIndex - wordStart + 1 == 5 &&
               string.Compare(source, wordStart, "ARRAY", 0, 5, StringComparison.OrdinalIgnoreCase) == 0;
    }

    private static bool IsSqlKeywordBeforeBracketIdentifier(ReadOnlySpan<char> word) =>
        word.Equals("SELECT", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("FROM", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("JOIN", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("INTO", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("UPDATE", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("DELETE", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("WHERE", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("AND", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("OR", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("NOT", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("AS", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("ON", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("BY", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("SET", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("IN", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("HAVING", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("DISTINCT", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("CASE", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("WHEN", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("THEN", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("ELSE", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("EXEC", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("EXECUTE", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("TABLE", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("VIEW", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("INDEX", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("SCHEMA", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("DATABASE", StringComparison.OrdinalIgnoreCase);

    private static bool IsIdentifierChar(char c) =>
        char.IsLetterOrDigit(c) || c == '_' || c == '$' || c == '#';

    private static bool TryReadDollarTag(string source, int startIndex, int end, out string tag)
    {
        tag = string.Empty;
        if (startIndex + 1 >= end || source[startIndex] != '$')
        {
            return false;
        }

        if (source[startIndex + 1] == '$')
        {
            tag = "$$";
            return true;
        }

        if (!(char.IsLetter(source[startIndex + 1]) || source[startIndex + 1] == '_'))
        {
            return false;
        }

        for (var j = startIndex + 2; j < end; j++)
        {
            var ch = source[j];
            if (ch == '$')
            {
                tag = source.Substring(startIndex, j - startIndex + 1);
                return true;
            }

            if (!(char.IsLetterOrDigit(ch) || ch == '_'))
            {
                return false;
            }
        }

        return false;
    }
}
