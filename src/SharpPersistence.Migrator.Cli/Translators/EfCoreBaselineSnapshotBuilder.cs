using System.Collections;
using System.Globalization;
using System.Reflection;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Cli.Translators;

internal sealed record EfBaselineBuildResult(
    IReadOnlyList<BaselineSnapshotItem> Items,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> SourceMigrations);

internal static class EfCoreBaselineSnapshotBuilder
{
    private readonly record struct ObjectKey(string Schema, string Name);

    public static async Task<EfBaselineBuildResult> CreateBaselineFromEfAsync(
        this IDbMigrator manager,
        string efCoreMigrationsDirectory,
        IReadOnlyCollection<string>? registryFilters,
        bool force = false,
        bool dryRun = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(manager);

        if (manager is not DbMigrator concrete)
        {
            throw new InvalidOperationException(
                $"CreateBaselineFromEfAsync requires the default '{nameof(DbMigrator)}' implementation.");
        }

        var searchAssemblies = EfCoreMigrationManagerExtensions.ResolveRegistryAssembliesForPath(
            concrete,
            efCoreMigrationsDirectory);

        var discovered = EfCoreMigrationTranslator.DiscoverCompiledMigrations(
            efCoreMigrationsDirectory,
            searchAssemblies);

        if (discovered.Count == 0)
        {
            throw new InvalidOperationException(
                $"No compiled EF Core migrations were found in '{efCoreMigrationsDirectory}'. " +
                "Point --source-path to the folder containing your EF Core migration .cs files.");
        }

        if (!dryRun)
        {
            await FileOperationJournal.RecoverIfNeededAsync(concrete.ScriptStore, ct).ConfigureAwait(false);
            MigrationUndoService.EnsureNoActiveUndoLock(concrete.ScriptStore);
        }

        var sortedScanned = RegistryDependencyResolver.SortAndScanTopologically(concrete.Options);
        var sortedRegistries = sortedScanned.Select(static s => s.Registry).ToList();
        var normalizedFilters = MigrationScriptGenerator.NormalizeRegistryFilters(registryFilters);
        var targets = MigrationScriptGenerator.FilterTargets(sortedScanned, normalizedFilters);
        if (targets.Count == 0)
        {
            return new EfBaselineBuildResult([], [], []);
        }

        var enumLookup = BuildEnumLookup(concrete.Options);
        var warnings = new List<string>();
        var sourceMigrations = new List<string>();
        var efTablesByKey = new Dictionary<ObjectKey, TableSchema>();
        var efSequencesByKey = new Dictionary<ObjectKey, SequenceSchema>();
        var efExtensionsByName = new Dictionary<string, PostgresExtensionSchema>(StringComparer.OrdinalIgnoreCase);
        var efEnumsByKey = new Dictionary<ObjectKey, PostgresEnumSchema>();

        var byContext = discovered
            .GroupBy(static m => m.DbContextName ?? string.Empty, StringComparer.OrdinalIgnoreCase);

        foreach (var group in byContext)
        {
            var latest = group.Last();
            var instance = Activator.CreateInstance(latest.MigrationType, nonPublic: true)
                ?? throw new InvalidOperationException($"Failed to instantiate EF Core migration '{latest.MigrationType.FullName}'.");

            var targetModel = latest.MigrationType
                .GetProperty("TargetModel", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.GetValue(instance);

            if (targetModel is null)
            {
                warnings.Add($"EF Core migration '{latest.MigrationId}' did not expose a TargetModel and was skipped.");
                continue;
            }

            var label = string.IsNullOrWhiteSpace(latest.DbContextName)
                ? latest.MigrationId
                : $"{latest.DbContextName}/{latest.MigrationId}";
            sourceMigrations.Add(label);

            var extracted = ExtractFromTargetModel(
                targetModel,
                latest.MigrationBaseType.Assembly,
                concrete.Options.Dialect,
                enumLookup);

            foreach (var table in extracted.Tables)
            {
                var key = MakeTableKey(table.Schema, table.TableName, concrete.Options.Dialect);
                if (!efTablesByKey.TryAdd(key, table))
                {
                    warnings.Add(
                        $"Duplicate EF Core table '{table.QualifiedName}' encountered in '{label}'; keeping the first definition.");
                }
            }

            if (extracted.Sequences is { Count: > 0 })
            {
                foreach (var seq in extracted.Sequences)
                {
                    var key = MakeTableKey(seq.Schema, seq.Name, concrete.Options.Dialect);
                    efSequencesByKey.TryAdd(key, seq);
                }
            }

            if (extracted.Extensions is { Count: > 0 })
            {
                foreach (var ext in extracted.Extensions)
                {
                    efExtensionsByName.TryAdd(ext.Name, ext);
                }
            }

            if (extracted.Enums is { Count: > 0 })
            {
                foreach (var pgEnum in extracted.Enums)
                {
                    var key = MakeTableKey(pgEnum.Schema, pgEnum.Name, concrete.Options.Dialect);
                    efEnumsByKey.TryAdd(key, pgEnum);
                }
            }
        }

        var duplicateSimpleNames = MigrationScriptGenerator.FindDuplicateSimpleRegistryNames(sortedRegistries);
        var dialect = concrete.Options.Dialect;

        // Track all C# tables across all registries so filtered runs do not warn on tables owned by other registries.
        var allKnownTableKeys = new HashSet<ObjectKey>();
        foreach (var (_, schema) in sortedScanned)
        {
            foreach (var tbl in schema.Tables)
            {
                allKnownTableKeys.Add(MakeTableKey(tbl.Schema, tbl.TableName, dialect));
            }
        }

        // Partition EF tables into target registries by exact (Schema, TableName) first.
        var assignedEfKeys = new HashSet<ObjectKey>();
        var matchedTargetTables = new HashSet<(int TargetIdx, ObjectKey Key)>();
        var targetEfTables = new List<TableSchema>[targets.Count];
        for (var i = 0; i < targets.Count; i++)
        {
            targetEfTables[i] = [];
            foreach (var csharpTable in targets[i].Schema.Tables)
            {
                var key = MakeTableKey(csharpTable.Schema, csharpTable.TableName, dialect);
                if (efTablesByKey.TryGetValue(key, out var efTable))
                {
                    AlignMatchedTableMetadata(efTable, csharpTable);
                    targetEfTables[i].Add(efTable);
                    assignedEfKeys.Add(key);
                    matchedTargetTables.Add((i, key));
                }
            }
        }

        // Fallback (Edge Case #10): match remaining unmatched EF tables uniquely by short CLR EntityName
        // against unmatched C# tables in target registries so table renames emit RENAME TABLE.
        var unmatchedEfTables = efTablesByKey
            .Where(kv => !assignedEfKeys.Contains(kv.Key) && !allKnownTableKeys.Contains(kv.Key))
            .ToList();

        var unmatchedCsharpByShortEntity = new Dictionary<string, List<(int TargetIdx, TableSchema Table)>>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < targets.Count; i++)
        {
            foreach (var csharpTable in targets[i].Schema.Tables)
            {
                var key = MakeTableKey(csharpTable.Schema, csharpTable.TableName, dialect);
                if (matchedTargetTables.Contains((i, key)))
                {
                    continue;
                }

                var shortName = ExtractShortEntityName(csharpTable.EntityName);
                if (string.IsNullOrWhiteSpace(shortName))
                {
                    continue;
                }

                if (!unmatchedCsharpByShortEntity.TryGetValue(shortName, out var list))
                {
                    list = [];
                    unmatchedCsharpByShortEntity[shortName] = list;
                }
                list.Add((i, csharpTable));
            }
        }

        var efCountByShortEntity = unmatchedEfTables
            .GroupBy(static kv => ExtractShortEntityName(kv.Value.EntityName), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.Count(), StringComparer.OrdinalIgnoreCase);

        foreach (var (efKey, efTable) in unmatchedEfTables)
        {
            var shortName = ExtractShortEntityName(efTable.EntityName);
            if (!string.IsNullOrWhiteSpace(shortName) &&
                efCountByShortEntity.TryGetValue(shortName, out var efCount) && efCount == 1 &&
                unmatchedCsharpByShortEntity.TryGetValue(shortName, out var csharpMatches) && csharpMatches.Count == 1)
            {
                var (targetIdx, csharpTable) = csharpMatches[0];
                AlignMatchedTableMetadata(efTable, csharpTable);
                targetEfTables[targetIdx].Add(efTable);
                assignedEfKeys.Add(efKey);
            }
            else
            {
                warnings.Add(
                    $"EF Core table '{efTable.QualifiedName}' did not match any C# entity registry and was excluded from the baseline.");
            }
        }

        var registrySchemas = new List<(string RegistryName, DbMigratorModel Schema)>(targets.Count);
        for (var i = 0; i < targets.Count; i++)
        {
            var (registry, currentSchema) = targets[i];
            var registryName = MigrationScriptGenerator.GetRegistryStorageName(registry.GetType(), duplicateSimpleNames);

            List<SequenceSchema>? matchedSequences = null;
            if (efSequencesByKey.Count > 0)
            {
                if (sortedScanned.Count == 1)
                {
                    matchedSequences = [.. efSequencesByKey.Values];
                }
                else if (currentSchema.Sequences is { Count: > 0 })
                {
                    matchedSequences = [];
                    foreach (var seq in currentSchema.Sequences)
                    {
                        var seqKey = MakeTableKey(seq.Schema, seq.Name, dialect);
                        if (efSequencesByKey.TryGetValue(seqKey, out var efSeq))
                        {
                            matchedSequences.Add(efSeq);
                        }
                    }
                    if (matchedSequences.Count == 0)
                    {
                        matchedSequences = null;
                    }
                }
            }

            registrySchemas.Add((
                registryName,
                new DbMigratorModel
                {
                    Dialect = dialect,
                    Tables = targetEfTables[i],
                    Sequences = matchedSequences
                }));
        }

        DbMigratorModel? globalSchema = null;
        if (dialect == SqlDialect.PostgreSql && (efExtensionsByName.Count > 0 || efEnumsByKey.Count > 0))
        {
            globalSchema = new DbMigratorModel
            {
                Dialect = dialect,
                Extensions = efExtensionsByName.Count > 0 ? [.. efExtensionsByName.Values] : null,
                Enums = efEnumsByKey.Count > 0 ? [.. efEnumsByKey.Values] : null
            };
        }

        var results = await MigrationScriptGenerator.WriteBaselineSnapshotsAsync(
            concrete.ScriptStore,
            dialect,
            registrySchemas,
            globalSchema,
            hasRegistryFilters: normalizedFilters.Count > 0,
            force: force,
            dryRun: dryRun,
            ct: ct).ConfigureAwait(false);

        return new EfBaselineBuildResult(results, warnings, sourceMigrations);
    }

    internal static DbMigratorModel ExtractFromTargetModel(
        object targetModel,
        Assembly relationalAssembly,
        SqlDialect sqlDialect,
        IReadOnlyDictionary<string, PostgresEnumSchema>? enumLookup = null)
    {
        var ext = new EfRelationalReflection(relationalAssembly);
        var (modelIdentityStrategy, _) = EfCoreMigrationTranslator.ExtractIdentity(targetModel);
        var model = new DbMigratorModel { Dialect = sqlDialect };

        // Group mapped entity types by normalized (Schema, TableName) to handle OwnsOne, table splitting, and TPH.
        var tableGroups = new Dictionary<ObjectKey, List<(object EntityType, string TableName, string? Schema)>>();
        var groupOrder = new List<ObjectKey>();

        foreach (var entityType in Enumerate(InvokeMethod(targetModel, "GetEntityTypes")))
        {
            var tableName = ext.GetTableName(entityType);
            if (string.IsNullOrWhiteSpace(tableName))
            {
                continue;
            }

            var schema = NormalizeEmptyToNull(ext.GetSchema(entityType));
            var key = MakeTableKey(schema, tableName, sqlDialect);
            if (!tableGroups.TryGetValue(key, out var list))
            {
                list = [];
                tableGroups[key] = list;
                groupOrder.Add(key);
            }

            list.Add((entityType, tableName, schema));
        }

        foreach (var key in groupOrder)
        {
            var orderedTypes = OrderEntityTypesInTableGroup(tableGroups[key]);
            var primary = orderedTypes[0];
            var tableName = primary.TableName;
            var schema = primary.Schema;
            var storeObject = ext.CreateTableStoreObject(tableName, schema);

            var table = new TableSchema
            {
                EntityName = ResolveEntityName(primary.EntityType),
                TableName = tableName,
                Schema = schema,
                Comment = NormalizeEmptyToNull(ext.GetTableComment(primary.EntityType))
            };

            var columnsByName = new Dictionary<string, ColumnSchema>(StringComparer.OrdinalIgnoreCase);
            var seenFks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenIndexes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenChecks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (entityType, _, _) in orderedTypes)
            {
                table.Comment ??= NormalizeEmptyToNull(ext.GetTableComment(entityType));
                ExtractColumns(entityType, storeObject, ext, sqlDialect, enumLookup, modelIdentityStrategy, columnsByName, table);
                ExtractPrimaryKey(entityType, tableName, storeObject, ext, table);
                ExtractForeignKeys(entityType, key, tableName, storeObject, ext, sqlDialect, seenFks, table);
                ExtractIndexes(entityType, storeObject, ext, seenIndexes, table);
                ExtractCheckConstraints(entityType, ext, seenChecks, table);
            }

            model.Tables.Add(table);
        }

        var sequences = ExtractSequences(targetModel, ext, sqlDialect);
        if (sequences.Count > 0)
        {
            model.Sequences = sequences;
        }

        if (sqlDialect == SqlDialect.PostgreSql)
        {
            ExtractPostgresGlobalObjects(targetModel, model);
        }

        return model;
    }

    private static void ExtractColumns(
        object entityType,
        object? storeObject,
        EfRelationalReflection ext,
        SqlDialect sqlDialect,
        IReadOnlyDictionary<string, PostgresEnumSchema>? enumLookup,
        IdentityGenerationStrategy? modelIdentityStrategy,
        Dictionary<string, ColumnSchema> columnsByName,
        TableSchema table)
    {
        foreach (var prop in Enumerate(InvokeMethod(entityType, "GetProperties")))
        {
            var propName = GetStringProp(prop, "Name") ?? string.Empty;
            var colName = ext.GetColumnName(prop, storeObject);
            if (string.IsNullOrWhiteSpace(colName))
            {
                colName = propName;
            }

            var isNullable = GetBoolProp(prop, "IsNullable");
            if (columnsByName.TryGetValue(colName, out var existing))
            {
                if (isNullable)
                {
                    existing.IsNullable = true;
                }
                continue;
            }

            var clrType = GetProp(prop, "ClrType") as Type ?? typeof(string);
            var explicitType = NormalizeEmptyToNull(ext.GetColumnType(prop, storeObject));
            var maxLength = GetIntAnnotation(prop, "MaxLength");
            var precision = GetIntAnnotation(prop, "Precision");
            var scale = GetIntAnnotation(prop, "Scale");
            var isUnicode = GetBoolAnnotation(prop, "Unicode");
            var defaultValueSql = NormalizeEmptyToNull(ext.GetDefaultValueSql(prop, storeObject));
            if (defaultValueSql is null && ext.TryGetDefaultValue(prop, storeObject, out var defaultValue) && defaultValue is not null)
            {
                defaultValueSql = EfCoreMigrationTranslator.FormatLiteral(defaultValue, sqlDialect);
            }

            var computedSql = NormalizeEmptyToNull(ext.GetComputedColumnSql(prop, storeObject));
            var isStored = computedSql is not null && (ext.GetIsStored(prop, storeObject) ?? false);
            var (identityStrategy, identityOptions) = EfCoreMigrationTranslator.ExtractIdentity(prop);
            if (identityStrategy is null &&
                modelIdentityStrategy is not null &&
                defaultValueSql is null &&
                computedSql is null &&
                IsIntegerIdentityClrType(clrType) &&
                string.Equals(GetProp(prop, "ValueGenerated")?.ToString(), "OnAdd", StringComparison.Ordinal))
            {
                identityStrategy = modelIdentityStrategy;
            }

            var colSchema = new ColumnSchema
            {
                PropertyName = propName,
                ColumnName = colName,
                ClrType = clrType,
                ClrTypeName = clrType.Name,
                SqlType = SqlTypeResolver.Resolve(
                    sqlDialect,
                    clrType,
                    explicitType,
                    maxLength,
                    precision,
                    scale,
                    isUnicode,
                    enumLookup),
                IsNullable = isNullable,
                MaxLength = maxLength,
                Precision = precision,
                Scale = scale,
                IsUnicode = isUnicode,
                DefaultValueSql = defaultValueSql,
                IdentityStrategy = identityStrategy,
                IdentityOptions = identityOptions,
                ComputedColumnSql = computedSql,
                IsComputedStored = isStored,
                Comment = NormalizeEmptyToNull(ext.GetColumnComment(prop, storeObject)),
                IsConcurrencyToken = GetBoolProp(prop, "IsConcurrencyToken")
            };

            columnsByName[colName] = colSchema;
            table.Columns.Add(colSchema);
        }
    }

    private static bool IsIntegerIdentityClrType(Type clrType)
    {
        var underlying = Nullable.GetUnderlyingType(clrType) ?? clrType;
        return underlying == typeof(short) || underlying == typeof(int) || underlying == typeof(long);
    }

    private static void ExtractPrimaryKey(
        object entityType,
        string tableName,
        object? storeObject,
        EfRelationalReflection ext,
        TableSchema table)
    {
        if (table.PrimaryKey is not null)
        {
            return;
        }

        var pk = InvokeMethod(entityType, "FindPrimaryKey");
        if (pk is null)
        {
            return;
        }

        var pkCols = new List<string>();
        var pkProps = new List<string>();
        foreach (var pkProp in Enumerate(GetProp(pk, "Properties")))
        {
            var pName = GetStringProp(pkProp, "Name") ?? string.Empty;
            var cName = ext.GetColumnName(pkProp, storeObject);
            pkProps.Add(pName);
            pkCols.Add(string.IsNullOrWhiteSpace(cName) ? pName : cName);
        }

        if (pkCols.Count > 0)
        {
            table.PrimaryKey = new PrimaryKeySchema
            {
                Name = ext.GetKeyName(pk) ?? $"PK_{tableName}",
                ColumnNames = pkCols,
                PropertyNames = pkProps
            };
        }
    }

    private static void ExtractForeignKeys(
        object entityType,
        ObjectKey tableKey,
        string tableName,
        object? storeObject,
        EfRelationalReflection ext,
        SqlDialect sqlDialect,
        HashSet<string> seenFks,
        TableSchema table)
    {
        foreach (var fk in Enumerate(InvokeMethod(entityType, "GetForeignKeys")))
        {
            var principalEntity = GetProp(fk, "PrincipalEntityType");
            if (principalEntity is null)
            {
                continue;
            }

            var principalTable = ext.GetTableName(principalEntity);
            if (string.IsNullOrWhiteSpace(principalTable))
            {
                continue;
            }

            var principalSchema = NormalizeEmptyToNull(ext.GetSchema(principalEntity));
            var principalStoreObject = ext.CreateTableStoreObject(principalTable, principalSchema);

            var depCols = new List<string>();
            var depProps = new List<string>();
            foreach (var p in Enumerate(GetProp(fk, "Properties")))
            {
                var pName = GetStringProp(p, "Name") ?? string.Empty;
                var cName = ext.GetColumnName(p, storeObject);
                depProps.Add(pName);
                depCols.Add(string.IsNullOrWhiteSpace(cName) ? pName : cName);
            }

            var principalKey = GetProp(fk, "PrincipalKey");
            var prinCols = new List<string>();
            var prinProps = new List<string>();
            if (principalKey is not null)
            {
                foreach (var p in Enumerate(GetProp(principalKey, "Properties")))
                {
                    var pName = GetStringProp(p, "Name") ?? string.Empty;
                    var cName = ext.GetColumnName(p, principalStoreObject);
                    prinProps.Add(pName);
                    prinCols.Add(string.IsNullOrWhiteSpace(cName) ? pName : cName);
                }
            }

            if (depCols.Count == 0 || prinCols.Count == 0)
            {
                continue;
            }

            var principalKeyObj = MakeTableKey(principalSchema, principalTable, sqlDialect);
            if (principalKeyObj == tableKey &&
                depCols.Count == prinCols.Count &&
                depCols.SequenceEqual(prinCols, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            var fkName = ext.GetForeignKeyConstraintName(fk)
                ?? $"FK_{tableName}_{principalTable}_{string.Join("_", depCols)}";
            var dedupKey = $"{fkName}|{string.Join(",", depCols)}->{principalKeyObj.Schema}.{principalKeyObj.Name}({string.Join(",", prinCols)})";
            if (!seenFks.Add(dedupKey))
            {
                continue;
            }

            table.ForeignKeys.Add(new ForeignKeySchema
            {
                Name = fkName,
                DependentColumns = depCols,
                DependentProperties = depProps,
                PrincipalEntityName = ResolveEntityName(principalEntity),
                PrincipalSchema = principalSchema,
                PrincipalTable = principalTable,
                PrincipalColumns = prinCols,
                PrincipalProperties = prinProps,
                OnDelete = EfCoreMigrationTranslator.MapReferentialAction(GetProp(fk, "DeleteBehavior"))
            });
        }
    }

    private static void ExtractIndexes(
        object entityType,
        object? storeObject,
        EfRelationalReflection ext,
        HashSet<string> seenIndexes,
        TableSchema table)
    {
        foreach (var idx in Enumerate(InvokeMethod(entityType, "GetIndexes")))
        {
            var idxName = ext.GetIndexDatabaseName(idx);
            if (string.IsNullOrWhiteSpace(idxName) || !seenIndexes.Add(idxName))
            {
                continue;
            }

            var isDescendingFlags = ext.GetIndexIsDescending(idx);
            var keys = new List<IndexKeySchema>();
            var propNames = new List<string>();
            var idxColPos = 0;
            foreach (var p in Enumerate(GetProp(idx, "Properties")))
            {
                var pName = GetStringProp(p, "Name") ?? string.Empty;
                var cName = ext.GetColumnName(p, storeObject);
                var isDesc = isDescendingFlags is not null &&
                             (isDescendingFlags.Count == 0 ||
                              (idxColPos < isDescendingFlags.Count && isDescendingFlags[idxColPos]));
                propNames.Add(pName);
                keys.Add(new IndexKeySchema
                {
                    ColumnName = string.IsNullOrWhiteSpace(cName) ? pName : cName,
                    PropertyName = pName,
                    IsDescending = isDesc
                });
                idxColPos++;
            }

            if (keys.Count == 0)
            {
                continue;
            }

            List<string>? includedCols = null;
            if (EfCoreMigrationTranslator.GetAnnotation(idx, "Npgsql:IndexInclude") is IEnumerable includeEnum and not string)
            {
                includedCols = [];
                foreach (var incPropObj in includeEnum)
                {
                    if (incPropObj is string incPropName && !string.IsNullOrWhiteSpace(incPropName))
                    {
                        var incProp = InvokeMethod(entityType, "FindProperty", incPropName);
                        var incColName = incProp is not null ? ext.GetColumnName(incProp, storeObject) : null;
                        includedCols.Add(string.IsNullOrWhiteSpace(incColName) ? incPropName : incColName);
                    }
                }
                if (includedCols.Count == 0)
                {
                    includedCols = null;
                }
            }

            table.Indexes.Add(new IndexSchema
            {
                Name = idxName,
                Keys = keys,
                PropertyNames = propNames,
                IsUnique = GetBoolProp(idx, "IsUnique"),
                FilterSql = NormalizeEmptyToNull(ext.GetIndexFilter(idx)),
                IncludedColumnNames = includedCols,
                Method = NormalizeEmptyToNull(EfCoreMigrationTranslator.GetAnnotation(idx, "Npgsql:IndexMethod")?.ToString())
            });
        }
    }

    private static void ExtractCheckConstraints(
        object entityType,
        EfRelationalReflection ext,
        HashSet<string> seenChecks,
        TableSchema table)
    {
        foreach (var chk in Enumerate(ext.GetCheckConstraints(entityType)))
        {
            var chkName = GetStringProp(chk, "Name") ?? GetStringProp(chk, "ModelName");
            var chkSql = GetStringProp(chk, "Sql");
            if (string.IsNullOrWhiteSpace(chkName) || string.IsNullOrWhiteSpace(chkSql) || !seenChecks.Add(chkName))
            {
                continue;
            }

            table.CheckConstraints.Add(new CheckConstraintSchema
            {
                Name = chkName,
                Sql = chkSql
            });
        }
    }

    private static List<SequenceSchema> ExtractSequences(
        object targetModel,
        EfRelationalReflection ext,
        SqlDialect sqlDialect)
    {
        var sequences = new List<SequenceSchema>();
        foreach (var seq in Enumerate(ext.GetSequences(targetModel)))
        {
            var seqName = GetStringProp(seq, "Name");
            if (string.IsNullOrWhiteSpace(seqName))
            {
                continue;
            }

            var seqSchema = NormalizeEmptyToNull(GetStringProp(seq, "Schema"));
            var seqType = (GetProp(seq, "Type") ?? GetProp(seq, "ClrType")) as Type ?? typeof(long);
            var startValue = GetLongProp(seq, "StartValue", 1L);
            var incrementBy = GetIntProp(seq, "IncrementBy", 1);
            var minValue = GetNullableLongProp(seq, "MinValue");
            var maxValue = GetNullableLongProp(seq, "MaxValue");
            var isCyclic = GetBoolProp(seq, "IsCyclic");

            sequences.Add(EfCoreMigrationTranslator.MapSequence(
                sqlDialect,
                seqName,
                seqSchema,
                seqType,
                startValue,
                incrementBy,
                minValue,
                maxValue,
                isCyclic));
        }

        return sequences;
    }

    private static void ExtractPostgresGlobalObjects(object targetModel, DbMigratorModel model)
    {
        var extensions = new List<PostgresExtensionSchema>();
        var enums = new List<PostgresEnumSchema>();

        foreach (var ann in Enumerate(InvokeMethod(targetModel, "GetAnnotations")))
        {
            var name = GetStringProp(ann, "Name");
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            if (name.StartsWith("Npgsql:PostgresExtension:", StringComparison.Ordinal))
            {
                var raw = name["Npgsql:PostgresExtension:".Length..];
                var (schema, extName) = SplitSchemaAndName(raw);
                if (!string.IsNullOrWhiteSpace(extName))
                {
                    extensions.Add(new PostgresExtensionSchema(extName, schema));
                }
            }
            else if (name.StartsWith("Npgsql:Enum:", StringComparison.Ordinal))
            {
                var raw = name["Npgsql:Enum:".Length..];
                var (schema, enumName) = SplitSchemaAndName(raw);
                var labels = ExtractEnumLabels(GetProp(ann, "Value"));
                if (!string.IsNullOrWhiteSpace(enumName) && labels.Count > 0)
                {
                    enums.Add(new PostgresEnumSchema
                    {
                        Name = enumName,
                        Schema = schema,
                        Labels = labels
                    });
                }
            }
        }

        if (extensions.Count > 0)
        {
            model.Extensions = extensions;
        }

        if (enums.Count > 0)
        {
            model.Enums = enums;
        }
    }

    private static List<string> ExtractEnumLabels(object? value)
    {
        if (value is string text)
        {
            return text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        }

        if (value is IEnumerable enumerable)
        {
            var labels = new List<string>();
            foreach (var item in enumerable)
            {
                if (item?.ToString()?.Trim() is { Length: > 0 } label)
                {
                    labels.Add(label);
                }
            }
            return labels;
        }

        return [];
    }

    private static (string? Schema, string Name) SplitSchemaAndName(string raw)
    {
        var dot = raw.IndexOf('.');
        if (dot <= 0)
        {
            return (null, raw.Trim());
        }

        var schema = raw[..dot].Trim();
        var name = raw[(dot + 1)..].Trim();
        return (string.IsNullOrWhiteSpace(schema) ? null : schema, name);
    }

    private static IReadOnlyDictionary<string, PostgresEnumSchema>? BuildEnumLookup(DbMigratorOptions options)
    {
        if (options.Dialect != SqlDialect.PostgreSql || options.PostgreSql.Enums.Count == 0)
        {
            return null;
        }

        var dict = new Dictionary<string, PostgresEnumSchema>(StringComparer.Ordinal);
        foreach (var pgEnum in options.PostgreSql.Enums)
        {
            if (!string.IsNullOrWhiteSpace(pgEnum.ClrTypeName))
            {
                dict[pgEnum.ClrTypeName] = pgEnum;
            }
        }

        return dict.Count > 0 ? dict : null;
    }

    private static void AlignMatchedTableMetadata(TableSchema efTable, TableSchema csharpTable)
    {
        efTable.EntityName = csharpTable.EntityName;

        var csharpColByColName = new Dictionary<string, ColumnSchema>(StringComparer.OrdinalIgnoreCase);
        foreach (var col in csharpTable.Columns)
        {
            csharpColByColName.TryAdd(col.ColumnName, col);
        }

        foreach (var efCol in efTable.Columns)
        {
            if (csharpColByColName.TryGetValue(efCol.ColumnName, out var csharpCol) &&
                !string.IsNullOrWhiteSpace(csharpCol.PropertyName))
            {
                efCol.PropertyName = csharpCol.PropertyName;
            }
        }
    }

    private static List<(object EntityType, string TableName, string? Schema)> OrderEntityTypesInTableGroup(
        List<(object EntityType, string TableName, string? Schema)> group)
    {
        if (group.Count <= 1)
        {
            return group;
        }

        return
        [
            .. group.OrderBy(static item => IsOwnedEntityType(item.EntityType) ? 1 : 0)
                .ThenBy(static item => GetProp(item.EntityType, "BaseType") is null ? 0 : 1)
                .ThenBy(static item => GetStringProp(item.EntityType, "Name") ?? string.Empty, StringComparer.Ordinal)
        ];
    }

    private static bool IsOwnedEntityType(object entityType) =>
        InvokeMethod(entityType, "IsOwned") is bool b && b;

    private static string ResolveEntityName(object entityType)
    {
        var clrType = GetProp(entityType, "ClrType") as Type;
        if (clrType is not null && clrType != typeof(Dictionary<string, object>))
        {
            return clrType.Name;
        }

        var name = GetStringProp(entityType, "Name") ?? string.Empty;
        return ExtractShortEntityName(name);
    }

    private static string ExtractShortEntityName(string entityName)
    {
        if (string.IsNullOrWhiteSpace(entityName))
        {
            return string.Empty;
        }

        var trimmed = entityName.Trim();
        var spaceIdx = trimmed.IndexOf(' ');
        if (spaceIdx > 0)
        {
            trimmed = trimmed[..spaceIdx];
        }

        var lastDot = trimmed.LastIndexOf('.');
        var shortName = lastDot >= 0 && lastDot < trimmed.Length - 1 ? trimmed[(lastDot + 1)..] : trimmed;
        var plusIdx = shortName.LastIndexOf('+');
        return plusIdx >= 0 && plusIdx < shortName.Length - 1 ? shortName[(plusIdx + 1)..] : shortName;
    }

    private static ObjectKey MakeTableKey(string? schema, string name, SqlDialect dialect)
    {
        var normalizedSchema = NormalizeSchema(schema, dialect);
        return new ObjectKey(
            normalizedSchema.ToLowerInvariant(),
            name.Trim().ToLowerInvariant());
    }

    private static string NormalizeSchema(string? schema, SqlDialect dialect)
    {
        if (string.IsNullOrWhiteSpace(schema))
        {
            return string.Empty;
        }

        var trimmed = schema.Trim();
        if (dialect == SqlDialect.PostgreSql &&
            string.Equals(trimmed, "public", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        return trimmed;
    }

    private static string? NormalizeEmptyToNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static object? InvokeMethod(object target, string methodName, params object?[] args)
    {
        var type = target.GetType();
        var method = type.GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .FirstOrDefault(m => m.Name == methodName && m.GetParameters().Length == args.Length);
        if (method is null)
        {
            foreach (var iface in type.GetInterfaces())
            {
                method = iface.GetMethods(BindingFlags.Instance | BindingFlags.Public)
                    .FirstOrDefault(m => m.Name == methodName && m.GetParameters().Length == args.Length);
                if (method is not null)
                {
                    break;
                }
            }
        }

        return method?.Invoke(target, args);
    }

    private static IEnumerable<object> Enumerate(object? value)
    {
        if (value is not IEnumerable enumerable || value is string)
        {
            yield break;
        }

        foreach (var item in enumerable)
        {
            if (item is not null)
            {
                yield return item;
            }
        }
    }

    private static object? GetProp(object target, string propName)
    {
        for (var current = target.GetType(); current is not null; current = current.BaseType)
        {
            var prop = current.GetProperty(
                propName,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly);
            if (prop is not null)
            {
                return prop.GetValue(target);
            }
        }

        foreach (var iface in target.GetType().GetInterfaces())
        {
            var prop = iface.GetProperty(propName, BindingFlags.Instance | BindingFlags.Public);
            if (prop is not null)
            {
                return prop.GetValue(target);
            }
        }

        return null;
    }

    private static string? GetStringProp(object target, string propName) =>
        GetProp(target, propName) as string;

    private static bool GetBoolProp(object target, string propName) =>
        GetProp(target, propName) is bool b && b;

    private static int GetIntProp(object target, string propName, int fallback) =>
        GetProp(target, propName) switch
        {
            int i => i,
            long l => (int)l,
            _ => fallback
        };

    private static long GetLongProp(object target, string propName, long fallback) =>
        GetProp(target, propName) switch
        {
            long l => l,
            int i => i,
            _ => fallback
        };

    private static long? GetNullableLongProp(object target, string propName) =>
        GetProp(target, propName) switch
        {
            long l => l,
            int i => i,
            _ => null
        };

    private static int? GetIntAnnotation(object annotatable, string name) =>
        EfCoreMigrationTranslator.GetAnnotation(annotatable, name) switch
        {
            int i => i,
            long l => (int)l,
            string s when int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null
        };

    private static bool? GetBoolAnnotation(object annotatable, string name) =>
        EfCoreMigrationTranslator.GetAnnotation(annotatable, name) switch
        {
            bool b => b,
            string s when bool.TryParse(s, out var parsed) => parsed,
            _ => null
        };

    private sealed class EfRelationalReflection
    {
        private readonly MethodInfo? _storeObjectTable;
        private readonly MethodInfo? _getTableName;
        private readonly MethodInfo? _getSchema;
        private readonly MethodInfo? _getTableComment;
        private readonly MethodInfo? _getCheckConstraints;
        private readonly MethodInfo? _getColumnNameWithStore;
        private readonly MethodInfo? _getColumnNameSimple;
        private readonly MethodInfo? _getColumnTypeWithStore;
        private readonly MethodInfo? _getColumnTypeSimple;
        private readonly MethodInfo? _getDefaultValueSqlWithStore;
        private readonly MethodInfo? _getDefaultValueSqlSimple;
        private readonly MethodInfo? _tryGetDefaultValueWithStore;
        private readonly MethodInfo? _getComputedColumnSqlWithStore;
        private readonly MethodInfo? _getComputedColumnSqlSimple;
        private readonly MethodInfo? _getIsStoredWithStore;
        private readonly MethodInfo? _getIsStoredSimple;
        private readonly MethodInfo? _getColumnCommentWithStore;
        private readonly MethodInfo? _getColumnCommentSimple;
        private readonly MethodInfo? _getKeyName;
        private readonly MethodInfo? _getFkConstraintName;
        private readonly MethodInfo? _getIndexDatabaseName;
        private readonly MethodInfo? _getIndexFilter;
        private readonly MethodInfo? _getSequences;

        public EfRelationalReflection(Assembly relationalAssembly)
        {
            var storeObjectType = relationalAssembly.GetType("Microsoft.EntityFrameworkCore.Metadata.StoreObjectIdentifier");
            _storeObjectTable = storeObjectType?.GetMethod("Table", BindingFlags.Public | BindingFlags.Static, null, [typeof(string), typeof(string)], null);

            var entityExt = relationalAssembly.GetType("Microsoft.EntityFrameworkCore.RelationalEntityTypeExtensions");
            _getTableName = FindStaticSingleParam(entityExt, "GetTableName");
            _getSchema = FindStaticSingleParam(entityExt, "GetSchema");
            _getTableComment = FindStaticSingleParam(entityExt, "GetComment");
            _getCheckConstraints = FindStaticSingleParam(entityExt, "GetCheckConstraints");

            var propExt = relationalAssembly.GetType("Microsoft.EntityFrameworkCore.RelationalPropertyExtensions");
            _getColumnNameWithStore = FindStaticWithStoreObject(propExt, "GetColumnName", storeObjectType);
            _getColumnNameSimple = FindStaticSingleParam(propExt, "GetColumnName");
            _getColumnTypeWithStore = FindStaticWithStoreObject(propExt, "GetColumnType", storeObjectType);
            _getColumnTypeSimple = FindStaticSingleParam(propExt, "GetColumnType");
            _getDefaultValueSqlWithStore = FindStaticWithStoreObject(propExt, "GetDefaultValueSql", storeObjectType);
            _getDefaultValueSqlSimple = FindStaticSingleParam(propExt, "GetDefaultValueSql");
            _tryGetDefaultValueWithStore = FindTryGetDefaultValue(propExt, storeObjectType);
            _getComputedColumnSqlWithStore = FindStaticWithStoreObject(propExt, "GetComputedColumnSql", storeObjectType);
            _getComputedColumnSqlSimple = FindStaticSingleParam(propExt, "GetComputedColumnSql");
            _getIsStoredWithStore = FindStaticWithStoreObject(propExt, "GetIsStored", storeObjectType);
            _getIsStoredSimple = FindStaticSingleParam(propExt, "GetIsStored");
            _getColumnCommentWithStore = FindStaticWithStoreObject(propExt, "GetComment", storeObjectType);
            _getColumnCommentSimple = FindStaticSingleParam(propExt, "GetComment");

            var keyExt = relationalAssembly.GetType("Microsoft.EntityFrameworkCore.RelationalKeyExtensions");
            _getKeyName = FindStaticSingleParam(keyExt, "GetName");

            var fkExt = relationalAssembly.GetType("Microsoft.EntityFrameworkCore.RelationalForeignKeyExtensions");
            _getFkConstraintName = FindStaticSingleParam(fkExt, "GetConstraintName");

            var idxExt = relationalAssembly.GetType("Microsoft.EntityFrameworkCore.RelationalIndexExtensions");
            _getIndexDatabaseName = FindStaticSingleParam(idxExt, "GetDatabaseName");
            _getIndexFilter = FindStaticSingleParam(idxExt, "GetFilter");

            var modelExt = relationalAssembly.GetType("Microsoft.EntityFrameworkCore.RelationalModelExtensions");
            _getSequences = FindStaticSingleParam(modelExt, "GetSequences");
        }

        public object? CreateTableStoreObject(string tableName, string? schema) =>
            _storeObjectTable?.Invoke(null, [tableName, schema]);

        public string? GetTableName(object entityType) =>
            _getTableName?.Invoke(null, [entityType]) as string;

        public string? GetSchema(object entityType) =>
            _getSchema?.Invoke(null, [entityType]) as string;

        public string? GetTableComment(object entityType) =>
            _getTableComment?.Invoke(null, [entityType]) as string;

        public object? GetCheckConstraints(object entityType) =>
            _getCheckConstraints?.Invoke(null, [entityType]);

        public string? GetColumnName(object prop, object? storeObject) =>
            InvokePropExt(_getColumnNameWithStore, _getColumnNameSimple, prop, storeObject) as string;

        public string? GetColumnType(object prop, object? storeObject) =>
            InvokePropExt(_getColumnTypeWithStore, _getColumnTypeSimple, prop, storeObject) as string;

        public string? GetDefaultValueSql(object prop, object? storeObject) =>
            InvokePropExt(_getDefaultValueSqlWithStore, _getDefaultValueSqlSimple, prop, storeObject) as string;

        public bool TryGetDefaultValue(object prop, object? storeObject, out object? defaultValue)
        {
            if (_tryGetDefaultValueWithStore is not null && storeObject is not null)
            {
                var args = new object?[] { prop, storeObject, null };
                if (_tryGetDefaultValueWithStore.Invoke(null, args) is true)
                {
                    defaultValue = args[2];
                    return true;
                }

                defaultValue = null;
                return false;
            }

            defaultValue = EfCoreMigrationTranslator.GetAnnotation(prop, "Relational:DefaultValue");
            return defaultValue is not null;
        }

        public string? GetComputedColumnSql(object prop, object? storeObject) =>
            InvokePropExt(_getComputedColumnSqlWithStore, _getComputedColumnSqlSimple, prop, storeObject) as string;

        public bool? GetIsStored(object prop, object? storeObject) =>
            InvokePropExt(_getIsStoredWithStore, _getIsStoredSimple, prop, storeObject) as bool?;

        public string? GetColumnComment(object prop, object? storeObject) =>
            InvokePropExt(_getColumnCommentWithStore, _getColumnCommentSimple, prop, storeObject) as string;

        public string? GetKeyName(object key) =>
            _getKeyName?.Invoke(null, [key]) as string;

        public string? GetForeignKeyConstraintName(object fk) =>
            _getFkConstraintName?.Invoke(null, [fk]) as string;

        public string? GetIndexDatabaseName(object index) =>
            _getIndexDatabaseName?.Invoke(null, [index]) as string;

        public string? GetIndexFilter(object index) =>
            _getIndexFilter?.Invoke(null, [index]) as string;

        public IReadOnlyList<bool>? GetIndexIsDescending(object index) =>
            GetProp(index, "IsDescending") as IReadOnlyList<bool>;

        public object? GetSequences(object model) =>
            _getSequences?.Invoke(null, [model]);

        private static object? InvokePropExt(MethodInfo? withStore, MethodInfo? simple, object prop, object? storeObject)
        {
            if (withStore is not null && storeObject is not null)
            {
                return withStore.Invoke(null, [prop, storeObject]);
            }

            return simple?.Invoke(null, [prop]);
        }

        private static MethodInfo? FindStaticSingleParam(Type? type, string name) =>
            type?.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .FirstOrDefault(m => m.Name == name && m.GetParameters().Length == 1);

        private static MethodInfo? FindStaticWithStoreObject(Type? type, string name, Type? storeObjectType)
        {
            if (type is null || storeObjectType is null)
            {
                return null;
            }

            var storeByRef = storeObjectType.MakeByRefType();
            return type.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .FirstOrDefault(m =>
                {
                    if (m.Name != name)
                    {
                        return false;
                    }

                    var p = m.GetParameters();
                    return p.Length == 2 &&
                           (p[1].ParameterType == storeByRef || p[1].ParameterType == storeObjectType);
                });
        }

        private static MethodInfo? FindTryGetDefaultValue(Type? type, Type? storeObjectType)
        {
            if (type is null || storeObjectType is null)
            {
                return null;
            }

            var storeByRef = storeObjectType.MakeByRefType();
            return type.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .FirstOrDefault(m =>
                {
                    if (m.Name != "TryGetDefaultValue")
                    {
                        return false;
                    }

                    var p = m.GetParameters();
                    return p.Length == 3 &&
                           (p[1].ParameterType == storeByRef || p[1].ParameterType == storeObjectType) &&
                           p[2].IsOut;
                });
        }
    }
}
