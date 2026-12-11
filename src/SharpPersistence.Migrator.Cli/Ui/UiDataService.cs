using SharpPersistence.Migrator.Enums;
using System.Collections.Concurrent;
using System.Text.Json;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Cli.Ui;

internal sealed class UiDataService : IDisposable
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly LoadedMigrationContext _loaded;
    private readonly UiLiveDbService _liveDb;

    public void Dispose() => _liveDb.Dispose();
    private readonly string? _scanError;
    private readonly IReadOnlyList<(string RegistryName, DbMigratorModel Model)> _scannedRegistries;
    private readonly Dictionary<(string Registry, string Entity), TableSchema> _tableLookup;
    private readonly ConcurrentDictionary<(string Registry, string Entity), UiTableDetailDto> _detailCache = new(TupleKeyComparer.Instance);
    private readonly ConcurrentDictionary<(string Registry, string Entity), EntityProvenanceReport> _provenanceCache = new(TupleKeyComparer.Instance);
    private readonly ConcurrentDictionary<string, Dictionary<string, (Type EntityType, Type? ConfigType)>> _registryMappingsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, UiErdDto> _erdCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lazy<UiDependenciesDto> _dependenciesCache;
    private readonly Lazy<UiOverviewDto> _staticOverviewCache;
    private readonly Lazy<DoctorNamingLookup> _doctorLookupCache;

    public string? ScanError => _scanError;

    public UiDataService(LoadedMigrationContext loaded)
    {
        _loaded = loaded;
        _liveDb = new UiLiveDbService(loaded);
        var options = loaded.Manager.Options;
        var scanned = new List<(string, DbMigratorModel)>();
        var lookup = new Dictionary<(string, string), TableSchema>(TupleKeyComparer.Instance);

        try
        {
            var scanWarnings = new List<string>();
            var scannedByRegistry = RegistryDependencyResolver.SortAndScanTopologically(
                options,
                validationErrors: scanWarnings);
            scanned.Capacity = scannedByRegistry.Count;

            foreach (var (registry, model) in scannedByRegistry)
            {
                var registryName = registry.GetType().Name;
                scanned.Add((registryName, model));

                foreach (var table in model.Tables)
                {
                    lookup[(registryName, table.EntityName)] = table;
                }
            }

            if (scanWarnings.Count > 0)
            {
                _scanError = scanWarnings.Count == 1
                    ? scanWarnings[0]
                    : $"{scanWarnings.Count} critical problem(s) found — {scanWarnings[0]}";
            }
        }
        catch (InvalidOperationException ex)
        {
            _scanError = ex.Message;
        }

        _scannedRegistries = scanned;
        _tableLookup = lookup;
        _dependenciesCache = new Lazy<UiDependenciesDto>(
            () => UiDependencyGraphBuilder.Build(_scannedRegistries, _loaded.Manager.Options));
        _staticOverviewCache = new Lazy<UiOverviewDto>(BuildStaticOverview);
        _doctorLookupCache = new Lazy<DoctorNamingLookup>(BuildDoctorNamingLookup);
    }

    public UiOverviewDto BuildOverview()
    {
        var baseOverview = _staticOverviewCache.Value;
        var runlist = BuildRunlist();
        return baseOverview with
        {
            RunlistScriptCount = runlist.Scripts.Count,
            RunlistError = runlist.Error
        };
    }

    private UiOverviewDto BuildStaticOverview()
    {
        var options = _loaded.Manager.Options;
        var registrySummaries = new List<UiRegistrySummaryDto>(_scannedRegistries.Count);
        var sequences = new List<UiSequenceDto>();
        var seenSequences = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var totalEntities = _scannedRegistries.Sum(static r => r.Model.Tables.Count);
        const int eagerTableThreshold = 1_000;
        var lazyRegistries = totalEntities > eagerTableThreshold;

        for (var i = 0; i < _scannedRegistries.Count; i++)
        {
            var (registryName, model) = _scannedRegistries[i];
            if (model.Sequences is { Count: > 0 })
            {
                foreach (var seq in model.Sequences)
                {
                    var key = $"{seq.Schema ?? string.Empty}.{seq.Name}";
                    if (seenSequences.Add(key))
                    {
                        sequences.Add(new UiSequenceDto(
                            seq.Name,
                            seq.Schema,
                            seq.ClrTypeName,
                            seq.StartValue,
                            seq.IncrementBy,
                            seq.MinValue,
                            seq.MaxValue,
                            seq.IsCyclic));
                    }
                }
            }

            var readOnlyCount = model.Tables.Count(static t => t.ExcludeFromMigrations);
            var regularCount = model.Tables.Count - readOnlyCount;
            var includeTables = !lazyRegistries || i == 0;
            IReadOnlyList<UiTableSummaryDto> tableSummaries = includeTables
                ? MapTableSummaries(registryName, model.Tables)
                : [];

            registrySummaries.Add(new UiRegistrySummaryDto(
                Name: registryName,
                Tables: tableSummaries,
                TotalTableCount: model.Tables.Count,
                RegularTableCount: regularCount,
                ReadOnlyTableCount: readOnlyCount,
                TablesLoaded: includeTables));
        }

        var enums = options.PostgreSql.Enums
            .OrderBy(static e => e.Name, StringComparer.Ordinal)
            .Select(static e => new UiPostgresEnumDto(e.Name, e.Schema, [.. e.Labels]))
            .ToList();

        return new UiOverviewDto(
            ProjectName: _loaded.HostName,
            StartupProjectPath: _loaded.StartupProjectDisplayPath,
            Dialect: options.Dialect.ToString(),
            TotalEntities: totalEntities,
            RunlistScriptCount: 0,
            RunlistError: null,
            Registries: registrySummaries,
            PostgresEnums: enums,
            Sequences: sequences.OrderBy(static s => s.Name, StringComparer.Ordinal).ToList(),
            ScanError: _scanError);
    }

    public IReadOnlyList<UiTableSummaryDto>? GetRegistryTables(string registryName)
    {
        var match = _scannedRegistries.FirstOrDefault(r =>
            string.Equals(r.RegistryName, registryName, StringComparison.OrdinalIgnoreCase));
        return match.Model is null
            ? null
            : MapTableSummaries(match.RegistryName, match.Model.Tables);
    }

    private static List<UiTableSummaryDto> MapTableSummaries(string registryName, IReadOnlyList<TableSchema> tables) =>
        tables
            .OrderBy(static t => GetShortName(t.EntityName), StringComparer.Ordinal)
            .Select(t => new UiTableSummaryDto(
                RegistryName: registryName,
                EntityName: t.EntityName,
                ShortEntityName: GetShortName(t.EntityName),
                TableName: t.TableName,
                Schema: t.Schema,
                QualifiedName: t.QualifiedName,
                ExcludeFromMigrations: t.ExcludeFromMigrations,
                ColumnCount: t.Columns.Count,
                ForeignKeyCount: t.ForeignKeys.Count,
                IndexCount: t.Indexes.Count))
            .ToList();

    public UiTableDetailDto? GetTableDetail(string registryName, string entityName)
    {
        if (!_tableLookup.TryGetValue((registryName, entityName), out var table))
        {
            return null;
        }

        return _detailCache.GetOrAdd(
            (registryName, entityName),
            _ => MapTableDetail(registryName, table));
    }

    public EntityProvenanceReport? GetEntityProvenance(string registryName, string entityName)
    {
        var key = (registryName, entityName);
        if (_provenanceCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var report = ComputeEntityProvenance(registryName, entityName);
        if (report is not null)
        {
            _provenanceCache.TryAdd(key, report);
        }

        return report;
    }

    private EntityProvenanceReport? ComputeEntityProvenance(string registryName, string entityName)
    {
        var options = _loaded.Manager.Options;
        var registry = options.Registries.FirstOrDefault(r =>
            string.Equals(r.GetType().Name, registryName, StringComparison.OrdinalIgnoreCase));
        if (registry is null)
        {
            return null;
        }

        var mappings = _registryMappingsCache.GetOrAdd(registryName, _ =>
        {
            var evaluated = EntityRegistryBuilder.Evaluate(registry);
            var map = new Dictionary<string, (Type EntityType, Type? ConfigType)>(StringComparer.OrdinalIgnoreCase);
            foreach (var (entityType, configType) in evaluated.Mappings)
            {
                var fullName = entityType.FullName ?? entityType.Name;
                map.TryAdd(fullName, (entityType, configType));
                map.TryAdd(entityType.Name, (entityType, configType));
            }
            return map;
        });

        if (!mappings.TryGetValue(entityName, out var match))
        {
            return null;
        }

        var matchedFullName = match.EntityType.FullName ?? match.EntityType.Name;
        _tableLookup.TryGetValue((registryName, matchedFullName), out var finalizedTable);
        finalizedTable ??= _tableLookup.GetValueOrDefault((registryName, entityName));
        return EntityProvenanceAnalyzer.Analyze(registry, match.EntityType, match.ConfigType, options, finalizedTable);
    }

    internal const int MaxErdNodes = 300;

    public UiErdDto BuildErd(string? registryFilter, string? search = null)
    {
        if (_scannedRegistries.Count == 0)
        {
            return new UiErdDto(null, [], []);
        }

        var selectedRegistry = string.IsNullOrWhiteSpace(registryFilter) ||
                               string.Equals(registryFilter, "ALL", StringComparison.OrdinalIgnoreCase)
            ? _scannedRegistries[0]
            : _scannedRegistries.FirstOrDefault(r =>
                string.Equals(r.RegistryName, registryFilter, StringComparison.OrdinalIgnoreCase));

        if (selectedRegistry.Model is null)
        {
            return new UiErdDto(registryFilter, [], []);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            return ComputeErd(selectedRegistry, search.Trim());
        }

        return _erdCache.GetOrAdd(selectedRegistry.RegistryName, _ => ComputeErd(selectedRegistry, null));
    }

    private static UiErdDto ComputeErd((string RegistryName, DbMigratorModel Model) selectedRegistry, string? search)
    {
        var registryName = selectedRegistry.RegistryName;
        var model = selectedRegistry.Model;

        IEnumerable<TableSchema> candidateTables = model.Tables;
        if (!string.IsNullOrWhiteSpace(search))
        {
            candidateTables = candidateTables.Where(t =>
                t.EntityName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                t.QualifiedName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                GetShortName(t.EntityName).Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        var selectedTables = candidateTables
            .OrderBy(static x => GetShortName(x.EntityName), StringComparer.Ordinal)
            .Take(MaxErdNodes)
            .ToList();

        var nodes = new List<UiErdNodeDto>(selectedTables.Count);
        var nodeKeyByTable = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var nodeKeyByEntity = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var t in selectedTables)
        {
            var key = $"{registryName}::{t.EntityName}";
            var pkCols = new HashSet<string>(t.PrimaryKey?.ColumnNames ?? [], StringComparer.OrdinalIgnoreCase);
            var fkCols = new HashSet<string>(t.ForeignKeys.SelectMany(static fk => fk.DependentColumns), StringComparer.OrdinalIgnoreCase);

            var cols = t.Columns
                .OrderByDescending(c => pkCols.Contains(c.ColumnName))
                .ThenBy(c => c.ColumnName, StringComparer.OrdinalIgnoreCase)
                .Select(c => new UiErdColumnDto(
                    c.ColumnName,
                    c.PropertyName,
                    c.SqlType,
                    pkCols.Contains(c.ColumnName),
                    fkCols.Contains(c.ColumnName),
                    c.IsNullable))
                .ToList();

            nodes.Add(new UiErdNodeDto(
                Key: key,
                RegistryName: registryName,
                EntityName: t.EntityName,
                ShortEntityName: GetShortName(t.EntityName),
                QualifiedName: t.QualifiedName,
                ExcludeFromMigrations: t.ExcludeFromMigrations,
                TotalColumns: t.Columns.Count,
                Columns: cols));

            if (!t.ExcludeFromMigrations || !nodeKeyByTable.ContainsKey(t.QualifiedName))
            {
                nodeKeyByTable[t.QualifiedName] = key;
            }

            if (!t.ExcludeFromMigrations || !nodeKeyByEntity.ContainsKey(t.EntityName))
            {
                nodeKeyByEntity[t.EntityName] = key;
            }
        }

        var edges = new List<UiErdEdgeDto>();
        foreach (var t in selectedTables)
        {
            var fromKey = $"{registryName}::{t.EntityName}";
            foreach (var fk in t.ForeignKeys)
            {
                var principalQualified = string.IsNullOrWhiteSpace(fk.PrincipalSchema)
                    ? fk.PrincipalTable
                    : $"{fk.PrincipalSchema}.{fk.PrincipalTable}";

                if (!nodeKeyByTable.TryGetValue(principalQualified, out var toKey) &&
                    !nodeKeyByEntity.TryGetValue(fk.PrincipalEntityName, out toKey))
                {
                    continue;
                }

                if (string.Equals(fromKey, toKey, StringComparison.Ordinal))
                {
                    continue;
                }

                edges.Add(new UiErdEdgeDto(
                    Id: $"{fromKey}->{toKey}::{fk.Name}",
                    FromKey: fromKey,
                    ToKey: toKey,
                    Name: fk.Name,
                    OnDelete: FormatReferentialAction(fk.OnDelete)));
            }
        }

        return new UiErdDto(registryName, nodes, edges);
    }

    public UiRunlistDto BuildRunlist()
    {
        try
        {
            var entries = _loaded.Manager.CreateRunlistManager().ResolveEffectiveOrder();
            var scripts = new List<UiRunlistScriptDto>(entries.Count);

            for (var i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                var undoPath = ResolveUndoSqlPath(e.FullPath);
                scripts.Add(new UiRunlistScriptDto(
                    Order: i + 1,
                    Id: e.Id.ToString("N"),
                    RegistryName: e.RegistryName,
                    ScriptName: e.ScriptName,
                    IsOverridden: e.IsOverridden,
                    HasUndoSql: undoPath is not null && File.Exists(undoPath)));
            }

            return new UiRunlistDto(Error: null, scripts);
        }
        catch (Exception ex)
        {
            return new UiRunlistDto(Error: ex.Message, []);
        }
    }

    public string? ReadRunlistScriptSql(string scriptId, bool undo = false)
    {
        if (!Guid.TryParse(scriptId, out var targetId))
        {
            return null;
        }

        var entries = _loaded.Manager.CreateRunlistManager().ResolveEffectiveOrder();
        var match = entries.FirstOrDefault(e => e.Id == targetId);
        if (match is null)
        {
            return null;
        }

        var path = undo ? ResolveUndoSqlPath(match.FullPath) : match.FullPath;
        return path is not null && File.Exists(path)
            ? File.ReadAllText(path)
            : null;
    }

    private static string? ResolveUndoSqlPath(string fullPath)
    {
        if (!fullPath.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) ||
            fullPath.EndsWith(DbMigratorConsts.UndoScriptSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return MigrationScriptGenerator.GetUndoSqlPath(fullPath);
    }

    private UiDoctorDto? _cachedDoctorDto;

    public async Task<UiDoctorDto> BuildDoctorAsync(bool checkDatabase, CancellationToken ct)
    {
        var report = await _loaded.Manager.DiagnoseAsync(
            registryFilter: null,
            checkDatabase: checkDatabase,
            ct: ct,
            includeInvalidRoutineDetails: false);

        var mappedDbChecks = MapDoctorItems(report.DatabaseChecks);
        var fullRegistries = report.RegistryReports
            .Select(r => new UiDoctorRegistryDto(
                r.RegistryName,
                r.EntityCount,
                r.ExcludedEntityCount,
                r.ColumnCount,
                r.ForeignKeyCount,
                r.ConstraintCount,
                MapDoctorItems(r.Items, r.RegistryName)))
            .ToList();

        var invalidRoutines = report.InvalidRoutines is null
            ? null
            : new UiInvalidRoutineSummaryDto(
                report.InvalidRoutines.TotalCount,
                report.InvalidRoutines.CountsByType,
                report.InvalidRoutines.ScannedSchemas);

        var fullDto = new UiDoctorDto(
            CheckedDatabase: report.CheckedDatabase,
            PassedCount: report.PassedCount,
            InfoCount: report.InfoCount,
            WarningCount: report.WarningCount,
            ErrorCount: report.ErrorCount,
            WiringChecks: MapDoctorItems(report.WiringChecks),
            RegistryReports: fullRegistries,
            CrossRegistryChecks: MapDoctorItems(report.CrossRegistryChecks),
            MigrationCoverageChecks: MapDoctorItems(report.MigrationCoverageChecks),
            DatabaseChecks: mappedDbChecks,
            InvalidRoutines: invalidRoutines);

        Volatile.Write(ref _cachedDoctorDto, fullDto);

        var dbByReg = mappedDbChecks
            .Where(static i => !string.IsNullOrWhiteSpace(i.RegistryName) && i.Severity != "Pass")
            .GroupBy(static i => i.RegistryName!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var seenRegs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var slimRegistries = new List<UiDoctorRegistryDto>(fullRegistries.Count + dbByReg.Count);
        foreach (var reg in fullRegistries)
        {
            seenRegs.Add(reg.RegistryName);
            var combined = reg.Items.Where(static i => i.Severity != "Pass")
                .Concat(dbByReg.TryGetValue(reg.RegistryName, out var extra) ? extra : [])
                .ToList();
            slimRegistries.Add(reg with
            {
                Items = [],
                ErrorCount = combined.Count(static i => i.Severity == "Error"),
                WarningCount = combined.Count(static i => i.Severity == "Warning"),
                InfoCount = combined.Count(static i => i.Severity == "Info"),
                TotalIssueCount = combined.Count
            });
        }

        foreach (var (regName, extra) in dbByReg)
        {
            if (seenRegs.Add(regName))
            {
                slimRegistries.Add(new UiDoctorRegistryDto(
                    regName, 0, 0, 0, 0, 0, [],
                    ErrorCount: extra.Count(static i => i.Severity == "Error"),
                    WarningCount: extra.Count(static i => i.Severity == "Warning"),
                    InfoCount: extra.Count(static i => i.Severity == "Info"),
                    TotalIssueCount: extra.Count));
            }
        }

        var generalDbChecks = mappedDbChecks
            .Where(static i => string.IsNullOrWhiteSpace(i.RegistryName))
            .ToList();

        return fullDto with
        {
            RegistryReports = slimRegistries,
            DatabaseChecks = generalDbChecks
        };
    }

    public UiDoctorIssuesPageDto GetDoctorIssuesPage(
        string? registry,
        string? severity,
        string? issueType,
        string? location,
        string? search,
        int offset,
        int limit)
    {
        var doctor = Volatile.Read(ref _cachedDoctorDto);
        if (doctor is null || string.IsNullOrWhiteSpace(registry))
        {
            return new UiDoctorIssuesPageDto(
                registry ?? string.Empty, Math.Max(0, offset), Math.Clamp(limit <= 0 ? 50 : limit, 1, 200),
                0, 0, 0,
                new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
                new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
                new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
                [], []);
        }

        var regItems = new List<UiDoctorItemDto>();
        var regReport = doctor.RegistryReports.FirstOrDefault(
            r => string.Equals(r.RegistryName, registry, StringComparison.OrdinalIgnoreCase));
        if (regReport is not null)
        {
            regItems.AddRange(regReport.Items.Where(static i => i.Severity != "Pass"));
        }

        regItems.AddRange(doctor.DatabaseChecks.Where(
            i => i.Severity != "Pass" && string.Equals(i.RegistryName, registry, StringComparison.OrdinalIgnoreCase)));

        return UiDoctorIssuesHelper.BuildPage(
            registry, regItems, severity, issueType, location, search, offset, limit);
    }

    public async Task<UiInvalidRoutinePageDto> GetInvalidRoutinesPageAsync(
        int offset,
        int limit,
        string? objectType,
        string? search,
        string? schema,
        string? registry,
        CancellationToken ct)
    {
        try
        {
            var page = await _loaded.Manager
                .ReadInvalidRoutinesPageAsync(
                    registryFilter: registry,
                    query: new InvalidRoutineQuery(offset, limit, objectType, search, schema),
                    ct: ct)
                .ConfigureAwait(false);

            return new UiInvalidRoutinePageDto(
                page.TotalCount,
                page.FilteredCount,
                page.Offset,
                page.Limit,
                page.CountsByType,
                page.ScannedSchemas,
                page.Items.Select(static item => new UiInvalidRoutineItemDto(
                    item.Owner,
                    item.ObjectType,
                    item.ObjectName,
                    item.IsUnqualifiedOwner,
                    item.HasCompileErrors,
                    item.Errors.Select(static e => new UiInvalidRoutineErrorDto(e.Sequence, e.Line, e.Position, e.Text)).ToList(),
                    item.HasMoreErrors,
                    item.CompileHint)).ToList());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var root = MigrationDoctor.UnwrapException(ex);
            return new UiInvalidRoutinePageDto(
                0,
                0,
                Math.Max(0, offset),
                Math.Clamp(limit <= 0 ? 50 : limit, 1, 200),
                new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
                [],
                [],
                Error: root.Message);
        }
    }

    public async Task<UiMigrationStatusDto> BuildMigrationStatusAsync(CancellationToken ct)
    {
        var statuses = await _loaded.Manager.GetStatusAsync(ct).ConfigureAwait(false);
        var scripts = statuses
            .Select(static s => new UiMigrationScriptStatusDto(
                Id: s.ScriptId.ToString("N"),
                RegistryName: s.RegistryName,
                ScriptName: s.ScriptName,
                IsApplied: s.IsApplied,
                HasChecksumMismatch: s.HasChecksumMismatch,
                AppliedAt: s.AppliedAt))
            .ToList();

        return new UiMigrationStatusDto(
            AppliedCount: scripts.Count(static s => s.IsApplied && !s.HasChecksumMismatch),
            PendingCount: scripts.Count(static s => !s.IsApplied),
            ChecksumMismatchCount: scripts.Count(static s => s.HasChecksumMismatch),
            Scripts: scripts);
    }

    public UiDependenciesDto BuildDependencies() => _dependenciesCache.Value;

    public UiDryRunDto BuildDryRun() =>
        UiDryRunBuilder.Build(_scannedRegistries, _loaded.Manager.Options);

    public UiSearchResponseDto SearchSchema(string? query, int limit = 40) =>
        UiSchemaSearcher.Search(_scannedRegistries, query, limit);

    private static UiTableDetailDto MapTableDetail(string registryName, TableSchema table)
    {
        var pkCols = new HashSet<string>(table.PrimaryKey?.ColumnNames ?? [], StringComparer.OrdinalIgnoreCase);
        var fkCols = new HashSet<string>(table.ForeignKeys.SelectMany(static fk => fk.DependentColumns), StringComparer.OrdinalIgnoreCase);

        var columns = table.Columns
            .Select(c => new UiColumnDto(
                ColumnName: c.ColumnName,
                PropertyName: c.PropertyName,
                ClrTypeName: c.ClrTypeName,
                SqlType: c.SqlType,
                IsNullable: c.IsNullable,
                IsPrimaryKey: pkCols.Contains(c.ColumnName),
                IsForeignKey: fkCols.Contains(c.ColumnName),
                IsIdentity: c.IsIdentity,
                IsOwnedColumn: c.IsOwnedColumn,
                IsConcurrencyToken: c.IsConcurrencyToken,
                IsRowVersion: c.IsRowVersion,
                IsSystemColumn: c.IsSystemColumn,
                MaxLength: c.MaxLength,
                Precision: c.Precision,
                Scale: c.Scale,
                DefaultValueSql: c.DefaultValueSql,
                ComputedColumnSql: c.ComputedColumnSql,
                IsComputedStored: c.IsComputedStored,
                Comment: c.Comment))
            .ToList();

        var fks = table.ForeignKeys
            .Select(static fk => new UiForeignKeyDto(
                Name: fk.Name,
                DependentColumns: [.. fk.DependentColumns],
                DependentProperties: [.. fk.DependentProperties],
                PrincipalEntityName: fk.PrincipalEntityName,
                PrincipalSchema: fk.PrincipalSchema,
                PrincipalTable: fk.PrincipalTable,
                PrincipalQualifiedName: string.IsNullOrWhiteSpace(fk.PrincipalSchema)
                    ? fk.PrincipalTable
                    : $"{fk.PrincipalSchema}.{fk.PrincipalTable}",
                PrincipalColumns: [.. fk.PrincipalColumns],
                PrincipalProperties: [.. fk.PrincipalProperties],
                OnDelete: FormatReferentialAction(fk.OnDelete),
                IsCircular: fk.IsCircular))
            .ToList();

        var colToProp = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in table.Columns)
        {
            colToProp.TryAdd(c.ColumnName, c.PropertyName);
        }

        var indexes = table.Indexes
            .Select(ix =>
            {
                var operatorsByKey = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var k in ix.Keys)
                {
                    if (!string.IsNullOrWhiteSpace(k.OperatorClass))
                    {
                        operatorsByKey.TryAdd(k.DisplayText, k.OperatorClass);
                    }
                }

                return new UiIndexDto(
                    Name: ix.Name,
                    Columns: ix.Keys.Select(static k => k.DisplayText).ToList(),
                    Properties: ix.Keys.Select(k => k.IsExpression ? string.Empty : colToProp.GetValueOrDefault(k.ColumnName ?? string.Empty, string.Empty)).ToList(),
                    IsDescending: ix.Keys.Any(static k => k.IsDescending) ? ix.Keys.Select(static k => k.IsDescending).ToList() : null,
                    IsUnique: ix.IsUnique,
                    FilterSql: ix.FilterSql,
                    IncludedColumns: ix.IncludedColumnNames is null ? null : [.. ix.IncludedColumnNames],
                    IncludedProperties: ix.IncludedPropertyNames is null ? null : [.. ix.IncludedPropertyNames],
                    OperatorsByColumn: operatorsByKey.Count > 0 ? operatorsByKey : null,
                    Method: ix.Method,
                    Tablespace: ix.Tablespace,
                    StorageParameters: ix.StorageParameters);
            })
            .ToList();

        var checks = table.CheckConstraints
            .Select(static ck => new UiCheckConstraintDto(ck.Name, ck.Sql))
            .ToList();

        var exclusions = (table.ExclusionConstraints ?? [])
            .Select(static ex => new UiExclusionConstraintDto(
                ex.Name,
                ex.Method,
                ex.Elements.Select(static el =>
                {
                    var expr = !string.IsNullOrWhiteSpace(el.ExpressionSql) ? el.ExpressionSql : el.ColumnName ?? el.PropertyName ?? "?";
                    var opClass = string.IsNullOrWhiteSpace(el.OperatorClass) ? string.Empty : $" {el.OperatorClass}";
                    return $"{expr}{opClass} WITH {el.Operator}";
                }).ToList(),
                ex.FilterSql))
            .ToList();

        return new UiTableDetailDto(
            RegistryName: registryName,
            EntityName: table.EntityName,
            ShortEntityName: GetShortName(table.EntityName),
            TableName: table.TableName,
            Schema: table.Schema,
            QualifiedName: table.QualifiedName,
            Comment: table.Comment,
            ExcludeFromMigrations: table.ExcludeFromMigrations,
            IsUnlogged: table.IsUnlogged,
            Tablespace: table.Tablespace,
            StorageParameters: table.StorageParameters,
            PrimaryKey: table.PrimaryKey is null
                ? null
                : new UiPrimaryKeyDto(table.PrimaryKey.Name, [.. table.PrimaryKey.ColumnNames]),
            Columns: columns,
            ForeignKeys: fks,
            Indexes: indexes,
            CheckConstraints: checks,
            ExclusionConstraints: exclusions);
    }

    internal static string GetShortName(string fullEntityName) =>
        SchemaDriftVerifier.GetShortEntityName(fullEntityName);

    private sealed record TableColumnLookup(
        Dictionary<string, string> PropertyByColumn,
        Dictionary<string, string> ColumnByProperty);

    private sealed record DoctorNamingLookup(
        Dictionary<string, TableSchema> TableByQualified,
        Dictionary<string, TableSchema> TableByName,
        Dictionary<(string Registry, string Entity), TableSchema> TableByRegEntity,
        Dictionary<string, TableSchema> TableByEntity,
        Dictionary<TableSchema, TableColumnLookup> ColumnsByTable);

    private DoctorNamingLookup BuildDoctorNamingLookup()
    {
        var tableByQualified = new Dictionary<string, TableSchema>(StringComparer.OrdinalIgnoreCase);
        var tableByName = new Dictionary<string, TableSchema>(StringComparer.OrdinalIgnoreCase);
        var tableByRegEntity = new Dictionary<(string Registry, string Entity), TableSchema>(TupleKeyComparer.Instance);
        var tableByEntity = new Dictionary<string, TableSchema>(StringComparer.OrdinalIgnoreCase);
        var columnsByTable = new Dictionary<TableSchema, TableColumnLookup>(ReferenceEqualityComparer.Instance);

        foreach (var (regName, model) in _scannedRegistries)
        {
            foreach (var t in model.Tables)
            {
                var shortName = GetShortName(t.EntityName);
                tableByQualified.TryAdd(t.QualifiedName, t);
                tableByName.TryAdd(t.TableName, t);
                tableByRegEntity.TryAdd((regName, shortName), t);
                tableByRegEntity.TryAdd((regName, t.EntityName), t);
                tableByEntity.TryAdd(shortName, t);
                tableByEntity.TryAdd(t.EntityName, t);

                if (!columnsByTable.ContainsKey(t))
                {
                    var propByCol = new Dictionary<string, string>(t.Columns.Count, StringComparer.OrdinalIgnoreCase);
                    var colByProp = new Dictionary<string, string>(t.Columns.Count, StringComparer.OrdinalIgnoreCase);
                    foreach (var col in t.Columns)
                    {
                        if (!string.IsNullOrWhiteSpace(col.ColumnName) && !string.IsNullOrWhiteSpace(col.PropertyName))
                        {
                            propByCol.TryAdd(col.ColumnName, col.PropertyName);
                            colByProp.TryAdd(col.PropertyName, col.ColumnName);
                        }
                    }

                    columnsByTable[t] = new TableColumnLookup(propByCol, colByProp);
                }
            }
        }

        return new DoctorNamingLookup(tableByQualified, tableByName, tableByRegEntity, tableByEntity, columnsByTable);
    }

    private List<UiDoctorItemDto> MapDoctorItems(IReadOnlyList<DoctorCheckItem> items, string? defaultRegistryName = null)
    {
        if (items.Count == 0)
        {
            return [];
        }

        var lookup = _doctorLookupCache.Value;
        var result = new List<UiDoctorItemDto>(items.Count);
        foreach (var i in items)
        {
            var regName = i.RegistryName ?? defaultRegistryName;
            TableSchema? matchedTable = null;

            if (!string.IsNullOrWhiteSpace(i.TableName))
            {
                lookup.TableByQualified.TryGetValue(i.TableName, out matchedTable);
                matchedTable ??= lookup.TableByName.GetValueOrDefault(i.TableName);
            }

            if (matchedTable is null && !string.IsNullOrWhiteSpace(i.EntityName))
            {
                var shortEntity = GetShortName(i.EntityName);
                if (!string.IsNullOrWhiteSpace(regName))
                {
                    lookup.TableByRegEntity.TryGetValue((regName, shortEntity), out matchedTable);
                    matchedTable ??= lookup.TableByRegEntity.GetValueOrDefault((regName, i.EntityName));
                }

                matchedTable ??= lookup.TableByEntity.GetValueOrDefault(shortEntity);
                matchedTable ??= lookup.TableByEntity.GetValueOrDefault(i.EntityName);
            }

            var entityName = !string.IsNullOrWhiteSpace(i.EntityName)
                ? i.EntityName
                : matchedTable is not null
                    ? GetShortName(matchedTable.EntityName)
                    : null;

            var tableName = !string.IsNullOrWhiteSpace(i.TableName)
                ? i.TableName
                : matchedTable?.QualifiedName;

            var columnName = i.ColumnName;
            var propertyName = i.PropertyName;

            if (matchedTable is not null && lookup.ColumnsByTable.TryGetValue(matchedTable, out var colLookup))
            {
                if (string.IsNullOrWhiteSpace(propertyName) && !string.IsNullOrWhiteSpace(columnName))
                {
                    if (colLookup.PropertyByColumn.TryGetValue(columnName, out var foundProp))
                    {
                        propertyName = foundProp;
                    }
                }
                else if (string.IsNullOrWhiteSpace(columnName) && !string.IsNullOrWhiteSpace(propertyName))
                {
                    if (colLookup.ColumnByProperty.TryGetValue(propertyName, out var foundCol))
                    {
                        columnName = foundCol;
                    }
                }
            }

            result.Add(new UiDoctorItemDto(
                Severity: i.Severity.ToString(),
                Message: i.Message,
                Hint: i.Hint,
                EntityName: entityName,
                RegistryName: regName,
                TableName: tableName,
                ColumnName: columnName,
                Expected: i.Expected,
                Actual: i.Actual,
                PropertyName: propertyName,
                ScriptName: i.ScriptName,
                ScriptId: i.ScriptId));
        }

        return result;
    }

    internal sealed class TupleKeyComparer : IEqualityComparer<(string Registry, string Entity)>
    {
        public static readonly TupleKeyComparer Instance = new();

        public bool Equals((string Registry, string Entity) x, (string Registry, string Entity) y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.Registry, y.Registry) &&
            StringComparer.OrdinalIgnoreCase.Equals(x.Entity, y.Entity);

        public int GetHashCode((string Registry, string Entity) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Registry),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Entity));
    }
    internal static string FormatReferentialAction(DbReferentialAction action) => action switch
    {
        DbReferentialAction.Cascade => "CASCADE",
        DbReferentialAction.SetNull => "SET NULL",
        DbReferentialAction.SetDefault => "SET DEFAULT",
        DbReferentialAction.Restrict => "RESTRICT",
        _ => "NO ACTION"
    };

    public UiRepairFilesDto ListRepairFiles()
    {
        var repairsDir = ScriptRepairService.ResolveRepairsDirectory(_loaded.Manager);
        if (!Directory.Exists(repairsDir))
        {
            return new UiRepairFilesDto([]);
        }

        var files = new DirectoryInfo(repairsDir)
            .GetFiles("*.sql", SearchOption.TopDirectoryOnly)
            .OrderByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .Select(f => new UiRepairFileItemDto(
                f.Name,
                f.Length,
                f.LastWriteTimeUtc.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", System.Globalization.CultureInfo.InvariantCulture)))
            .ToList();

        return new UiRepairFilesDto(files);
    }

    public string? ReadRepairFileSql(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) ||
            !fileName.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) ||
            fileName.Contains('/') ||
            fileName.Contains('\\') ||
            fileName.Contains("..", StringComparison.Ordinal))
        {
            return null;
        }

        var repairsDir = Path.GetFullPath(ScriptRepairService.ResolveRepairsDirectory(_loaded.Manager));
        if (!Directory.Exists(repairsDir))
        {
            return null;
        }

        var fullPath = Path.GetFullPath(Path.Combine(repairsDir, fileName));
        var normalizedRoot = repairsDir.EndsWith(Path.DirectorySeparatorChar)
            ? repairsDir
            : repairsDir + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase) || !File.Exists(fullPath))
        {
            return null;
        }

        return File.ReadAllText(fullPath);
    }

    public Task<UiRepairScanDto> ScanRepairAsync(
        string? registryFilter,
        CancellationToken ct,
        string? search = null,
        int? limit = null,
        int offset = 0,
        bool refresh = false) =>
        _liveDb.ScanRepairAsync(registryFilter, ct, search, limit, offset, refresh);

    public async Task<UiTableLiveDiffDto?> CheckTableLiveDiffAsync(string registryName, string entityName, CancellationToken ct) =>
        _tableLookup.TryGetValue((registryName, entityName), out var table)
            ? await _liveDb.CheckTableLiveDiffAsync(registryName, table, ct).ConfigureAwait(false)
            : null;

    public Task<UiAdaptReportDto> GetAdaptReportAsync(
        string? registryFilter,
        CancellationToken ct,
        int? limit = null,
        int offset = 0,
        string? mode = null,
        string? issueType = null,
        string? search = null,
        bool refresh = false) =>
        _liveDb.GetAdaptReportAsync(registryFilter, ct, limit, offset, mode, issueType, search, refresh);

    public Task<UiAdaptOtherTableInspectionDto> InspectOtherTableAsync(string schema, string tableName, CancellationToken ct) =>
        _liveDb.InspectOtherTableAsync(schema, tableName, ct);
}
