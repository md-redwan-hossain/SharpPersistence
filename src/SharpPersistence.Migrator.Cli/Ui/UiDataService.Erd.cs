using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Cli.Ui;

internal sealed partial class UiDataService
{
    internal const int MaxErdNodes = 300;

    public UiErdDto BuildErd(string? registryFilter, string? search = null, string? mode = null)
    {
        if (_scannedRegistries.Count == 0)
        {
            return new UiErdDto(null, [], [], 0);
        }

        var selectedRegistry = string.IsNullOrWhiteSpace(registryFilter) ||
                               string.Equals(registryFilter, "ALL", StringComparison.OrdinalIgnoreCase)
            ? _scannedRegistries[0]
            : _scannedRegistries.FirstOrDefault(r =>
                string.Equals(r.RegistryName, registryFilter, StringComparison.OrdinalIgnoreCase));

        if (selectedRegistry.Model is null)
        {
            return new UiErdDto(registryFilter, [], [], 0);
        }

        var normalizedMode = string.IsNullOrWhiteSpace(mode)
            ? "all"
            : mode.Trim().ToLowerInvariant() switch
            {
                "regular" => "regular",
                "readonly" => "readonly",
                _ => "all"
            };

        if (!string.IsNullOrWhiteSpace(search))
        {
            return ComputeErd(selectedRegistry, search.Trim(), normalizedMode);
        }

        var cacheKey = $"{selectedRegistry.RegistryName}::{normalizedMode}";
        return _erdCache.GetOrAdd(cacheKey, _ => ComputeErd(selectedRegistry, null, normalizedMode));
    }

    private static UiErdDto ComputeErd(
        (string RegistryName, DbMigratorModel Model) selectedRegistry,
        string? search,
        string normalizedMode)
    {
        var registryName = selectedRegistry.RegistryName;
        var model = selectedRegistry.Model;

        IEnumerable<TableSchema> candidateTables = model.Tables;
        if (normalizedMode == "regular")
        {
            candidateTables = candidateTables.Where(static t => !t.ExcludeFromMigrations);
        }
        else if (normalizedMode == "readonly")
        {
            candidateTables = candidateTables.Where(static t => t.ExcludeFromMigrations);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            candidateTables = candidateTables.Where(t =>
                t.EntityName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                t.QualifiedName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                GetShortName(t.EntityName).Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        var matchingTables = candidateTables
            .OrderBy(static x => GetShortName(x.EntityName), StringComparer.Ordinal)
            .ToList();
        var totalMatchingNodes = matchingTables.Count;
        var selectedTables = matchingTables.Count > MaxErdNodes
            ? matchingTables.GetRange(0, MaxErdNodes)
            : matchingTables;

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

        return new UiErdDto(registryName, nodes, edges, totalMatchingNodes);
    }
}
