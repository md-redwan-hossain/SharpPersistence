namespace SharpPersistence.Migrator.Services;

/// <summary>
/// Scans sanitized SQL scripts for explicit transaction-control boundaries (BEGIN/COMMIT/ROLLBACK/ABORT)
/// and non-transactional DDL tokens (VACUUM, CONCURRENTLY, CREATE/DROP DATABASE, ALTER SYSTEM, DISCARD ALL).
/// </summary>
internal static class SqlTransactionScanner
{
    public static bool IsTransactionBeginStatement(string stmt)
    {
        var sanitized = SqlDdlPatterns.StripCommentsAndLiterals(stmt).Trim().TrimEnd(';').Trim();
        return IsTransactionBeginStatement(sanitized.AsSpan());
    }

    public static bool IsTransactionCommitStatement(string stmt)
    {
        var sanitized = SqlDdlPatterns.StripCommentsAndLiterals(stmt).Trim().TrimEnd(';').Trim();
        return IsTransactionCommitStatement(sanitized.AsSpan());
    }

    public static bool IsTransactionRollbackStatement(string stmt)
    {
        var sanitized = SqlDdlPatterns.StripCommentsAndLiterals(stmt).Trim().TrimEnd(';').Trim();
        return IsTransactionRollbackStatement(sanitized.AsSpan());
    }

    public static bool ContainsNonOuterTransactionalControl(string sql)
    {
        var sanitized = SqlDdlPatterns.StripCommentsAndLiterals(sql);
        return ContainsConcurrentlyToken(sanitized) || ContainsTransactionControlTokens(sanitized);
    }

    public static bool ContainsTransactionControlTokens(string sanitizedSql)
    {
        var span = sanitizedSql.AsSpan();
        var i = 0;
        var atomicDepth = 0;
        var plsqlDepth = 0;
        var caseDepth = 0;

        while (i < span.Length)
        {
            while (i < span.Length && (char.IsWhiteSpace(span[i]) || span[i] == ';'))
            {
                i++;
            }

            if (i >= span.Length)
            {
                break;
            }

            var stmtStart = i;
            while (i < span.Length && span[i] != ';')
            {
                if (span[i] == '"')
                {
                    SkipDoubleQuotedIdentifier(span, ref i);
                    continue;
                }

                i++;
            }

            var stmt = span[stmtStart..i].Trim();
            var startsWithBlockEnd = false;
            if (atomicDepth > 0 || plsqlDepth > 0)
            {
                var p = 0;
                var first = ReadSqlKeywordToken(stmt, ref p);
                if (first.Equals("END", StringComparison.OrdinalIgnoreCase))
                {
                    startsWithBlockEnd = true;
                }
            }

            UpdateBlockDepth(stmt, ref atomicDepth, ref plsqlDepth, ref caseDepth);

            if (!startsWithBlockEnd && atomicDepth == 0 && plsqlDepth == 0 && IsTransactionControlOrNonTransactionalStatement(stmt))
            {
                return true;
            }
        }

        return false;
    }

    private static void UpdateBlockDepth(
        ReadOnlySpan<char> stmt,
        ref int atomicDepth,
        ref int plsqlDepth,
        ref int caseDepth)
    {
        var pos = 0;
        while (pos < stmt.Length)
        {
            while (pos < stmt.Length && !char.IsLetter(stmt[pos]) && stmt[pos] != '_')
            {
                if (stmt[pos] == '"')
                {
                    SkipDoubleQuotedIdentifier(stmt, ref pos);
                    continue;
                }

                pos++;
            }

            if (pos >= stmt.Length)
            {
                break;
            }

            var word = ReadSqlKeywordToken(stmt, ref pos);
            if (word.IsEmpty)
            {
                break;
            }

            if (word.Equals("BEGIN", StringComparison.OrdinalIgnoreCase))
            {
                var nextPos = pos;
                while (nextPos < stmt.Length && char.IsWhiteSpace(stmt[nextPos]))
                {
                    nextPos++;
                }

                if (nextPos < stmt.Length)
                {
                    if (stmt[nextPos] == '"')
                    {
                        plsqlDepth++;
                    }
                    else if (char.IsLetter(stmt[nextPos]) || stmt[nextPos] == '_')
                    {
                        var nextWord = ReadSqlKeywordToken(stmt, ref nextPos);
                        if (nextWord.Equals("ATOMIC", StringComparison.OrdinalIgnoreCase))
                        {
                            atomicDepth++;
                            pos = nextPos;
                        }
                        else if (!IsBeginTransactionModifier(nextWord))
                        {
                            plsqlDepth++;
                        }
                    }
                    else
                    {
                        plsqlDepth++;
                    }
                }
            }
            else if ((atomicDepth > 0 || plsqlDepth > 0) && word.Equals("CASE", StringComparison.OrdinalIgnoreCase))
            {
                caseDepth++;
            }
            else if (word.Equals("END", StringComparison.OrdinalIgnoreCase))
            {
                var nextPos = pos;
                var nextWord = ReadSqlKeywordToken(stmt, ref nextPos);
                if (nextWord.Equals("IF", StringComparison.OrdinalIgnoreCase) ||
                    nextWord.Equals("LOOP", StringComparison.OrdinalIgnoreCase))
                {
                    pos = nextPos;
                    continue;
                }

                if (caseDepth > 0)
                {
                    caseDepth--;
                    if (nextWord.Equals("CASE", StringComparison.OrdinalIgnoreCase))
                    {
                        pos = nextPos;
                    }
                }
                else if (atomicDepth > 0)
                {
                    atomicDepth--;
                }
                else if (plsqlDepth > 0)
                {
                    plsqlDepth--;
                }
            }
        }
    }

    public static bool ContainsConcurrentlyToken(string sanitizedSql)
    {
        var span = sanitizedSql.AsSpan();
        var i = 0;
        while (i < span.Length)
        {
            while (i < span.Length && (char.IsWhiteSpace(span[i]) || span[i] == ';'))
            {
                i++;
            }

            if (i >= span.Length)
            {
                break;
            }

            var stmtStart = i;
            while (i < span.Length && span[i] != ';')
            {
                if (span[i] == '"')
                {
                    SkipDoubleQuotedIdentifier(span, ref i);
                    continue;
                }

                i++;
            }

            var stmt = span[stmtStart..i].Trim();
            if (IsConcurrentlyDdlStatement(stmt))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsConcurrentlyDdlStatement(ReadOnlySpan<char> stmt)
    {
        var pos = 0;
        var first = ReadSqlKeywordToken(stmt, ref pos);
        if (first.IsEmpty)
        {
            return false;
        }

        if (first.Equals("CREATE", StringComparison.OrdinalIgnoreCase))
        {
            var second = ReadSqlKeywordToken(stmt, ref pos);
            if (second.Equals("UNIQUE", StringComparison.OrdinalIgnoreCase))
            {
                second = ReadSqlKeywordToken(stmt, ref pos);
            }

            if (!second.Equals("INDEX", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var third = ReadSqlKeywordToken(stmt, ref pos);
            return third.Equals("CONCURRENTLY", StringComparison.OrdinalIgnoreCase);
        }

        if (first.Equals("DROP", StringComparison.OrdinalIgnoreCase))
        {
            var second = ReadSqlKeywordToken(stmt, ref pos);
            if (!second.Equals("INDEX", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var third = ReadSqlKeywordToken(stmt, ref pos);
            return third.Equals("CONCURRENTLY", StringComparison.OrdinalIgnoreCase);
        }

        if (first.Equals("REFRESH", StringComparison.OrdinalIgnoreCase))
        {
            var second = ReadSqlKeywordToken(stmt, ref pos);
            var third = ReadSqlKeywordToken(stmt, ref pos);
            if (!second.Equals("MATERIALIZED", StringComparison.OrdinalIgnoreCase) ||
                !third.Equals("VIEW", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var fourth = ReadSqlKeywordToken(stmt, ref pos);
            return fourth.Equals("CONCURRENTLY", StringComparison.OrdinalIgnoreCase);
        }

        if (first.Equals("REINDEX", StringComparison.OrdinalIgnoreCase))
        {
            return ContainsUnquotedKeyword(stmt[pos..], "CONCURRENTLY");
        }

        return false;
    }

    private static bool ContainsUnquotedKeyword(ReadOnlySpan<char> span, string keyword)
    {
        var pos = 0;
        while (pos < span.Length)
        {
            while (pos < span.Length && !char.IsLetter(span[pos]) && span[pos] != '_')
            {
                if (span[pos] == '"')
                {
                    SkipDoubleQuotedIdentifier(span, ref pos);
                    continue;
                }

                pos++;
            }

            if (pos >= span.Length)
            {
                break;
            }

            var word = ReadSqlKeywordToken(span, ref pos);
            if (word.Equals(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static void SkipDoubleQuotedIdentifier(ReadOnlySpan<char> span, ref int pos)
    {
        pos++; // opening quote
        while (pos < span.Length)
        {
            if (span[pos] == '"')
            {
                pos++;
                if (pos < span.Length && span[pos] == '"')
                {
                    pos++;
                    continue;
                }

                break;
            }

            pos++;
        }
    }

    private static bool IsBeginTransactionModifier(ReadOnlySpan<char> token)
        => token.Equals("WORK", StringComparison.OrdinalIgnoreCase) ||
           token.Equals("TRANSACTION", StringComparison.OrdinalIgnoreCase) ||
           token.Equals("ISOLATION", StringComparison.OrdinalIgnoreCase) ||
           token.Equals("READ", StringComparison.OrdinalIgnoreCase) ||
           token.Equals("DEFERRABLE", StringComparison.OrdinalIgnoreCase) ||
           token.Equals("NOT", StringComparison.OrdinalIgnoreCase);

    private static bool IsTransactionEndModifier(ReadOnlySpan<char> token)
        => token.IsEmpty ||
           token.Equals("WORK", StringComparison.OrdinalIgnoreCase) ||
           token.Equals("TRANSACTION", StringComparison.OrdinalIgnoreCase) ||
           token.Equals("AND", StringComparison.OrdinalIgnoreCase);

    private static bool IsTransactionBeginStatement(ReadOnlySpan<char> stmt)
    {
        var pos = 0;
        var first = ReadSqlKeywordToken(stmt, ref pos);
        if (first.IsEmpty)
        {
            return false;
        }

        var second = ReadSqlKeywordToken(stmt, ref pos);
        if (first.Equals("BEGIN", StringComparison.OrdinalIgnoreCase))
        {
            return second.IsEmpty || IsBeginTransactionModifier(second);
        }

        return first.Equals("START", StringComparison.OrdinalIgnoreCase) &&
               second.Equals("TRANSACTION", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTransactionCommitStatement(ReadOnlySpan<char> stmt)
    {
        var pos = 0;
        var first = ReadSqlKeywordToken(stmt, ref pos);
        if (first.IsEmpty)
        {
            return false;
        }

        var second = ReadSqlKeywordToken(stmt, ref pos);
        return (first.Equals("COMMIT", StringComparison.OrdinalIgnoreCase) ||
                first.Equals("END", StringComparison.OrdinalIgnoreCase)) &&
               IsTransactionEndModifier(second);
    }

    private static bool IsTransactionRollbackStatement(ReadOnlySpan<char> stmt)
    {
        var pos = 0;
        var first = ReadSqlKeywordToken(stmt, ref pos);
        if (first.IsEmpty)
        {
            return false;
        }

        var second = ReadSqlKeywordToken(stmt, ref pos);
        return (first.Equals("ROLLBACK", StringComparison.OrdinalIgnoreCase) ||
                first.Equals("ABORT", StringComparison.OrdinalIgnoreCase)) &&
               IsTransactionEndModifier(second);
    }

    private static bool IsTransactionControlOrNonTransactionalStatement(ReadOnlySpan<char> stmt)
    {
        if (IsTransactionBeginStatement(stmt) || IsTransactionCommitStatement(stmt))
        {
            return true;
        }

        var pos = 0;
        var first = ReadSqlKeywordToken(stmt, ref pos);
        if (first.IsEmpty)
        {
            return false;
        }

        if (first.Equals("VACUUM", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var second = ReadSqlKeywordToken(stmt, ref pos);
        if (first.Equals("ROLLBACK", StringComparison.OrdinalIgnoreCase))
        {
            return IsTransactionEndModifier(second) ||
                   second.Equals("PREPARED", StringComparison.OrdinalIgnoreCase);
        }

        if (first.Equals("COMMIT", StringComparison.OrdinalIgnoreCase))
        {
            return second.Equals("PREPARED", StringComparison.OrdinalIgnoreCase);
        }

        if (first.Equals("ABORT", StringComparison.OrdinalIgnoreCase))
        {
            return IsTransactionEndModifier(second);
        }

        if (first.Equals("CREATE", StringComparison.OrdinalIgnoreCase) ||
            first.Equals("DROP", StringComparison.OrdinalIgnoreCase))
        {
            return second.Equals("DATABASE", StringComparison.OrdinalIgnoreCase) ||
                   second.Equals("TABLESPACE", StringComparison.OrdinalIgnoreCase);
        }

        if (first.Equals("ALTER", StringComparison.OrdinalIgnoreCase))
        {
            if (second.Equals("SYSTEM", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (second.Equals("TYPE", StringComparison.OrdinalIgnoreCase))
            {
                return ContainsAlterTypeAddValue(stmt[pos..]);
            }

            return false;
        }

        if (first.Equals("DISCARD", StringComparison.OrdinalIgnoreCase))
        {
            return second.Equals("ALL", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static bool ContainsAlterTypeAddValue(ReadOnlySpan<char> rest)
    {
        var pos = 0;
        var prevWasAdd = false;
        while (pos < rest.Length)
        {
            if (rest[pos] == '"')
            {
                SkipDoubleQuotedIdentifier(rest, ref pos);
                prevWasAdd = false;
                continue;
            }

            if (char.IsLetter(rest[pos]) || rest[pos] == '_')
            {
                var token = ReadSqlKeywordToken(rest, ref pos);
                if (prevWasAdd && token.Equals("VALUE", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                prevWasAdd = token.Equals("ADD", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!char.IsWhiteSpace(rest[pos]))
            {
                prevWasAdd = false;
            }

            pos++;
        }

        return false;
    }

    private static ReadOnlySpan<char> ReadSqlKeywordToken(ReadOnlySpan<char> span, ref int pos)
    {
        while (pos < span.Length && char.IsWhiteSpace(span[pos]))
        {
            pos++;
        }

        var start = pos;
        while (pos < span.Length && (char.IsLetterOrDigit(span[pos]) || span[pos] == '_'))
        {
            pos++;
        }

        return span[start..pos];
    }
}
