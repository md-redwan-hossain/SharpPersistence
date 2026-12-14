using System.Data.Common;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Services;

internal sealed class SchemaAdaptationAnalyzer
{
    private readonly DbMigratorOptions _options;
    private readonly IMigrationDialect _dialect;

    private bool UseCaseSensitiveIdentifiers =>
        _options.Dialect == SqlDialect.PostgreSql &&
        _options.IdentifierCase is SqlIdentifierCase.PascalCase or SqlIdentifierCase.CamelCase;

    private StringComparer IdentifierComparer =>
        UseCaseSensitiveIdentifiers
            ? StringComparer.Ordinal
            : StringComparer.OrdinalIgnoreCase;

    private SchemaTableKeyComparer TableKeyComparer =>
        UseCaseSensitiveIdentifiers
            ? SchemaTableKeyComparer.Ordinal
            : SchemaTableKeyComparer.OrdinalIgnoreCase;

    public SchemaAdaptationAnalyzer(DbMigratorOptions options)
    {
        _options = options;
        _dialect = MigrationDialectRegistry.Get(options);
    }

    public async Task<AdaptationReport> AnalyzeAsync(
        DbConnection conn,
        string? registryFilter = null,
        CancellationToken ct = default)
    {
        var scannedRegistries = RegistryDependencyResolver.SortAndScanTopologically(_options);

        HashSet<int>? matchedRegistryIndices = null;
        if (!string.IsNullOrWhiteSpace(registryFilter))
        {
            var registryTypes = scannedRegistries.Select(static s => s.Registry.GetType()).ToList();
            var (isSuccess, matchedIndices, errorMessage) = MigrationScriptGenerator.TryResolveRegistryFilters(
                registryTypes,
                [registryFilter.Trim()]);
            if (!isSuccess)
            {
                throw new InvalidOperationException(errorMessage);
            }

            matchedRegistryIndices = [.. matchedIndices];
        }

        var allMappedTables = new List<(string RegistryName, TableSchema Table)>();
        var targetTables = new List<(string RegistryName, TableSchema Table)>();
        var duplicateSimpleNames = MigrationScriptGenerator.FindDuplicateSimpleRegistryNames(
            scannedRegistries.Select(static s => s.Registry).ToList());

        for (var i = 0; i < scannedRegistries.Count; i++)
        {
            var (registry, model) = scannedRegistries[i];
            var registryName = MigrationScriptGenerator.GetRegistryStorageName(registry.GetType(), duplicateSimpleNames);
            var matchesFilter = matchedRegistryIndices is null || matchedRegistryIndices.Contains(i);

            foreach (var table in model.Tables)
            {
                allMappedTables.Add((registryName, table));
                if (matchesFilter && !table.ExcludeFromMigrations)
                {
                    targetTables.Add((registryName, table));
                }
            }
        }

        if (targetTables.Count == 0)
        {
            return new AdaptationReport(_options.Dialect.ToString(), [], []);
        }

        var hasUnqualified = allMappedTables.Any(t => string.IsNullOrWhiteSpace(t.Table.Schema));
        var hasExplicit = allMappedTables.Any(t => !string.IsNullOrWhiteSpace(t.Table.Schema));
        var defaultSchema = hasUnqualified && hasExplicit
            ? await _dialect.ResolveDefaultSchemaAsync(conn, ct).ConfigureAwait(false)
            : null;

        var activeSchemas = targetTables
            .Select(t => ResolveEffectiveSchema(t.Table.Schema, defaultSchema))
            .Distinct(IdentifierComparer)
            .ToList();

        var liveTableNames = await _dialect.ReadLiveTableNamesAsync(conn, activeSchemas, ct).ConfigureAwait(false);
        var queryTables = ResolveLiveQueryTables(targetTables, liveTableNames, s => ResolveEffectiveSchema(s, defaultSchema), TableKeyComparer);
        var liveColumns = await _dialect.ReadLiveColumnsAsync(conn, queryTables, ct).ConfigureAwait(false);
        var liveObjects = await _dialect.ReadLiveTableObjectsAsync(conn, queryTables, ct).ConfigureAwait(false);

        return AnalyzeCore(allMappedTables, targetTables, liveColumns, liveObjects, liveTableNames, defaultSchema);
    }

    internal static IReadOnlyList<(string RegistryName, TableSchema Table)> ResolveLiveQueryTables(
        IReadOnlyList<(string RegistryName, TableSchema Table)> targetTables,
        IReadOnlyList<(string Schema, string Table)> liveTableNames,
        Func<string?, string>? normalizeSchema = null,
        SchemaTableKeyComparer? tableKeyComparer = null)
    {
        if (liveTableNames.Count == 0)
        {
            return targetTables;
        }

        var resolveSchema = normalizeSchema ?? (static s => s?.Trim() ?? string.Empty);
        var liveActualByKey = new Dictionary<(string Schema, string Table), string>(
            liveTableNames.Count,
            tableKeyComparer ?? SchemaTableKeyComparer.Instance);
        foreach (var (schema, table) in liveTableNames)
        {
            liveActualByKey.TryAdd((resolveSchema(schema), table), table);
        }

        List<(string RegistryName, TableSchema Table)>? resolved = null;
        for (var i = 0; i < targetTables.Count; i++)
        {
            var (registryName, table) = targetTables[i];
            var key = (resolveSchema(table.Schema), table.TableName);
            if (liveActualByKey.TryGetValue(key, out var liveTableName) &&
                !string.Equals(liveTableName, table.TableName, StringComparison.Ordinal))
            {
                if (resolved is null)
                {
                    resolved = new List<(string RegistryName, TableSchema Table)>(targetTables.Count);
                    for (var j = 0; j < i; j++)
                    {
                        resolved.Add(targetTables[j]);
                    }
                }

                resolved.Add((registryName, new TableSchema
                {
                    EntityName = table.EntityName,
                    Schema = table.Schema,
                    TableName = liveTableName
                }));
            }
            else if (resolved is not null)
            {
                resolved.Add((registryName, table));
            }
        }

        return resolved ?? targetTables;
    }

    public async Task<OtherTableInspection?> InspectOtherTableAsync(
        DbConnection conn,
        string schema,
        string tableName,
        CancellationToken ct = default)
    {
        var normalizedSchema = _dialect.NormalizeSchemaName(schema);
        var probeTable = new TableSchema
        {
            EntityName = tableName,
            Schema = string.IsNullOrWhiteSpace(schema) ? null : schema.Trim(),
            TableName = tableName.Trim()
        };

        var probeList = new List<(string RegistryName, TableSchema Table)>(1) { (string.Empty, probeTable) };
        var liveColumns = await _dialect.ReadLiveColumnsAsync(conn, probeList, ct).ConfigureAwait(false);
        var liveObjects = await _dialect.ReadLiveTableObjectsAsync(conn, probeList, ct).ConfigureAwait(false);

        var liveColsByKey = ToCaseInsensitiveLookup(liveColumns);
        if (!liveColsByKey.TryGetValue((normalizedSchema, probeTable.TableName), out var colEntry))
        {
            return null;
        }

        var liveObjByKey = ToCaseInsensitiveLookup(liveObjects);
        var objEntry = liveObjByKey.GetValueOrDefault((normalizedSchema, probeTable.TableName)) ?? new LiveTableObjects();
        var pkCols = new HashSet<string>(
            objEntry.PrimaryKey?.Columns ?? [],
            StringComparer.OrdinalIgnoreCase);

        var cols = colEntry
            .OrderByDescending(kv => pkCols.Contains(kv.Key))
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new OtherTableColumn(
                kv.Key,
                kv.Value.SqlType,
                kv.Value.IsNullable,
                pkCols.Contains(kv.Key)))
            .ToList();

        var fks = objEntry.ForeignKeys.Values
            .OrderBy(fk => fk.Name, StringComparer.OrdinalIgnoreCase)
            .Select(fk => new OtherTableForeignKey(
                fk.Name,
                fk.DependentColumns,
                fk.PrincipalSchema,
                fk.PrincipalTable,
                fk.PrincipalColumns,
                fk.OnDelete.ToString(),
                fk.IsValidated))
            .ToList();

        var indexes = objEntry.Indexes.Values
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .Select(i => new OtherTableIndex(i.Name, i.KeyColumns, i.IsUnique, i.HasExpressionKey))
            .ToList();

        var checks = objEntry.CheckConstraints.Values
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Select(c => new OtherTableCheckConstraint(c.Name, c.IsValidated))
            .ToList();

        return new OtherTableInspection(
            normalizedSchema,
            probeTable.TableName,
            cols,
            fks,
            indexes,
            checks);
    }

    internal AdaptationReport AnalyzeCore(
        IReadOnlyList<(string RegistryName, TableSchema Table)> allMappedTables,
        IReadOnlyList<(string RegistryName, TableSchema Table)> targetTables,
        IReadOnlyDictionary<(string Schema, string Table), Dictionary<string, LiveColumnInfo>> liveColumns,
        IReadOnlyDictionary<(string Schema, string Table), LiveTableObjects> liveObjects,
        IReadOnlyList<(string Schema, string Table)> liveTableNames,
        string? defaultSchema = null)
    {
        var tableLookupByKey = new Dictionary<(string Schema, string Table), TableSchema>(TableKeyComparer);
        foreach (var (_, table) in allMappedTables)
        {
            var key = (ResolveEffectiveSchema(table.Schema, defaultSchema), table.TableName);
            tableLookupByKey.TryAdd(key, table);
        }

        var liveColsByKey = ToCaseInsensitiveLookup(liveColumns, TableKeyComparer);
        var liveObjByKey = ToCaseInsensitiveLookup(liveObjects, TableKeyComparer);
        var liveTableNameByKey = new Dictionary<(string Schema, string Table), string>(
            liveColumns.Count,
            TableKeyComparer);
        foreach (var (schema, tableName) in liveColumns.Keys)
        {
            liveTableNameByKey.TryAdd((schema, tableName), tableName);
        }

        var reports = new List<AdaptedTableReport>();
        foreach (var (registryName, table) in targetTables)
        {
            var lookupSchema = _dialect.NormalizeSchemaName(table.Schema);
            if (!liveColsByKey.TryGetValue((lookupSchema, table.TableName), out var liveCols))
            {
                // DB is the source of truth in Adapt; skip tables that do not exist in the live DB.
                continue;
            }

            var liveTableName = liveTableNameByKey.GetValueOrDefault((lookupSchema, table.TableName)) ?? table.TableName;
            var isTableNameCaseMismatch = !string.Equals(table.TableName, liveTableName, StringComparison.Ordinal);

            var liveObj = liveObjByKey.GetValueOrDefault((lookupSchema, table.TableName)) ?? new LiveTableObjects();
            var colMismatches = new List<AdaptedColumnMismatch>();
            var unmappedCols = new List<AdaptedUnmappedColumn>();
            var constraints = new List<AdaptedConstraintSuggestion>();

            AnalyzeColumns(table, liveCols, colMismatches, unmappedCols);
            AnalyzePrimaryKey(table, liveObj, constraints);
            AnalyzeForeignKeys(table, liveObj, tableLookupByKey, defaultSchema, constraints);
            AnalyzeIndexes(table, liveObj, constraints);
            AnalyzeCheckConstraints(table, liveObj, constraints);

            reports.Add(new AdaptedTableReport(
                registryName,
                GetShortEntityName(table.EntityName),
                lookupSchema,
                table.TableName,
                table.QualifiedName,
                colMismatches,
                unmappedCols,
                constraints,
                LiveTableName: liveTableName,
                IsTableNameCaseMismatch: isTableNameCaseMismatch));
        }

        var otherTablesBySchema = liveTableNames
            .Where(t => !IsHistoryTable(t.Table))
            .Where(t => !tableLookupByKey.ContainsKey((ResolveEffectiveSchema(t.Schema, defaultSchema), t.Table)))
            .GroupBy(t => ResolveEffectiveSchema(t.Schema, defaultSchema), IdentifierComparer)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new OtherSchemaTables(
                g.Key,
                g.Select(x => x.Table)
                    .Distinct(IdentifierComparer)
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                    .ToList()))
            .Where(g => g.TableNames.Count > 0)
            .ToList();

        return new AdaptationReport(_options.Dialect.ToString(), reports, otherTablesBySchema);
    }

    private void AnalyzeColumns(
        TableSchema table,
        Dictionary<string, LiveColumnInfo> liveCols,
        List<AdaptedColumnMismatch> mismatches,
        List<AdaptedUnmappedColumn> unmapped)
    {
        var csharpCols = new Dictionary<string, ColumnSchema>(IdentifierComparer);
        foreach (var c in table.Columns)
        {
            if (!c.IsSystemColumn)
            {
                csharpCols.TryAdd(c.ColumnName, c);
            }
        }

        foreach (var (liveColName, liveCol) in liveCols.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (csharpCols.TryGetValue(liveColName, out var csharpCol))
            {
                var isTypeMismatch = !_dialect.AreSqlTypesCompatible(csharpCol.SqlType, liveCol.SqlType);
                var isOracleVirtualComputed = _options.Dialect == SqlDialect.Oracle &&
                                              !string.IsNullOrWhiteSpace(csharpCol.ComputedColumnSql);
                var isNullMismatch = !isOracleVirtualComputed && liveCol.IsNullable != csharpCol.IsNullable;
                var isNameCaseMismatch = !string.Equals(csharpCol.ColumnName, liveColName, StringComparison.Ordinal);

                if (isTypeMismatch || isNullMismatch || isNameCaseMismatch)
                {
                    var propName = string.IsNullOrWhiteSpace(csharpCol.PropertyName)
                        ? AdaptationSnippetGenerator.ToPascalCase(csharpCol.ColumnName)
                        : csharpCol.PropertyName;

                    var csharpIsUnicode = _options.Dialect == SqlDialect.Oracle
                        ? AdaptationSnippetGenerator.InferOracleIsUnicode(csharpCol.SqlType)
                        : null;

                    var snippet = AdaptationSnippetGenerator.BuildColumnConfigSnippet(
                        propName,
                        liveCol.SqlType,
                        liveCol.IsNullable,
                        includeType: isTypeMismatch,
                        includeNullability: isNullMismatch,
                        explicitColumnName: isNameCaseMismatch ? liveColName : null,
                        dialect: _options.Dialect,
                        csharpClrTypeName: csharpCol.ClrTypeName,
                        currentProviderClrType: csharpCol.ProviderClrType,
                        isEnum: csharpCol.IsEnum,
                        oracleCompatibility: _options.Oracle.Compatibility,
                        csharpIsUnicode: csharpIsUnicode) ?? string.Empty;

                    mismatches.Add(new AdaptedColumnMismatch(
                        propName,
                        csharpCol.ColumnName,
                        csharpCol.SqlType,
                        csharpCol.IsNullable,
                        liveCol.SqlType,
                        liveCol.IsNullable,
                        isTypeMismatch,
                        isNullMismatch,
                        snippet,
                        LiveColumnName: liveColName,
                        IsNameCaseMismatch: isNameCaseMismatch));
                }
            }
            else
            {
                var propSnippet = AdaptationSnippetGenerator.BuildUnmappedPropertySnippet(
                    _options.Dialect,
                    liveColName,
                    liveCol.SqlType,
                    liveCol.IsNullable,
                    out var suggestedProp);

                var defaultColName = NamingFormatter.Format(suggestedProp, _options.IdentifierCase);
                var configSnippet = AdaptationSnippetGenerator.BuildUnmappedColumnConfigSnippet(
                    suggestedProp,
                    liveColName,
                    defaultColName,
                    liveCol.SqlType,
                    _options.Dialect);

                unmapped.Add(new AdaptedUnmappedColumn(
                    liveColName,
                    suggestedProp,
                    liveCol.SqlType,
                    liveCol.IsNullable,
                    propSnippet,
                    configSnippet));
            }
        }
    }

    private void AnalyzePrimaryKey(
        TableSchema table,
        LiveTableObjects liveObj,
        List<AdaptedConstraintSuggestion> suggestions)
    {
        var livePk = liveObj.PrimaryKey;
        if (livePk is null || livePk.Columns.Count == 0)
        {
            return;
        }

        var csharpPk = table.PrimaryKey;
        var sameCols = csharpPk is not null &&
                       csharpPk.ColumnNames.SequenceEqual(livePk.Columns, IdentifierComparer);
        if (sameCols)
        {
            return;
        }

        var colToProp = BuildColumnToPropertyMap(table);
        var mappedProps = TryMapColumns(livePk.Columns, colToProp, out var unmappedCols);
        var snippet = mappedProps is not null
            ? AdaptationSnippetGenerator.BuildPrimaryKeyConfigSnippet(mappedProps, livePk.Name)
            : null;
        var note = unmappedCols.Count > 0
            ? $"Primary key column(s) not mapped in C#: {string.Join(", ", unmappedCols)}."
            : null;

        var summary = csharpPk is null
            ? $"Live DB has primary key '{livePk.Name}' ({string.Join(", ", livePk.Columns)}), not mapped in C#."
            : $"Live DB primary key ({string.Join(", ", livePk.Columns)}) differs from C# ({string.Join(", ", csharpPk.ColumnNames)}).";

        suggestions.Add(new AdaptedConstraintSuggestion("PrimaryKey", livePk.Name, summary, snippet, note));
    }

    private void AnalyzeForeignKeys(
        TableSchema table,
        LiveTableObjects liveObj,
        Dictionary<(string Schema, string Table), TableSchema> tableLookupByKey,
        string? defaultSchema,
        List<AdaptedConstraintSuggestion> suggestions)
    {
        var colToProp = BuildColumnToPropertyMap(table);
        var fkByName = new Dictionary<string, ForeignKeySchema>(table.ForeignKeys.Count, IdentifierComparer);
        var fkBySignature = new Dictionary<string, ForeignKeySchema>(table.ForeignKeys.Count, IdentifierComparer);
        foreach (var fk in table.ForeignKeys)
        {
            fkByName.TryAdd(fk.Name, fk);
            var sig = BuildFkSignature(
                fk.DependentColumns,
                ResolveEffectiveSchema(fk.PrincipalSchema, defaultSchema),
                fk.PrincipalTable,
                fk.PrincipalColumns);
            fkBySignature.TryAdd(sig, fk);
        }

        foreach (var liveFk in liveObj.ForeignKeys.Values.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
        {
            var livePrinSchema = ResolveEffectiveSchema(liveFk.PrincipalSchema, defaultSchema);
            if (!fkByName.TryGetValue(liveFk.Name, out var matched))
            {
                var liveSig = BuildFkSignature(liveFk.DependentColumns, livePrinSchema, liveFk.PrincipalTable, liveFk.PrincipalColumns);
                fkBySignature.TryGetValue(liveSig, out matched);
            }

            var onDeleteMatches = matched is not null &&
                                  SchemaDriftVerifier.AreReferentialActionsEquivalent(_options.Dialect, matched.OnDelete, liveFk.OnDelete);
            var validatedMatches = matched is not null && (!liveFk.IsValidated) == matched.IsNotValid;
            if (matched is not null && onDeleteMatches && validatedMatches)
            {
                continue;
            }

            var depProps = TryMapColumns(liveFk.DependentColumns, colToProp, out var unmappedDep);
            tableLookupByKey.TryGetValue((livePrinSchema, liveFk.PrincipalTable), out var principalTable);

            string? snippet = null;
            string? note = null;

            if (unmappedDep.Count > 0)
            {
                note = $"Dependent column(s) not mapped in C#: {string.Join(", ", unmappedDep)}.";
            }
            else if (principalTable is null)
            {
                var target = string.IsNullOrWhiteSpace(livePrinSchema)
                    ? liveFk.PrincipalTable
                    : $"{livePrinSchema}.{liveFk.PrincipalTable}";
                note = $"Target table '{target}' is not mapped to a C# entity.";
            }
            else
            {
                var prinColToProp = BuildColumnToPropertyMap(principalTable);
                var prinProps = TryMapColumns(liveFk.PrincipalColumns, prinColToProp, out var unmappedPrin);
                if (unmappedPrin.Count > 0)
                {
                    note = $"Target column(s) on '{GetShortEntityName(principalTable.EntityName)}' not mapped in C#: {string.Join(", ", unmappedPrin)}.";
                }
                else
                {
                    snippet = AdaptationSnippetGenerator.BuildForeignKeyConfigSnippet(
                        depProps!,
                        GetShortEntityName(principalTable.EntityName),
                        prinProps!,
                        liveFk.Name,
                        liveFk.OnDelete,
                        liveFk.IsValidated);
                }
            }

            var targetDisplay = string.IsNullOrWhiteSpace(livePrinSchema)
                ? liveFk.PrincipalTable
                : $"{livePrinSchema}.{liveFk.PrincipalTable}";
            var summary = matched is null
                ? $"FK ({string.Join(", ", liveFk.DependentColumns)}) -> {targetDisplay}({string.Join(", ", liveFk.PrincipalColumns)}), ON DELETE {liveFk.OnDelete}"
                : $"FK '{liveFk.Name}' differs from C# (C#: ON DELETE {matched.OnDelete}{(matched.IsNotValid ? ", NOT VALIDATED" : "")}, Live: ON DELETE {liveFk.OnDelete}{(liveFk.IsValidated ? "" : ", NOT VALIDATED")}).";

            suggestions.Add(new AdaptedConstraintSuggestion("ForeignKey", liveFk.Name, summary, snippet, note));
        }
    }

    private void AnalyzeIndexes(
        TableSchema table,
        LiveTableObjects liveObj,
        List<AdaptedConstraintSuggestion> suggestions)
    {
        var comparer = IdentifierComparer;
        var colToProp = BuildColumnToPropertyMap(table);
        var idxByName = new Dictionary<string, IndexSchema>(table.Indexes.Count, comparer);
        var idxByCols = new Dictionary<string, IndexSchema>(table.Indexes.Count, comparer);
        foreach (var idx in table.Indexes)
        {
            idxByName.TryAdd(idx.Name, idx);
            if (!idx.HasExpressionKeys)
            {
                var colsKey = string.Join(
                    '\u001F',
                    idx.Keys
                        .Where(static k => !k.IsExpression && !string.IsNullOrWhiteSpace(k.ColumnName))
                        .Select(static k => k.ColumnName!));
                if (colsKey.Length > 0)
                {
                    idxByCols.TryAdd(colsKey, idx);
                }
            }
        }

        foreach (var liveIdx in liveObj.Indexes.Values.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase))
        {
            idxByName.TryGetValue(liveIdx.Name, out var matchedByName);

            if (matchedByName is not null && matchedByName.IsUnique == liveIdx.IsUnique)
            {
                var expectedKeyDisplay = matchedByName.Keys.Select(static k => k.DisplayText).ToList();
                var columnsMatch = matchedByName.HasExpressionKeys || liveIdx.HasExpressionKey
                    ? SchemaDriftVerifier.AreIndexExpressionsEqual(
                        expectedKeyDisplay,
                        liveIdx.KeyColumns,
                        matchedByName.HasExpressionKeys,
                        liveIdx.HasExpressionKey)
                    : expectedKeyDisplay.SequenceEqual(liveIdx.KeyColumns, comparer);

                if (columnsMatch)
                {
                    continue;
                }
            }

            IndexSchema? matchedByColumns = null;
            if (matchedByName is null && !liveIdx.HasExpressionKey && liveIdx.KeyColumns.Count > 0)
            {
                idxByCols.TryGetValue(string.Join('\u001F', liveIdx.KeyColumns), out matchedByColumns);
            }

            string? snippet = null;
            string? note = null;

            if (liveIdx.HasExpressionKey)
            {
                note = "Expression/function-based index; configure manually with HasFunctionalIndex if needed.";
            }
            else
            {
                var mappedProps = TryMapColumns(liveIdx.KeyColumns, colToProp, out var unmappedCols);
                if (unmappedCols.Count > 0)
                {
                    note = $"Index column(s) not mapped in C#: {string.Join(", ", unmappedCols)}.";
                }
                else if (mappedProps is { Count: > 0 })
                {
                    snippet = AdaptationSnippetGenerator.BuildIndexConfigSnippet(mappedProps, liveIdx.Name, liveIdx.IsUnique);
                }
            }

            var colsLabel = liveIdx.HasExpressionKey
                ? "expression"
                : string.Join(", ", liveIdx.KeyColumns);
            var uniqueLabel = liveIdx.IsUnique ? "UNIQUE INDEX" : "INDEX";
            var summary = matchedByName is not null
                ? matchedByName.IsUnique != liveIdx.IsUnique
                    ? $"{uniqueLabel} ({colsLabel}) uniqueness differs from C#."
                    : $"{uniqueLabel} ({colsLabel}) key columns or expression differ from C#."
                : matchedByColumns is not null
                    ? matchedByColumns.IsUnique == liveIdx.IsUnique
                        ? $"{uniqueLabel} ({colsLabel}) exists in DB as '{liveIdx.Name}', but C# expects '{matchedByColumns.Name}' (add .HasDatabaseName(\"{liveIdx.Name}\"))."
                        : $"{uniqueLabel} ({colsLabel}) exists in DB as '{liveIdx.Name}', but C# expects '{matchedByColumns.Name}' with different uniqueness."
                    : $"{uniqueLabel} ({colsLabel}) exists in DB but is not mapped in C#.";

            suggestions.Add(new AdaptedConstraintSuggestion("Index", liveIdx.Name, summary, snippet, note));
        }
    }

    private void AnalyzeCheckConstraints(
        TableSchema table,
        LiveTableObjects liveObj,
        List<AdaptedConstraintSuggestion> suggestions)
    {
        var ckNames = new HashSet<string>(table.CheckConstraints.Count, IdentifierComparer);
        foreach (var ck in table.CheckConstraints)
        {
            ckNames.Add(ck.Name);
        }

        foreach (var liveCk in liveObj.CheckConstraints.Values.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (ckNames.Contains(liveCk.Name))
            {
                continue;
            }

            suggestions.Add(new AdaptedConstraintSuggestion(
                "CheckConstraint",
                liveCk.Name,
                $"Check constraint '{liveCk.Name}' exists in DB{(liveCk.IsValidated ? "" : " (NOT VALIDATED)")} but is not mapped in C#.",
                ConfigSnippet: null,
                Note: "Add via builder.HasCheckConstraint(...) if you want this check managed in C#."));
        }
    }

    private static string BuildFkSignature(
        IReadOnlyList<string> dependentColumns,
        string? principalSchema,
        string principalTable,
        IReadOnlyList<string> principalColumns) =>
        $"{string.Join('\u001F', dependentColumns)}\u001E{principalSchema ?? string.Empty}\u001E{principalTable}\u001E{string.Join('\u001F', principalColumns)}";

    private Dictionary<string, string> BuildColumnToPropertyMap(TableSchema table)
    {
        var map = new Dictionary<string, string>(IdentifierComparer);
        foreach (var col in table.Columns)
        {
            if (!col.IsSystemColumn && !string.IsNullOrWhiteSpace(col.PropertyName))
            {
                map.TryAdd(col.ColumnName, col.PropertyName);
            }
        }

        return map;
    }

    private static List<string>? TryMapColumns(
        IReadOnlyList<string> columns,
        Dictionary<string, string> colToProp,
        out List<string> unmapped)
    {
        unmapped = [];
        var mapped = new List<string>(columns.Count);
        foreach (var col in columns)
        {
            if (colToProp.TryGetValue(col, out var prop))
            {
                mapped.Add(prop);
            }
            else
            {
                unmapped.Add(col);
            }
        }

        return unmapped.Count == 0 ? mapped : null;
    }

    private string ResolveEffectiveSchema(string? schema, string? defaultSchema)
    {
        var normalized = _dialect.NormalizeSchemaName(schema);
        return string.IsNullOrEmpty(normalized) && !string.IsNullOrWhiteSpace(defaultSchema)
            ? defaultSchema.Trim()
            : normalized;
    }

    private static bool IsHistoryTable(string tableName) =>
        string.Equals(tableName, DbMigratorConsts.HistoryTableName, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(tableName, "__EFMigrationsHistory", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(tableName, "__ef_migrations_history", StringComparison.OrdinalIgnoreCase);

    private static string GetShortEntityName(string entityName) =>
        SchemaDriftVerifier.GetShortEntityName(entityName);

    internal static IReadOnlyDictionary<(string Schema, string Table), T> ToCaseInsensitiveLookup<T>(
        IReadOnlyDictionary<(string Schema, string Table), T> dict,
        SchemaTableKeyComparer? comparer = null)
    {
        var effectiveComparer = comparer ?? SchemaTableKeyComparer.Instance;
        if (dict.Count == 0 ||
            (dict is Dictionary<(string Schema, string Table), T> concrete &&
             ReferenceEquals(concrete.Comparer, effectiveComparer)))
        {
            return dict;
        }

        var copy = new Dictionary<(string Schema, string Table), T>(dict.Count, effectiveComparer);
        foreach (var (key, value) in dict)
        {
            copy.TryAdd(key, value);
        }

        return copy;
    }

    internal sealed class SchemaTableKeyComparer(StringComparer comparer) : IEqualityComparer<(string Schema, string Table)>
    {
        public static readonly SchemaTableKeyComparer Ordinal = new(StringComparer.Ordinal);
        public static readonly SchemaTableKeyComparer OrdinalIgnoreCase = new(StringComparer.OrdinalIgnoreCase);
        public static readonly SchemaTableKeyComparer Instance = OrdinalIgnoreCase;

        public bool Equals((string Schema, string Table) x, (string Schema, string Table) y) =>
            comparer.Equals(x.Schema, y.Schema) &&
            comparer.Equals(x.Table, y.Table);

        public int GetHashCode((string Schema, string Table) obj) =>
            HashCode.Combine(
                comparer.GetHashCode(obj.Schema ?? string.Empty),
                comparer.GetHashCode(obj.Table ?? string.Empty));
    }
}
