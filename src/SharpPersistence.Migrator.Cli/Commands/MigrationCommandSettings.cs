using System.ComponentModel;
using Spectre.Console;
using Spectre.Console.Cli;

namespace SharpPersistence.Migrator.Cli;

internal class CliSettingsBase : CommandSettings
{
    [CommandOption("--verbose")]
    [Description("Show full stack traces and diagnostic details on errors.")]
    public bool Verbose { get; init; }
}

internal class SharedSettings : CliSettingsBase
{
    [CommandOption("--project <PATH>")]
    [Description("Migrator .csproj file or directory containing IDesignTimeDbMigratorFactory and DbMigrator/ (resolved from db-migrator-config.json if omitted).")]
    public string? ProjectPath { get; init; }

    [CommandOption("--no-build")]
    [Description("Skip running 'dotnet build' on the migrator project before loading it.")]
    public bool NoBuild { get; init; }

    [CommandOption("--ci|--non-interactive")]
    [Description("Disable interactive prompts (project pickers and rename prompts).")]
    public bool NonInteractive { get; init; }

    [CommandOption("--ignore-version-mismatch")]
    [Description("Bypass the CLI vs. project SharpPersistence.Migrator version check.")]
    public bool IgnoreVersionMismatch { get; init; }

    internal virtual bool IsMutatingCommand => false;
}

internal sealed class DiffSettings : SharedSettings
{
    internal override bool IsMutatingCommand => true;
    [CommandOption("-n|--name <NAME>")]
    [Description("Migration name (required).")]
    public string MigrationName { get; init; } = string.Empty;

    [CommandOption("-r|--registry <REGISTRY>")]
    [Description("Target registry class name (repeatable). Required when multiple registries exist unless --all is specified.")]
    public string[]? RegistryFilters { get; init; }

    [CommandOption("--all")]
    [Description("Generate migrations across all registered entity registries.")]
    public bool AllRegistries { get; init; }

    [CommandOption("--allow-empty")]
    [Description("Generate an empty migration script when no schema changes are detected (requires a single target registry).")]
    public bool AllowEmpty { get; init; }

    [CommandOption("--dry-run")]
    [Description("Preview generated SQL without writing files or updating snapshots.")]
    public bool DryRun { get; init; }

    [CommandOption("--force-initial")]
    [Description("Allow generating an initial CREATE TABLE migration even when legacy _translated/ scripts exist without a baseline snapshot.")]
    public bool ForceInitial { get; init; }

    internal IReadOnlyList<string> GetNormalizedRegistryFilters()
    {
        if (RegistryFilters is null || RegistryFilters.Length == 0)
        {
            return [];
        }

        var normalized = new List<string>(RegistryFilters.Length);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in RegistryFilters)
        {
            var trimmed = raw?.Trim();
            if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
            {
                normalized.Add(trimmed);
            }
        }

        return normalized;
    }

    public override ValidationResult Validate()
    {
        var nameError = CliEnvironment.ValidateScriptLabel(MigrationName, "--name <NAME>");
        if (nameError is not null)
        {
            return ValidationResult.Error(nameError);
        }

        if (RegistryFilters is { Length: > 0 } && RegistryFilters.Any(string.IsNullOrWhiteSpace))
        {
            return ValidationResult.Error("--registry <REGISTRY> cannot be empty.");
        }

        var normalized = GetNormalizedRegistryFilters();

        if (AllRegistries && normalized.Count > 0)
        {
            return ValidationResult.Error("--registry and --all cannot be used together.");
        }

        if (AllowEmpty && AllRegistries)
        {
            return ValidationResult.Error("--allow-empty cannot be used with --all. Specify a single --registry <NAME>.");
        }

        if (AllowEmpty && normalized.Count > 1)
        {
            return ValidationResult.Error("--allow-empty can only be used with a single --registry <NAME>.");
        }

        return ValidationResult.Success();
    }
}

internal sealed class MigrateSettings : SharedSettings
{
    internal override bool IsMutatingCommand => true;

    [CommandOption("--steps <COUNT>")]
    [Description("Apply at most COUNT pending migration scripts in runlist order, then stop.")]
    public int? Steps { get; init; }

    [CommandOption("--to [SCRIPT_ID]")]
    [Description("Apply pending migration scripts up to and including this 32-char script ID, then stop (omit SCRIPT_ID to pick interactively).")]
    public FlagValue<string>? ToScriptId { get; init; }

    [CommandOption("--dry-run")]
    [Description("Preview pending scripts without executing against the database.")]
    public bool DryRun { get; init; }

    [CommandOption("--sync-ef-history")]
    [Description("Sync applied entries from __EFMigrationsHistory before running migrations.")]
    public bool SyncEfHistory { get; init; }

    [CommandOption("--skip-permission-check")]
    [Description("Skip pre-migration database permission verification (useful for ephemeral integration-test databases).")]
    public bool SkipPermissionCheck { get; init; }

    [CommandOption("--skip-data-check")]
    [Description("Skip pre-migration live data safety scans (NOT NULL, length shrink, numeric narrowing, and unique duplicates).")]
    public bool SkipDataCheck { get; init; }

    public override ValidationResult Validate()
    {
        var hasTo = ToScriptId is { IsSet: true };
        if (Steps.HasValue && hasTo)
        {
            return ValidationResult.Error("Cannot specify both --steps and --to. Choose one.");
        }

        if (Steps is <= 0)
        {
            return ValidationResult.Error("--steps must be greater than zero.");
        }

        if (hasTo)
        {
            var rawTo = ToScriptId!.Value;
            if (string.IsNullOrWhiteSpace(rawTo))
            {
                if (NonInteractive)
                {
                    return ValidationResult.Error("--to requires a <SCRIPT_ID> in --ci/--non-interactive mode.");
                }
            }
            else if (!Guid.TryParse(rawTo.Trim(), out _))
            {
                return ValidationResult.Error($"Invalid --to script ID '{rawTo}'. Expected a 32-char hex or standard GUID.");
            }
        }

        return ValidationResult.Success();
    }
}

internal sealed class TranslateEfSettings : SharedSettings
{
    internal override bool IsMutatingCommand => true;

    [CommandOption("--source-path <DIR>")]
    [Description("Path to the EF Core Migrations folder containing *.cs migration files (required).")]
    public string SourcePath { get; init; } = string.Empty;

    [CommandOption("--dry-run")]
    [Description("Preview translated SQL scripts without writing files.")]
    public bool DryRun { get; init; }

    [CommandOption("--idempotent")]
    [Description("Wrap non-idempotent translated DDL statements with idempotent existence guards.")]
    public bool Idempotent { get; init; }

    public override ValidationResult Validate() =>
        string.IsNullOrWhiteSpace(SourcePath)
            ? ValidationResult.Error("Missing required option: --source-path <DIR>.")
            : ValidationResult.Success();
}

internal sealed class SyncEfCoreHistorySettings : SharedSettings
{
    internal override bool IsMutatingCommand => true;

    [CommandOption("--dry-run")]
    [Description("Preview without writing changes.")]
    public bool DryRun { get; init; }

    [CommandOption("--schema <SCHEMA>")]
    [Description("Optional database schema to limit EF Core history table discovery.")]
    public string? Schema { get; init; }

    [CommandOption("--ef-history-table <NAME>")]
    [Description("Optional custom EF Core history table name (defaults to auto-discovering __EFMigrationsHistory and __ef_migrations_history across all user schemas).")]
    public string? EfHistoryTable { get; init; }
}

internal sealed class DoctorSettings : SharedSettings
{
    [CommandOption("-r|--registry [REGISTRY]")]
    [Description("Optional registry class name to check (omit REGISTRY to pick interactively).")]
    public FlagValue<string>? RegistryFilter { get; init; }

    [CommandOption("--check-db")]
    [Description("Also verify live database connectivity, migration history, and schema sync.")]
    public bool CheckDb { get; init; }

    [CommandOption("--runlist")]
    [Description("Run a focused check on db-migrator-runlist.jsonc, overrides, script IDs, and SQL DDL dependencies.")]
    public bool RunlistOnly { get; init; }
}

internal sealed class StatusSettings : SharedSettings
{
    [CommandOption("--show-checksums")]
    [Description("Include the normalized SHA-256 checksum column for all scripts.")]
    public bool ShowChecksums { get; init; }
}

internal sealed class RunlistShowSettings : SharedSettings
{
    [CommandOption("--recent <COUNT>")]
    [Description("Show only the N most recent entries of the effective runlist.")]
    public int? Recent { get; init; }

    [CommandOption("--checksums")]
    [Description("Compute and display the normalized SHA-256 checksum for each script (offline).")]
    public bool ShowChecksums { get; init; }

    [CommandOption("--script <ID_OR_NAME>")]
    [Description("Filter to scripts matching a script ID or filename substring (prints checksum and UPDATE SQL when --checksums is set).")]
    public string? ScriptFilter { get; init; }

    public override ValidationResult Validate() =>
        Recent is <= 0
            ? ValidationResult.Error("--recent must be greater than 0.")
            : ValidationResult.Success();
}

internal sealed class RunlistSyncSettings : SharedSettings
{
    internal override bool IsMutatingCommand => true;

    [CommandOption("--prune")]
    [Description("Remove orphaned script IDs from db-migrator-runlist.jsonc whose .sql files were deleted.")]
    public bool Prune { get; init; }

    [CommandOption("--dry-run")]
    [Description("Preview header stamps and runlist updates without writing files.")]
    public bool DryRun { get; init; }
}

internal sealed class UndoSettings : SharedSettings
{
    internal override bool IsMutatingCommand => true;

    [CommandOption("-r|--registry <REGISTRY>")]
    [Description("Target registry name (or '_global' / '_deferred') to undo (required unless --resume is specified).")]
    public string? Registry { get; init; }

    [CommandOption("--steps <COUNT>")]
    [Description("Number of most recent migrations in the target registry to undo (default: 1 when --to is not specified).")]
    public int? Steps { get; init; }

    [CommandOption("--to [SCRIPT_ID]")]
    [Description("Undo all migrations in the target registry after this stable base script ID (omit SCRIPT_ID to pick interactively).")]
    public FlagValue<string>? ToScriptId { get; init; }

    [CommandOption("--dry-run")]
    [Description("Preview undo SQL, DB status, and affected snapshots without modifying DB or files.")]
    public bool DryRun { get; init; }

    [CommandOption("--resume")]
    [Description("Resume an interrupted undo operation recorded in DbMigrator/.db-migrator-runtime-state/.undo.lock.")]
    public bool Resume { get; init; }

    [CommandOption("--offline")]
    [Description("Skip database connection and undo local files, snapshots, and runlist only.")]
    public bool Offline { get; init; }

    public override ValidationResult Validate()
    {
        if (!Resume)
        {
            if (NonInteractive && string.IsNullOrWhiteSpace(Registry))
            {
                return ValidationResult.Error("--registry <REGISTRY> is required (unless --resume is specified).");
            }

            var hasTo = ToScriptId is { IsSet: true };
            if (Steps.HasValue && hasTo)
            {
                return ValidationResult.Error("Cannot specify both --steps <COUNT> and --to <SCRIPT_ID>.");
            }

            if (Steps is <= 0)
            {
                return ValidationResult.Error("--steps must be greater than 0.");
            }

            if (hasTo)
            {
                var rawTo = ToScriptId!.Value;
                if (string.IsNullOrWhiteSpace(rawTo))
                {
                    if (NonInteractive)
                    {
                        return ValidationResult.Error("--to requires a <SCRIPT_ID> in --ci/--non-interactive mode.");
                    }
                }
                else if (!Guid.TryParse(rawTo.Trim(), out var parsed) || parsed == Guid.Empty)
                {
                    return ValidationResult.Error($"Invalid --to script ID '{rawTo}'.");
                }
            }
        }

        if (NonInteractive && !DryRun)
        {
            return ValidationResult.Error("'db-migrator undo' is a dev-time interactive command and cannot execute in --ci/--non-interactive mode (use --dry-run to preview).");
        }

        return ValidationResult.Success();
    }
}

internal sealed class TranslateEfConfigsSettings : CliSettingsBase
{
    [CommandOption("-s|--source-path <DIR>")]
    [Description("Directory containing EF Core IEntityTypeConfiguration<T> .cs files (required).")]
    public string SourcePath { get; init; } = string.Empty;

    [CommandOption("-o|--output-path <DIR>")]
    [Description("Optional output directory for translated IEntityConfiguration<T> files (defaults to <source-path>/TranslatedEfConfigs).")]
    public string? OutputPath { get; init; }

    [CommandOption("--namespace <NAMESPACE>")]
    [Description("Optional root namespace for translated files (defaults to deriving from --output-path relative to --source-path).")]
    public string? Namespace { get; init; }

    [CommandOption("--no-attribute")]
    [Description("Do not add [[EntityConfiguration<T>]] attributes to translated classes.")]
    public bool NoAttribute { get; init; }

    [CommandOption("--dry-run")]
    [Description("Preview translated files without writing to disk.")]
    public bool DryRun { get; init; }

    [CommandOption("-f|--force")]
    [Description("Overwrite existing translated files in the output directory.")]
    public bool Force { get; init; }

    public override ValidationResult Validate() =>
        string.IsNullOrWhiteSpace(SourcePath)
            ? ValidationResult.Error("Missing required option: --source-path <DIR>.")
            : ValidationResult.Success();
}

internal sealed class PendingScriptsSettings : SharedSettings
{
    [CommandOption("--fail")]
    [Description("Return exit code 1 if any pending SQL migration scripts exist.")]
    public bool Fail { get; init; }
}

internal sealed class PendingModelChangesSettings : SharedSettings
{
    [CommandOption("-r|--registry [REGISTRY]")]
    [Description("Optional registry class name to filter (omit REGISTRY to pick interactively).")]
    public FlagValue<string>? RegistryFilter { get; init; }

    [CommandOption("--show-sql")]
    [Description("Preview the generated SQL diff for pending model changes.")]
    public bool ShowSql { get; init; }

    [CommandOption("--fail")]
    [Description("Return exit code 1 if any un-migrated model changes are detected.")]
    public bool Fail { get; init; }
}

internal sealed class RepairSettings : SharedSettings
{
    internal override bool IsMutatingCommand => true;

    [CommandOption("-n|--name <NAME>")]
    [Description("Optional label included in the repair filename ({yyyyMMddHHmmss}_{name}_{hash8}.sql).")]
    public string? Name { get; init; }

    [CommandOption("-r|--registry [REGISTRY]")]
    [Description("Optional registry class name to filter (omit REGISTRY to pick interactively).")]
    public FlagValue<string>? RegistryFilter { get; init; }

    [CommandOption("--dry-run")]
    [Description("Preview the generated repair SQL in the console without writing a file.")]
    public bool DryRun { get; init; }

    public override ValidationResult Validate()
    {
        if (!string.IsNullOrWhiteSpace(Name))
        {
            var err = CliEnvironment.ValidateScriptLabel(Name, "--name <NAME>");
            if (err is not null)
            {
                return ValidationResult.Error(err);
            }
        }

        return ValidationResult.Success();
    }
}

internal sealed class AdaptSettings : SharedSettings
{
    [CommandOption("-r|--registry [REGISTRY]")]
    [Description("Optional registry class name to filter (omit REGISTRY to pick interactively).")]
    public FlagValue<string>? RegistryFilter { get; init; }

    [CommandOption("--only-issues")]
    [Description("Show only tables that have alignment differences against the live database.")]
    public bool OnlyIssues { get; init; }

    [CommandOption("--json")]
    [Description("Output the adaptation report as JSON.")]
    public bool Json { get; init; }
}