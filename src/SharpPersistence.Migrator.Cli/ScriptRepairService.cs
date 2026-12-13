using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Cli.Ui;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Cli;

internal sealed record AppliedScriptInput(
    Guid ScriptId,
    string RegistryName,
    string ScriptName,
    DateTimeOffset AppliedAt,
    string Sql);

internal sealed record SurvivingDdlEntry(
    Guid ScriptId,
    string RegistryName,
    string ScriptName,
    DateTimeOffset AppliedAt,
    UiDdlStatementDto Statement,
    int Order);

internal sealed record MissingDdlEntry(
    Guid ScriptId,
    string RegistryName,
    string ScriptName,
    string DisplayMigrationName,
    DateTimeOffset TimestampUtc,
    UiDdlStatementDto Statement,
    string IdempotentSql);

internal sealed record ScriptRepairScanResult(
    bool Connected,
    int AppliedScriptsScanned,
    int PendingScriptsCount,
    int SurvivingObjectsChecked,
    long ElapsedMs,
    string? Error,
    IReadOnlyList<string> AllRegistries,
    IReadOnlyList<MissingDdlEntry> MissingEntries,
    string RepairSql);

internal static partial class ScriptRepairService
{
    private sealed class SurvivingDdlIndex
    {
        private readonly Dictionary<string, SurvivingDdlEntry> _byKey = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _bySchema = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Schema, string Table), HashSet<string>> _byTableChildren = new();
        private readonly Dictionary<string, HashSet<string>> _indexKeysByName = new(StringComparer.Ordinal);

        public IReadOnlyCollection<SurvivingDdlEntry> Values => _byKey.Values;

        public void Set(string key, SurvivingDdlEntry entry, SqlDialect dialect)
        {
            if (!_byKey.ContainsKey(key))
            {
                var stmt = entry.Statement;
                var normSchema = NormalizeSchema(stmt.Schema, dialect);
                AddToBucket(_bySchema, normSchema, key);

                if (IsTableChild(stmt.ObjectType))
                {
                    var normTable = NormalizeName(stmt.TableName, dialect);
                    AddToBucket(_byTableChildren, (normSchema, normTable), key);
                }

                if (string.Equals(stmt.ObjectType, "Index", StringComparison.OrdinalIgnoreCase))
                {
                    var normObj = NormalizeName(stmt.ObjectName, dialect);
                    AddToBucket(_indexKeysByName, normObj, key);
                }
            }

            _byKey[key] = entry;
        }

        public bool Remove(string key, SqlDialect dialect) =>
            TryRemove(key, dialect, out _);

        public bool TryRemove(string key, SqlDialect dialect, out SurvivingDdlEntry? removed)
        {
            if (!_byKey.Remove(key, out removed))
            {
                return false;
            }

            var stmt = removed.Statement;
            var normSchema = NormalizeSchema(stmt.Schema, dialect);
            RemoveFromBucket(_bySchema, normSchema, key);

            if (IsTableChild(stmt.ObjectType))
            {
                var normTable = NormalizeName(stmt.TableName, dialect);
                RemoveFromBucket(_byTableChildren, (normSchema, normTable), key);
            }

            if (string.Equals(stmt.ObjectType, "Index", StringComparison.OrdinalIgnoreCase))
            {
                var normObj = NormalizeName(stmt.ObjectName, dialect);
                RemoveFromBucket(_indexKeysByName, normObj, key);
            }

            return true;
        }

        public bool TryRemoveUnqualifiedIndex(string objectName, SqlDialect dialect, out SurvivingDdlEntry? removed)
        {
            var normObj = NormalizeName(objectName, dialect);
            if (_indexKeysByName.TryGetValue(normObj, out var matches) && matches.Count == 1)
            {
                foreach (var singleKey in matches)
                {
                    return TryRemove(singleKey, dialect, out removed);
                }
            }

            removed = null;
            return false;
        }

        public void RemoveUnqualifiedIndex(string objectName, SqlDialect dialect) =>
            TryRemoveUnqualifiedIndex(objectName, dialect, out _);

        public void RenameTableChildren(string? schema, string oldTableName, string newTableName, SqlDialect dialect)
        {
            var normSchema = NormalizeSchema(schema, dialect);
            var normOldTable = NormalizeName(oldTableName, dialect);
            if (!_byTableChildren.TryGetValue((normSchema, normOldTable), out var childKeys))
            {
                return;
            }

            foreach (var k in childKeys.ToArray())
            {
                if (!TryRemove(k, dialect, out var child) || child is null)
                {
                    continue;
                }

                var oldStmt = child.Statement;
                var newTarget = string.Equals(oldStmt.ObjectType, "Column", StringComparison.OrdinalIgnoreCase)
                    ? $"{FormatQualifiedTarget(oldStmt.Schema, newTableName)}.{oldStmt.ObjectName}"
                    : oldStmt.Target;
                var rewrittenSql = RewriteRenamedIdentifierInSql(oldStmt.Sql, oldTableName, newTableName, "Table");
                var updatedStmt = oldStmt with { TableName = newTableName, Target = newTarget, Sql = rewrittenSql };
                var newKey = BuildObjectKey(updatedStmt, dialect);
                Set(newKey, child with { Statement = updatedStmt }, dialect);
            }
        }

        public void RenameTableColumnReferences(string? schema, string? tableName, string oldColumnName, string newColumnName, SqlDialect dialect)
        {
            if (string.IsNullOrWhiteSpace(tableName))
            {
                return;
            }

            var normSchema = NormalizeSchema(schema, dialect);
            var normTable = NormalizeName(tableName, dialect);

            var tableKey = $"TABLE|{normSchema}|{normTable}";
            if (!_byKey.TryGetValue(tableKey, out var tableEntry) &&
                dialect == SqlDialect.Oracle &&
                !string.IsNullOrEmpty(normSchema))
            {
                tableKey = $"TABLE||{normTable}";
                _byKey.TryGetValue(tableKey, out tableEntry);
            }

            if (tableEntry is not null &&
                string.Equals(tableEntry.Statement.ObjectType, "Table", StringComparison.OrdinalIgnoreCase))
            {
                var rewrittenTableSql = RewriteRenamedColumnInParentheses(
                    tableEntry.Statement.Sql,
                    oldColumnName,
                    newColumnName,
                    isCreateTable: true);
                if (!string.Equals(rewrittenTableSql, tableEntry.Statement.Sql, StringComparison.Ordinal))
                {
                    _byKey[tableKey] = tableEntry with { Statement = tableEntry.Statement with { Sql = rewrittenTableSql } };
                }
            }

            if (!_byTableChildren.TryGetValue((normSchema, normTable), out var childKeys))
            {
                return;
            }

            foreach (var k in childKeys.ToArray())
            {
                if (!_byKey.TryGetValue(k, out var child))
                {
                    continue;
                }

                var oldStmt = child.Statement;
                if (!string.Equals(oldStmt.ObjectType, "Index", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(oldStmt.ObjectType, "Constraint", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var rewrittenSql = RewriteRenamedColumnInParentheses(oldStmt.Sql, oldColumnName, newColumnName);
                if (!string.Equals(rewrittenSql, oldStmt.Sql, StringComparison.Ordinal))
                {
                    _byKey[k] = child with { Statement = oldStmt with { Sql = rewrittenSql } };
                }
            }
        }

        public void RemoveTableChildren(string? schema, string tableName, SqlDialect dialect)
        {
            var normSchema = NormalizeSchema(schema, dialect);
            var normTable = NormalizeName(tableName, dialect);
            if (_byTableChildren.TryGetValue((normSchema, normTable), out var childKeys))
            {
                foreach (var k in childKeys.ToArray())
                {
                    Remove(k, dialect);
                }
            }
        }

        public void RemoveSchemaObjects(string schemaName, SqlDialect dialect)
        {
            var normSchema = NormalizeName(schemaName, dialect);
            if (_bySchema.TryGetValue(normSchema, out var schemaKeys))
            {
                foreach (var k in schemaKeys.ToArray())
                {
                    Remove(k, dialect);
                }
            }
        }

        private static bool IsTableChild(string objectType) =>
            string.Equals(objectType, "Column", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(objectType, "Constraint", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(objectType, "Index", StringComparison.OrdinalIgnoreCase);

        private static void AddToBucket<TKey>(Dictionary<TKey, HashSet<string>> dict, TKey bucketKey, string value)
            where TKey : notnull
        {
            if (!dict.TryGetValue(bucketKey, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                dict[bucketKey] = set;
            }

            set.Add(value);
        }

        private static void RemoveFromBucket<TKey>(Dictionary<TKey, HashSet<string>> dict, TKey bucketKey, string value)
            where TKey : notnull
        {
            if (dict.TryGetValue(bucketKey, out var set))
            {
                set.Remove(value);
                if (set.Count == 0)
                {
                    dict.Remove(bucketKey);
                }
            }
        }
    }

    private static string RewriteRenamedIdentifierInSql(string sql, string oldName, string newName, string objectType)
    {
        if (string.IsNullOrWhiteSpace(sql) || string.IsNullOrWhiteSpace(oldName) || string.IsNullOrWhiteSpace(newName) ||
            string.Equals(oldName, newName, StringComparison.Ordinal))
        {
            return sql;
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

            if (!afterReferences &&
                eligiblePosition &&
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

            if (c == '$')
            {
                var j = i + 1;
                while (j < len && (char.IsLetterOrDigit(sql[j]) || sql[j] == '_')) j++;
                if (j < len && sql[j] == '$')
                {
                    var tag = sql.Substring(i, j - i + 1);
                    var endIdx = sql.IndexOf(tag, j + 1, StringComparison.Ordinal);
                    i = endIdx >= 0 ? endIdx + tag.Length : len;
                    continue;
                }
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

    public static IReadOnlyList<SurvivingDdlEntry> ComputeSurvivingStatements(
        IReadOnlyList<AppliedScriptInput> appliedScripts,
        SqlDialect dialect,
        string? registryFilter = null)
    {
        var surviving = new SurvivingDdlIndex();
        var order = 0;

        foreach (var script in appliedScripts)
        {
            ApplyScriptToSurvivingMap(
                surviving,
                script.ScriptId,
                script.RegistryName,
                script.ScriptName,
                script.AppliedAt,
                script.Sql,
                dialect,
                ref order);
        }

        return FinalizeSurvivingList(surviving, registryFilter);
    }

    private static void ApplyScriptToSurvivingMap(
        SurvivingDdlIndex surviving,
        Guid scriptId,
        string registryName,
        string scriptName,
        DateTimeOffset appliedAt,
        string sql,
        SqlDialect dialect,
        ref int order)
    {
        var statements = UiDdlCatalogChecker.ParseScriptDdls(sql, dialect, includeRenames: true);
        foreach (var stmt in statements)
        {
            var key = BuildObjectKey(stmt, dialect);
            if (string.Equals(stmt.Action, "DROP", StringComparison.OrdinalIgnoreCase))
            {
                if (!surviving.Remove(key, dialect))
                {
                    if (string.Equals(stmt.ObjectType, "Index", StringComparison.OrdinalIgnoreCase) &&
                        string.IsNullOrWhiteSpace(stmt.Schema))
                    {
                        surviving.RemoveUnqualifiedIndex(stmt.ObjectName, dialect);
                    }
                    else if (dialect == SqlDialect.Oracle && !string.IsNullOrWhiteSpace(stmt.Schema))
                    {
                        var unqualifiedStmt = stmt with { Schema = null };
                        surviving.Remove(BuildObjectKey(unqualifiedStmt, dialect), dialect);
                    }
                }

                if (string.Equals(stmt.ObjectType, "Table", StringComparison.OrdinalIgnoreCase))
                {
                    surviving.RemoveTableChildren(stmt.Schema, stmt.ObjectName, dialect);
                }
                else if (string.Equals(stmt.ObjectType, "Schema", StringComparison.OrdinalIgnoreCase))
                {
                    surviving.RemoveSchemaObjects(stmt.ObjectName, dialect);
                }

                continue;
            }

            if (string.Equals(stmt.Action, "RENAME", StringComparison.OrdinalIgnoreCase))
            {
                if (!surviving.TryRemove(key, dialect, out var removed))
                {
                    if (string.Equals(stmt.ObjectType, "Index", StringComparison.OrdinalIgnoreCase) &&
                        string.IsNullOrWhiteSpace(stmt.Schema))
                    {
                        surviving.TryRemoveUnqualifiedIndex(stmt.ObjectName, dialect, out removed);
                    }
                    else if (dialect == SqlDialect.Oracle && !string.IsNullOrWhiteSpace(stmt.Schema))
                    {
                        var unqualifiedStmt = stmt with { Schema = null };
                        surviving.TryRemove(BuildObjectKey(unqualifiedStmt, dialect), dialect, out removed);
                    }
                }

                if (!string.IsNullOrWhiteSpace(stmt.NewName))
                {
                    var newName = stmt.NewName;
                    if (removed is not null)
                    {
                        var oldStmt = removed.Statement;
                        var isTable = string.Equals(oldStmt.ObjectType, "Table", StringComparison.OrdinalIgnoreCase);
                        var isColumn = string.Equals(oldStmt.ObjectType, "Column", StringComparison.OrdinalIgnoreCase);
                        var isConstraint = string.Equals(oldStmt.ObjectType, "Constraint", StringComparison.OrdinalIgnoreCase);
                        var updatedTableName = isTable ? newName : oldStmt.TableName;
                        var updatedTarget = isColumn
                            ? $"{FormatQualifiedTarget(oldStmt.Schema, updatedTableName)}.{newName}"
                            : isConstraint
                                ? newName
                                : FormatQualifiedTarget(oldStmt.Schema, newName);
                        var rewrittenSql = RewriteRenamedIdentifierInSql(oldStmt.Sql, oldStmt.ObjectName, newName, oldStmt.ObjectType);
                        var updatedStmt = oldStmt with
                        {
                            TableName = updatedTableName,
                            ObjectName = newName,
                            Target = updatedTarget,
                            Sql = rewrittenSql
                        };
                        var newKey = BuildObjectKey(updatedStmt, dialect);
                        surviving.Set(newKey, removed with { Statement = updatedStmt }, dialect);
                    }

                    if (string.Equals(stmt.ObjectType, "Table", StringComparison.OrdinalIgnoreCase))
                    {
                        surviving.RenameTableChildren(stmt.Schema, stmt.ObjectName, newName, dialect);
                    }
                    else if (string.Equals(stmt.ObjectType, "Column", StringComparison.OrdinalIgnoreCase))
                    {
                        surviving.RenameTableColumnReferences(stmt.Schema, stmt.TableName, stmt.ObjectName, newName, dialect);
                    }
                }
                else if (string.Equals(stmt.ObjectType, "Table", StringComparison.OrdinalIgnoreCase))
                {
                    surviving.RemoveTableChildren(stmt.Schema, stmt.ObjectName, dialect);
                }

                continue;
            }

            surviving.Set(
                key,
                new SurvivingDdlEntry(
                    scriptId,
                    registryName,
                    scriptName,
                    appliedAt,
                    stmt,
                    order++),
                dialect);
        }
    }

    private static List<SurvivingDdlEntry> FinalizeSurvivingList(
        SurvivingDdlIndex surviving,
        string? registryFilter)
    {
        IEnumerable<SurvivingDdlEntry> query = surviving.Values;
        if (!string.IsNullOrWhiteSpace(registryFilter))
        {
            query = query.Where(e => string.Equals(e.RegistryName, registryFilter, StringComparison.OrdinalIgnoreCase));
        }

        return query
            .OrderBy(e => GetDependencyRank(e.Statement.ObjectType))
            .ThenBy(e => e.Order)
            .ToList();
    }

    public static async Task<ScriptRepairScanResult> ScanLiveAsync(
        DbMigrator manager,
        string? registryFilter,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var options = manager.Options;
        var scriptStore = new MigrationScriptStore(options);
        var runlistManager = new MigrationRunlistManager(options, scriptStore);
        var historyStore = new MigrationHistoryStore(options);
        var opener = manager.ConnectionOpener;

        IReadOnlyList<RunlistScriptEntry> effectiveOrder;
        try
        {
            effectiveOrder = runlistManager.ResolveEffectiveOrder();
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new ScriptRepairScanResult(
                false, 0, 0, 0, sw.ElapsedMilliseconds, ex.Message, [], [], string.Empty);
        }

        var allRegistries = effectiveOrder
            .Select(e => e.RegistryName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(r => r, StringComparer.OrdinalIgnoreCase)
            .ToList();

        DbConnection? conn = null;
        try
        {
            conn = await opener.OpenAsync(ct).ConfigureAwait(false);
            var historyExists = await historyStore.HistoryTableExistsAsync(conn, ct).ConfigureAwait(false);
            if (!historyExists)
            {
                sw.Stop();
                return new ScriptRepairScanResult(
                    true, 0, effectiveOrder.Count, 0, sw.ElapsedMilliseconds, null, allRegistries, [], string.Empty);
            }

            var appliedRecords = await historyStore.ReadAppliedAsync(conn, ct).ConfigureAwait(false);
            var appliedById = new Dictionary<Guid, DateTimeOffset>(appliedRecords.Count);
            foreach (var record in appliedRecords)
            {
                if (!appliedById.TryGetValue(record.ScriptId, out var existingAppliedAt) ||
                    record.AppliedAt > existingAppliedAt)
                {
                    appliedById[record.ScriptId] = record.AppliedAt;
                }
            }

            var survivingMap = new SurvivingDdlIndex();
            var order = 0;
            var appliedCount = 0;
            var pendingCount = 0;

            foreach (var entry in effectiveOrder)
            {
                if (!appliedById.TryGetValue(entry.Id, out var appliedAt))
                {
                    pendingCount++;
                    continue;
                }

                appliedCount++;
                var sql = await File.ReadAllTextAsync(entry.FullPath, ct).ConfigureAwait(false);
                ApplyScriptToSurvivingMap(
                    survivingMap,
                    entry.Id,
                    entry.RegistryName,
                    entry.ScriptName,
                    appliedAt,
                    sql,
                    options.Dialect,
                    ref order);
            }

            var surviving = FinalizeSurvivingList(survivingMap, registryFilter);
            if (surviving.Count == 0)
            {
                sw.Stop();
                return new ScriptRepairScanResult(
                    true, appliedCount, pendingCount, 0, sw.ElapsedMilliseconds, null, allRegistries, [], string.Empty);
            }

            var indexedStatements = surviving
                .Select((e, i) => e.Statement with { Index = i })
                .ToList();

            List<UiDdlCheckResultDto> results;
            if (options.Dialect == SqlDialect.PostgreSql)
            {
                results = await PostgresDdlCatalogReader.EvaluateBatchAsync(conn, indexedStatements, ct).ConfigureAwait(false);
            }
            else
            {
                results = await OracleDdlCatalogReader.EvaluateBatchAsync(conn, indexedStatements, ct).ConfigureAwait(false);
            }

            var missing = new List<MissingDdlEntry>();
            for (var i = 0; i < surviving.Count && i < results.Count; i++)
            {
                if (results[i].ExistsInDb)
                {
                    continue;
                }

                var entry = surviving[i];
                var (displayName, tsUtc) = ExtractDisplayMetadata(entry.ScriptName, entry.ScriptId, entry.AppliedAt);
                var idempotentSql = EnsureIdempotentSql(entry.Statement, options.Dialect);
                missing.Add(new MissingDdlEntry(
                    entry.ScriptId,
                    entry.RegistryName,
                    entry.ScriptName,
                    displayName,
                    tsUtc,
                    entry.Statement,
                    idempotentSql));
            }

            var repairSql = FormatRepairSql(missing);
            sw.Stop();
            return new ScriptRepairScanResult(
                true,
                appliedCount,
                pendingCount,
                surviving.Count,
                sw.ElapsedMilliseconds,
                null,
                allRegistries,
                missing,
                repairSql);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            var root = MigrationDoctor.UnwrapException(ex);
            return new ScriptRepairScanResult(
                false, 0, 0, 0, sw.ElapsedMilliseconds, root.Message, allRegistries, [], string.Empty);
        }
        finally
        {
            if (conn is not null)
            {
                await conn.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public static string FormatRepairSql(IReadOnlyList<MissingDdlEntry> missingEntries)
    {
        if (missingEntries.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        for (var i = 0; i < missingEntries.Count; i++)
        {
            if (i > 0)
            {
                sb.AppendLine();
            }

            var entry = missingEntries[i];
            sb.Append("-- ").AppendLine(entry.ScriptId.ToString("N"));
            sb.Append("-- ")
                .Append(entry.RegistryName)
                .Append(" [")
                .Append(entry.DisplayMigrationName)
                .Append("] [")
                .Append(entry.TimestampUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
                .AppendLine(" UTC]");
            sb.AppendLine(entry.IdempotentSql.TrimEnd());
        }

        return sb.ToString();
    }

    public static string BuildRepairFileName(string? name, string repairSql, DateTimeOffset utcNow)
    {
        var timestamp = utcNow.ToUniversalTime().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var hash8 = MigrationScriptStore.ComputeSha256(repairSql)[..8];
        var sanitized = SanitizeOptionalName(name);
        return string.IsNullOrEmpty(sanitized)
            ? $"{timestamp}_{hash8}.sql"
            : $"{timestamp}_{sanitized}_{hash8}.sql";
    }

    public static string ResolveRepairsDirectory(DbMigrator manager) =>
        Path.Combine(manager.ResolveMigrationsDirectory(), DbMigratorConsts.RepairsDirectoryName);

    public static string EnsureIdempotentSql(UiDdlStatementDto stmt, SqlDialect dialect)
    {
        var raw = stmt.Sql.Trim();
        if (raw.Length == 0)
        {
            return raw;
        }

        if (IsAlreadyIdempotent(raw, dialect))
        {
            return EnsureTerminator(raw, dialect);
        }

        return dialect == SqlDialect.PostgreSql
            ? WrapPostgresIdempotent(stmt, raw)
            : WrapOracleIdempotent(stmt, raw);
    }

    internal static (string DisplayName, DateTimeOffset TimestampUtc) ExtractDisplayMetadata(
        string scriptName,
        Guid scriptId,
        DateTimeOffset fallbackTimestamp)
    {
        var fileName = Path.GetFileNameWithoutExtension(scriptName);
        var rest = fileName;

        var idPrefix = scriptId.ToString("N") + "_";
        if (rest.StartsWith(idPrefix, StringComparison.OrdinalIgnoreCase))
        {
            rest = rest[idPrefix.Length..];
        }
        else if (rest.Length > 33 && rest[32] == '_' && Guid.TryParseExact(rest[..32], "N", out _))
        {
            rest = rest[33..];
        }

        DateTimeOffset? parsedTs = null;
        if (rest.Length > 15 && rest[14] == '_' &&
            DateTimeOffset.TryParseExact(
                rest[..14],
                "yyyyMMddHHmmss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var fileTs))
        {
            parsedTs = fileTs;
            rest = rest[15..];
        }

        var displayName = string.IsNullOrWhiteSpace(rest) ? fileName : rest;
        var timestamp = parsedTs ?? TryExtractUuidV7Timestamp(scriptId) ?? fallbackTimestamp.ToUniversalTime();
        return (displayName, timestamp);
    }

    private static DateTimeOffset? TryExtractUuidV7Timestamp(Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        if (!id.TryWriteBytes(bytes, bigEndian: true, out _))
        {
            return null;
        }

        var version = (bytes[6] & 0xF0) >> 4;
        if (version != 7)
        {
            return null;
        }

        long ms = ((long)bytes[0] << 40)
            | ((long)bytes[1] << 32)
            | ((long)bytes[2] << 24)
            | ((long)bytes[3] << 16)
            | ((long)bytes[4] << 8)
            | bytes[5];

        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(ms);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static bool IsAlreadyIdempotent(string sql, SqlDialect dialect)
    {
        var sanitized = SqlDdlPatterns.StripCommentsAndLiterals(sql, stripDollarQuoted: dialect != SqlDialect.PostgreSql).TrimStart();
        if (dialect == SqlDialect.PostgreSql)
        {
            if (sanitized.Contains("IF NOT EXISTS", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (sanitized.StartsWith("DO ", StringComparison.OrdinalIgnoreCase) ||
                sanitized.StartsWith("DO$", StringComparison.OrdinalIgnoreCase) ||
                sanitized.StartsWith("DO\r", StringComparison.OrdinalIgnoreCase) ||
                sanitized.StartsWith("DO\n", StringComparison.OrdinalIgnoreCase))
            {
                return PgIdempotentGuardRx().IsMatch(sanitized);
            }

            return false;
        }

        if (sanitized.Contains("IF NOT EXISTS", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (sanitized.StartsWith("DECLARE", StringComparison.OrdinalIgnoreCase) ||
            sanitized.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase))
        {
            return sanitized.Contains("EXCEPTION", StringComparison.OrdinalIgnoreCase) ||
                   sanitized.Contains("COUNT(*)", StringComparison.OrdinalIgnoreCase) ||
                   sanitized.Contains("ALL_TABLES", StringComparison.OrdinalIgnoreCase) ||
                   sanitized.Contains("USER_TABLES", StringComparison.OrdinalIgnoreCase) ||
                   sanitized.Contains("ALL_TAB_COLUMNS", StringComparison.OrdinalIgnoreCase) ||
                   sanitized.Contains("USER_TAB_COLUMNS", StringComparison.OrdinalIgnoreCase) ||
                   sanitized.Contains("ALL_CONSTRAINTS", StringComparison.OrdinalIgnoreCase) ||
                   sanitized.Contains("USER_CONSTRAINTS", StringComparison.OrdinalIgnoreCase) ||
                   sanitized.Contains("ALL_INDEXES", StringComparison.OrdinalIgnoreCase) ||
                   sanitized.Contains("USER_INDEXES", StringComparison.OrdinalIgnoreCase) ||
                   sanitized.Contains("ALL_SEQUENCES", StringComparison.OrdinalIgnoreCase) ||
                   sanitized.Contains("ALL_TYPES", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    internal static string EnsureTerminator(string sql, SqlDialect dialect)
    {
        var trimmed = sql.TrimEnd();
        if (dialect == SqlDialect.Oracle)
        {
            var noComments = SqlDdlPatterns.StripComments(trimmed).TrimStart();
            var isPlSql = noComments.StartsWith("DECLARE", StringComparison.OrdinalIgnoreCase) ||
                          noComments.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase);
            if (isPlSql)
            {
                return Translators.EfCoreMigrationTranslator.HasStandaloneSlashTerminator(trimmed)
                    ? trimmed
                    : trimmed + "\n/";
            }

            return trimmed.EndsWith(';') ? trimmed : trimmed + ";";
        }

        return trimmed.EndsWith(';') ? trimmed : trimmed + ";";
    }

    private static string WrapPostgresIdempotent(UiDdlStatementDto stmt, string rawSql)
    {
        var terminated = rawSql.EndsWith(';') ? rawSql : rawSql + ";";

        if (string.Equals(stmt.ObjectType, "Index", StringComparison.OrdinalIgnoreCase))
        {
            var concurrentMatch = CreateIndexConcurrentlyRx().Match(terminated);
            if (concurrentMatch.Success)
            {
                return string.Concat(
                    terminated.AsSpan(0, concurrentMatch.Length),
                    "IF NOT EXISTS ",
                    terminated.AsSpan(concurrentMatch.Length));
            }
        }

        static string PgMatch(string column, string rawValue)
        {
            var trimmed = rawValue.Trim();
            var lower = trimmed.ToLowerInvariant();
            if (string.Equals(trimmed, lower, StringComparison.Ordinal))
            {
                return $"{column} = '{EscapeSqlLiteral(trimmed)}'";
            }

            return $"{column} IN ('{EscapeSqlLiteral(trimmed)}', '{EscapeSqlLiteral(lower)}')";
        }

        var rawSchema = string.IsNullOrWhiteSpace(stmt.Schema) ? "public" : stmt.Schema.Trim();
        var rawTable = (stmt.TableName ?? string.Empty).Trim();
        var rawObj = stmt.ObjectName.Trim();

        var existsQuery = stmt.ObjectType switch
        {
            "Schema" =>
                $"SELECT 1 FROM information_schema.schemata WHERE {PgMatch("schema_name", rawObj)}",
            "Extension" =>
                $"SELECT 1 FROM pg_extension WHERE {PgMatch("extname", rawObj)}",
            "Table" =>
                $"SELECT 1 FROM information_schema.tables WHERE {PgMatch("table_schema", rawSchema)} AND {PgMatch("table_name", rawObj)}",
            "Column" =>
                $"SELECT 1 FROM information_schema.columns WHERE {PgMatch("table_schema", rawSchema)} AND {PgMatch("table_name", rawTable)} AND {PgMatch("column_name", rawObj)}",
            "Constraint" => string.IsNullOrEmpty(rawTable)
                ? $"SELECT 1 FROM pg_constraint c JOIN pg_namespace n ON n.oid = c.connamespace WHERE {PgMatch("n.nspname", rawSchema)} AND {PgMatch("c.conname", rawObj)}"
                : $"SELECT 1 FROM pg_constraint c JOIN pg_class cl ON cl.oid = c.conrelid JOIN pg_namespace n ON n.oid = cl.relnamespace WHERE {PgMatch("n.nspname", rawSchema)} AND {PgMatch("cl.relname", rawTable)} AND {PgMatch("c.conname", rawObj)}",
            "Index" =>
                $"SELECT 1 FROM pg_indexes WHERE {PgMatch("schemaname", rawSchema)} AND {PgMatch("indexname", rawObj)}",
            "Sequence" =>
                $"SELECT 1 FROM information_schema.sequences WHERE {PgMatch("sequence_schema", rawSchema)} AND {PgMatch("sequence_name", rawObj)}",
            "Type" =>
                $"SELECT 1 FROM pg_type t JOIN pg_namespace n ON n.oid = t.typnamespace WHERE {PgMatch("n.nspname", rawSchema)} AND {PgMatch("t.typname", rawObj)}",
            _ => null,
        };

        if (existsQuery is null)
        {
            return terminated;
        }

        var indented = IndentLines(terminated, "        ");
        var tag = "$$";
        if (indented.Contains(tag, StringComparison.Ordinal) || existsQuery.Contains(tag, StringComparison.Ordinal))
        {
            var suffix = 0;
            do
            {
                tag = suffix == 0 ? "$sp_repair$" : $"$sp_repair_{suffix}$";
                suffix++;
            }
            while (indented.Contains(tag, StringComparison.Ordinal) || existsQuery.Contains(tag, StringComparison.Ordinal));
        }

        return $$"""
            DO {{tag}}
            BEGIN
                IF NOT EXISTS (
                    {{existsQuery}}
                ) THEN
            {{indented}}
                END IF;
            END {{tag}};
            """;
    }

    internal static string WrapOracleIdempotent(UiDdlStatementDto stmt, string rawSql)
    {
        var trimmed = rawSql.TrimEnd();
        var sanitizedHead = SqlDdlPatterns.StripComments(trimmed).TrimStart();
        var isPlSql = sanitizedHead.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase) ||
                      sanitizedHead.StartsWith("DECLARE", StringComparison.OrdinalIgnoreCase);
        var inner = isPlSql
            ? (Translators.EfCoreMigrationTranslator.HasStandaloneSlashTerminator(trimmed)
                ? trimmed[..^1].TrimEnd()
                : trimmed)
            : trimmed.TrimEnd(';').TrimEnd();
        var escapedInner = EscapeSqlLiteral(inner);
        static string OracleMatch(string column, string rawValue)
        {
            var trimmed = rawValue.Trim();
            var upper = trimmed.ToUpperInvariant();
            if (string.Equals(trimmed, upper, StringComparison.Ordinal))
            {
                return $"{column} = '{EscapeSqlLiteral(trimmed)}'";
            }

            return $"{column} IN ('{EscapeSqlLiteral(trimmed)}', '{EscapeSqlLiteral(upper)}')";
        }

        var rawSchema = stmt.Schema?.Trim() ?? string.Empty;
        var rawTable = stmt.TableName?.Trim() ?? string.Empty;
        var rawObj = stmt.ObjectName.Trim();

        var ownerClause = string.IsNullOrEmpty(rawSchema)
            ? "OWNER = USER"
            : OracleMatch("OWNER", rawSchema);
        var seqOwnerClause = string.IsNullOrEmpty(rawSchema)
            ? "SEQUENCE_OWNER = USER"
            : OracleMatch("SEQUENCE_OWNER", rawSchema);

        var countQuery = stmt.ObjectType switch
        {
            "Table" =>
                $"SELECT COUNT(*) INTO v_count FROM ALL_TABLES WHERE {ownerClause} AND {OracleMatch("TABLE_NAME", rawObj)}",
            "Column" =>
                $"SELECT COUNT(*) INTO v_count FROM ALL_TAB_COLUMNS WHERE {ownerClause} AND {OracleMatch("TABLE_NAME", rawTable)} AND {OracleMatch("COLUMN_NAME", rawObj)}",
            "Constraint" =>
                $"SELECT COUNT(*) INTO v_count FROM ALL_CONSTRAINTS WHERE {ownerClause} AND {OracleMatch("CONSTRAINT_NAME", rawObj)}",
            "Index" =>
                $"SELECT COUNT(*) INTO v_count FROM ALL_INDEXES WHERE {ownerClause} AND {OracleMatch("INDEX_NAME", rawObj)}",
            "Sequence" =>
                $"SELECT COUNT(*) INTO v_count FROM ALL_SEQUENCES WHERE {seqOwnerClause} AND {OracleMatch("SEQUENCE_NAME", rawObj)}",
            "Type" =>
                $"SELECT COUNT(*) INTO v_count FROM ALL_TYPES WHERE {ownerClause} AND {OracleMatch("TYPE_NAME", rawObj)}",
            _ => null,
        };

        if (countQuery is null)
        {
            return EnsureTerminator(rawSql, SqlDialect.Oracle);
        }

        if (Encoding.UTF8.GetByteCount(escapedInner) <= 30000)
        {
            return $$"""
                DECLARE
                    v_count NUMBER;
                BEGIN
                    {{countQuery}};
                    IF v_count = 0 THEN
                        EXECUTE IMMEDIATE '{{escapedInner}}';
                    END IF;
                END;
                /
                """;
        }

        // Chunk >30 KB UTF-8 DDL via CLOB to stay under Oracle's 32,767-byte PLS-00172 string literal limit.
        var sb = new StringBuilder();
        sb.AppendLine("DECLARE");
        sb.AppendLine("    v_count NUMBER;");
        sb.AppendLine("    v_sql CLOB := EMPTY_CLOB();");
        sb.AppendLine("BEGIN");
        sb.Append("    ").Append(countQuery).AppendLine(";");
        sb.AppendLine("    IF v_count = 0 THEN");
        var raw = inner;
        const int maxChunkChars = 7500; // Worst-case 4 UTF-8 bytes/char = 30,000 bytes < 32,767
        for (var offset = 0; offset < raw.Length;)
        {
            var len = Math.Min(maxChunkChars, raw.Length - offset);
            if (offset + len < raw.Length && char.IsHighSurrogate(raw[offset + len - 1]))
            {
                len--;
            }

            if (len <= 0)
            {
                len = 1;
            }

            var chunk = raw.Substring(offset, len).Replace("'", "''");
            sb.Append("        v_sql := v_sql || TO_CLOB('").Append(chunk).AppendLine("');");
            offset += len;
        }

        sb.AppendLine("        EXECUTE IMMEDIATE v_sql;");
        sb.AppendLine("    END IF;");
        sb.AppendLine("END;");
        sb.Append('/');
        return sb.ToString();
    }

    private static string BuildObjectKey(UiDdlStatementDto stmt, SqlDialect dialect)
    {
        var type = stmt.ObjectType.ToUpperInvariant();
        var schema = NormalizeSchema(stmt.Schema, dialect);
        var table = NormalizeName(stmt.TableName, dialect);
        var obj = NormalizeName(stmt.ObjectName, dialect);

        return type switch
        {
            "SCHEMA" or "EXTENSION" => $"{type}|{obj}",
            "COLUMN" or "CONSTRAINT" => $"{type}|{schema}|{table}|{obj}",
            _ => $"{type}|{schema}|{obj}",
        };
    }

    private static string NormalizeSchema(string? schema, SqlDialect dialect)
    {
        if (string.IsNullOrWhiteSpace(schema))
        {
            return dialect == SqlDialect.PostgreSql ? "public" : string.Empty;
        }

        return NormalizeName(schema, dialect);
    }

    private static string NormalizeName(string? name, SqlDialect dialect)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var trimmed = name.Trim().Trim('"');
        return dialect == SqlDialect.Oracle
            ? trimmed.ToUpperInvariant()
            : trimmed.ToLowerInvariant();
    }

    private static int GetDependencyRank(string objectType) =>
        objectType.ToUpperInvariant() switch
        {
            "SCHEMA" => 0,
            "EXTENSION" => 1,
            "TYPE" => 2,
            "SEQUENCE" => 3,
            "TABLE" => 4,
            "COLUMN" => 5,
            "INDEX" => 6,
            "CONSTRAINT" => 7,
            _ => 8,
        };

    private static string SanitizeOptionalName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var cleaned = InvalidFileCharsRx().Replace(name.Trim(), "_");
        cleaned = MultiUnderscoreRx().Replace(cleaned, "_").Trim('_');
        return cleaned;
    }

    private static string EscapeSqlLiteral(string value) =>
        Dialects.SqlFormatHelper.EscapeLiteral(value);

    private static string IndentLines(string text, string indent)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        return string.Join('\n', lines.Select(l => l.Length == 0 ? l : indent + l));
    }

    [GeneratedRegex(@"\A(?:\s|--[^\r\n]*(?:\r?\n|$)|/\*[\s\S]*?\*/)*CREATE\s+(?:UNIQUE\s+)?INDEX\s+CONCURRENTLY\s+", RegexOptions.IgnoreCase)]
    private static partial Regex CreateIndexConcurrentlyRx();

    [GeneratedRegex(@"[^a-zA-Z0-9_\-]+")]
    private static partial Regex InvalidFileCharsRx();

    [GeneratedRegex(@"\b(?:pg_catalog|information_schema)\s*\.|\b(?:pg_class|pg_constraint|pg_type|exception)\b", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex PgIdempotentGuardRx();

    [GeneratedRegex(@"_+")]
    private static partial Regex MultiUnderscoreRx();
}
