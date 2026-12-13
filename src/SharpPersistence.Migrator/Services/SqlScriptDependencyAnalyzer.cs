using System.Text;
using System.Text.RegularExpressions;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Services;

internal sealed record RunlistScriptEntry(
    Guid Id,
    string RegistryName,
    string ScriptName,
    string FullPath,
    bool IsOverridden = false);

internal static partial class SqlScriptDependencyAnalyzer
{
    internal sealed record ScriptDdlProfile(
        HashSet<string> ProvidesTables,
        HashSet<string> RequiresTables,
        HashSet<string> DropsTables,
        HashSet<string> ProvidesObjects,
        HashSet<string> RequiresObjects,
        HashSet<string> DropsObjects);

    public static List<DoctorCheckItem> ValidateOrder(IReadOnlyList<RunlistScriptEntry> orderedScripts)
    {
        var checks = new List<DoctorCheckItem>();
        if (orderedScripts.Count <= 1)
        {
            return checks;
        }

        var profiles = new Dictionary<Guid, ScriptDdlProfile>(orderedScripts.Count);
        var sanitizedByScript = new Dictionary<Guid, string>(orderedScripts.Count);
        var allCreatedTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allCreatedObjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var script in orderedScripts)
        {
            if (!File.Exists(script.FullPath))
            {
                continue;
            }

            var sql = File.ReadAllText(script.FullPath);
            var sanitized = SanitizeForDdlAnalysis(sql, out var nextValDeps);
            var profile = AnalyzeStripped(sanitized, nextValDeps);
            profiles[script.Id] = profile;
            sanitizedByScript[script.Id] = sanitized;

            foreach (var t in profile.ProvidesTables)
            {
                allCreatedTables.Add(t);
            }

            foreach (var o in profile.ProvidesObjects)
            {
                allCreatedObjects.Add(o);
            }
        }

        if (allCreatedObjects.Any(static o => o.StartsWith("type:", StringComparison.OrdinalIgnoreCase)))
        {
            PopulateTypeUsage(profiles, orderedScripts, allCreatedObjects, sanitizedByScript);
        }

        var activeTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var droppedTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var activeObjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var script in orderedScripts)
        {
            if (!profiles.TryGetValue(script.Id, out var profile))
            {
                continue;
            }

            var scriptDisplayName = $"{script.RegistryName}/{script.ScriptName}";
            var scriptIdText = script.Id.ToString("N");

            foreach (var reqTable in profile.RequiresTables)
            {
                if (droppedTables.Contains(reqTable))
                {
                    checks.Add(new DoctorCheckItem(
                        DoctorSeverity.Error,
                        $"Script '{scriptDisplayName}' ({scriptIdText}) references table '{reqTable}' after it was dropped by an earlier script.",
                        Hint: "Reorder the scripts using db-migrator-runlist.overrides.jsonc.",
                        TableName: reqTable,
                        ScriptName: scriptDisplayName,
                        ScriptId: scriptIdText));
                }
                else if (allCreatedTables.Contains(reqTable) &&
                         !activeTables.Contains(reqTable) &&
                         !profile.ProvidesTables.Contains(reqTable))
                {
                    checks.Add(new DoctorCheckItem(
                        DoctorSeverity.Error,
                        $"Script '{scriptDisplayName}' ({scriptIdText}) references or alters table '{reqTable}' before it is created.",
                        Hint: "Check db-migrator-runlist.overrides.jsonc or run 'db-migrator runlist sync'.",
                        TableName: reqTable,
                        ScriptName: scriptDisplayName,
                        ScriptId: scriptIdText));
                }
            }

            foreach (var reqObj in profile.RequiresObjects)
            {
                if (allCreatedObjects.Contains(reqObj) &&
                    !activeObjects.Contains(reqObj) &&
                    !profile.ProvidesObjects.Contains(reqObj))
                {
                    checks.Add(new DoctorCheckItem(
                        DoctorSeverity.Error,
                        $"Script '{scriptDisplayName}' ({scriptIdText}) uses object '{reqObj}' before it is created.",
                        Hint: "Check db-migrator-runlist.overrides.jsonc or run 'db-migrator runlist sync'.",
                        ScriptName: scriptDisplayName,
                        ScriptId: scriptIdText));
                }
            }

            foreach (var t in profile.ProvidesTables)
            {
                activeTables.Add(t);
                droppedTables.Remove(t);
            }

            foreach (var o in profile.ProvidesObjects)
            {
                activeObjects.Add(o);
            }

            foreach (var d in profile.DropsTables)
            {
                activeTables.Remove(d);
                droppedTables.Add(d);
            }
        }

        return checks;
    }

    public static List<RunlistScriptEntry> SortByDependenciesAndTimestamp(
        IReadOnlyList<RunlistScriptEntry> scripts,
        IReadOnlyList<IEntityRegistry> sortedRegistries)
    {
        if (scripts.Count <= 1)
        {
            return [.. scripts];
        }

        var registryRank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["_global"] = 0,
            ["_translated"] = 1
        };

        var duplicateSimpleNames = MigrationScriptGenerator.FindDuplicateSimpleRegistryNames(sortedRegistries);
        var rank = 2;
        foreach (var reg in sortedRegistries)
        {
            registryRank[MigrationScriptGenerator.GetRegistryStorageName(reg.GetType(), duplicateSimpleNames)] = rank++;
        }

        registryRank["_deferred"] = rank + 1000;

        var orderedByTimestamp = scripts
            .OrderBy(s => ExtractTimestampPrefix(s.ScriptName), StringComparer.Ordinal)
            .ThenBy(s => registryRank.GetValueOrDefault(s.RegistryName, rank))
            .ThenBy(s => s.ScriptName, StringComparer.Ordinal)
            .ToList();

        var profiles = new Dictionary<Guid, ScriptDdlProfile>(orderedByTimestamp.Count);
        var creatorsByTable = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        var creatorsByObject = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        var allCreatedObjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sanitizedByScript = new Dictionary<Guid, string>(orderedByTimestamp.Count);

        for (var i = 0; i < orderedByTimestamp.Count; i++)
        {
            var s = orderedByTimestamp[i];
            var sql = File.Exists(s.FullPath) ? File.ReadAllText(s.FullPath) : string.Empty;
            var sanitized = SanitizeForDdlAnalysis(sql, out var nextValDeps);
            var profile = AnalyzeStripped(sanitized, nextValDeps);
            profiles[s.Id] = profile;
            sanitizedByScript[s.Id] = sanitized;

            foreach (var t in profile.ProvidesTables)
            {
                if (!creatorsByTable.TryGetValue(t, out var list))
                {
                    list = [];
                    creatorsByTable[t] = list;
                }

                list.Add(i);
            }

            foreach (var o in profile.ProvidesObjects)
            {
                if (!creatorsByObject.TryGetValue(o, out var list))
                {
                    list = [];
                    creatorsByObject[o] = list;
                }

                list.Add(i);
                allCreatedObjects.Add(o);
            }
        }

        if (allCreatedObjects.Any(static o => o.StartsWith("type:", StringComparison.OrdinalIgnoreCase)))
        {
            PopulateTypeUsage(profiles, orderedByTimestamp, allCreatedObjects, sanitizedByScript);
        }

        var n = orderedByTimestamp.Count;
        var adj = new HashSet<int>[n];
        var inDegree = new int[n];
        var requirersByTable = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        var requirersByObject = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < n; i++)
        {
            adj[i] = [];
            var p = profiles[orderedByTimestamp[i].Id];
            foreach (var reqTable in p.RequiresTables)
            {
                if (!requirersByTable.TryGetValue(reqTable, out var list))
                {
                    list = [];
                    requirersByTable[reqTable] = list;
                }

                list.Add(i);
            }

            foreach (var reqObj in p.RequiresObjects)
            {
                if (!requirersByObject.TryGetValue(reqObj, out var list))
                {
                    list = [];
                    requirersByObject[reqObj] = list;
                }

                list.Add(i);
            }
        }

        for (var i = 0; i < n; i++)
        {
            var profile = profiles[orderedByTimestamp[i].Id];
            foreach (var reqTable in profile.RequiresTables)
            {
                if (creatorsByTable.TryGetValue(reqTable, out var creators))
                {
                    var creatorIdx = -1;
                    foreach (var c in creators)
                    {
                        if (c < i)
                        {
                            creatorIdx = c;
                        }
                        else if (creatorIdx < 0 && c != i)
                        {
                            creatorIdx = c;
                        }
                    }

                    if (creatorIdx >= 0 && creatorIdx != i && adj[creatorIdx].Add(i))
                    {
                        inDegree[i]++;
                    }
                }
            }

            foreach (var reqObj in profile.RequiresObjects)
            {
                if (creatorsByObject.TryGetValue(reqObj, out var creators))
                {
                    var creatorIdx = -1;
                    foreach (var c in creators)
                    {
                        if (c < i)
                        {
                            creatorIdx = c;
                        }
                        else if (creatorIdx < 0 && c != i)
                        {
                            creatorIdx = c;
                        }
                    }

                    if (creatorIdx >= 0 && creatorIdx != i && adj[creatorIdx].Add(i))
                    {
                        inDegree[i]++;
                    }
                }
            }

            foreach (var dropTable in profile.DropsTables)
            {
                if (requirersByTable.TryGetValue(dropTable, out var requirers))
                {
                    foreach (var j in requirers)
                    {
                        if (j < i && adj[j].Add(i))
                        {
                            inDegree[i]++;
                        }
                    }
                }

                if (creatorsByTable.TryGetValue(dropTable, out var tableCreators))
                {
                    foreach (var k in tableCreators)
                    {
                        if (k < i && adj[k].Add(i))
                        {
                            inDegree[i]++;
                        }
                        else if (k > i && adj[i].Add(k))
                        {
                            inDegree[k]++;
                        }
                    }
                }
            }

            foreach (var dropObj in profile.DropsObjects)
            {
                if (requirersByObject.TryGetValue(dropObj, out var objRequirers))
                {
                    foreach (var j in objRequirers)
                    {
                        if (j < i && adj[j].Add(i))
                        {
                            inDegree[i]++;
                        }
                    }
                }

                if (creatorsByObject.TryGetValue(dropObj, out var objCreators))
                {
                    foreach (var k in objCreators)
                    {
                        if (k < i && adj[k].Add(i))
                        {
                            inDegree[i]++;
                        }
                        else if (k > i && adj[i].Add(k))
                        {
                            inDegree[k]++;
                        }
                    }
                }
            }
        }

        var ready = new SortedSet<int>();
        for (var i = 0; i < n; i++)
        {
            if (inDegree[i] == 0)
            {
                ready.Add(i);
            }
        }

        var result = new List<RunlistScriptEntry>(n);
        while (ready.Count > 0)
        {
            var next = ready.Min;
            ready.Remove(next);
            result.Add(orderedByTimestamp[next]);

            foreach (var dep in adj[next])
            {
                inDegree[dep]--;
                if (inDegree[dep] == 0)
                {
                    ready.Add(dep);
                }
            }
        }

        // If DDL statements themselves form a cycle, append remaining in timestamp order
        // so ValidateOrder() can report the exact DDL conflict.
        if (result.Count < n)
        {
            var seen = result.Select(r => r.Id).ToHashSet();
            foreach (var item in orderedByTimestamp)
            {
                if (seen.Add(item.Id))
                {
                    result.Add(item);
                }
            }
        }

        return result;
    }

    private static string ExtractTimestampPrefix(string scriptName)
    {
        var fileName = Path.GetFileName(scriptName);
        var withoutId = MigrationScriptHeader.StripIdPrefix(fileName);
        var idx = withoutId.IndexOf('_', StringComparison.Ordinal);
        if (idx >= 8 && withoutId[..idx].All(char.IsDigit))
        {
            return withoutId[..idx];
        }

        return "99999999999999";
    }

    internal static ScriptDdlProfile AnalyzeScript(string sql) =>
        AnalyzeScript(sql, out _);

    internal static ScriptDdlProfile AnalyzeScript(string sql, out string sanitizedSql)
    {
        sanitizedSql = SanitizeForDdlAnalysis(sql, out var nextValDeps);
        return AnalyzeStripped(sanitizedSql, nextValDeps);
    }

    private static string SanitizeForDdlAnalysis(string sql, out List<string> nextValSequences)
    {
        var commentStripped = SqlDdlPatterns.StripComments(sql);
        var expanded = ExpandExecuteImmediate(commentStripped);

        nextValSequences = [];
        foreach (Match m in NextValRegex().Matches(expanded))
        {
            var seqIdent = NormalizeIdent(m.Groups[1].Value);
            if (!string.IsNullOrWhiteSpace(seqIdent))
            {
                nextValSequences.Add(seqIdent);
            }
        }

        var sanitized = SqlDdlPatterns.StripCommentsAndLiterals(expanded, stripDollarQuoted: false);
        foreach (Match m in OracleNextValRegex().Matches(sanitized))
        {
            var seqIdent = NormalizeIdent(m.Groups[1].Value);
            if (!string.IsNullOrWhiteSpace(seqIdent))
            {
                nextValSequences.Add(seqIdent);
            }
        }

        return sanitized;
    }

    internal static string ExpandExecuteImmediate(string sql)
    {
        var hasExecute = sql.Contains("EXECUTE", StringComparison.OrdinalIgnoreCase);
        var hasToClob = sql.Contains("TO_CLOB", StringComparison.OrdinalIgnoreCase);
        if (!hasExecute && !hasToClob)
        {
            return sql;
        }

        var sb = new StringBuilder(sql);
        if (hasExecute)
        {
            foreach (var inner in SqlDdlPatterns.ExtractExecuteImmediateBodies(sql))
            {
                if (!string.IsNullOrWhiteSpace(inner))
                {
                    sb.AppendLine();
                    sb.Append(inner);
                    sb.Append(';');
                }
            }
        }

        if (hasToClob)
        {
            StringBuilder? clobBuf = null;
            var prevEnd = -1;
            foreach (Match cm in ClobAppendRegex().Matches(sql))
            {
                var isConsecutive = prevEnd >= 0 && sql.AsSpan(prevEnd, cm.Index - prevEnd).IsWhiteSpace();
                if (!isConsecutive && clobBuf is { Length: > 0 })
                {
                    sb.AppendLine();
                    sb.Append(clobBuf);
                    sb.Append(';');
                    clobBuf.Clear();
                }

                clobBuf ??= new StringBuilder();
                clobBuf.Append(cm.Groups[1].Value.Replace("''", "'", StringComparison.Ordinal));
                prevEnd = cm.Index + cm.Length;
            }

            if (clobBuf is { Length: > 0 })
            {
                sb.AppendLine();
                sb.Append(clobBuf);
                sb.Append(';');
            }
        }

        return sb.ToString();
    }

    private static ScriptDdlProfile AnalyzeStripped(string sanitizedSql, IReadOnlyList<string> nextValDeps)
    {
        var providesTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var requiresTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dropsTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var providesObjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var requiresObjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dropsObjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match m in SqlDdlPatterns.CreateTable().Matches(sanitizedSql))
        {
            providesTables.Add(NormalizeQualified(SqlDdlPatterns.ParseQualified(m, 1, null)));
        }

        foreach (Match m in SqlDdlPatterns.AlterTable().Matches(sanitizedSql))
        {
            requiresTables.Add(NormalizeQualified(SqlDdlPatterns.ParseQualified(m, 1, null)));
        }

        foreach (Match m in AlterTableRenameToRegex().Matches(sanitizedSql))
        {
            var oldQualified = SqlDdlPatterns.ParseQualified(m, 1, null);
            var newName = m.Groups[5].Success
                ? m.Groups[5].Value.Replace("\"\"", "\"", StringComparison.Ordinal)
                : m.Groups[6].Value;
            var oldFull = NormalizeQualified(oldQualified);
            var newFull = NormalizeQualified((oldQualified.Schema, newName));
            if (!string.IsNullOrWhiteSpace(oldFull))
            {
                dropsTables.Add(oldFull);
            }

            if (!string.IsNullOrWhiteSpace(newFull))
            {
                providesTables.Add(newFull);
            }
        }

        foreach (Match m in AlterTableSetSchemaRegex().Matches(sanitizedSql))
        {
            var oldQualified = SqlDdlPatterns.ParseQualified(m, 1, null);
            var newSchema = m.Groups[5].Success
                ? m.Groups[5].Value.Replace("\"\"", "\"", StringComparison.Ordinal)
                : m.Groups[6].Value;
            var oldFull = NormalizeQualified(oldQualified);
            var newFull = NormalizeQualified((newSchema, oldQualified.Name));
            if (!string.IsNullOrWhiteSpace(oldFull))
            {
                dropsTables.Add(oldFull);
            }

            if (!string.IsNullOrWhiteSpace(newFull))
            {
                providesTables.Add(newFull);
            }
        }

        foreach (Match m in ReferencesRegex().Matches(sanitizedSql))
        {
            requiresTables.Add(NormalizeIdent(m.Groups[1].Value));
        }

        foreach (Match m in SqlDdlPatterns.GrantObjectPrivilege().Matches(sanitizedSql))
        {
            var qualified = SqlDdlPatterns.ParseQualified(m, 2, null);
            if (!string.IsNullOrWhiteSpace(qualified.Name))
            {
                requiresTables.Add(NormalizeQualified(qualified));
            }
        }

        foreach (Match m in SqlDdlPatterns.CreateIndex().Matches(sanitizedSql))
        {
            requiresTables.Add(NormalizeQualified(SqlDdlPatterns.ParseQualified(m, 5, null)));
        }

        foreach (Match m in SqlDdlPatterns.DropTable().Matches(sanitizedSql))
        {
            dropsTables.Add(NormalizeQualified(SqlDdlPatterns.ParseQualified(m, 1, null)));
        }

        foreach (Match m in SqlDdlPatterns.CreateSequence().Matches(sanitizedSql))
        {
            providesObjects.Add("seq:" + NormalizeQualified(SqlDdlPatterns.ParseQualified(m, 1, null)));
        }

        foreach (Match m in SqlDdlPatterns.DropSequence().Matches(sanitizedSql))
        {
            dropsObjects.Add("seq:" + NormalizeQualified(SqlDdlPatterns.ParseQualified(m, 1, null)));
        }

        foreach (Match m in SqlDdlPatterns.CreateExtension().Matches(sanitizedSql))
        {
            var extName = SqlDdlPatterns.FirstNonEmpty(m, 1, 2);
            if (!string.IsNullOrWhiteSpace(extName))
            {
                providesObjects.Add("ext:" + extName);
            }
        }

        foreach (Match m in SqlDdlPatterns.DropExtension().Matches(sanitizedSql))
        {
            var extName = SqlDdlPatterns.FirstNonEmpty(m, 1, 2);
            if (!string.IsNullOrWhiteSpace(extName))
            {
                dropsObjects.Add("ext:" + extName);
            }
        }

        foreach (var seq in nextValDeps)
        {
            requiresObjects.Add("seq:" + seq);
        }

        foreach (Match m in SqlDdlPatterns.TypeDdl().Matches(sanitizedSql))
        {
            if (string.Equals(m.Groups[1].Value, "CREATE", StringComparison.OrdinalIgnoreCase))
            {
                providesObjects.Add("type:" + NormalizeQualified(SqlDdlPatterns.ParseQualified(m, 2, null)));
            }
            else if (string.Equals(m.Groups[1].Value, "DROP", StringComparison.OrdinalIgnoreCase))
            {
                dropsObjects.Add("type:" + NormalizeQualified(SqlDdlPatterns.ParseQualified(m, 2, null)));
            }
        }

        return new ScriptDdlProfile(
            providesTables,
            requiresTables,
            dropsTables,
            providesObjects,
            requiresObjects,
            dropsObjects);
    }

    private static void PopulateTypeUsage(
        Dictionary<Guid, ScriptDdlProfile> profiles,
        IReadOnlyList<RunlistScriptEntry> orderedScripts,
        HashSet<string> allCreatedObjects,
        IReadOnlyDictionary<Guid, string> sanitizedByScript)
    {
        var keysByShortName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var obj in allCreatedObjects)
        {
            if (!obj.StartsWith("type:", StringComparison.Ordinal))
            {
                continue;
            }

            var typeName = obj["type:".Length..];
            var shortName = typeName.Contains('.', StringComparison.Ordinal)
                ? typeName[(typeName.LastIndexOf('.') + 1)..]
                : typeName;

            if (!keysByShortName.TryGetValue(shortName, out var keys))
            {
                keys = [];
                keysByShortName[shortName] = keys;
            }

            keys.Add(obj);
        }

        if (keysByShortName.Count == 0)
        {
            return;
        }

        var typeNames = string.Join("|", keysByShortName.Keys.Select(Regex.Escape));
        var typeRef = $@"(?:""?(?<schema>[A-Za-z_][\w$]*)""?\s*\.\s*)?""?(?<name>{typeNames})""?(?![\w""])";
        var pattern =
            $@"(?:" +
            @"\btype\s+(?:if\s+exists\s+)?|" +
            @"::\s*|" +
            @"\bas\s+|" +
            @"(?:^\s*|[(,]\s*|\badd\s+(?:column\s+)?(?:if\s+not\s+exists\s+)?)" +
            @"(?!constraint\b|table\b|index\b|schema\b|sequence\b|extension\b|column\b|references\b|from\b|join\b|on\b|into\b|primary\b|unique\b|foreign\b|check\b|exclude\b)" +
            @"(?:""[A-Za-z_][\w$]*""|[A-Za-z_][\w$]*)\s+" +
            $@"){typeRef}";
        var combinedTypeRegex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Multiline, TimeSpan.FromSeconds(5));

        var shortNames = keysByShortName.Keys.ToArray();
        foreach (var script in orderedScripts)
        {
            if (!profiles.TryGetValue(script.Id, out var profile) ||
                !sanitizedByScript.TryGetValue(script.Id, out var sanitized) ||
                sanitized.Length == 0)
            {
                continue;
            }

            var hasCandidate = false;
            for (var i = 0; i < shortNames.Length; i++)
            {
                if (sanitized.IndexOf(shortNames[i], StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    hasCandidate = true;
                    break;
                }
            }

            if (!hasCandidate)
            {
                continue;
            }

            try
            {
                foreach (Match match in combinedTypeRegex.Matches(sanitized))
                {
                    var name = match.Groups["name"].Value;
                    if (!keysByShortName.TryGetValue(name, out var keys))
                    {
                        continue;
                    }

                    var schemaGroup = match.Groups["schema"];
                    var matchedSchema = schemaGroup.Success ? schemaGroup.Value : null;

                    foreach (var key in keys)
                    {
                        if (matchedSchema is not null)
                        {
                            var expectedKey = string.Equals(matchedSchema, "public", StringComparison.OrdinalIgnoreCase)
                                ? $"type:{name}"
                                : $"type:{matchedSchema}.{name}";
                            if (!string.Equals(key, expectedKey, StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }
                        }

                        if (!profile.ProvidesObjects.Contains(key))
                        {
                            profile.RequiresObjects.Add(key);
                        }
                    }
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // Best-effort: skip type-usage scan for pathological script rather than crashing doctor --runlist.
            }
        }
    }

    private static string NormalizeIdent(string raw)
    {
        var cleaned = raw.Replace("\"", string.Empty, StringComparison.Ordinal).Trim();
        var dotIdx = cleaned.IndexOf('.', StringComparison.Ordinal);
        if (dotIdx >= 0)
        {
            var schemaPart = cleaned[..dotIdx].Trim();
            var namePart = cleaned[(dotIdx + 1)..].Trim();
            cleaned = string.Equals(schemaPart, "public", StringComparison.OrdinalIgnoreCase)
                ? namePart
                : $"{schemaPart}.{namePart}";
        }

        return cleaned;
    }

    private static string NormalizeQualified((string? Schema, string Name) pair) =>
        string.IsNullOrWhiteSpace(pair.Schema) || string.Equals(pair.Schema, "public", StringComparison.OrdinalIgnoreCase)
            ? pair.Name
            : $"{pair.Schema}.{pair.Name}";

    [GeneratedRegex("""\bREFERENCES\s+(?!ON\b)((?:"[^"]+"|\w+)(?:\s*\.\s*(?:"[^"]+"|\w+))?)""", RegexOptions.IgnoreCase)]
    private static partial Regex ReferencesRegex();

    [GeneratedRegex("""nextval\s*\(\s*'([^']+)'""", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex NextValRegex();

    [GeneratedRegex("""(?<![A-Za-z0-9_$"])((?:"[^"]+"|[A-Za-z_][\w$]*)(?:\s*\.\s*(?:"[^"]+"|[A-Za-z_][\w$]*))?)\s*\.\s*(?:NEXTVAL|CURRVAL)\b""", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex OracleNextValRegex();

    [GeneratedRegex("""\bv_sql\s*:=\s*(?:v_sql\s*\|\|\s*)?TO_CLOB\s*\(\s*'((?:''|[^'])*)'\s*\)\s*;""", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex ClobAppendRegex();

    [GeneratedRegex($"""\bALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?{SqlDdlPatterns.Qualified}\s+RENAME\s+TO\s+{SqlDdlPatterns.Ident}""", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex AlterTableRenameToRegex();

    [GeneratedRegex($"""\bALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?{SqlDdlPatterns.Qualified}\s+SET\s+SCHEMA\s+{SqlDdlPatterns.Ident}""", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex AlterTableSetSchemaRegex();
}
