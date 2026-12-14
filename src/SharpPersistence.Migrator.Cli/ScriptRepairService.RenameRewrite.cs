using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Cli.Ui;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Cli;

internal static partial class ScriptRepairService
{
    private static string RewriteRenamedIdentifierInSql(string sql, string oldName, string newName, string objectType)
    {
        if (string.IsNullOrWhiteSpace(sql) || string.IsNullOrWhiteSpace(oldName) || string.IsNullOrWhiteSpace(newName) ||
            string.Equals(oldName, newName, StringComparison.Ordinal))
        {
            return sql;
        }

        if (TryRewriteWrappedDdl(sql, inner => RewriteRenamedIdentifierInSql(inner, oldName, newName, objectType), out var wrappedResult))
        {
            return wrappedResult;
        }

        var tokens = TokenizeSqlForRename(sql);
        var targetIndex = FindDdlTargetIdentifierIndex(tokens, oldName, objectType);
        if (targetIndex < 0)
        {
            for (var i = 0; i < tokens.Count; i++)
            {
                if (tokens[i].IsIdentifier &&
                    string.Equals(tokens[i].UnquotedText, oldName, StringComparison.OrdinalIgnoreCase) &&
                    !(i + 1 < tokens.Count && tokens[i + 1].RawText == "."))
                {
                    targetIndex = i;
                    break;
                }
            }
        }

        if (targetIndex < 0)
        {
            return sql;
        }

        var tok = tokens[targetIndex];
        var replacement = FormatRenamedIdentifier(newName, tok.IsQuoted);
        return string.Concat(sql.AsSpan(0, tok.Start), replacement, sql.AsSpan(tok.Start + tok.Length));
    }

    private static string RewriteRenamedColumnInParentheses(
        string sql,
        string oldColumnName,
        string newColumnName,
        bool isCreateTable = false)
    {
        if (string.IsNullOrWhiteSpace(sql) || string.IsNullOrWhiteSpace(oldColumnName) || string.IsNullOrWhiteSpace(newColumnName) ||
            string.Equals(oldColumnName, newColumnName, StringComparison.Ordinal))
        {
            return sql;
        }

        if (TryRewriteWrappedDdl(sql, inner => RewriteRenamedColumnInParentheses(inner, oldColumnName, newColumnName, isCreateTable), out var wrappedResult))
        {
            return wrappedResult;
        }

        var tokens = TokenizeSqlForRename(sql);
        var sb = new System.Text.StringBuilder(sql.Length);
        var lastPos = 0;
        var parenDepth = 0;
        var afterReferences = false;
        var referencesDepth = -1;
        var inWhereClause = false;
        var atCreateTableItemStart = false;

        for (var i = 0; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            if (tok.RawText == ";")
            {
                afterReferences = false;
                referencesDepth = -1;
                inWhereClause = false;
                atCreateTableItemStart = false;
                continue;
            }

            if (!tok.IsQuoted && tok.IsIdentifier &&
                string.Equals(tok.RawText, "REFERENCES", StringComparison.OrdinalIgnoreCase))
            {
                afterReferences = true;
                referencesDepth = parenDepth;
                continue;
            }

            if (parenDepth == 0 && !tok.IsQuoted && tok.IsIdentifier &&
                string.Equals(tok.RawText, "WHERE", StringComparison.OrdinalIgnoreCase))
            {
                inWhereClause = true;
                continue;
            }

            if (tok.RawText == ",")
            {
                if (afterReferences && parenDepth == referencesDepth)
                {
                    afterReferences = false;
                    referencesDepth = -1;
                }

                if (isCreateTable && parenDepth == 1)
                {
                    atCreateTableItemStart = true;
                }

                continue;
            }

            if (tok.RawText == "(")
            {
                parenDepth++;
                if (isCreateTable && parenDepth == 1)
                {
                    atCreateTableItemStart = true;
                }

                continue;
            }

            if (tok.RawText == ")")
            {
                if (parenDepth > 0) parenDepth--;
                if (afterReferences && parenDepth < referencesDepth)
                {
                    afterReferences = false;
                    referencesDepth = -1;
                }

                if (isCreateTable && parenDepth == 0)
                {
                    atCreateTableItemStart = false;
                }

                continue;
            }

            var isCreateTableColumnDefName = isCreateTable && parenDepth == 1 && atCreateTableItemStart;
            if (isCreateTable && parenDepth == 1 && atCreateTableItemStart)
            {
                atCreateTableItemStart = false;
                if (!tok.IsQuoted && tok.IsIdentifier &&
                    (string.Equals(tok.RawText, "CONSTRAINT", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(tok.RawText, "PRIMARY", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(tok.RawText, "UNIQUE", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(tok.RawText, "FOREIGN", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(tok.RawText, "CHECK", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(tok.RawText, "EXCLUDE", StringComparison.OrdinalIgnoreCase)))
                {
                    isCreateTableColumnDefName = false;
                }
            }

            var eligiblePosition = isCreateTable
                ? (isCreateTableColumnDefName || parenDepth >= 2)
                : (parenDepth > 0 || inWhereClause);

            var isTypeCastTarget = !tok.IsQuoted && i >= 2 && tokens[i - 1].RawText == ":" && tokens[i - 2].RawText == ":";
            var isUnquotedKeywordOrType = !tok.IsQuoted && !isCreateTableColumnDefName && IsSqlKeywordOrType(tok.RawText);

            if (!afterReferences &&
                eligiblePosition &&
                !isTypeCastTarget &&
                !isUnquotedKeywordOrType &&
                tok.IsIdentifier &&
                string.Equals(tok.UnquotedText, oldColumnName, StringComparison.OrdinalIgnoreCase) &&
                !(i + 1 < tokens.Count && tokens[i + 1].RawText is "." or "("))
            {
                sb.Append(sql, lastPos, tok.Start - lastPos);
                sb.Append(FormatRenamedIdentifier(newColumnName, tok.IsQuoted));
                lastPos = tok.Start + tok.Length;
            }
        }

        if (lastPos == 0)
        {
            return sql;
        }

        sb.Append(sql, lastPos, sql.Length - lastPos);
        return sb.ToString();
    }

    private static bool TryRewriteWrappedDdl(string sql, Func<string, string> rewriter, out string result)
    {
        result = sql;
        var span = sql.AsSpan();
        var trimmedStart = 0;
        while (trimmedStart < span.Length && char.IsWhiteSpace(span[trimmedStart]))
        {
            trimmedStart++;
        }

        // PostgreSQL DO $tag$ ... $tag$ wrapper
        if (span[trimmedStart..].StartsWith("DO", StringComparison.OrdinalIgnoreCase) &&
            trimmedStart + 2 < span.Length &&
            char.IsWhiteSpace(span[trimmedStart + 2]))
        {
            var p = trimmedStart + 2;
            while (p < span.Length && char.IsWhiteSpace(span[p])) p++;
            if (p < span.Length && span[p] == '$')
            {
                var tagEnd = p + 1;
                while (tagEnd < span.Length && (char.IsLetterOrDigit(span[tagEnd]) || span[tagEnd] == '_')) tagEnd++;
                if (tagEnd < span.Length && span[tagEnd] == '$')
                {
                    var tag = sql.Substring(p, tagEnd - p + 1);
                    var bodyStart = tagEnd + 1;
                    var closeIdx = sql.LastIndexOf(tag, StringComparison.Ordinal);
                    if (closeIdx > bodyStart)
                    {
                        var inner = sql.Substring(bodyStart, closeIdx - bodyStart);
                        var rewrittenInner = rewriter(inner);
                        result = string.Concat(sql.AsSpan(0, bodyStart), rewrittenInner, sql.AsSpan(closeIdx));
                        return true;
                    }
                }
            }
        }

        // Oracle PL/SQL EXECUTE IMMEDIATE '...' wrapper (only inside BEGIN / DECLARE blocks, outside comments/literals)
        var tokens = TokenizeSqlForRename(sql);
        if (tokens.Count >= 3 &&
            !tokens[0].IsQuoted &&
            tokens[0].IsIdentifier &&
            (string.Equals(tokens[0].RawText, "BEGIN", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(tokens[0].RawText, "DECLARE", StringComparison.OrdinalIgnoreCase)))
        {
            for (var i = 1; i + 1 < tokens.Count; i++)
            {
                if (!tokens[i].IsQuoted && tokens[i].IsIdentifier &&
                    string.Equals(tokens[i].RawText, "EXECUTE", StringComparison.OrdinalIgnoreCase) &&
                    !tokens[i + 1].IsQuoted && tokens[i + 1].IsIdentifier &&
                    string.Equals(tokens[i + 1].RawText, "IMMEDIATE", StringComparison.OrdinalIgnoreCase))
                {
                    var p = tokens[i + 1].Start + tokens[i + 1].Length;
                    while (p < sql.Length && char.IsWhiteSpace(sql[p])) p++;
                    if (p < sql.Length && sql[p] == '\'')
                    {
                        var literalStart = p + 1;
                        var cur = literalStart;
                        while (cur < sql.Length)
                        {
                            if (sql[cur] == '\'')
                            {
                                if (cur + 1 < sql.Length && sql[cur + 1] == '\'')
                                {
                                    cur += 2;
                                    continue;
                                }

                                var rawLiteral = sql.Substring(literalStart, cur - literalStart);
                                var unescaped = rawLiteral.Replace("''", "'", StringComparison.Ordinal);
                                var rewrittenInner = rewriter(unescaped);
                                var reescaped = rewrittenInner.Replace("'", "''", StringComparison.Ordinal);
                                result = string.Concat(sql.AsSpan(0, literalStart), reescaped, sql.AsSpan(cur));
                                return true;
                            }

                            cur++;
                        }
                    }

                    break;
                }
            }
        }

        return false;
    }

    private static readonly HashSet<string> SqlKeywordsAndTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "NULL", "NOT", "AND", "OR", "IS", "IN", "LIKE", "ILIKE", "BETWEEN", "CASE", "WHEN", "THEN", "ELSE", "END",
        "TRUE", "FALSE", "AS", "ASC", "DESC", "NULLS", "FIRST", "LAST", "DEFAULT", "PRIMARY", "KEY", "UNIQUE",
        "FOREIGN", "REFERENCES", "CHECK", "CONSTRAINT", "GENERATED", "ALWAYS", "BY", "IDENTITY", "STORED", "VIRTUAL",
        "COLLATE", "USING", "INCLUDE", "WHERE", "WITH", "ON", "DELETE", "UPDATE", "CASCADE", "RESTRICT", "SET", "NO", "ACTION",
        "INT", "INTEGER", "BIGINT", "SMALLINT", "NUMERIC", "DECIMAL", "NUMBER", "REAL", "DOUBLE", "PRECISION", "FLOAT",
        "BOOLEAN", "BOOL", "CHAR", "CHARACTER", "VARYING", "VARCHAR", "VARCHAR2", "NVARCHAR2", "CLOB", "NCLOB", "BLOB",
        "RAW", "TEXT", "BYTEA", "UUID", "JSON", "JSONB", "XML", "DATE", "TIME", "TIMESTAMP", "TIMESTAMPTZ", "INTERVAL", "MONEY"
    };

    private static bool IsSqlKeywordOrType(string token) => SqlKeywordsAndTypes.Contains(token);

    private static string FormatRenamedIdentifier(string newName, bool wasQuoted)
    {
        if (wasQuoted || !IsValidUnquotedIdentifier(newName))
        {
            return $"\"{newName.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
        }

        return newName;
    }

    private static bool IsValidUnquotedIdentifier(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        var first = name[0];
        if (!((first >= 'A' && first <= 'Z') || (first >= 'a' && first <= 'z') || first == '_'))
        {
            return false;
        }

        for (var i = 1; i < name.Length; i++)
        {
            var c = name[i];
            if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '$'))
            {
                return false;
            }
        }

        return true;
    }

    private readonly record struct SqlRenameToken(int Start, int Length, string RawText, string UnquotedText, bool IsIdentifier, bool IsQuoted);

    private static List<SqlRenameToken> TokenizeSqlForRename(string sql)
    {
        var tokens = new List<SqlRenameToken>();
        var i = 0;
        var len = sql.Length;
        while (i < len)
        {
            var c = sql[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }

            if (c == '-' && i + 1 < len && sql[i + 1] == '-')
            {
                i += 2;
                while (i < len && sql[i] != '\n') i++;
                continue;
            }

            if (c == '/' && i + 1 < len && sql[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < len && !(sql[i] == '*' && sql[i + 1] == '/')) i++;
                i = Math.Min(len, i + 2);
                continue;
            }

            if (c == '\'')
            {
                i++;
                while (i < len)
                {
                    if (sql[i] == '\'')
                    {
                        if (i + 1 < len && sql[i + 1] == '\'') { i += 2; continue; }
                        i++;
                        break;
                    }
                    i++;
                }
                continue;
            }

            if (c == '$' && SqlDdlPatterns.TryReadDollarTag(sql, i, out var tag))
            {
                var endIdx = sql.IndexOf(tag, i + tag.Length, StringComparison.Ordinal);
                i = endIdx >= 0 ? endIdx + tag.Length : len;
                continue;
            }

            if (c == '"')
            {
                var start = i++;
                while (i < len)
                {
                    if (sql[i] == '"')
                    {
                        if (i + 1 < len && sql[i + 1] == '"') { i += 2; continue; }
                        i++;
                        break;
                    }
                    i++;
                }
                var rawTok = sql.Substring(start, i - start);
                var unquoted = rawTok.Length >= 2 ? rawTok.Substring(1, rawTok.Length - 2).Replace("\"\"", "\"") : rawTok;
                tokens.Add(new SqlRenameToken(start, i - start, rawTok, unquoted, IsIdentifier: true, IsQuoted: true));
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                var start = i++;
                while (i < len && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_' || sql[i] == '$')) i++;
                var rawTok = sql.Substring(start, i - start);
                tokens.Add(new SqlRenameToken(start, i - start, rawTok, rawTok, IsIdentifier: true, IsQuoted: false));
                continue;
            }

            tokens.Add(new SqlRenameToken(i, 1, sql.Substring(i, 1), sql.Substring(i, 1), IsIdentifier: false, IsQuoted: false));
            i++;
        }

        return tokens;
    }

    private static int FindDdlTargetIdentifierIndex(List<SqlRenameToken> tokens, string oldName, string objectType)
    {
        static bool Kw(SqlRenameToken t, string kw) => !t.IsQuoted && t.IsIdentifier && string.Equals(t.RawText, kw, StringComparison.OrdinalIgnoreCase);

        static int SkipQualifiersAndMatch(List<SqlRenameToken> toks, int idx, string expectedName, bool allowOpeningParen = false)
        {
            while (idx < toks.Count)
            {
                if (Kw(toks[idx], "IF") && idx + 2 < toks.Count && Kw(toks[idx + 1], "NOT") && Kw(toks[idx + 2], "EXISTS")) { idx += 3; continue; }
                if (Kw(toks[idx], "IF") && idx + 1 < toks.Count && Kw(toks[idx + 1], "EXISTS")) { idx += 2; continue; }
                if (Kw(toks[idx], "CONCURRENTLY") || Kw(toks[idx], "ONLY") || Kw(toks[idx], "COLUMN")) { idx++; continue; }
                if (allowOpeningParen && toks[idx].RawText == "(") { idx++; continue; }
                break;
            }

            if (idx + 2 < toks.Count && toks[idx].IsIdentifier && toks[idx + 1].RawText == ".")
            {
                idx += 2;
            }

            if (idx < toks.Count && toks[idx].IsIdentifier && string.Equals(toks[idx].UnquotedText, expectedName, StringComparison.OrdinalIgnoreCase))
            {
                return idx;
            }

            return -1;
        }

        for (var i = 0; i < tokens.Count; i++)
        {
            if (string.Equals(objectType, "Table", StringComparison.OrdinalIgnoreCase))
            {
                if (Kw(tokens[i], "TABLE") || Kw(tokens[i], "ON"))
                {
                    var m = SkipQualifiersAndMatch(tokens, i + 1, oldName);
                    if (m >= 0) return m;
                }
            }
            else if (string.Equals(objectType, "Index", StringComparison.OrdinalIgnoreCase))
            {
                if (Kw(tokens[i], "INDEX"))
                {
                    var m = SkipQualifiersAndMatch(tokens, i + 1, oldName);
                    if (m >= 0) return m;
                }
            }
            else if (string.Equals(objectType, "Constraint", StringComparison.OrdinalIgnoreCase))
            {
                if (Kw(tokens[i], "CONSTRAINT"))
                {
                    var m = SkipQualifiersAndMatch(tokens, i + 1, oldName);
                    if (m >= 0) return m;
                }
            }
            else if (string.Equals(objectType, "Column", StringComparison.OrdinalIgnoreCase))
            {
                if (Kw(tokens[i], "ADD"))
                {
                    var m = SkipQualifiersAndMatch(tokens, i + 1, oldName, allowOpeningParen: true);
                    if (m >= 0) return m;
                }
            }
        }

        return -1;
    }

    private static string FormatQualifiedTarget(string? schema, string? name) =>
        string.IsNullOrWhiteSpace(schema) ? name ?? string.Empty : $"{schema}.{name}";

}
