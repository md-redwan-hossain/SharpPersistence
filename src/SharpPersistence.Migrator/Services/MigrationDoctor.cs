using System.Reflection;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Diffing;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Services;

internal sealed class MigrationDoctor
{
    private readonly DbMigratorOptions _options;
    private readonly MigrationScriptStore _scriptStore;
    private readonly DoctorWiringValidator _wiringValidator;
    private readonly DoctorEntityValidator _entityValidator;
    private readonly DoctorCrossRegistryValidator _crossRegistryValidator;
    private readonly DoctorDatabaseValidator _databaseValidator;

    public MigrationDoctor(
        DbMigratorOptions options,
        IMigrationDialect dialect,
        MigrationConnectionOpener connectionOpener,
        MigrationScriptStore scriptStore,
        MigrationHistoryStore historyStore,
        SchemaDriftVerifier driftVerifier)
    {
        _options = options;
        _scriptStore = scriptStore;
        _wiringValidator = new DoctorWiringValidator(options);
        _entityValidator = new DoctorEntityValidator(options, dialect);
        _crossRegistryValidator = new DoctorCrossRegistryValidator(options, dialect);
        _databaseValidator = new DoctorDatabaseValidator(
            options,
            dialect,
            connectionOpener,
            scriptStore,
            historyStore,
            driftVerifier);
    }

    public async Task<DoctorReport> DiagnoseAsync(
        string? registryFilter,
        bool checkDatabase,
        CancellationToken ct,
        IProgress<string>? progress = null,
        bool includeInvalidRoutineDetails = true)
    {
        progress?.Report("Validating DI wiring and scanning entity registries...");
        var wiringChecks = _wiringValidator.Validate(registryFilter);
        var registryReports = new List<DoctorRegistryReport>();
        var crossRegistryChecks = new List<DoctorCheckItem>();
        var migrationCoverageChecks = new List<DoctorCheckItem>();

        var duplicateSimpleNames = MigrationScriptGenerator.FindDuplicateSimpleRegistryNames(_options.Registries);
        var targetRegistries = string.IsNullOrWhiteSpace(registryFilter)
            ? _options.Registries
            : _options.Registries
                .Where(r =>
                    string.Equals(MigrationScriptGenerator.GetRegistryStorageName(r.GetType(), duplicateSimpleNames), registryFilter, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(r.GetType().Name, registryFilter, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(r.GetType().FullName, registryFilter, StringComparison.OrdinalIgnoreCase))
                .ToList();

        var (allTableDefinitions, evaluatedRegistries) = ScanAllRegistriesSafely(crossRegistryChecks, duplicateSimpleNames);

        var enumLookup = _options.PostgreSql.Enums.ToDictionary(e => e.ClrTypeName, StringComparer.Ordinal);
        var targetRegistryNames = targetRegistries
            .Select(r => MigrationScriptGenerator.GetRegistryStorageName(r.GetType(), duplicateSimpleNames))
            .ToHashSet(StringComparer.Ordinal);

        var validatedRegistryIndex = 0;
        foreach (var (_, regName, evaluated, items) in evaluatedRegistries)
        {
            if (!targetRegistryNames.Contains(regName))
            {
                continue;
            }

            validatedRegistryIndex++;
            progress?.Report($"Validating registry {validatedRegistryIndex}/{targetRegistryNames.Count}: {regName}...");

            var entityCount = 0;
            var excludedEntityCount = 0;
            var columnCount = 0;
            var fkCount = 0;
            var constraintCount = 0;

            if (evaluated is not null)
            {
                foreach (var entityType in evaluated.Mappings.Keys)
                {
                    if (!allTableDefinitions.TryGetValue(entityType, out var entry) ||
                        !string.Equals(entry.RegistryName, regName, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var tb = entry.Table;
                    entityCount++;
                    if (tb.ExcludeFromMigrations)
                    {
                        excludedEntityCount++;
                    }
                    columnCount += tb.ColumnsByProp.Count;
                    fkCount += tb.ForeignKeys.Count;
                    constraintCount += tb.CheckConstraints.Count + tb.ExclusionConstraints.Count + tb.Indexes.Count;

                    _entityValidator.ValidateTable(tb, allTableDefinitions, enumLookup, items);
                }
            }

            if (!items.Any(i => i.Severity is DoctorSeverity.Error or DoctorSeverity.Warning))
            {
                items.Insert(0, new DoctorCheckItem(
                    DoctorSeverity.Pass,
                    $"All {entityCount} entities, {columnCount} columns, {fkCount} foreign keys, and {constraintCount} constraints are valid"));
            }

            registryReports.Add(new DoctorRegistryReport(
                regName,
                entityCount,
                excludedEntityCount,
                columnCount,
                fkCount,
                constraintCount,
                items));
        }

        var anyEvaluatedErrors = evaluatedRegistries.Any(r => r.Items.Any(i => i.Severity == DoctorSeverity.Error));

        _crossRegistryValidator.Validate(
            allTableDefinitions,
            crossRegistryChecks,
            anyEvaluatedErrors);

        var hasSchemaErrors = anyEvaluatedErrors ||
                              crossRegistryChecks.Any(c => c.Severity == DoctorSeverity.Error);

        IReadOnlyList<(IEntityRegistry Registry, DbMigratorModel Model)>? preScannedModels = null;
        if (!hasSchemaErrors && evaluatedRegistries.Count > 0)
        {
            var buildersByType = allTableDefinitions.ToDictionary(kv => kv.Key, kv => kv.Value.Table);
            var evaluatedByRegistry = new Dictionary<IEntityRegistry, EntityRegistryBuilder>(evaluatedRegistries.Count);
            foreach (var (registry, _, evaluated, _) in evaluatedRegistries)
            {
                if (evaluated is not null)
                {
                    evaluatedByRegistry[registry] = evaluated;
                }
            }

            preScannedModels = SchemaScanner.FinalizeByRegistry(
                _options.Registries,
                buildersByType,
                evaluatedByRegistry,
                _options.Dialect,
                _options.PostgreSql.Enums,
                _options.EntityReplacements);
        }

        if (!hasSchemaErrors && targetRegistries.Count > 0 && preScannedModels is not null)
        {
            progress?.Report("Checking cross-registry constraints and migration coverage...");
            await RunMigrationCoverageChecksAsync(
                targetRegistries,
                preScannedModels,
                string.IsNullOrWhiteSpace(registryFilter),
                migrationCoverageChecks,
                ct).ConfigureAwait(false);
        }

        if (MigrationUndoService.HasActiveUndoLock(_scriptStore))
        {
            migrationCoverageChecks.Add(new DoctorCheckItem(
                DoctorSeverity.Error,
                $"Interrupted undo lock file found at '{MigrationUndoService.ResolveLockPath(_scriptStore)}'.",
                Hint: "Run 'db-migrator undo --resume' to finish recovering the interrupted undo operation."));
        }

        var runlistChecks = new MigrationRunlistManager(_options, _scriptStore)
            .Validate(applied: null, includeDdlValidation: true, out var preDiscoveredScripts);
        migrationCoverageChecks.AddRange(runlistChecks);

        if (checkDatabase)
        {
            progress?.Report("Inspecting live database connectivity and schema...");
        }

        List<DoctorCheckItem> databaseChecks;
        InvalidRoutineSummary? invalidRoutines = null;
        if (checkDatabase)
        {
            (databaseChecks, invalidRoutines) = await _databaseValidator
                .ValidateAsync(
                    registryFilter,
                    hasSchemaErrors,
                    ct,
                    preScannedModels,
                    preDiscoveredScripts,
                    includeInvalidRoutineDetails)
                .ConfigureAwait(false);
        }
        else
        {
            databaseChecks = [];
        }

        return new DoctorReport(
            _options.Dialect,
            checkDatabase,
            wiringChecks,
            registryReports,
            crossRegistryChecks,
            migrationCoverageChecks,
            databaseChecks,
            invalidRoutines);
    }

    private (
        Dictionary<Type, (string RegistryName, TableDefinition Table)> AllTables,
        List<(IEntityRegistry Registry, string Name, EntityRegistryBuilder? Evaluated, List<DoctorCheckItem> Items)> EvaluatedRegistries)
        ScanAllRegistriesSafely(List<DoctorCheckItem> crossRegistryChecks, HashSet<string> duplicateSimpleNames)
    {
        var nullabilityContext = new NullabilityInfoContext();
        var allTableDefinitions = new Dictionary<Type, (string RegistryName, TableDefinition Table)>();
        var evaluatedRegistries = new List<(IEntityRegistry Registry, string Name, EntityRegistryBuilder? Evaluated, List<DoctorCheckItem> Items)>();

        foreach (var registry in _options.Registries)
        {
            var regName = MigrationScriptGenerator.GetRegistryStorageName(registry.GetType(), duplicateSimpleNames);
            var items = new List<DoctorCheckItem>();
            EntityRegistryBuilder? evaluated;

            try
            {
                evaluated = EntityRegistryBuilder.Evaluate(registry);
            }
            catch (Exception ex)
            {
                var root = UnwrapException(ex);
                items.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    $"Registry '{regName}' threw {root.GetType().Name} during Configure(): {root.Message}"));
                evaluatedRegistries.Add((registry, regName, null, items));
                continue;
            }

            var registrySchema = string.IsNullOrWhiteSpace(evaluated.DefaultSchema) ? null : evaluated.DefaultSchema;
            var effectivePropConventions = SchemaScanner.CombineConventions(_options.PropertyConventions, evaluated.PropertyConventions);
            var effectiveEntityConventions = SchemaScanner.CombineConventions(_options.EntityConventions, evaluated.EntityConventions);

            foreach (var (entityType, registration) in evaluated.Mappings)
            {
                if (allTableDefinitions.TryGetValue(entityType, out var existing))
                {
                    crossRegistryChecks.Add(new DoctorCheckItem(
                        DoctorSeverity.Error,
                        $"Entity '{entityType.Name}' is mapped in both '{existing.RegistryName}' and '{regName}'.",
                        Hint: "Map each entity in only one IEntityRegistry."));
                    continue;
                }

                try
                {
                    var tableDef = SchemaScanner.BuildSingleTableDefinition(
                        entityType,
                        registration,
                        registrySchema,
                        _options.Dialect,
                        _options.IdentifierCase,
                        effectivePropConventions,
                        _options.SqlExpressionOptions,
                        nullabilityContext,
                        _options.PluralizeTableNames,
                        effectiveEntityConventions,
                        _options.TableNameConventions);

                    allTableDefinitions[entityType] = (regName, tableDef);
                }
                catch (Exception ex)
                {
                    var root = UnwrapException(ex);
                    items.Add(new DoctorCheckItem(
                        DoctorSeverity.Error,
                        $"Configuration failed ({root.GetType().Name}): {root.Message}",
                        EntityName: entityType.Name));
                }
            }

            evaluatedRegistries.Add((registry, regName, evaluated, items));
        }

        return (allTableDefinitions, evaluatedRegistries);
    }

    private async Task RunMigrationCoverageChecksAsync(
        IReadOnlyList<IEntityRegistry> targetRegistries,
        IReadOnlyList<(IEntityRegistry Registry, DbMigratorModel Model)> preScannedModels,
        bool checkGlobal,
        List<DoctorCheckItem> checks,
        CancellationToken ct)
    {
        var stateDir = _scriptStore.ResolveSnapshotDirectory();
        var scannedByRegistry = preScannedModels.ToDictionary(static x => x.Registry, static x => x.Model);
        var totalPendingChanges = 0;

        var baselineDir = Path.Combine(stateDir, DbMigratorConsts.BaselineSnapshotsDirectoryName);
        var invalidBaselinePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(baselineDir))
        {
            var baselineFiles = Directory.GetFiles(baselineDir, "*.json", SearchOption.TopDirectoryOnly);
            Array.Sort(baselineFiles, StringComparer.OrdinalIgnoreCase);
            foreach (var bf in baselineFiles)
            {
                try { await SnapshotJsonSerializer.DeserializeSnapshotFromFileAsync(bf, _options.Dialect, ct).ConfigureAwait(false); }
                catch (Exception ex)
                {
                    invalidBaselinePaths.Add(bf);
                    checks.Add(new DoctorCheckItem(DoctorSeverity.Error,
                        $"Baseline snapshot '{DbMigratorConsts.BaselineSnapshotsDirectoryName}/{Path.GetFileName(bf)}' is invalid: {ex.Message}",
                        Hint: "Re-generate the baseline snapshot with 'db-migrator ef baseline --source-path <EF_MIGRATIONS_DIR> --force'."));
                }
            }
        }

        if (checkGlobal)
        {
            var globalSnapshotPath = Path.Combine(stateDir, "_global.json");
            var baselineGlobalPath = MigrationScriptGenerator.ResolveBaselineSnapshotPath(stateDir, "_global");
            var prevGlobalPath = File.Exists(globalSnapshotPath) ? globalSnapshotPath : (File.Exists(baselineGlobalPath) ? baselineGlobalPath : null);
            if (prevGlobalPath is null || !invalidBaselinePaths.Contains(prevGlobalPath))
            {
                var prevGlobalJson = prevGlobalPath is not null ? await File.ReadAllTextAsync(prevGlobalPath, ct).ConfigureAwait(false) : null;
                var globalSchema = new DbMigratorModel
                {
                    Extensions = _options.PostgreSql.Extensions.Count > 0 ? [.. _options.PostgreSql.Extensions] : null,
                    Enums = _options.PostgreSql.Enums.Count > 0 ? [.. _options.PostgreSql.Enums] : null
                };
                if (prevGlobalJson is not null ||
                    globalSchema.Extensions is { Count: > 0 } ||
                    globalSchema.Enums is { Count: > 0 })
                {
                    totalPendingChanges += StandaloneSchemaDiffer.CountPendingOperations(globalSchema, prevGlobalJson, _options.Dialect);
                }
            }
        }

        var duplicateSimpleNames = MigrationScriptGenerator.FindDuplicateSimpleRegistryNames(_options.Registries);
        var hasTranslatedScripts = MigrationScriptGenerator.HasTranslatedScripts(_scriptStore.ResolveMigrationsDirectory());
        foreach (var registry in targetRegistries)
        {
            var registryName = MigrationScriptGenerator.GetRegistryStorageName(registry.GetType(), duplicateSimpleNames);
            var snapshotPath = Path.Combine(stateDir, $"{registryName}.json");
            var baselinePath = MigrationScriptGenerator.ResolveBaselineSnapshotPath(stateDir, registryName);
            var resolvedPrev = File.Exists(snapshotPath) ? snapshotPath : (File.Exists(baselinePath) ? baselinePath : null);
            if (resolvedPrev is not null && invalidBaselinePaths.Contains(resolvedPrev))
            {
                continue;
            }

            var previousJson = resolvedPrev is not null ? await File.ReadAllTextAsync(resolvedPrev, ct).ConfigureAwait(false) : null;
            if (resolvedPrev is null && hasTranslatedScripts)
            {
                checks.Add(new DoctorCheckItem(DoctorSeverity.Warning,
                    $"Registry '{registryName}' has no snapshot or baseline snapshot while legacy '_translated/' scripts exist",
                    Hint: $"Run `db-migrator ef baseline --source-path <EF_MIGRATIONS_DIR> --registry {registryName}` after verifying alignment with `db-migrator adapt --only-issues`"));
            }

            var currentSchema = scannedByRegistry[registry];

            totalPendingChanges += StandaloneSchemaDiffer.CountPendingOperations(currentSchema, previousJson, _options.Dialect);
        }

        if (totalPendingChanges == 0)
        {
            checks.Add(new DoctorCheckItem(
                DoctorSeverity.Pass,
                "All entity changes are covered by migration scripts"));
        }
        else
        {
            var msg = totalPendingChanges == 1
                ? "1 entity change is not in a migration script yet"
                : $"{totalPendingChanges} entity changes are not in a migration script yet";

            checks.Add(new DoctorCheckItem(
                DoctorSeverity.Warning,
                msg,
                Hint: "Run `db-migrator generate --name <Name>`"));
        }
    }

    internal static Exception UnwrapException(Exception ex) =>
        ex is TargetInvocationException tie && tie.InnerException is not null
            ? tie.InnerException
            : ex;
}
