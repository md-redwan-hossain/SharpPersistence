namespace SharpPersistence.Parsers.Internals;

internal static class SqlLexicalScanner
{
    internal static void Advance(
        string source,
        int start,
        int length,
        ref bool inSingleQuote,
        ref bool inDoubleQuote,
        ref bool inBacktickQuote,
        ref int bracketDepth,
        ref int blockCommentDepth,
        ref string? dollarTag)
    {
        var end = start + length;
        for (var i = start; i < end; i++)
        {
            var c = source[i];

            if (blockCommentDepth > 0)
            {
                if (c == '/' && i + 1 < end && source[i + 1] == '*')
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
                if (c == '\'')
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
                if (c == '"')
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
                else if (c == '\'' && (i == start || source[i - 1] is '[' or ',' or '(' or '|' or '+' or '=' or ':' or '<' or '>' or '!' || char.IsWhiteSpace(source[i - 1])))
                {
                    inSingleQuote = true;
                }
                else if (c == '[')
                {
                    bracketDepth++;
                }
                else if (c == ']')
                {
                    if (bracketDepth == 1 && i + 1 < end && source[i + 1] == ']')
                    {
                        i++;
                    }
                    else
                    {
                        bracketDepth--;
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
                bracketDepth = 1;
            }
            else if (c == '$' && TryReadDollarTag(source, i, end, out var tag))
            {
                dollarTag = tag;
                i += tag.Length - 1;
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
        }
    }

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
