# Migrating from EF Core

Move an existing EF Core codebase to `SharpPersistence.Migrator` in four explicit CLI steps without losing your migration history.

## Step 0 (Optional): Annotate Existing Entities

If your domain entities aren't yet marked with `[Entity]` (or `[Entity<TGroup>]`), annotate all concrete top-level entity classes in a folder in one pass:

```powershell
db-migrator annotate-entities --directory src/Domain/Entities --dry-run
```

## Step 1: Translate `IEntityTypeConfiguration<T>` Files

Run `ef translate-configs` on your configurations folder (this runs only when you invoke the command):

```powershell
# Preview first without modifying files
db-migrator ef translate-configs --source-path src/Infrastructure/Configurations --dry-run

# Write translated files into <source-path>/TranslatedEfConfigs (or pass --output-path for a custom folder)
db-migrator ef translate-configs --source-path src/Infrastructure/Configurations --output-path src/Infrastructure/MigratorConfigs
```

### What It Rewrites Automatically

* `IEntityTypeConfiguration<T>` -> `IEntityConfiguration<T>`, `EntityTypeBuilder<T>` -> `EntityBuilder<T>`, adds `sealed` and `[EntityConfiguration<T>]`
* `builder.ToTable("orders", "sales")` -> `builder.ToTable("orders").HasSchema("sales")`, and `builder.Metadata.HasSchema("sales")` / `SetSchema("sales")` -> `builder.HasSchema("sales")`
* `...Metadata.SetAnnotation(...)` and `...HasAnnotation(...)` -> `...SetAnnotation(...)` (on both entities and properties)
* Flattens `builder.ToTable("orders", t => { t.HasCheckConstraint(...); t.ExcludeFromMigrations(); })`
* Rewrites `HasOne<TPrincipal>().WithMany()/WithOne().HasForeignKey(...).HasConstraintName(...).OnDelete(DeleteBehavior.X)` -> `HasForeignKey(...).References<TPrincipal>(...).HasConstraintName(...).OnDelete(DbReferentialAction.X)` (chaining `.HasUniqueIndex()` for 1:1 `WithOne()` relationships)
* Automatically emits explicit `builder.HasIndex(...)` calls for uncovered many-to-one (`N:1`) foreign keys (skipping FKs already covered as the leading columns of `HasKey(...)` or an unfiltered `HasIndex(...)`, and skipping `WithOne()` 1:1 FKs which emit `.HasUniqueIndex()`) — because unlike EF Core, `SharpPersistence.Migrator` requires explicit `.HasIndex(...)` declarations for `N:1` foreign keys
* Separates top-level `;`-terminated statements inside `Configure(...)` with a clean blank line for readability
* Rewrites `HasMethod("gin")` -> `HasMethod(PostgresIndexMethod.Gin)`, `HasOperators(...)` -> `HasOperator(...)`, `cc.Case()` / `HasFilter(...)` interpolated `nameof(...)` expressions -> typed `expr => ...`, and strips redundant `.ToString()` on non-`string` properties
* Strips no-op `HasFilter(null)`, `HasFilter(default)`, and `HasFilter("")` calls (chained or standalone)
* Rewrites `HasIdentityOptions(...)` -> `HasIdentityOptions(new IdentityColumnOptions { ... })`
* Updates `using` directives and flags EF-only calls (`OwnsMany`, `HasData`, `HasTrigger`, etc.) with `// TODO(SharpPersistence.Migrator): ...` comments

## Step 2: Translate Existing EF Core Migrations to SQL

Translate existing EF Core C# migration files 1-to-1 into `DbMigrator/Scripts/_translated/<DbContextName>/` (grouped automatically by each migration's `[DbContext(typeof(...))]` attribute):

```powershell
db-migrator ef translate-migrations --source-path src/Modules/AccessControlModule/Migrations --project src/DbMigrator/DbMigrator.csproj
db-migrator ef translate-migrations --source-path src/Modules/SalesModule/Migrations --project src/DbMigrator/DbMigrator.csproj
```

::: important User Responsibilities for Legacy EF Migrations
* **Translate legacy scripts first:** Run `ef translate-migrations` at the very start of your migration to `SharpPersistence.Migrator`, before generating any new `SharpPersistence.Migrator` scripts.
* **Translate multi-`DbContext` projects in dependency order:** Each invocation appends to `db-migrator-runlist.jsonc` in order. It is your responsibility to run `ef translate-migrations` for parent/shared `DbContext` projects before dependent ones (and use `db-migrator-runlist.overrides.jsonc` + `db-migrator doctor --runlist` for any interleaved cross-`DbContext` dependencies).
* **Review and fix translated SQL before syncing or migrating:** Translating and verifying historical scripts is your responsibility. If any translated script contains skipped/custom EF operations (`-- Unsupported EF Core operation skipped`) or provider-specific quirks, edit the `.sql` file(s) under `DbMigrator/Scripts/_translated/<DbContextName>/` and verify them **before** running `ef sync-history` or `migrate` (since both lock in each file's SHA-256 checksum in `__db_migrator_logs`).
:::

## Step 3: Sync `__EFMigrationsHistory`

`ef sync-history` is a **one-time bridge for existing databases** so `SharpPersistence.Migrator` does not re-execute historical EF Core migrations that EF Core already applied.

### Why It's Needed

After Step 2, your historical migrations live as `.sql` files in `DbMigrator/Scripts/_translated/` and are listed in `db-migrator-runlist.jsonc`:

* **Brand-new empty databases** (fresh dev machines, CI test databases, new tenants) need those `_translated/*.sql` scripts to **actually run** during `db-migrator migrate` to build the schema from scratch.
* **Existing databases** (dev, staging, production) already have those tables and columns because EF Core ran them earlier and recorded their IDs in `__EFMigrationsHistory`—but `SharpPersistence.Migrator`'s own history table (`__db_migrator_logs`) is still empty. Without `ef sync-history`, `db-migrator migrate` would treat all `_translated/*.sql` scripts as pending and try to execute them again.

### What `ef sync-history` Does

1. **Auto-discovers EF Core history tables** across all user schemas (`__EFMigrationsHistory` and `__ef_migrations_history`, matching both `MigrationId` and `migration_id` columns—ideal for multi-schema modular monoliths).
2. **Matches each applied EF Core `MigrationId`** to the corresponding translated file in `DbMigrator/Scripts/_translated/<DbContextName>/`. If the same `MigrationId` exists in multiple `_translated/<DbContextName>/` folders, `ef sync-history` refuses to mark all of them applied blindly and asks you to pass `--schema` or `--ef-history-table` to disambiguate.
3. **Records each match in `__db_migrator_logs`** with its script ID and SHA-256 checksum **without executing any SQL**.

> **Config translator highlights (`ef translate-configs`):** Automatically rewrites legacy `SqlCheckConstraintGenerator` calls—including fluent `cc.Case().When(...).EndWithElse(...)` chains into type-safe `expr.If(...).Then(...)` / `expr.And` / `expr.Or` predicates—and strips redundant `.ToString()` calls inside `In`/`NotIn`/comparisons for non-`string` entity properties (such as `char` or enums) while preserving `.ToString()` on `string` columns.

Once synced, `db-migrator migrate` skips those historical `_translated/*.sql` scripts on that database and only executes new `SharpPersistence.Migrator` scripts going forward.

```powershell
# Preview which _translated scripts will be marked as applied (no DB writes)
db-migrator ef sync-history --project src/DbMigrator/DbMigrator.csproj --dry-run

# Sync EF Core history into __db_migrator_logs
db-migrator ef sync-history --project src/DbMigrator/DbMigrator.csproj

# Optional: restrict to a single schema or specify a custom EF Core history table name
db-migrator ef sync-history --project src/DbMigrator/DbMigrator.csproj --schema sales_module --ef-history-table custom_ef_history
```

Finally, run `db-migrator doctor --check-db` to confirm your translated configs, registries, and live database match, or run `db-migrator adapt` (or open **Migrations → Adapt** in `db-migrator ui`) whenever the live database is the source of truth and you need copyable C# property and fluent configuration snippets to align your entities with it.

## Step 4: Capture Offline Baseline Snapshots (`ef baseline`)

Capture an offline baseline snapshot for each registry before running `db-migrator generate`. Pass `--source-path` (`-s`) pointing to your EF Core `Migrations/` directory so the baseline is built directly from the last compiled EF Core `Migration.TargetModel` per `DbContext` (offline, no database connection). That way, any new C# entities, tables, or columns you added during migration are excluded from `_baseline/` and immediately emitted as a delta by `db-migrator generate`:

```powershell
# Recommended: build DbMigrator/Snapshots/_baseline/<Registry>.json from EF Core's last TargetModel
db-migrator ef baseline --source-path src/WebApi/Migrations --all

# Re-baseline a single registry (use --force to overwrite an existing _baseline/<Registry>.json)
db-migrator ef baseline --source-path src/WebApi/Migrations --registry AppEntityRegistry --force

# Or omit --source-path only when your compiled C# registries already match the legacy database 1-to-1
db-migrator ef baseline --all
```

In `--source-path` mode, `ef baseline` automatically merges `OwnsOne` and TPH shared tables without self-referencing ownership FKs, skips keyless/view-only types, writes a valid 0-table baseline for brand-new registries, matches renamed tables by entity name so `generate` emits `RENAME TABLE`, and prints warnings for any EF Core tables that do not match a C# registry.

When you run `db-migrator generate`, the differ automatically falls back to `DbMigrator/Snapshots/_baseline/<Registry>.json` and emits only the true delta (`ALTER TABLE`, `RENAME TABLE`, `RENAME CONSTRAINT`, and `CREATE TABLE` for new tables). If `DbMigrator/Scripts/_translated/` exists and a registry has neither a regular snapshot nor a baseline snapshot, `db-migrator generate` stops with a guardrail error until you run `db-migrator ef baseline` (or pass `--force-initial` for a brand-new module with no legacy tables).
