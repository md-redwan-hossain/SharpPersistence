using System.Reflection;
using Humanizer;
using SharpPersistence.Abstractions.Attributes;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Services;

internal static class EntityProvenanceAnalyzer
{
    private const string DefaultLabel = "Default";

    public static EntityProvenanceReport Analyze(
        IEntityRegistry registry,
        Type entityType,
        Type? configType,
        DbMigratorOptions options,
        TableSchema? finalizedTable = null,
        EntityRegistryBuilder? preEvaluatedRegistry = null)
    {
        var registryName = registry.GetType().Name;
        var evaluated = preEvaluatedRegistry ?? EntityRegistryBuilder.Evaluate(registry);
        var defaultSchema = string.IsNullOrWhiteSpace(evaluated.DefaultSchema) ? null : evaluated.DefaultSchema;
        var enumLookup = SchemaFinalizer.BuildEnumLookup(options.PostgreSql.Enums);

        var rawTableName = options.PluralizeTableNames
            ? entityType.Name.Pluralize(inputIsKnownToBeSingular: false)
            : entityType.Name;
        var formattedDefaultTable = NamingFormatter.Format(rawTableName, options.IdentifierCase);
        var formattedCaseName = NamingFormatter.Format(options.IdentifierCase.ToString(), options.IdentifierCase);
        var defaultNamingLabel = options.PluralizeTableNames
            ? $"Default ({formattedCaseName}, pluralized)"
            : $"Default ({formattedCaseName})";

        var tableNameChain = new List<string> { defaultNamingLabel };
        var effectiveTableName = formattedDefaultTable;

        if (options.TableNameConventions is { Count: > 0 })
        {
            for (var i = 0; i < options.TableNameConventions.Count; i++)
            {
                var ctx = new TableNameContext(entityType, effectiveTableName, defaultSchema, options.IdentifierCase);
                var custom = options.TableNameConventions[i](ctx);
                if (!string.IsNullOrWhiteSpace(custom))
                {
                    var trimmed = custom.Trim();
                    if (!string.Equals(trimmed, effectiveTableName, StringComparison.Ordinal))
                    {
                        effectiveTableName = trimmed;
                        var label = options.TableNameConventions.Count > 1
                            ? $"Global: MapTableNames (#{i + 1})"
                            : "Global: MapTableNames";
                        tableNameChain.Add(label);
                    }
                }
            }
        }

        // Start WITHOUT property conventions so Default reflects pure CLR reflection
        var tb = new TableDefinition(
            entityType,
            effectiveTableName,
            defaultSchema,
            options.Dialect,
            options.IdentifierCase,
            options.SqlExpressionOptions,
            propertyConventions: null,
            nullabilityContext: new NullabilityInfoContext());

        evaluated.Mappings.TryGetValue(entityType, out var registration);

        if (registration.IsReadOnly ?? SchemaScanner.IsEntityReadOnly(entityType))
        {
            tb.ExcludeFromMigrations = true;
        }

        foreach (var prop in SchemaScanner.GetScalarProperties(entityType))
        {
            tb.GetOrAddColumn(prop.Name, prop.PropertyType, prop);
            if (string.Equals(prop.Name, "Id", StringComparison.OrdinalIgnoreCase))
            {
                tb.SetPrimaryKey([prop.Name], null, isDefaultId: true);
            }
        }

        var tracker = new ProvenanceTracker(tb, enumLookup, DefaultLabel, tableNameChain);

        // 1. Property conventions (Before, Global then Registry)
        var matchedPropRules = new List<MatchedPropertyRuleProvenance>();
        ApplyPropertyRules(tb, options.PropertyConventions, ModelCreationPhase.BeforeEntityConfigClass, "Global", tracker, matchedPropRules);
        ApplyPropertyRules(tb, evaluated.PropertyConventions, ModelCreationPhase.BeforeEntityConfigClass, "Registry", tracker, matchedPropRules);

        // 2. Entity conventions (Before)
        var matchedEntityRules = new List<MatchedEntityRuleProvenance>();
        ApplyEntityRules(tb, options.EntityConventions, ModelCreationPhase.BeforeEntityConfigClass, "Global", tracker, matchedEntityRules);
        ApplyEntityRules(tb, evaluated.EntityConventions, ModelCreationPhase.BeforeEntityConfigClass, "Registry", tracker, matchedEntityRules);

        // 3. Entity config class
        var effectiveConfigType = configType ?? registration.ConfigInvoker?.ConfigType;
        if (registration.ConfigInvoker is not null || effectiveConfigType is not null)
        {
            var preConfigProps = tb.ColumnsByProp.Keys.ToHashSet(StringComparer.Ordinal);
            var label = $"Entity Config: {effectiveConfigType!.Name}";
            if (registration.ConfigInvoker is not null)
            {
                registration.ConfigInvoker.Invoke(tb);
            }
            else if (effectiveConfigType is not null)
            {
                var configInstance = Activator.CreateInstance(effectiveConfigType, nonPublic: true);
                if (configInstance is not null)
                {
                    var invokerType = typeof(EntityConfigInvoker<>).MakeGenericType(entityType);
                    if (Activator.CreateInstance(invokerType, configInstance) is IEntityConfigInvoker fallbackInvoker)
                    {
                        fallbackInvoker.Invoke(tb);
                    }
                }
            }
            tracker.RecordDiff(label);

            // Apply before-phase property conventions to any newly added owned columns, then preserve optional navigation nullability.
            var newOwnedCols = tb.ColumnsByProp.Values
                .Where(c => !preConfigProps.Contains(c.PropertyName) && !string.IsNullOrEmpty(c.OwnedNavigationPath))
                .ToList();
            if (newOwnedCols.Count > 0)
            {
                ApplyPropertyRulesToSubset(newOwnedCols, options.PropertyConventions, ModelCreationPhase.BeforeEntityConfigClass, "Global", tracker, matchedPropRules);
                ApplyPropertyRulesToSubset(newOwnedCols, evaluated.PropertyConventions, ModelCreationPhase.BeforeEntityConfigClass, "Registry", tracker, matchedPropRules);

                foreach (var ownedCol in newOwnedCols)
                {
                    if (ownedCol.RequiresNullableColumn)
                    {
                        ownedCol.IsNullable = true;
                    }
                }
            }
        }

        // 4. Entity conventions (After)
        ApplyEntityRules(tb, options.EntityConventions, ModelCreationPhase.AfterEntityConfigClass, "Global", tracker, matchedEntityRules);
        ApplyEntityRules(tb, evaluated.EntityConventions, ModelCreationPhase.AfterEntityConfigClass, "Registry", tracker, matchedEntityRules);

        // 5. Property conventions (After, Global then Registry)
        ApplyPropertyRules(tb, options.PropertyConventions, ModelCreationPhase.AfterEntityConfigClass, "Global", tracker, matchedPropRules);
        ApplyPropertyRules(tb, evaluated.PropertyConventions, ModelCreationPhase.AfterEntityConfigClass, "Registry", tracker, matchedPropRules);

        // Reverse lookup for ReplaceEntityTypes
        var replaced = new List<string>();
        foreach (var (fromType, toType) in options.EntityReplacements)
        {
            if (toType == entityType)
            {
                replaced.Add(fromType.Name);
            }
        }

        var qualifiedName = finalizedTable?.QualifiedName
            ?? (string.IsNullOrWhiteSpace(tb.Schema) ? tb.TableName : $"{tb.Schema}.{tb.TableName}");

        return tracker.BuildReport(
            registryName,
            entityType.FullName ?? entityType.Name,
            entityType.Name,
            qualifiedName,
            effectiveConfigType?.Name,
            effectiveConfigType?.FullName,
            matchedPropRules,
            matchedEntityRules,
            replaced,
            finalizedTable);
    }

    private static void ApplyPropertyRules(
        TableDefinition tb,
        IReadOnlyList<PropertyConventionRule>? rules,
        ModelCreationPhase phase,
        string scope,
        ProvenanceTracker tracker,
        List<MatchedPropertyRuleProvenance> matched)
    {
        var cols = tb.IgnoredProperties.Count > 0
            ? tb.ColumnsByProp.Values.Where(c => !tb.IgnoredProperties.Contains(c.PropertyName)).ToList()
            : tb.ColumnsByProp.Values.ToList();
        ApplyPropertyRulesToSubset(cols, rules, phase, scope, tracker, matched);
    }

    private static void ApplyPropertyRulesToSubset(
        IReadOnlyList<ColumnDefinition> columns,
        IReadOnlyList<PropertyConventionRule>? rules,
        ModelCreationPhase phase,
        string scope,
        ProvenanceTracker tracker,
        List<MatchedPropertyRuleProvenance> matched)
    {
        if (rules is null or { Count: 0 } || columns.Count == 0)
        {
            return;
        }

        foreach (var rule in rules)
        {
            if (rule.Phase != phase)
            {
                continue;
            }

            var typeName = FormatTypeName(rule.TargetClrType);
            var displayTypeName = phase == ModelCreationPhase.AfterEntityConfigClass
                ? $"{typeName} (After)"
                : typeName;
            var label = $"{scope}: ConfigureProperties<{displayTypeName}>";
            var matchingCols = 0;

            foreach (var col in columns)
            {
                if (!SchemaScanner.MatchesPropertyConvention(rule.TargetClrType, col.ClrType))
                {
                    continue;
                }

                matchingCols++;
                var wasNullable = col.IsNullable;
                rule.Configure(new ColumnBuilder(col));
                if (phase == ModelCreationPhase.AfterEntityConfigClass && wasNullable && col.RequiresNullableColumn)
                {
                    col.IsNullable = true;
                }
            }

            var changes = tracker.RecordDiff(label);
            if (matchingCols > 0 || changes > 0)
            {
                var existingIdx = matched.FindIndex(m =>
                    string.Equals(m.Scope, scope, StringComparison.Ordinal) &&
                    string.Equals(m.PropertyTypeName, displayTypeName, StringComparison.Ordinal));
                if (existingIdx >= 0)
                {
                    matched[existingIdx] = matched[existingIdx] with
                    {
                        ColumnCount = matched[existingIdx].ColumnCount + matchingCols
                    };
                }
                else
                {
                    matched.Add(new MatchedPropertyRuleProvenance(scope, displayTypeName, matchingCols));
                }
            }
        }
    }

    private static void ApplyEntityRules(
        TableDefinition tb,
        IReadOnlyList<EntityConventionRule>? rules,
        ModelCreationPhase phase,
        string scope,
        ProvenanceTracker tracker,
        List<MatchedEntityRuleProvenance> matched)
    {
        if (rules is null or { Count: 0 })
        {
            return;
        }

        var phaseText = phase == ModelCreationPhase.BeforeEntityConfigClass
            ? "Before Config Class"
            : "After Config Class";
        var ruleIdx = 0;

        using var _ = tb.BeginConventionScope();
        foreach (var rule in rules)
        {
            if (rule.Phase != phase)
            {
                continue;
            }

            ruleIdx++;
            var label = rules.Count(r => r.Phase == phase) > 1
                ? $"{scope}: ConfigureEntities ({phaseText} #{ruleIdx})"
                : $"{scope}: ConfigureEntities ({phaseText})";
            rule.Apply(tb);
            var changes = tracker.RecordDiff(label);
            if (changes > 0)
            {
                matched.Add(new MatchedEntityRuleProvenance(scope, phaseText, label, changes));
            }
        }
    }

    private static string FormatTypeName(Type type) => type.Name switch
    {
        "String" => "string",
        "Int32" => "int",
        "Int64" => "long",
        "Int16" => "short",
        "Boolean" => "bool",
        "Decimal" => "decimal",
        "Double" => "double",
        "Single" => "float",
        "Byte" => "byte",
        "Char" => "char",
        _ => type.Name
    };

    private sealed class ProvenanceTracker
    {
        private readonly TableDefinition _tb;
        private readonly IReadOnlyDictionary<string, PostgresEnumSchema> _enumLookup;
        private readonly List<string> _tableNameChain;
        private string _lastTableKey;

        private string _lastPkSignature;
        private readonly List<string> _pkChain = [];

        private readonly Dictionary<string, Dictionary<string, string>> _lastColFacets = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<string, (string Value, string SetBy, string? Overrode)>> _colFacetHistory = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<string>> _colLayerChains = new(StringComparer.Ordinal);

        private readonly Dictionary<string, string> _lastIndexSigs = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<string>> _indexChains = new(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<string, string> _lastFkSigs = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<string>> _fkChains = new(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<string, string> _lastCheckSigs = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<string>> _checkChains = new(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<string, string> _lastExclSigs = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<string>> _exclChains = new(StringComparer.OrdinalIgnoreCase);

        public ProvenanceTracker(
            TableDefinition tb,
            IReadOnlyDictionary<string, PostgresEnumSchema> enumLookup,
            string initialLabel,
            List<string> tableNameChain)
        {
            _tb = tb;
            _enumLookup = enumLookup;
            _tableNameChain = tableNameChain;
            _lastTableKey = $"{tb.Schema ?? string.Empty}.{tb.TableName}";
            _lastPkSignature = BuildPkSignature(tb);
            if (tb.PkProperties.Count > 0)
            {
                _pkChain.Add("Default ('Id' convention)");
            }

            foreach (var col in tb.ColumnsByProp.Values)
            {
                var facets = CaptureColumnFacets(col);
                _lastColFacets[col.PropertyName] = facets;
                var history = new Dictionary<string, (string, string, string?)>(StringComparer.Ordinal);
                foreach (var (k, v) in facets)
                {
                    history[k] = (v, initialLabel, null);
                }

                _colFacetHistory[col.PropertyName] = history;
                _colLayerChains[col.PropertyName] = [initialLabel];
            }
        }

        public int RecordDiff(string layerLabel)
        {
            var changes = 0;

            var tableKey = $"{_tb.Schema ?? string.Empty}.{_tb.TableName}";
            if (!string.Equals(tableKey, _lastTableKey, StringComparison.Ordinal))
            {
                _lastTableKey = tableKey;
                AddUnique(_tableNameChain, layerLabel);
                changes++;
            }

            var pkSig = BuildPkSignature(_tb);
            if (!string.Equals(pkSig, _lastPkSignature, StringComparison.Ordinal))
            {
                _lastPkSignature = pkSig;
                AddUnique(_pkChain, layerLabel);
                changes++;
            }

            foreach (var col in _tb.ColumnsByProp.Values)
            {
                var current = CaptureColumnFacets(col);
                if (!_lastColFacets.TryGetValue(col.PropertyName, out var prev))
                {
                    _lastColFacets[col.PropertyName] = current;
                    var history = new Dictionary<string, (string, string, string?)>(StringComparer.Ordinal);
                    foreach (var (k, v) in current)
                    {
                        history[k] = (v, layerLabel, null);
                    }

                    _colFacetHistory[col.PropertyName] = history;
                    _colLayerChains[col.PropertyName] = [layerLabel];
                    changes++;
                    continue;
                }

                var colChanged = false;
                var colHistory = _colFacetHistory[col.PropertyName];
                foreach (var (facet, newVal) in current)
                {
                    if (!prev.TryGetValue(facet, out var oldVal) || !string.Equals(oldVal, newVal, StringComparison.Ordinal))
                    {
                        string? overrode = null;
                        if (colHistory.TryGetValue(facet, out var existing) &&
                            !string.IsNullOrEmpty(existing.Value) &&
                            !string.Equals(existing.Value, "—", StringComparison.Ordinal))
                        {
                            overrode = $"{existing.Value} ({existing.SetBy})";
                        }

                        colHistory[facet] = (newVal, layerLabel, overrode);
                        prev[facet] = newVal;
                        colChanged = true;
                        changes++;
                    }
                }

                if (colChanged)
                {
                    AddUnique(_colLayerChains[col.PropertyName], layerLabel);
                }
            }

            foreach (var ix in _tb.Indexes)
            {
                var key = BuildIndexKey(ix);
                var sig = BuildIndexSignature(ix);
                if (!_lastIndexSigs.TryGetValue(key, out var prevSig) || !string.Equals(prevSig, sig, StringComparison.Ordinal))
                {
                    _lastIndexSigs[key] = sig;
                    if (!_indexChains.TryGetValue(key, out var chain))
                    {
                        chain = [];
                        _indexChains[key] = chain;
                    }

                    AddUnique(chain, layerLabel);
                    changes++;
                }
            }

            foreach (var fk in _tb.ForeignKeys)
            {
                var key = BuildFkKey(fk);
                var sig = BuildFkSignature(fk);
                if (!_lastFkSigs.TryGetValue(key, out var prevSig) || !string.Equals(prevSig, sig, StringComparison.Ordinal))
                {
                    _lastFkSigs[key] = sig;
                    if (!_fkChains.TryGetValue(key, out var chain))
                    {
                        chain = [];
                        _fkChains[key] = chain;
                    }

                    AddUnique(chain, layerLabel);
                    changes++;
                }
            }

            foreach (var (name, ck) in _tb.CheckConstraints)
            {
                var sig = $"{name}|{ck.IsNotValid}|{ck.DelimitIdentifiers}|{ck.NestedColumnSeparator}";
                if (!_lastCheckSigs.TryGetValue(name, out var prevSig) || !string.Equals(prevSig, sig, StringComparison.Ordinal))
                {
                    _lastCheckSigs[name] = sig;
                    if (!_checkChains.TryGetValue(name, out var chain))
                    {
                        chain = [];
                        _checkChains[name] = chain;
                    }

                    AddUnique(chain, layerLabel);
                    changes++;
                }
            }

            foreach (var (name, ex) in _tb.ExclusionConstraints)
            {
                var sig = $"{name}|{ex.Method}|{ex.Elements.Count}|{ex.FilterSql}|{ex.Tablespace}";
                if (!_lastExclSigs.TryGetValue(name, out var prevSig) || !string.Equals(prevSig, sig, StringComparison.Ordinal))
                {
                    _lastExclSigs[name] = sig;
                    if (!_exclChains.TryGetValue(name, out var chain))
                    {
                        chain = [];
                        _exclChains[name] = chain;
                    }

                    AddUnique(chain, layerLabel);
                    changes++;
                }
            }

            return changes;
        }

        public EntityProvenanceReport BuildReport(
            string registryName,
            string entityName,
            string shortEntityName,
            string qualifiedName,
            string? configClassName,
            string? configClassFullName,
            List<MatchedPropertyRuleProvenance> matchedPropRules,
            List<MatchedEntityRuleProvenance> matchedEntityRules,
            List<string> replacedEntityTypes,
            TableSchema? finalizedTable)
        {
            var pk = finalizedTable?.PrimaryKey is not null
                ? new ObjectProvenance(
                    finalizedTable.PrimaryKey.Name,
                    _pkChain.Count > 0 ? _pkChain[^1] : DefaultLabel,
                    _pkChain.Count > 0 ? _pkChain : [DefaultLabel])
                : (_tb.PkProperties.Count > 0
                    ? new ObjectProvenance(
                        _tb.PkName ?? $"pk_{_tb.TableName}",
                        _pkChain.Count > 0 ? _pkChain[^1] : DefaultLabel,
                        _pkChain.Count > 0 ? _pkChain : [DefaultLabel])
                    : null);

            var columns = new List<ColumnProvenance>();
            foreach (var col in _tb.ColumnsByProp.Values.OrderBy(c => c.ColumnName, StringComparer.OrdinalIgnoreCase))
            {
                var chain = _colLayerChains.GetValueOrDefault(col.PropertyName, [DefaultLabel]);
                var history = _colFacetHistory.GetValueOrDefault(col.PropertyName, new());
                var facets = history
                    .Where(kv => !string.Equals(kv.Value.Value, "—", StringComparison.Ordinal) || kv.Value.Overrode is not null)
                    .Select(kv => new FacetProvenance(kv.Key, kv.Value.Value, kv.Value.SetBy, kv.Value.Overrode))
                    .ToList();

                columns.Add(new ColumnProvenance(
                    col.ColumnName,
                    col.PropertyName,
                    chain[^1],
                    chain,
                    facets));
            }

            var indexes = new List<ObjectProvenance>();
            foreach (var ix in _tb.Indexes)
            {
                var key = BuildIndexKey(ix);
                var matchedFinal = finalizedTable?.Indexes.FirstOrDefault(f =>
                    (!string.IsNullOrWhiteSpace(ix.IndexName) &&
                     string.Equals(f.Name, ix.IndexName, StringComparison.OrdinalIgnoreCase)) ||
                    f.PropertyNames.SequenceEqual(ix.PropertyNames, StringComparer.OrdinalIgnoreCase));
                var finalName = matchedFinal?.Name ?? ix.IndexName ?? key;
                var chain = _indexChains.GetValueOrDefault(key, [DefaultLabel]);
                indexes.Add(new ObjectProvenance(finalName, chain[^1], chain));
            }

            var fks = new List<ObjectProvenance>();
            foreach (var fk in _tb.ForeignKeys)
            {
                var key = BuildFkKey(fk);
                var matchedFinal = finalizedTable?.ForeignKeys.FirstOrDefault(f =>
                    (!string.IsNullOrWhiteSpace(fk.ConstraintName) &&
                     string.Equals(f.Name, fk.ConstraintName, StringComparison.OrdinalIgnoreCase)) ||
                    f.DependentProperties.SequenceEqual(fk.DependentProps, StringComparer.OrdinalIgnoreCase));
                var finalName = matchedFinal?.Name ?? fk.ConstraintName ?? key;
                var chain = _fkChains.GetValueOrDefault(key, [DefaultLabel]);
                fks.Add(new ObjectProvenance(finalName, chain[^1], chain));
            }

            var checks = _tb.CheckConstraints.Keys
                .Select(name =>
                {
                    var chain = _checkChains.GetValueOrDefault(name, [DefaultLabel]);
                    return new ObjectProvenance(name, chain[^1], chain);
                })
                .ToList();

            var exclusions = _tb.ExclusionConstraints.Keys
                .Select(name =>
                {
                    var chain = _exclChains.GetValueOrDefault(name, [DefaultLabel]);
                    return new ObjectProvenance(name, chain[^1], chain);
                })
                .ToList();

            return new EntityProvenanceReport(
                RegistryName: registryName,
                EntityName: entityName,
                ShortEntityName: shortEntityName,
                QualifiedName: qualifiedName,
                ConfigClassName: configClassName,
                ConfigClassFullName: configClassFullName,
                TableNameSource: _tableNameChain[^1],
                TableNameChain: _tableNameChain,
                MatchedPropertyRules: matchedPropRules,
                MatchedEntityRules: matchedEntityRules,
                ReplacedEntityTypes: replacedEntityTypes,
                PrimaryKey: pk,
                Columns: columns,
                Indexes: indexes,
                ForeignKeys: fks,
                CheckConstraints: checks,
                ExclusionConstraints: exclusions);
        }

        private Dictionary<string, string> CaptureColumnFacets(ColumnDefinition col)
        {
            string resolvedSqlType;
            try
            {
                resolvedSqlType = _tb.ResolveColumnSqlType(col, _enumLookup);
            }
            catch
            {
                resolvedSqlType = col.ExplicitSqlType ?? col.ClrType.Name;
            }

            var defaultVal = col.DefaultValueSql
                ?? (col.HasDefaultValue ? (col.DefaultValue?.ToString() ?? "NULL") : "—");
            var computed = col.ComputedColumnSql is not null
                ? $"{(col.IsComputedStored ? "STORED" : "VIRTUAL")} {col.ComputedColumnSql}"
                : (col.ComputedColumnSqlRenderer is not null ? "(expression)" : "—");

            return new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Column Name"] = col.ColumnName,
                ["SQL Type"] = resolvedSqlType,
                ["Nullability"] = col.IsNullable ? "NULL" : "NOT NULL",
                ["Max Length"] = col.MaxLength?.ToString() ?? "—",
                ["Precision / Scale"] = col.Precision.HasValue
                    ? (col.Scale.HasValue ? $"({col.Precision}, {col.Scale})" : $"({col.Precision})")
                    : "—",
                ["Identity"] = col.IsIdentity ? (col.IdentityStrategy?.ToString() ?? "Identity") : "—",
                ["Default Value"] = defaultVal,
                ["Computed"] = computed,
                ["Comment"] = col.Comment ?? "—",
                ["Concurrency"] = col.IsRowVersion ? "RowVersion" : (col.IsConcurrencyToken ? "ConcurrencyToken" : "—")
            };
        }

        private static string BuildPkSignature(TableDefinition tb) =>
            $"{tb.PkName ?? string.Empty}|{string.Join(",", tb.PkProperties)}";

        private static string BuildIndexKey(IndexDefinition ix) =>
            ix.PropertyNames.Count > 0 ? string.Join(",", ix.PropertyNames) : (ix.IndexName ?? string.Empty);

        private static string BuildIndexSignature(IndexDefinition ix) =>
            $"{ix.IndexName}|{string.Join(",", ix.PropertyNames)}|{ix.IsUnique}|{ix.Method}|{ix.FilterSql}|{ix.Tablespace}";

        private static string BuildFkKey(ForeignKeyDefinition fk) =>
            string.Join(",", fk.DependentProps);

        private static string BuildFkSignature(ForeignKeyDefinition fk) =>
            $"{fk.ConstraintName}|{fk.PrincipalType.FullName}|{string.Join(",", fk.DependentProps)}|{string.Join(",", fk.PrincipalProps)}|{fk.OnDelete}|{fk.IsCircular}|{fk.IsNotValid}";

        private static void AddUnique(List<string> list, string value)
        {
            if (list.Count == 0 || !string.Equals(list[^1], value, StringComparison.Ordinal))
            {
                list.Add(value);
            }
        }
    }
}
