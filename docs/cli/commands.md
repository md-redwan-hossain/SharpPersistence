# `entity-warden` CLI Reference

Install as a global or local .NET tool:

```powershell
dotnet tool install --global EntityWarden.Cli
```

## Shared Options

`entity-warden` targets a dedicated migrator console project (such as `src/MyApp.DbMigrator`) that hosts `AddEntityWarden(...)` or `IDesignTimeEntityWardenFactory` and owns `DbMigrator/` (`Scripts/`, `Snapshots/`, `migration-runlist.jsonc`). All commands resolve this project through `entity-warden-config.json` or `--project <PATH>`:

| Option | Description |
| --- | --- |
| `--project <PATH>` | Migrator `.csproj` or directory containing `IDesignTimeEntityWardenFactory` and `DbMigrator/` (resolved from `entity-warden-config.json` if omitted) |
| `--no-build` | Skip `dotnet build` before loading the migrator assembly |
| `--ci`, `--non-interactive` | Disable interactive prompts (project pickers and rename prompts) |
| `--verbose` | Enable verbose diagnostic output (also configurable via `ENTITY_WARDEN_VERBOSE=1`) |
| `--ignore-version-mismatch` | Bypass `CliVersionGuard` when the CLI version differs from the target project's `EntityWarden` package version (also via `ENTITY_WARDEN_IGNORE_VERSION_MISMATCH=1`) |
| `-n`, `--name <NAME>` | Migration or repair label name (on `generate`, `repair`) |
| `-r`, `--registry <REGISTRY>` / `[REGISTRY]` | Target registry filter (`<REGISTRY>` required when passing `-r` on `generate` and `undo`; optional interactive picker when omitted on `doctor`, `pending-model-changes`, `repair`, `adapt`) |
| Short flags | Command-specific short aliases include `-g` (`--generate` on `config`), `-s` (`--source-path` on `ef translate-configs`), `-o` (`--output-path` on `ef translate-configs`), `-f` (`--force`), `-p` (`--port` on `ui`, `--password` on `sql`), `-d` (`--dialect` on `sql`, `--directory` on `annotate-entities`), `-u` (`--user` on `sql`), and `-t` (`--tablespace` on `sql migrator-user`) |

## Commands

### `config`

Scans your solution (`.slnx` / `.sln`) and generates, inspects, or updates `entity-warden-config.json` at the solution root so you don't need to pass `--project` on every command.

```powershell
# Generate or refresh entity-warden-config.json at the solution root
entity-warden config --generate   # or -g

# Update the default migrator project (interactive picker if path is omitted) or inspect the current config
entity-warden config --set-default [src/EntityWarden/EntityWarden.csproj]
entity-warden config --show
```

```json
{
  "defaultProject": "src/EntityWarden/EntityWarden.csproj",
  "projects": [
    "src/EntityWarden/EntityWarden.csproj"
  ],
  "otherProjects": []
}
```

- When `defaultProject` is omitted and multiple migrator projects exist, CLI commands open a searchable interactive picker (pass `--ci` in CI pipelines to fail fast instead of prompting).

### `ui`

Starts a local browser UI (`http://127.0.0.1:5077`, automatically probing ports `5077`-`5087` if busy when `--port` is not specified) backed by your compiled registries without running your Web API host or touching the database until you click **Run Live DB Check**. Includes a light/dark theme toggle in the header.

```powershell
# Launch and open browser automatically
entity-warden ui

# Custom port, without auto-opening a browser tab
entity-warden ui --port 5099 --no-open --project EntityWarden/EntityWarden.csproj
```

Includes 5 views plus `Ctrl/Cmd + K` global search across entities, columns, indexes, foreign keys, and constraints:
- **Entities**: Sidebar **Regular / Read Only / All** filter (defaults to **Regular**), tables (`EntityName` + `schema.table`), columns, index counts, foreign keys (`1:1` / `N:1`, required/optional, SQL columns + CLR properties), indexes (key/included columns with CLR properties, ordering, operators, filters, storage), check/exclusion constraints, per-table **Live DB Diff** modal (comparing the C# model against the live database on demand), and **lazy Config Sources** inspection (click **Config Sources** in the entity header, the PK chip, or the far-left `Source` button on any column/FK/index/constraint row to trace `Default → Global/Registry rules → Entity Config` overrides on demand). Tablespace and storage parameter pills appear only when configured.
- **Dependencies**: Topological registry dependency graph with order badges (`#1`, `#2`, ...), a **Wheel Zoom: Off / On** toggle (off by default), cross-registry FK inspector (showing SQL tables/columns and CLR `Entity.Property` names), and `ReplaceEntityTypes` mappings.
- **Migrations**: **Runlist** (effective execution order with muted color `#N` and per-registry pills, a searchable registry combobox that preserves global `#N` order, wrapped script names/UUIDs, on-demand **Check Live Status** showing `Applied` / `Pending` / `Checksum Mismatch` badges with local 12-hour applied timestamps and status filter, and a 3-tab script inspector for **Up SQL**, **Undo SQL** (`.undo.sql`), and **DDL Operations** with live catalog checks such as `Already Created` / `Not Created` and `Already Dropped` / `Still Exists`), **Pending Model Changes** (read-only pending schema diff vs. `EntityWarden/Snapshots/*.json`), **Repair** (read-only live scan for missing objects from applied scripts with idempotent repair SQL preview, plus an offline viewer with live DDL object checks for saved scripts in `EntityWarden/Scripts/_repairs/`), and **Adapt** (read-only schema adaptation report treating the live DB as source of truth, with C# property/config snippets, Markdown and plain-text report exports, and an unmapped-table inspector).
- **Doctor**: Offline wiring/schema checks with side-by-side **DI & Wiring** and **Live Database** cards, Markdown and plain-text copy exports, a searchable registry combobox and search box, single-select **Issue types** and **Issue Location** (`All`, `DB`, `Model`, `Mismatch`) filters, grouped per-script runlist/dependency issue cards (with wrapped name, copyable UUID, highlighted `schema.table` + CLR entity pills, and deduplicated hints), grouped **duplicate-object cards** (with schema filter pills), dual SQL/CLR naming on mismatch diagnostics (including `Info`-level advisory diagnostics such as unindexed foreign keys), on-demand **Run Live DB Check**, and on Oracle a dedicated **Invalid Routines** panel (`InvalidRoutinesPanel`) showing `INVALID` PL/SQL objects and compiler errors.
- **ERD**: Interactive table-level relationship graph with pan/zoom, a **Wheel Zoom: Off / On** toggle (off by default), a searchable **registry combobox** filter plus a **table/entity search box** (filtering server-side across large 30k-40k class schemas), PK-first + alphabetical DB column lists (with CLR property names on hover), in-place vertical expand/collapse (`+N more column(s)` / `Show less`), **card click focus** (highlights outgoing FKs in blue and incoming FKs in green while dimming unrelated cards; press `Escape` or click empty canvas to clear), a top-right **Open in Entities** button on each card, and a **Regular / Read Only / All** filter (defaults to **Regular** so read-only reference entities stay out of the way until toggled).

### `doctor`

Validates DI wiring, entity registries, configs, foreign key type compatibility, cross-registry table/index/constraint collisions, entity type replacements, and migration script coverage **offline by default**. Pass `--check-db` to also verify live DB connectivity, `__entity_warden_migrations`, database user permissions across all persisted scripts (applied and pending, including Oracle `SELECT ON SYS.V_$PARAMETER`), live server feature compatibility (PostgreSQL 15+ `AreNullsDistinct(false)`, PG 18+ `NOT NULL ... NOT VALID` and `VIRTUAL` columns; Oracle `OracleDbCompatibility` 19/21/23 vs `min(serverVersion, COMPATIBLE)`, native `JSON` 21c+, native `BOOLEAN` 23ai+, `MAX_STRING_SIZE` limits, and 30/128-byte identifiers), and live drift across **tables, columns, nullability, SQL types, primary keys, foreign keys, indexes, and check constraints** (read-only).

```powershell
# Offline check (CI-safe)
entity-warden doctor --project EntityWarden/EntityWarden.csproj

# Include runlist and snapshot LastScriptId validation
entity-warden doctor --runlist --project EntityWarden/EntityWarden.csproj

# Single registry + live DB check
entity-warden doctor --registry SalesRegistry --check-db --project EntityWarden/EntityWarden.csproj
```

Sample output:

```text
entity-warden doctor
Project: WebApi (PostgreSQL)  •  Mode: Live DB  •  Registries: 2

Dependency Injection Configuration:
  ✓ Services loaded from WebApi/WebApi.csproj (Program.cs)
  ✓ Migrator configured (Database: PostgreSQL, Naming: LowerSnakeCase)
  ✓ Database connection string and driver verified
  ✓ 2 registries wired: CoreRegistry, SalesRegistry

Registry: CoreRegistry: (6 entities, 41 columns)
  ✓ All 6 entities, 41 columns, 4 foreign keys, and 5 constraints are valid

Registry: SalesRegistry: (11 entities, 84 columns)
  ✓ All 11 entities, 84 columns, 9 foreign keys, and 7 constraints are valid

Migration Scripts:
  ✓ All entity changes are covered by migration scripts

Live Database:
  ✓ Connected to PostgreSQL 18.0 (db: app_dev, 8 ms)
  ✓ Migration history table '__entity_warden_migrations' verified (4 applied, 0 pending)
  ✓ Live database matches your migration scripts

──────────────────────────────────────────────────────────────────────────────
Summary: 9 passed, 0 warnings, 0 errors  (exit code 0)
```

### `generate`

Compares entity configurations against your latest per-registry JSON snapshots in `EntityWarden/Snapshots/` and generates safe-to-re-run SQL scripts under `EntityWarden/Scripts/`. Reports every generated script, snapshot create/update/rename, and `migration-runlist.jsonc` update (in both normal and `--dry-run` modes).

- **SQL-first `camelCase` snapshots**: Each registry gets its own `EntityWarden/Snapshots/<Registry>.json` (plus `_global.json` for PostgreSQL extensions/enums) with `snapshotVersion`, `dialect`, SQL DDL state, and `entityName`/`propertyName` anchors for automatic rename detection (omitting C#/EF runtime-only metadata and `null`/`false` noise). When no active snapshot exists yet, `generate` falls back to `EntityWarden/Snapshots/_baseline/<Registry>.json` (and `_baseline/_global.json`) created by `entity-warden ef baseline`.
- **Legacy EF guardrail**: If `EntityWarden/Scripts/_translated/` contains translated EF Core scripts and a target registry has neither an active snapshot nor a baseline snapshot, `generate` aborts with an error pointing to `entity-warden ef baseline` (pass `--force-initial` to override for a brand-new module with no legacy tables).
- **Registry rename & cross-registry move safety**: If you rename a registry class, `generate` detects the orphaned snapshot and interactively asks to rename it (or fails fast in `--ci` mode). Moving an entity from one registry to another in the same run aborts before writing any files so data is never dropped and recreated.

```powershell
entity-warden generate --name Initial --project EntityWarden/EntityWarden.csproj
entity-warden generate --name AddOrders --registry SalesRegistry --dry-run
entity-warden generate --name AddAuditColumns --all
```

Options: `--name <NAME>` (required), `-r|--registry <REGISTRY>` (repeatable), `--all`, `--ci`, `--non-interactive`, `--allow-empty`, `--dry-run`, `--force-initial`.

When a project has only one registered `IEntityRegistry`, it is selected automatically. When multiple registries exist and neither `--registry` nor `--all` is provided, an interactive searchable picker is shown (or an error listing available registries is returned in `--ci` / non-interactive terminals). `--allow-empty` requires a single target registry and cannot be combined with `--all` or multiple `--registry` values.

### `migrate`

Applies all pending SQL migration scripts inside a distributed lock (`pg_advisory_lock` / `DBMS_LOCK`). Verifies SHA-256 checksums of already-applied scripts first and fails fast if an applied script was edited on disk. Strict CLI option parsing is enabled across all commands—unknown or misspelled flags (such as `--step` instead of `--steps`) abort immediately before executing any work.

```powershell
entity-warden migrate --project EntityWarden/EntityWarden.csproj
entity-warden migrate --dry-run --sync-ef-history
entity-warden migrate --steps 1 --project EntityWarden/EntityWarden.csproj
entity-warden migrate --to 019ac0e8b3a27f1d9c4e5b2a1f8d3c01 --project EntityWarden/EntityWarden.csproj
```

Options: `--steps <COUNT>` (apply at most `COUNT` pending scripts and pause), `--to [SCRIPT_ID]` (apply pending scripts up to and including `SCRIPT_ID`; opens an interactive picker when omitted), `--dry-run`, `--sync-ef-history`, `--skip-permission-check` (bypass the automatic catalog permission preflight, e.g. in ephemeral integration-test containers), `--skip-data-check` (bypass the automatic live data safety preflight), `--ci`, `--non-interactive`.

Before executing statement #1 (or creating `__entity_warden_migrations`), `migrate` automatically runs two read-only preflight checks against pending scripts for both PostgreSQL and Oracle:

1. **Catalog Permission Preflight** (bypass with `--skip-permission-check`): aborts with copy-pasteable `GRANT` / `ALTER USER` hints if any required privilege is missing.
2. **Live Data Safety Preflight** (also runs on `migrate --dry-run`; bypass with `--skip-data-check`): runs short-circuiting (`EXISTS` / `ROWNUM = 1`, 5s timeout per probe) checks before any DDL runs for: (a) `ADD COLUMN ... NOT NULL` without `DEFAULT`/`GENERATED` on a non-empty table, (b) `SET NOT NULL` / `MODIFY ... NOT NULL` when `NULL` rows exist, (c) string length shrinks (`varchar`/`char`/`VARCHAR2`/`NVARCHAR2`) when longer values exist, (d) numeric narrowing (`bigint` -> `int` -> `smallint`, `numeric`/`NUMBER(p,s)`) when out-of-range values exist, and (e) `UNIQUE` constraint or unfiltered unique index additions when duplicate non-null values exist. Probes downgrade to yellow warnings if a scan times out after 5s or if an earlier `UPDATE`/`DELETE` in pending scripts modifies the same table.

#### Migration History Table Columns

Applied migrations are recorded in `__entity_warden_migrations` (schema configurable via `UseHistorySchema(schema)`), keyed by `script_id` so renaming a registry, folder, or script filename never causes re-execution:

| Column | PostgreSQL | Oracle | Description |
| :--- | :--- | :--- | :--- |
| `script_id` *(PK)* | `uuid NOT NULL` | `VARCHAR2(36) NOT NULL` | Unique UUIDv7 script ID from the filename prefix (stored without hyphens in Oracle) |
| `script_name` | `varchar(512) NOT NULL` | `NVARCHAR2(512) NOT NULL` | Relative path under the migrations directory (e.g., `SalesRegistry/019ac0..._20261126062500_initial.sql`) |
| `checksum_sha256` | `varchar(64) NOT NULL` | `VARCHAR2(64) NOT NULL` | Lowercase hex SHA-256 hash of the normalized SQL body (tamper detection) |
| `applied_at` | `timestamp with time zone NOT NULL DEFAULT now()` | `TIMESTAMP(7) WITH TIME ZONE DEFAULT SYSTIMESTAMP NOT NULL` | UTC timestamp recorded by the database |

#### How Checksum Verification (`checksum_sha256`) Works

`EntityWarden` guards against accidentally editing already-applied `.sql` files (which would silently cause fresh environments and existing production databases to diverge):

1. **On first apply (`entity-warden migrate`)**: The migrator strips any leading UTF-8 BOM, normalizes line endings (`\r\n` and `\r` -> `\n` so Windows and Linux Git checkouts produce the same hash), computes the lowercase hex SHA-256 hash of the SQL body, and stores it in `checksum_sha256` alongside `script_id`.
2. **Before any subsequent `entity-warden migrate`**: Every script on disk whose `script_id` already exists in the history table is re-hashed and compared against the stored `checksum_sha256`. If any applied script was modified on disk, `migrate` **aborts immediately before executing any pending scripts** and lists the tampered file(s).
3. **Read-only inspection (`status` & `doctor --check-db`)**: Both run the same comparison without modifying the database and report mismatches as `CHECKSUM MISMATCH` / `Error`.
4. **Resolving a mismatch**: Revert the edits to the already-applied `.sql` file and generate a new migration (`entity-warden generate --name <Name>`) for the new schema change instead.

### `undo`

Reverts recent dev-time migrations for a **required** target `--registry` (including `_global` or `_deferred`), executing each script's companion `.undo.sql` against the database (when applied), deleting the row from `__entity_warden_migrations`, restoring the registry snapshot via `EntityWarden/Snapshots/_undo/<id>.undo.json`, removing the script ID from `migration-runlist.jsonc`, and deleting the undone files. If neither `--steps` nor `--to` is specified, `--steps` defaults to `1`.

Requires `opt.AllowMigrationUndoIf(...)` to return `true` (fail-closed by default) and always prompts for interactive confirmation (defaults to `No`, blocked in `--ci` unless `--dry-run`). Uses `DbMigrator/.entity-warden-runtime-state/.undo.lock` for mutual exclusion and crash recovery via `--resume`. Long-running commands (`doctor`, `migrate`, `undo`, `ui`, etc.) render live progress spinners on `stderr` so `stdout` output (including `--json`) stays clean.

```bash
# Undo the last 2 migrations in SalesRegistry
entity-warden undo --registry SalesRegistry --steps 2

# Undo offline (skip database connection; revert local files, snapshots, and runlist only)
entity-warden undo --registry SalesRegistry --steps 1 --offline

# Undo all SalesRegistry migrations after a stable base script ID (before pulling another dev's branch)
entity-warden undo --registry SalesRegistry --to 019ac0e8b3a27f1d9c4e5b2a1f8d3c01

# Preview undo plan, DB status, warnings, and .undo.sql without modifying DB or files
entity-warden undo --registry SalesRegistry --steps 2 --dry-run

# Resume an interrupted undo recorded in DbMigrator/.entity-warden-runtime-state/.undo.lock
entity-warden undo --resume
```

### `repair`

Scans all applied migration scripts in effective runlist order, cancels out objects dropped by later scripts, checks every surviving object against the live database, and generates an **idempotent** repair SQL script under `EntityWarden/Scripts/_repairs/`.

Files in `EntityWarden/Scripts/_repairs/` are excluded from `migration-runlist.jsonc`, `status`, and `migrate`, and are never executed automatically.

```powershell
# Generate EntityWarden/Scripts/_repairs/{yyyyMMddHHmmss}_{hash8}.sql
entity-warden repair

# Include an optional label: EntityWarden/Scripts/_repairs/{yyyyMMddHHmmss}_RestoreOrdersFk_{hash8}.sql
entity-warden repair --name RestoreOrdersFk --registry SalesRegistry

# Preview generated idempotent SQL in the console without writing a file
entity-warden repair --dry-run
```

### `adapt`

Read-only **DB to C# Model Adaptation Report** treating the **live database as the source of truth**. Compares compiled entity registries against the live database and outputs copyable C# `public required` auto-properties and fluent configuration snippets for column type/nullability mismatches, unmapped DB columns, missing PKs/FKs/indexes/check constraints, and unmapped tables in the active schemas. When a live SQL type maps cleanly via an EF Core pre-defined value conversion (such as `DateOnly` -> `NVARCHAR2(10)` or `TimeSpan` -> `bigint`), `adapt` suggests `.HasConversion<T>()` alongside a commented `// If using the EF Core Bridge:` `ValueConverter` snippet, and emits `.IsUnicode(false)` / `.IsUnicode()` for Oracle `VARCHAR2` / `CLOB` / `CHAR` vs. `NVARCHAR2` / `NCLOB` columns.

In `entity-warden ui` (**Migrations -> Adapt**), you also get:
- **Searchable registry combobox** + **Scan Live DB**, single-select **Issue types** filter pills (**Type / Null Mismatch**, **Unmapped Columns**, **Foreign Keys**, **Indexes**, **Primary Keys**), **Collapse All / Expand All**, and a compact table view for the **Aligned** tab.
- **Copy All (Markdown)** / **Copy All (Text)** (top bar) and per-table **Copy Markdown** / **Copy Text** buttons that export structured DB-to-C# alignment changes in Markdown or plain text.
- **Unmapped Tables**: clickable list of unmapped live tables grouped by schema, with a purely DB-side inspector (columns, SQL types, nullability, PKs, FKs, indexes, and check constraints).
- **Case-Mismatch Detection**: detects tables, columns, and indexes whose live database names differ only in casing from the configured model, and emits exact `.ToTable(...)` / `.HasColumnName(...)` / `.HasDatabaseName(...)` alignment snippets.

```powershell
# Inspect all registries against the live database
entity-warden adapt

# Filter to one registry (interactive picker if omitted) and show only tables needing alignment
entity-warden adapt --registry SalesRegistry --only-issues

# Output machine-readable JSON
entity-warden adapt --json
```

### Script Naming Convention & `runlist`

Every generated `.sql` script (registry, `_global`, and `_deferred`) follows the uniform naming format:

```text
{guid_without_hyphens}_{yyyyMMddHHmmss}_{lower_snake_name}.sql
```

- **Script ID (`{guid_without_hyphens}`)**: 32-character lowercase hex UUIDv7 (`Guid.CreateVersion7().ToString("N")`) at the start of the filename. Because UUIDv7 is time-ordered, files sort chronologically in Git and File Explorer, and `entity-warden` identifies scripts directly from filenames without opening `.sql` files.
- **Timestamp (`{yyyyMMddHHmmss}`)**: UTC generation timestamp.
- **Normalized name (`{lower_snake_name}`)**: Migration names are normalized to `lower_snake_case` (spaces, hyphens, and PascalCase become `_`; e.g., `"Add Trading Type"` -> `add_trading_type`, `"AddedPat"` -> `added_pat`).
- **Translated EF Core migrations (`_translated/<DbContextName>/`)**: `{guid_without_hyphens}_{normalized_ef_migration_id}.sql` (grouped by `[DbContext(typeof(...))]`).

Script execution order is tracked in `EntityWarden/Scripts/migration-runlist.jsonc` as an array of 32-character lowercase hex GUIDs (without hyphens). To manually reorder a subset of scripts (such as `--allow-empty` data migrations), add an optional `EntityWarden/Scripts/migration-runlist.overrides.jsonc` containing arrays of 2 or more script IDs (supports `//` comments and trailing commas): See [Runlist & Execution Order Overrides](/migrator/runlist-and-overrides) for the full resolution algorithm, validation rules, and step-by-step walkthrough.

```jsonc
[
  [
    "019ac0e8b3a27f1d9c4e5b2a1f8d3c01", // add_note
    "019ac0e8b3a37f1d9c4e5b2a1f8d3c02", // custom_backfill
    "019ac0e8b3a47f1d9c4e5b2a1f8d3c03"  // drop_old_col
  ]
]
```

```powershell
# Print effective execution order (including override flags; optionally pass --recent <N>, --checksums, or --script <ID_OR_NAME>)
entity-warden runlist show --project EntityWarden/EntityWarden.csproj
entity-warden runlist show --project EntityWarden/EntityWarden.csproj --checksums --script changed_tbl_name

# Prefix any unprefixed .sql files with a 32-char UUIDv7 and update migration-runlist.jsonc
# (--prune also removes orphaned EntityWarden/Snapshots/_undo/<id>.undo.json files; --dry-run previews changes)
entity-warden runlist sync --project EntityWarden/EntityWarden.csproj
```

### `status`, `pending-scripts`, & `pending-model-changes`

- **`status`** inspects applied vs. pending migration scripts against the database history table, checks applied scripts for SHA-256 checksum mismatches (printing DB vs. disk hashes plus a dialect-aware `UPDATE` SQL snippet whenever a mismatch is detected; pass `--show-checksums` to show SHA-256 hashes for all scripts), and displays `Applied At (Local)` in 12-hour local PC time with each timestamp's UTC offset.
- **`pending-scripts`** lists `.sql` scripts in the runlist that have not yet been applied to the database (pass `--fail` to return exit code `1` in deploy/CD gates).
- **`pending-model-changes`** compares compiled C# entity registries against local `EntityWarden/Snapshots/*.json` **offline** (no database connection required) to catch forgotten `entity-warden generate` runs (pass `--fail` for PR CI gates and `--show-sql` to preview the SQL diff).

```powershell
# Table showing APPLIED / PENDING / CHECKSUM MISMATCH
entity-warden status --project EntityWarden/EntityWarden.csproj

# List unapplied SQL scripts (fail CI with exit code 1 if any are pending)
entity-warden pending-scripts --project EntityWarden/EntityWarden.csproj --fail

# Offline CI check: fail build if C# entity models changed without a generated migration
entity-warden pending-model-changes --no-build --project EntityWarden/EntityWarden.csproj --fail
```

### `ef translate-configs`

Translates EF Core `IEntityTypeConfiguration<T>` C# files into `IEntityConfiguration<T>` files without overwriting the originals. When `--output-path` is omitted, translated files are written into `<source-path>/TranslatedEfConfigs`. Namespaces are automatically rewritten to match the output directory (e.g., `...EntityConfigs` → `...EntityConfigs.TranslatedEfConfigs` or `...MigratorConfigs`) so translated files never collide with the original EF Core configs.

```powershell
entity-warden ef translate-configs --source-path Infrastructure/Configurations --dry-run
entity-warden ef translate-configs --source-path Infrastructure/Configurations --output-path Infrastructure/MigratorConfigs
entity-warden ef translate-configs --source-path Infrastructure/Configurations --namespace MyApp.Infrastructure.MigratorConfigs
```

Options: `--source-path <DIR>` (required), `--output-path <DIR>` (optional, defaults to `<source-path>/TranslatedEfConfigs`), `--namespace <NAMESPACE>` (optional root namespace override), `--no-attribute`, `--force`, `--dry-run`.

The translator also upgrades two common raw-SQL patterns to the type-safe `ISqlPredicateBuilder<TEntity>` (`expr => ...`) API when unambiguous, removing the now-unused local variable declarations automatically:
- Interpolated or concatenated `HasFilter(...)` expressions referencing `nameof(...)`-derived column locals (e.g., `HasFilter($"{processedAtUtc} IS NULL")` -> `HasFilter(expr => expr.Column(x => x.ProcessedAtUtc).IsNull())`), supporting `IS [NOT] NULL`, comparisons, `IN`/`NOT IN`, `BETWEEN`/`NOT BETWEEN`, `AND`, `OR`, and `NOT`. No-op `HasFilter(null)`, `HasFilter(default)`, and `HasFilter("")` calls (both chained and standalone) are stripped automatically because `EntityWarden` has no default unique-index filter.
- Legacy `SqlCheckConstraintGenerator` expressions inside `HasCheckConstraint(...)` / `ToTable(t => t.HasCheckConstraint(...))` (e.g., `cc.Or(cc.And(...))`, `SqlOperandType.Column`, and `SqlDataType.VarChar`/`Text` -> `.Length()`). Redundant `.ToString()` calls on non-string columns (`char`, enums, etc.) are stripped automatically by resolving entity property types across the nearest `.csproj` and its transitive `ProjectReference` graph (with namespace disambiguation, inherited base classes, and positional `record` parameters; when no `.csproj` exists, such as .NET 10 file-based apps, scanning stays strictly inside the source directory). Any unsupported raw SQL construct falls back safely to the original expression and preserves its local variables.
- Custom `.Metadata.*` calls (such as `builder.Metadata.Set...` or `propertyBuilder.Metadata.Set...`) are preserved with generated TODO/stub helpers so EF Core-specific metadata customizations are never silently lost during translation.

### `annotate-entities`

Annotates concrete top-level entity classes in a directory with `[Entity]` (default) or `[Entity<TGroup>]` when `--entity-group-name` is provided (skipping `abstract`, `static`, generic, and nested classes).

```powershell
# Built-in ungrouped [Entity]
entity-warden annotate-entities --directory Domain/Entities --dry-run

# Grouped [Entity<SalesGroup>] with its namespace
entity-warden annotate-entities --directory Modules/Sales/Domain/Entities --entity-group-name SalesGroup --entity-group-namespace MyApp.Sales.Domain

# Read-only stub entities
entity-warden annotate-entities --directory Modules/Sales/Domain/Entities/Ref --read-only
```

Options: `--directory <DIR>` (required), `--entity-group-name <NAME>` and `--entity-group-namespace <NAMESPACE>` (optional, must be provided together), `--read-only`, `--dry-run`.

### `ef translate-migrations` & `ef sync-history`

`ef translate-migrations` converts compiled EF Core `Migration` classes in `--source-path` 1-to-1 into idempotent SQL scripts under `EntityWarden/Scripts/_translated/<DbContextName>/` and appends them to `migration-runlist.jsonc`. Translate legacy migrations first—and in dependency order for multi-`DbContext` solutions—then review/fix any translated `.sql` files before running `ef sync-history` or `migrate`. `ef sync-history` auto-discovers `__EFMigrationsHistory` and `__ef_migrations_history` tables across all user schemas (matching both `MigrationId` and `migration_id`, or targeting a specific table with `--schema <SCHEMA>` / `--ef-history-table <NAME>`) and records matching `_translated` scripts as already applied in `__entity_warden_migrations` so existing databases won't re-run historical migrations.

```powershell
entity-warden ef translate-migrations --source-path WebApi/Migrations --project EntityWarden/EntityWarden.csproj
entity-warden ef translate-migrations --source-path WebApi/Migrations --project EntityWarden/EntityWarden.csproj --idempotent
entity-warden ef sync-history --project EntityWarden/EntityWarden.csproj --dry-run
```

### `ef baseline`

Captures offline baseline snapshots under `EntityWarden/Snapshots/_baseline/<Registry>.json` (and `_baseline/_global.json` when global objects exist) for projects migrated from EF Core, without emitting fake `.sql` files or modifying `migration-runlist.jsonc`. Builds the baseline from the last compiled EF Core `Migration.TargetModel` per `DbContext` found under `-s|--source-path <DIR>` so new C# tables or columns not yet in EF Core are excluded and picked up by `generate`. Subsequent `generate`, `pending-model-changes`, and `doctor` runs automatically fall back to `_baseline/` until a registry generates its first native migration. Undo patches for that first post-baseline migration keep `_baseline/` intact and never drop baseline tables.

```powershell
entity-warden ef baseline --source-path WebApi/Migrations
entity-warden ef baseline --source-path Modules/Sales/Migrations --registry SalesRegistry --force
entity-warden ef baseline --source-path WebApi/Migrations --dry-run
```

Options: `-s|--source-path <DIR>` (required; EF Core `Migrations/` folder to build baseline from compiled EF Core `Migration.TargetModel`), `-r|--registry <REGISTRY>` (repeatable; auto-selected when only one registry exists), `--force` (overwrite existing `_baseline/*.json` files; refused if an active `Snapshots/<Registry>.json` already exists), `--dry-run`.

### `sql migrator-user` & `sql crud-user`

Prints one-time DBA bootstrap SQL to stdout to create and grant either a dedicated global migrator user (`migrator-user`) or a zero-DDL global CRUD runtime user (`crud-user`) (no database connection or `--project` required).

```powershell
# Oracle migrator user: defaults to DB_MIGRATOR with a random 24-character secure password
entity-warden sql migrator-user --dialect oracle

# Oracle migrator user: custom user, password, and tablespace
entity-warden sql migrator-user --dialect oracle --user APP_MIGRATOR --password "StrongPass#2026" --tablespace APP_DATA

# Oracle runtime CRUD user (zero DDL): defaults to APP_USER with a random 24-character secure password
entity-warden sql crud-user --dialect oracle --user APP_USER
```

Options: `-d|--dialect <DIALECT>` (required; currently only `oracle` is supported), `-u|--user <USER>` (optional; defaults to `DB_MIGRATOR` for `migrator-user` and `APP_USER` for `crud-user`), `-p|--password <PASSWORD>` (optional; generates a random 24-character secure password when omitted), `-t|--tablespace <TABLESPACE>` (`migrator-user` only; Oracle default: `USERS`).

Validation rules: `--user` and `--tablespace` must be valid unquoted SQL identifiers (letters, digits, `_`, `$`, `#`, starting with a letter, max 128 characters), and `--password` cannot contain double quotes (`"`), control characters, or newlines so emitted Oracle `IDENTIFIED BY "..."` statements remain injection-safe.

### `sql idempotent`

Converts non-idempotent DDL statements (`CREATE`, `ADD`, `RENAME`, `DROP`) in a `.sql` file into idempotent PostgreSQL or Oracle SQL while preserving leading header comments, outer `BEGIN; ... COMMIT;` blocks, already-idempotent statements, and DML statements (flagged as manual review). Useful for hand-written `--allow-empty` scripts and legacy SQL files.

```powershell
# Print idempotent SQL to stdout
entity-warden sql idempotent --file EntityWarden/Scripts/Sales/01a2_custom.sql --dialect postgresql

# Write to a new file or overwrite an unapplied script in place
entity-warden sql idempotent --file script.sql --dialect oracle --output script.idempotent.sql
entity-warden sql idempotent --file EntityWarden/Scripts/Sales/01a2_custom.sql --dialect postgresql --in-place
```

Options: `-f|--file <PATH>` (required), `-d|--dialect <DIALECT>` (`postgresql` or `oracle`; default: `postgresql`), `-o|--output <PATH>` (write to file instead of stdout), `--in-place` (overwrite the input file directly; use only for pending/unapplied scripts). Also available in the browser UI under **Migrations -> Idempotent SQL**.
