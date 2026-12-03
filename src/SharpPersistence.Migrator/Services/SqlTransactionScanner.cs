namespace SharpPersistence.Migrator.Services;

/// <summary>
/// Scans sanitized SQL scripts for explicit transaction-control boundaries (BEGIN/COMMIT/ROLLBACK)
/// and non-transactional DDL tokens (VACUUM, CONCURRENTLY).
/// </summary>
internal static class SqlTransactionScanner
{
    public static bool IsTransactionBeginStatement(string stmt)
    {
        var sanitized = SqlDdlPatterns.StripCommentsAndLiterals(stmt).Trim().TrimEnd(';').Trim();
        var span = sanitized.AsSpan();
        var pos = 0;
        var first = ReadSqlKeywordToken(span, ref pos);
        if (first.IsEmpty)
        {
            return false;
        }

        var second = ReadSqlKeywordToken(span, ref pos);
        if (first.Equals("BEGIN", StringComparison.OrdinalIgnoreCase))
        {
            return second.IsEmpty ||
                   second.Equals("WORK", StringComparison.OrdinalIgnoreCase) ||
                   second.Equals("TRANSACTION", StringComparison.OrdinalIgnoreCase) ||
                   second.Equals("ISOLATION", StringComparison.OrdinalIgnoreCase) ||
                   second.Equals("READ", StringComparison.OrdinalIgnoreCase) ||
                   second.Equals("DEFERRABLE", StringComparison.OrdinalIgnoreCase) ||
                   second.Equals("NOT", StringComparison.OrdinalIgnoreCase);
        }

        return first.Equals("START", StringComparison.OrdinalIgnoreCase) &&
               second.Equals("TRANSACTION", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsTransactionCommitStatement(string stmt)
    {
        var sanitized = SqlDdlPatterns.StripCommentsAndLiterals(stmt).Trim().TrimEnd(';').Trim();
        var span = sanitized.AsSpan();
        var pos = 0;
        var first = ReadSqlKeywordToken(span, ref pos);
        if (first.IsEmpty)
        {
            return false;
        }

        var second = ReadSqlKeywordToken(span, ref pos);
        return (first.Equals("COMMIT", StringComparison.OrdinalIgnoreCase) ||
                first.Equals("END", StringComparison.OrdinalIgnoreCase)) &&
               (second.IsEmpty ||
                second.Equals("WORK", StringComparison.OrdinalIgnoreCase) ||
                second.Equals("TRANSACTION", StringComparison.OrdinalIgnoreCase));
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
                i++;
            }

            var stmt = span[stmtStart..i].Trim();
            var startsWithAtomicEnd = false;
            if (atomicDepth > 0)
            {
                var p = 0;
                var first = ReadSqlKeywordToken(stmt, ref p);
                if (first.Equals("END", StringComparison.OrdinalIgnoreCase))
                {
                    startsWithAtomicEnd = true;
                }
            }

            UpdateAtomicBlockDepth(stmt, ref atomicDepth, ref caseDepth);

            if (!startsWithAtomicEnd && atomicDepth == 0 && IsTransactionControlOrNonTransactionalStatement(stmt))
            {
                return true;
            }
        }

        return false;
    }

    private static void UpdateAtomicBlockDepth(ReadOnlySpan<char> stmt, ref int atomicDepth, ref int caseDepth)
    {
        var pos = 0;
        var prevWasBegin = false;
        while (pos < stmt.Length)
        {
            while (pos < stmt.Length && !char.IsLetter(stmt[pos]) && stmt[pos] != '_')
            {
                if (!char.IsWhiteSpace(stmt[pos]))
                {
                    prevWasBegin = false;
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

            if (word.Equals("ATOMIC", StringComparison.OrdinalIgnoreCase) && prevWasBegin)
            {
                atomicDepth++;
            }
            else if (atomicDepth > 0 && word.Equals("CASE", StringComparison.OrdinalIgnoreCase))
            {
                caseDepth++;
            }
            else if (word.Equals("END", StringComparison.OrdinalIgnoreCase))
            {
                if (caseDepth > 0)
                {
                    caseDepth--;
                }
                else if (atomicDepth > 0)
                {
                    atomicDepth--;
                }
            }

            prevWasBegin = word.Equals("BEGIN", StringComparison.OrdinalIgnoreCase);
        }
    }

    public static bool ContainsConcurrentlyToken(string sanitizedSql)
    {
        var idx = 0;
        while ((idx = sanitizedSql.IndexOf("CONCURRENTLY", idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var beforeOk = idx == 0 || (!char.IsLetterOrDigit(sanitizedSql[idx - 1]) && sanitizedSql[idx - 1] != '_' && sanitizedSql[idx - 1] != '"');
            var afterIdx = idx + "CONCURRENTLY".Length;
            var afterOk = afterIdx >= sanitizedSql.Length || (!char.IsLetterOrDigit(sanitizedSql[afterIdx]) && sanitizedSql[afterIdx] != '_' && sanitizedSql[afterIdx] != '"');
            if (beforeOk && afterOk)
            {
                return true;
            }

            idx = afterIdx;
        }

        return false;
    }

    private static bool IsTransactionControlOrNonTransactionalStatement(ReadOnlySpan<char> stmt)
    {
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
        if (first.Equals("BEGIN", StringComparison.OrdinalIgnoreCase))
        {
            return second.IsEmpty ||
                   second.Equals("WORK", StringComparison.OrdinalIgnoreCase) ||
                   second.Equals("TRANSACTION", StringComparison.OrdinalIgnoreCase) ||
                   second.Equals("ISOLATION", StringComparison.OrdinalIgnoreCase) ||
                   second.Equals("READ", StringComparison.OrdinalIgnoreCase) ||
                   second.Equals("DEFERRABLE", StringComparison.OrdinalIgnoreCase) ||
                   second.Equals("NOT", StringComparison.OrdinalIgnoreCase);
        }

        if (first.Equals("COMMIT", StringComparison.OrdinalIgnoreCase) ||
            first.Equals("ROLLBACK", StringComparison.OrdinalIgnoreCase) ||
            first.Equals("END", StringComparison.OrdinalIgnoreCase))
        {
            return second.IsEmpty ||
                   second.Equals("WORK", StringComparison.OrdinalIgnoreCase) ||
                   second.Equals("TRANSACTION", StringComparison.OrdinalIgnoreCase) ||
                   second.Equals("AND", StringComparison.OrdinalIgnoreCase);
        }

        return first.Equals("START", StringComparison.OrdinalIgnoreCase) &&
               second.Equals("TRANSACTION", StringComparison.OrdinalIgnoreCase);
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
