using System.Text.RegularExpressions;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Cli.Ui;

internal sealed partial class UiDataService
{
    private sealed class InFlightDoctorRun(Task<UiDoctorDto> task, CancellationTokenSource cts)
    {
        public Task<UiDoctorDto> Task { get; } = task;
        public CancellationTokenSource Cts { get; } = cts;
        public int ActiveWaiters;
    }

    private readonly Lock _doctorCacheLock = new();
    private long _offlineDoctorGeneration;
    private long _completedOfflineDoctorGeneration;
    private UiDoctorDto? _cachedOfflineDoctorDto;
    private InFlightDoctorRun? _inFlightOfflineDoctorRun;
    private long _liveDoctorGeneration;
    private long _completedLiveDoctorGeneration;
    private UiDoctorDto? _cachedLiveDoctorDto;
    private InFlightDoctorRun? _inFlightLiveDoctorRun;
    private bool _lastDoctorCheckedDatabase;

    public async Task<UiDoctorDto> BuildDoctorAsync(bool checkDatabase, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        InFlightDoctorRun run;
        lock (_doctorCacheLock)
        {
            var existing = checkDatabase ? _inFlightLiveDoctorRun : _inFlightOfflineDoctorRun;
            if (existing is not null && !existing.Task.IsCompleted && !existing.Cts.IsCancellationRequested)
            {
                run = existing;
            }
            else
            {
                var cts = new CancellationTokenSource();
                var task = Task.Run(() => ExecuteBuildDoctorCoreAsync(checkDatabase, cts), CancellationToken.None);
                run = new InFlightDoctorRun(task, cts);
                if (!task.IsCompleted)
                {
                    if (checkDatabase)
                    {
                        _inFlightLiveDoctorRun = run;
                    }
                    else
                    {
                        _inFlightOfflineDoctorRun = run;
                    }
                }
            }

            run.ActiveWaiters++;
        }

        try
        {
            return await run.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            var shouldCancel = false;
            lock (_doctorCacheLock)
            {
                run.ActiveWaiters--;
                if (run.ActiveWaiters <= 0 && !run.Task.IsCompleted)
                {
                    shouldCancel = true;
                }
            }

            if (shouldCancel)
            {
                try { run.Cts.Cancel(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task<UiDoctorDto> ExecuteBuildDoctorCoreAsync(bool checkDatabase, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        try
        {
            var requestGeneration = checkDatabase
                ? Interlocked.Increment(ref _liveDoctorGeneration)
                : Interlocked.Increment(ref _offlineDoctorGeneration);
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

        lock (_doctorCacheLock)
        {
            if (checkDatabase)
            {
                if (_cachedLiveDoctorDto is null || requestGeneration >= _completedLiveDoctorGeneration)
                {
                    _cachedLiveDoctorDto = fullDto;
                    _completedLiveDoctorGeneration = requestGeneration;
                    _lastDoctorCheckedDatabase = true;
                }
            }
            else
            {
                if (_cachedOfflineDoctorDto is null || requestGeneration >= _completedOfflineDoctorGeneration)
                {
                    _cachedOfflineDoctorDto = fullDto;
                    _completedOfflineDoctorGeneration = requestGeneration;
                    _lastDoctorCheckedDatabase = false;
                }
            }
        }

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
            var breakdown = ComputeDoctorErrorBreakdown(combined);
            slimRegistries.Add(reg with
            {
                Items = [],
                ErrorCount = combined.Count(static i => i.Severity == "Error"),
                WarningCount = combined.Count(static i => i.Severity == "Warning"),
                InfoCount = combined.Count(static i => i.Severity == "Info"),
                TotalIssueCount = combined.Count,
                InvalidEntityCount = breakdown.InvalidEntities,
                InvalidColumnCount = breakdown.InvalidColumns,
                InvalidFkCount = breakdown.InvalidFks,
                InvalidConstraintCount = breakdown.InvalidConstraints
            });
        }

        foreach (var (regName, extra) in dbByReg)
        {
            if (seenRegs.Add(regName))
            {
                var breakdown = ComputeDoctorErrorBreakdown(extra);
                slimRegistries.Add(new UiDoctorRegistryDto(
                    regName, 0, 0, 0, 0, 0, [],
                    ErrorCount: extra.Count(static i => i.Severity == "Error"),
                    WarningCount: extra.Count(static i => i.Severity == "Warning"),
                    InfoCount: extra.Count(static i => i.Severity == "Info"),
                    TotalIssueCount: extra.Count,
                    InvalidEntityCount: breakdown.InvalidEntities,
                    InvalidColumnCount: breakdown.InvalidColumns,
                    InvalidFkCount: breakdown.InvalidFks,
                    InvalidConstraintCount: breakdown.InvalidConstraints));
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
        finally
        {
            lock (_doctorCacheLock)
            {
                if (checkDatabase)
                {
                    if (ReferenceEquals(_inFlightLiveDoctorRun?.Cts, cts))
                    {
                        _inFlightLiveDoctorRun = null;
                    }
                }
                else
                {
                    if (ReferenceEquals(_inFlightOfflineDoctorRun?.Cts, cts))
                    {
                        _inFlightOfflineDoctorRun = null;
                    }
                }
            }

            cts.Dispose();
        }
    }

    public UiDoctorIssuesPageDto GetDoctorIssuesPage(
        string? registry,
        string? severity,
        string? issueType,
        string? location,
        string? search,
        int offset,
        int limit,
        bool? checkDatabase = null)
    {
        UiDoctorDto? doctor;
        lock (_doctorCacheLock)
        {
            if (checkDatabase.HasValue)
            {
                doctor = checkDatabase.Value
                    ? _cachedLiveDoctorDto
                    : _cachedOfflineDoctorDto;
            }
            else
            {
                doctor = _lastDoctorCheckedDatabase
                    ? (_cachedLiveDoctorDto ?? _cachedOfflineDoctorDto)
                    : (_cachedOfflineDoctorDto ?? _cachedLiveDoctorDto);
            }
        }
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

    private static (int InvalidEntities, int InvalidColumns, int InvalidFks, int InvalidConstraints) ComputeDoctorErrorBreakdown(
        IReadOnlyList<UiDoctorItemDto> items)
    {
        var invalidEntities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var invalidColKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var invalidFks = 0;
        var invalidConstraints = 0;
        var unstructuredColErrors = 0;

        foreach (var item in items)
        {
            if (!string.Equals(item.Severity, "Error", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var entityKey = item.EntityName ?? item.TableName;
            if (!string.IsNullOrWhiteSpace(entityKey))
            {
                invalidEntities.Add(entityKey);
            }

            var msg = item.Message ?? string.Empty;
            var isFk = FkMessageRegex().IsMatch(msg);
            var isConstraint = ConstraintMessageRegex().IsMatch(msg);
            if (isFk) invalidFks++;
            if (isConstraint) invalidConstraints++;

            if (!string.IsNullOrWhiteSpace(item.ColumnName))
            {
                invalidColKeys.Add($"{entityKey ?? string.Empty}::{item.ColumnName}");
            }
            else if (!isFk && !isConstraint && ColumnMessageRegex().IsMatch(msg))
            {
                unstructuredColErrors++;
            }
        }

        return (invalidEntities.Count, invalidColKeys.Count + unstructuredColErrors, invalidFks, invalidConstraints);
    }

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

    [GeneratedRegex(@"\b(fk|foreign key|principal)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FkMessageRegex();

    [GeneratedRegex(@"\b(constraint|check|exclusion)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConstraintMessageRegex();

    [GeneratedRegex(@"\b(column|computed|property|type)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ColumnMessageRegex();
}
