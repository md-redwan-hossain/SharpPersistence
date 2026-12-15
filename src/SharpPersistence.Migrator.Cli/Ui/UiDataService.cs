using SharpPersistence.Migrator.Enums;
using System.Collections.Concurrent;
using System.Text.Json;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Cli.Ui;

internal sealed partial class UiDataService : IDisposable
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly LoadedMigrationContext _loaded;
    private readonly UiLiveDbService _liveDb;

    public void Dispose()
    {
        _migrationStatusGate.Dispose();
        _dryRunCacheGate.Dispose();
        _liveDb.Dispose();
    }

    private readonly string? _scanError;
    private readonly IReadOnlyList<(string RegistryName, DbMigratorModel Model)> _scannedRegistries;
    private readonly Dictionary<string, (string RegistryName, IReadOnlyList<(TableSchema Table, string ShortEntityName)> Tables)> _sortedRegistryTables;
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
        var sortedTables = new Dictionary<string, (string RegistryName, IReadOnlyList<(TableSchema Table, string ShortEntityName)> Tables)>(StringComparer.OrdinalIgnoreCase);
        var lookup = new Dictionary<(string, string), TableSchema>(TupleKeyComparer.Instance);

        try
        {
            var scanWarnings = new List<string>();
            var scannedByRegistry = RegistryDependencyResolver.SortAndScanTopologically(
                options,
                validationErrors: scanWarnings);
            scanned.Capacity = scannedByRegistry.Count;
            var duplicateSimpleNames = MigrationScriptGenerator.FindDuplicateSimpleRegistryNames(
                scannedByRegistry.Select(static x => x.Registry).ToList());

            foreach (var (registry, model) in scannedByRegistry)
            {
                var registryName = MigrationScriptGenerator.GetRegistryStorageName(registry.GetType(), duplicateSimpleNames);
                scanned.Add((registryName, model));

                var preSorted = new List<(TableSchema Table, string ShortEntityName)>(model.Tables.Count);
                foreach (var table in model.Tables)
                {
                    lookup[(registryName, table.EntityName)] = table;
                    preSorted.Add((table, GetShortName(table.EntityName)));
                }

                preSorted.Sort(static (a, b) => string.CompareOrdinal(a.ShortEntityName, b.ShortEntityName));
                sortedTables[registryName] = (registryName, preSorted);
            }

            if (scanWarnings.Count > 0)
            {
                _scanError = scanWarnings.Count == 1
                    ? scanWarnings[0]
                    : $"{scanWarnings.Count} critical problem(s) found - {scanWarnings[0]}";
            }
        }
        catch (InvalidOperationException ex)
        {
            _scanError = ex.Message;
        }

        _scannedRegistries = scanned;
        _sortedRegistryTables = sortedTables;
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
            var includeTables = !lazyRegistries || (i == 0 && model.Tables.Count <= eagerTableThreshold);
            IReadOnlyList<UiTableSummaryDto> tableSummaries = includeTables && _sortedRegistryTables.TryGetValue(registryName, out var sortedEntry)
                ? MapTableSummaries(sortedEntry.RegistryName, sortedEntry.Tables)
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

    public IReadOnlyList<UiTableSummaryDto>? GetRegistryTables(
        string registryName,
        string? search = null,
        int? offset = null,
        int? limit = null)
    {
        if (!_sortedRegistryTables.TryGetValue(registryName, out var entry))
        {
            return null;
        }

        IEnumerable<(TableSchema Table, string ShortEntityName)> tables = entry.Tables;
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            tables = tables.Where(item =>
                item.Table.EntityName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                item.Table.TableName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                item.Table.QualifiedName.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        if (offset is > 0)
        {
            tables = tables.Skip(offset.Value);
        }

        if (limit is > 0)
        {
            tables = tables.Take(Math.Min(limit.Value, 1000));
        }

        return tables
            .Select(item => new UiTableSummaryDto(
                RegistryName: entry.RegistryName,
                EntityName: item.Table.EntityName,
                ShortEntityName: item.ShortEntityName,
                TableName: item.Table.TableName,
                Schema: item.Table.Schema,
                QualifiedName: item.Table.QualifiedName,
                ExcludeFromMigrations: item.Table.ExcludeFromMigrations,
                ColumnCount: item.Table.Columns.Count,
                ForeignKeyCount: item.Table.ForeignKeys.Count,
                IndexCount: item.Table.Indexes.Count))
            .ToList();
    }

    private static List<UiTableSummaryDto> MapTableSummaries(
        string registryName,
        IReadOnlyList<(TableSchema Table, string ShortEntityName)> sortedTables) =>
        sortedTables
            .Select(item => new UiTableSummaryDto(
                RegistryName: registryName,
                EntityName: item.Table.EntityName,
                ShortEntityName: item.ShortEntityName,
                TableName: item.Table.TableName,
                Schema: item.Table.Schema,
                QualifiedName: item.Table.QualifiedName,
                ExcludeFromMigrations: item.Table.ExcludeFromMigrations,
                ColumnCount: item.Table.Columns.Count,
                ForeignKeyCount: item.Table.ForeignKeys.Count,
                IndexCount: item.Table.Indexes.Count))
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
        var duplicateSimpleNames = MigrationScriptGenerator.FindDuplicateSimpleRegistryNames(options.Registries);
        var registry = options.Registries.FirstOrDefault(r =>
            string.Equals(MigrationScriptGenerator.GetRegistryStorageName(r.GetType(), duplicateSimpleNames), registryName, StringComparison.OrdinalIgnoreCase));
        if (registry is null)
        {
            return null;
        }

        var mappings = _registryMappingsCache.GetOrAdd(registryName, _ =>
        {
            var evaluated = EntityRegistryBuilder.Evaluate(registry);
            var map = new Dictionary<string, (Type EntityType, Type? ConfigType)>(StringComparer.OrdinalIgnoreCase);
            foreach (var (entityType, registration) in evaluated.Mappings)
            {
                var fullName = entityType.FullName ?? entityType.Name;
                map.TryAdd(fullName, (entityType, registration.ConfigType));
                map.TryAdd(entityType.Name, (entityType, registration.ConfigType));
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


    public UiDependenciesDto BuildDependencies() => _dependenciesCache.Value;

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
}
