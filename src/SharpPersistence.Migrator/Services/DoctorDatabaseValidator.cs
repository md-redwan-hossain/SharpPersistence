using System.Data.Common;
using System.Diagnostics;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Services;

internal sealed class DoctorDatabaseValidator(
    DbMigratorOptions options,
    IMigrationDialect dialect,
    MigrationConnectionOpener connectionOpener,
    MigrationScriptStore scriptStore,
    MigrationHistoryStore historyStore,
    SchemaDriftVerifier driftVerifier)
{
    public async Task<(List<DoctorCheckItem> Checks, InvalidRoutineSummary? InvalidRoutines)> ValidateAsync(
        string? registryFilter,
        bool hasSchemaErrors,
        CancellationToken ct,
        IReadOnlyList<(IEntityRegistry Registry, DbMigratorModel Model)>? preScannedModels = null,
        IReadOnlyList<(Guid ScriptId, string RegistryName, string ScriptName, string FullPath)>? preDiscoveredScripts = null,
        bool includeInvalidRoutineDetails = true)
    {
        var checks = new List<DoctorCheckItem>();
        InvalidRoutineSummary? invalidRoutines = null;
        DbConnection? conn = null;

        try
        {
            var sw = Stopwatch.StartNew();
            conn = await connectionOpener.OpenAsync(ct).ConfigureAwait(false);

            await using (var pingCmd = conn.CreateCommand())
            {
                pingCmd.CommandText = dialect.PingSql;
                _ = await pingCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            }

            sw.Stop();
            var version = string.IsNullOrWhiteSpace(conn.ServerVersion) ? string.Empty : $" {conn.ServerVersion}";
            var dbInfo = string.IsNullOrWhiteSpace(conn.Database) ? string.Empty : $"db: {conn.Database}, ";
            checks.Add(new DoctorCheckItem(
                DoctorSeverity.Pass,
                $"Connected to {options.Dialect}{version} ({dbInfo}{sw.ElapsedMilliseconds} ms)"));
        }
        catch (Exception ex)
        {
            var root = MigrationDoctor.UnwrapException(ex);
            checks.Add(new DoctorCheckItem(
                DoctorSeverity.Error,
                $"Failed to connect to database: {root.Message}",
                Hint: "Verify your connection string, credentials, and network access."));
            if (conn is not null)
            {
                await conn.DisposeAsync().ConfigureAwait(false);
            }

            return (checks, null);
        }

        try
        {
            if (!hasSchemaErrors)
            {
                var modelsForVersionCheck = preScannedModels ?? RegistryDependencyResolver.SortAndScanTopologically(options);
                var filteredVersionModels = string.IsNullOrWhiteSpace(registryFilter)
                    ? modelsForVersionCheck
                    : modelsForVersionCheck.Where(m => string.Equals(m.Registry.GetType().Name, registryFilter, StringComparison.OrdinalIgnoreCase)).ToList();
                var compatChecks = await dialect.CheckServerFeatureCompatibilityAsync(conn, filteredVersionModels, ct).ConfigureAwait(false);
                checks.AddRange(compatChecks);
            }

            var (historyExists, _) = await CheckHistoryTableAsync(conn, registryFilter, preDiscoveredScripts, checks, ct).ConfigureAwait(false);
            var beforePermCount = checks.Count;
            await CheckPermissionsAsync(conn, registryFilter, historyExists, preDiscoveredScripts, checks, ct).ConfigureAwait(false);

            // Avoid reporting the same Oracle V$PARAMETER privilege error twice (keep the user-specific one from CheckPermissionsAsync)
            if (checks.Skip(beforePermCount).Any(c =>
                    c.Severity is DoctorSeverity.Warning or DoctorSeverity.Error &&
                    c.Message.Contains("V_$PARAMETER", StringComparison.OrdinalIgnoreCase)))
            {
                checks.RemoveAll(c =>
                    c.Severity is DoctorSeverity.Warning or DoctorSeverity.Error &&
                    c.Message.StartsWith("Unable to read Oracle V$PARAMETER", StringComparison.Ordinal));
            }

            if (!hasSchemaErrors)
            {
                await CheckLiveSchemaSyncAsync(conn, registryFilter, preScannedModels, checks, ct).ConfigureAwait(false);
                if (dialect.SupportsInvalidRoutineCheck)
                {
                    invalidRoutines = await CheckInvalidRoutinesAsync(
                        conn,
                        registryFilter,
                        preScannedModels,
                        includeInvalidRoutineDetails,
                        checks,
                        ct).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            var root = MigrationDoctor.UnwrapException(ex);
            checks.Add(new DoctorCheckItem(
                DoctorSeverity.Error,
                $"Live database verification failed: {root.Message}"));
        }
        finally
        {
            await conn.DisposeAsync().ConfigureAwait(false);
        }

        return (checks, invalidRoutines);
    }

    private async Task<(bool HistoryExists, HashSet<Guid> AppliedIds)> CheckHistoryTableAsync(
        DbConnection conn,
        string? registryFilter,
        IReadOnlyList<(Guid ScriptId, string RegistryName, string ScriptName, string FullPath)>? preDiscoveredScripts,
        List<DoctorCheckItem> checks,
        CancellationToken ct)
    {
        var historyExists = await historyStore.HistoryTableExistsAsync(conn, ct).ConfigureAwait(false);
        if (!historyExists)
        {
            checks.Add(new DoctorCheckItem(
                DoctorSeverity.Warning,
                $"Migration history table '{DbMigratorConsts.HistoryTableName}' does not exist yet",
                Hint: "Run `db-migrator migrate` to initialize it and apply pending scripts."));
            return (false, []);
        }

        var applied = await historyStore.ReadAppliedAsync(conn, ct).ConfigureAwait(false);
        var appliedIds = applied.Select(static a => a.ScriptId).ToHashSet();
        try
        {
            var discovered = preDiscoveredScripts ?? scriptStore.DiscoverScripts();
            var statuses = await scriptStore.BuildStatusItemsAsync(applied, ct, discovered).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(registryFilter))
            {
                statuses = statuses
                    .Where(s => string.Equals(s.RegistryName, registryFilter, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            var appliedCount = statuses.Count(s => s.IsApplied);
            var pendingCount = statuses.Count(s => !s.IsApplied);
            var mismatchCount = statuses.Count(s => s.HasChecksumMismatch);

            if (mismatchCount > 0)
            {
                checks.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    $"Migration history table '{DbMigratorConsts.HistoryTableName}' found {mismatchCount} modified script(s) after being applied.",
                    Hint: "Run `db-migrator status` to inspect checksum mismatches."));
            }
            else if (pendingCount > 0)
            {
                checks.Add(new DoctorCheckItem(
                    DoctorSeverity.Warning,
                    $"Migration history table '{DbMigratorConsts.HistoryTableName}' verified ({appliedCount} applied, {pendingCount} pending)",
                    Hint: "Run `db-migrator migrate` to apply pending scripts."));
            }
            else
            {
                checks.Add(new DoctorCheckItem(
                    DoctorSeverity.Pass,
                    $"Migration history table '{DbMigratorConsts.HistoryTableName}' verified ({appliedCount} applied, 0 pending)"));
            }

            var orderWarning = MigrationRunlistManager.CheckAppliedOrderWarning(discovered, applied);
            if (orderWarning is not null)
            {
                checks.Add(orderWarning);
            }
        }
        catch (Exception ex)
        {
            checks.Add(new DoctorCheckItem(
                DoctorSeverity.Warning,
                $"Could not verify pending scripts against '{DbMigratorConsts.HistoryTableName}': {ex.Message}",
                Hint: "Fix the runlist errors above or run `db-migrator runlist sync`."));
        }

        return (true, appliedIds);
    }

    private async Task CheckPermissionsAsync(
        DbConnection conn,
        string? registryFilter,
        bool historyExists,
        IReadOnlyList<(Guid ScriptId, string RegistryName, string ScriptName, string FullPath)>? preDiscoveredScripts,
        List<DoctorCheckItem> checks,
        CancellationToken ct)
    {
        try
        {
            var scripts = preDiscoveredScripts ?? scriptStore.DiscoverScripts();
            if (!string.IsNullOrWhiteSpace(registryFilter))
            {
                scripts = scripts
                    .Where(s => string.Equals(s.RegistryName, registryFilter, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            var requirements = SqlPermissionRequirementExtractor.Create(options, dialect, historyExists);
            foreach (var (_, _, _, fullPath) in scripts)
            {
                var body = await File.ReadAllTextAsync(fullPath, ct).ConfigureAwait(false);
                SqlPermissionRequirementExtractor.AddScript(requirements, body, dialect);
            }

            var permissionChecks = await dialect.CheckPermissionsAsync(conn, requirements, ct).ConfigureAwait(false);
            checks.AddRange(permissionChecks);
        }
        catch (Exception ex)
        {
            var root = MigrationDoctor.UnwrapException(ex);
            checks.Add(new DoctorCheckItem(
                DoctorSeverity.Warning,
                $"Could not verify database permissions: {root.Message}"));
        }
    }

    private async Task CheckLiveSchemaSyncAsync(
        DbConnection conn,
        string? registryFilter,
        IReadOnlyList<(IEntityRegistry Registry, DbMigratorModel Model)>? preScannedModels,
        List<DoctorCheckItem> checks,
        CancellationToken ct)
    {
        var diffs = await driftVerifier.VerifyAsync(conn, preScannedModels, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(registryFilter))
        {
            diffs = diffs
                .Where(d => string.Equals(d.RegistryName, registryFilter, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        if (diffs.Count == 0)
        {
            checks.Add(new DoctorCheckItem(
                DoctorSeverity.Pass,
                "Live database matches your migration scripts"));
            return;
        }

        var diffWord = diffs.Count == 1 ? "difference" : "differences";
        checks.Add(new DoctorCheckItem(
            DoctorSeverity.Error,
            $"Live database does not match your migration scripts ({diffs.Count} unexpected {diffWord})"));

        foreach (var diff in diffs)
        {
            var target = string.IsNullOrWhiteSpace(diff.ColumnName)
                ? diff.TableName
                : $"{diff.TableName}.{diff.ColumnName}";

            checks.Add(new DoctorCheckItem(
                DoctorSeverity.Error,
                $"[{diff.RegistryName}] {target}: {diff.Details}",
                EntityName: diff.EntityName ?? diff.TableName,
                RegistryName: diff.RegistryName,
                TableName: diff.TableName,
                ColumnName: diff.ColumnName,
                Expected: diff.Expected,
                Actual: diff.Actual));
        }
    }

    internal static List<string> ExtractSchemasForRoutineCheck(
        DbMigratorOptions options,
        string? registryFilter,
        IReadOnlyList<(IEntityRegistry Registry, DbMigratorModel Model)>? preScannedModels)
    {
        var models = preScannedModels ?? RegistryDependencyResolver.SortAndScanTopologically(options);
        var filtered = string.IsNullOrWhiteSpace(registryFilter)
            ? models
            : models.Where(m => string.Equals(m.Registry.GetType().Name, registryFilter, StringComparison.OrdinalIgnoreCase)).ToList();

        var schemas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, model) in filtered)
        {
            foreach (var table in model.Tables)
            {
                schemas.Add(string.IsNullOrWhiteSpace(table.Schema) ? string.Empty : table.Schema.Trim());
            }
        }

        return [.. schemas];
    }

    internal static string FormatSummaryBreakdown(IReadOnlyDictionary<string, int> countsByType)
    {
        var order = new[] { "PROCEDURE", "FUNCTION", "PACKAGE", "PACKAGE BODY", "TRIGGER", "VIEW" };
        var parts = new List<string>();
        foreach (var type in order)
        {
            if (countsByType.TryGetValue(type, out var count) && count > 0)
            {
                var label = (type, count) switch
                {
                    ("PACKAGE BODY", 1) => "package body",
                    ("PACKAGE BODY", _) => "package bodies",
                    (_, 1) => type.ToLowerInvariant(),
                    _ => $"{type.ToLowerInvariant()}s"
                };
                parts.Add($"{count:N0} {label}");
            }
        }

        return parts.Count > 0 ? string.Join(", ", parts) : "0 objects";
    }

    internal static DoctorCheckItem FormatInvalidRoutineDetailItem(InvalidRoutineItem item)
    {
        var qualified = item.IsUnqualifiedOwner || string.IsNullOrWhiteSpace(item.Owner)
            ? item.ObjectName
            : $"{item.Owner}.{item.ObjectName}";

        if (!item.HasCompileErrors)
        {
            return new DoctorCheckItem(
                DoctorSeverity.Warning,
                $"[{item.ObjectType}] {qualified}: INVALID (stale dependency; no recorded compile errors)",
                Hint: item.CompileHint);
        }

        var errSummary = string.Join(" | ", item.Errors.Select(static e => $"L{e.Line}:{e.Position} {e.Text}"));
        if (item.HasMoreErrors)
        {
            errSummary += " (+more errors)";
        }

        return new DoctorCheckItem(
            DoctorSeverity.Error,
            $"[{item.ObjectType}] {qualified}: {errSummary}",
            Hint: item.CompileHint);
    }

    private async Task<InvalidRoutineSummary?> CheckInvalidRoutinesAsync(
        DbConnection conn,
        string? registryFilter,
        IReadOnlyList<(IEntityRegistry Registry, DbMigratorModel Model)>? preScannedModels,
        bool includeDetails,
        List<DoctorCheckItem> checks,
        CancellationToken ct)
    {
        try
        {
            var schemas = ExtractSchemasForRoutineCheck(options, registryFilter, preScannedModels);
            var summary = await dialect.CountInvalidRoutinesAsync(conn, schemas, ct).ConfigureAwait(false);
            if (summary.TotalCount == 0)
            {
                checks.Add(new DoctorCheckItem(
                    DoctorSeverity.Pass,
                    "All Oracle procedures, functions, packages, triggers, and views are valid"));
                return summary;
            }

            var breakdown = FormatSummaryBreakdown(summary.CountsByType);
            var scopeLabel = summary.ScannedSchemas.Count > 0 ? $" in schema(s) {string.Join(", ", summary.ScannedSchemas)}" : string.Empty;
            var objWord = summary.TotalCount == 1 ? "object" : "objects";
            var summaryIndex = checks.Count;
            checks.Add(new DoctorCheckItem(
                DoctorSeverity.Warning,
                $"Found {summary.TotalCount:N0} invalid Oracle {objWord} ({breakdown}){scopeLabel}",
                Hint: includeDetails ? null : "Inspect invalid objects in the paginated Invalid Oracle Objects panel below."));

            if (includeDetails)
            {
                var page = await dialect.ReadInvalidRoutinesPageAsync(conn, schemas, new InvalidRoutineQuery(0, 50), ct).ConfigureAwait(false);
                var hasErrors = false;
                foreach (var item in page.Items)
                {
                    hasErrors |= item.HasCompileErrors;
                    checks.Add(FormatInvalidRoutineDetailItem(item));
                }

                if (hasErrors) checks[summaryIndex] = checks[summaryIndex] with { Severity = DoctorSeverity.Error };
                if (summary.TotalCount > page.Items.Count)
                {
                    checks.Add(new DoctorCheckItem(
                        DoctorSeverity.Info,
                        $"Showing first {page.Items.Count} of {summary.TotalCount:N0} invalid Oracle objects.",
                        Hint: "Run `db-migrator ui` to browse, search, and filter all pages."));
                }
            }

            return summary;
        }
        catch (Exception ex)
        {
            checks.Add(new DoctorCheckItem(DoctorSeverity.Warning, $"Could not check invalid Oracle routines: {MigrationDoctor.UnwrapException(ex).Message}"));
            return null;
        }
    }
}
