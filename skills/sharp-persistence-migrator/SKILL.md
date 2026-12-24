---
name: sharp-persistence-migrator
description: >-
  Configure C#-first database migrations, entity registries, fluent table/FK/index/check/exclusion
  builders, compile-time Roslyn entity discovery, EF Core model bridging, DbContext registry binding,
  and db-migrator CLI commands (including config and browser UI) for PostgreSQL and Oracle using
  SharpPersistence.Migrator.
---

# SharpPersistence.Migrator

Use `SharpPersistence.Migrator.PostgreSql` or `SharpPersistence.Migrator.Oracle` (which transitively include `SharpPersistence.Migrator`, plus `SharpPersistence.Migrator.EfCore.PostgreSql` or `SharpPersistence.Migrator.EfCore.Oracle` when bridging to `DbContext`) for C#-first schema definitions, idempotent SQL migration scripts, and compile-time entity discovery across PostgreSQL and Oracle.

## Dedicated Migrator Project Architecture

- **Single dedicated migrator console project** (e.g., `src/MyApp.DbMigrator`) - do **not** split into separate startup vs. destination projects or embed migration scripts in an application host unless explicitly requested.
- That migrator project declares `[assembly: EntityRegistryRoot]` (or `<EntityRegistryRoot>true</EntityRegistryRoot>`), configures `AddDbMigrator(...)` or `IDesignTimeDbMigratorFactory`, references all module assemblies, and owns `DbMigrator/` (`Scripts/` including `db-migrator-runlist.jsonc`, and `Snapshots/`).
- `db-migrator` targets this single project via `db-migrator-config.json` (`defaultProject`) or `--project <PATH>`.
- **PostgreSQL pooling & Oracle lock timeouts:** PostgreSQL migrations use session-level `pg_advisory_lock` and session timeouts (never use PgBouncer `pool_mode = transaction`; use a direct or session-pooled connection). `UseCommandTimeout` also governs Oracle `DBMS_LOCK.REQUEST` wait time (`<= 0` waits indefinitely).

## DI & Setup (`AddDbMigrator`)

```csharp
// AssemblyInfo.cs (place assembly-level attributes in AssemblyInfo.cs, not Program.cs)
using SharpPersistence.Migrator.Attributes;
[assembly: EntityRegistryRoot]

// Program.cs
using Npgsql;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Generated;

builder.Services.AddDbMigrator(opt =>
{
    // PostgreSQL (defaults: LowerSnakeCase, history table __db_migrator_logs in public)
    opt.UsePostgreSql(() => new NpgsqlConnection(connectionString))
        .HasPostgresExtension("btree_gist")
        .HasPostgresEnum<BookingStatus>("booking_status");

    // Or Oracle (defaults: UpperSnakeCase, Oracle19)
    // opt.UseOracle(() => new OracleConnection(connectionString)).WithCompatibility(OracleDbCompatibility.Oracle23);

    opt.UseHistorySchema("public")
        .UseNamingConvention(SqlIdentifierCase.LowerSnakeCase)
        .PluralizeTableNames()
        .MapTableNames(ctx =>
            ctx.SatisfiesType<ILookupEntity>() ? $"{ctx.NamingConvention.Transform("lk_")}{ctx.CurrentTableName}" : ctx.CurrentTableName)
        .ConfigureProperties<string>(ModelCreationPhase.BeforeEntityConfigClass, c => c.HasMaxLength(200))
        .ConfigureEntities(ModelCreationPhase.BeforeEntityConfigClass, m =>
        {
            m.Entity<ICreateTracking>(e =>
                e.HasForeignKey(x => x.CreatedByUserId)
                    .References<RefUser>(u => u.Id)
                    .OnDelete(DbReferentialAction.Restrict));
        })
        .ReplaceEntityTypes(r => r.Replace<RefUser, User>())
        .ConfigureSqlExpressionBuilder(expr => expr
            .UseDelimitedIdentifiers(true)
            .UseNestedColumnSeparator("_"))
        .AddGeneratedEntityRegistries();
});
```

- Implement `IDesignTimeDbMigratorFactory` (`ConfigureAsync`, optionally implementing `IAsyncDisposable` / `IDisposable` for cleanup such as Testcontainers) in class-library projects without `Program.cs`.
- Inject `IDbMigrator` at runtime (`CanConnectToDatabaseAsync(CancellationToken cancellationToken = default)`, `HasPendingMigrationAsync(CancellationToken cancellationToken = default)`, `MigrateAsync(MigrateOptions? options = null, CancellationToken cancellationToken = default)`, `UndoAsync(UndoOptions options, CancellationToken cancellationToken = default)`, `GetStatusAsync(CancellationToken cancellationToken = default)`, `GetPendingMigrationsAsync(CancellationToken cancellationToken = default)`, `GetAppliedMigrationsAsync(CancellationToken cancellationToken = default)`, `EnsureHistoryTableAsync(CancellationToken cancellationToken = default)`), and check `DbMigratorState.IsDesignTime` (equivalent to `EF.IsDesignTime`) to skip runtime migrations during `db-migrator` CLI bootstrapping.

## Entity Registries & Fluent Builders

```csharp
[EntityConfiguration<Booking>]
public sealed class BookingConfiguration : IEntityConfiguration<Booking>
{
    public void Configure(EntityBuilder<Booking> builder)
    {
        builder.ToTable("bookings")
            .HasSchema("sales")
            .IsUnlogged()
            .UseTablespace("fast_ssd")
            .HasStorageParameter(PostgresStorageParameter.Fillfactor, 85);

        builder.HasKey(x => x.Id).HasName("pk_bookings");
        builder.Property(x => x.Code).HasMaxLength(32).IsRequired();
        builder.Property(x => x.Total)
            .HasPrecision(18, 2)
            .HasComputedColumnSql(expr => expr.Column(x => x.Amount).Math().Plus(x => x.Tax))
            .IsStored();
        builder.Ignore(x => x.ComputedLabel);

        builder.HasForeignKey(x => x.CustomerId)
            .References<Customer>(c => c.Id)
            .HasConstraintName("fk_bookings_customers_customer_id")
            .OnDelete(DbReferentialAction.Restrict);

        // 1-to-1 FK with unique index (auto-named uq_{table}_{cols}, or pass an explicit name to HasUniqueIndex("...")); use .IsCircular() to defer cycles to _deferred/
        builder.HasForeignKey(x => x.InvoiceId)
            .References<Invoice>(i => i.Id)
            .HasUniqueIndex();

        builder.HasIndex(x => x.CustomerId)
            .HasDatabaseName("ix_bookings_customer_id")
            .HasFilter(expr => expr.Column(x => x.IsCancelled).EqualTo(false))
            .IncludeProperties(x => x.Amount);

        builder.HasCheckConstraint("ck_bookings_amount",
            cc => cc.Column(x => x.Amount).GreaterThan(0m));

        builder.HasExclusionConstraint("excl_bookings_room_slot")
            .HasMethod(PostgresIndexMethod.Gist)
            .WithElement(x => x.RoomId, PostgresExclusionOperator.Equals)
            .WithRange(x => x.StartsAt, x => x.EndsAt, PostgresExclusionOperator.Overlaps, PostgresRangeBounds.InclusiveLowerExclusiveUpper);
    }
}

[EntityRegistry]
public sealed partial class SalesRegistry : IEntityRegistry
{
    public void Configure(IEntityRegistryBuilder registry)
    {
        registry.HasDefaultSchema("sales");
        registry.HasSequence<long>("booking_seq").StartsAt(1000).IncrementsBy(1);
    }
}
```

- Always keep `[EntityRegistry]` classes `sealed partial`, implementing `IEntityRegistry` (`public void Configure(IEntityRegistryBuilder registry)` is optional; empty registries can be a single line `public sealed partial class SalesRegistry : IEntityRegistry;`).
- Always use `HasForeignKey(...).References<TPrincipal>(...)` (do not use `HasOne`). Chain `.HasIndex()` / `.HasIndex("custom_name")` directly on the FK for a covering index (`ix_*`), or `.HasUniqueIndex()` / `.HasUniqueIndex("custom_name")` for 1-to-1 relationships (`uq_*`).
- **Index creation is explicit (not automatic like EF Core):** `SharpPersistence.Migrator` does **not** auto-create indexes on foreign keys. Chain `.HasIndex()` / `.HasIndex("custom_name")` on `HasForeignKey(...)` (or call `builder.HasIndex(...)`) whenever you want an index on the FK columns (especially on Oracle to avoid parent-table locks).
- Use `OwnsOne(x => x.Nav, a => ...)` for inline table-split owned value objects (supports `Property`, `Ignore`, `HasIndex`, and nested `OwnsOne`; nullable navigations automatically make all owned columns nullable and reject `.IsRequired()`).
- Use `IsUnique()`, `HasDatabaseName(...)` on `IndexBuilder`, `IsDescending(...)` for per-column sort order, and `HasName(...)` on `KeyBuilder`.
- Common entity/column/sequence/options APIs: `ExcludeFromMigrations()` (read-only/external tables), `HasPreviousTableName(...)` & `HasPreviousColumnName(...)` (explicit rename hints), `HasColumnName(...)`, `HasColumnOrder(int)` (explicit `CREATE TABLE` column position), `HasColumnType(...)`, `HasComment(...)`, `HasDefaultValueSql(...)`, `IsUnicode(...)`, `ValueGeneratedOnAdd()` / `ValueGeneratedOnAddOrUpdate()` / `ValueGeneratedNever()`, `IsRowVersion()` (auto-maps `uint` properties to PostgreSQL `xmin` system column), `SetAnnotation(key, value)`, `WithExpression(...)` (exclusion constraint expression elements), sequence bounds (`HasMin(...)`, `HasMax(...)`, `IsCyclic(...)`), and `DbMigratorOptionsBuilder.UseCommandTimeout(...)`.
- **Deterministic `CREATE TABLE` column order**: Columns are ordered in 5 tiers: (1) explicit `.HasColumnOrder(int)` ascending, (2) primary key columns in `HasKey(...)` order, (3) non-PK CLR properties on the derived class in declaration order (`MetadataToken`) with owned-navigation columns inline, (4) base-class properties walking up the inheritance chain, and (5) shadow properties alphabetically.
- **EF Core runtime-only extensions (`SharpPersistence.Migrator.EfCore`):** Use `.Ef` on `ColumnBuilder` / `ColumnBuilder<T>` (`col.Ef.HasSentinel(true)`, `col.Ef.IsConcurrencyToken()`, chainable without lambdas) and on `EntityBuilder<T>` (`builder.Ef.HasQueryFilter(e => !e.IsDeleted)`, `builder.Ef.HasQueryFilter("Tenant", ...)`). These are `[JsonIgnore]` runtime settings with zero SQL DDL or snapshot impact.
- Use `HasFunctionalIndex("ix_name", expr => ...)` (single expression) or `HasFunctionalIndex("ix_name", ix => { ix.Column(...); ix.Expression(...).Descending().HasOperator(...); })` (mixed columns + expressions) for PostgreSQL expression indexes and Oracle function-based indexes (skipped by EF Core bridge; verified by name + uniqueness in `doctor --check-db`).
- **Zero-downtime & PostgreSQL fluent extensions (`SharpPersistence.Migrator.PostgreSql`):**
  - `.HasFilter(string?)` / `.HasFilter(expr => ...)` on `IndexBuilder` / `FunctionalIndexBuilder` is PostgreSQL-only (requires `SharpPersistence.Migrator.PostgreSql`; on Oracle, use `HasFunctionalIndex` with `Case().When(...).Then(...).End()`). Installing both `SharpPersistence.Migrator.PostgreSql` and `SharpPersistence.Migrator.Oracle` in the same project fails build with `SPM099` unless `<SharpPersistenceAllowMultipleDialects>true</SharpPersistenceAllowMultipleDialects>` is explicitly set.
  - `.IsCreatedConcurrently()` on `IndexBuilder` emits PostgreSQL `CREATE INDEX CONCURRENTLY` after `COMMIT;` (ignored in snapshots); `.UseConcurrentIndexDropStrategy()` on `EntityBuilder<TEntity>` (entity-level, `[JsonIgnore]`) and `.IsDroppedConcurrently()` on `IndexBuilder` (index-level, persisted in snapshot when `true`) emit `DROP INDEX CONCURRENTLY IF EXISTS` before `BEGIN;`.
  - `.AreNullsDistinct(false)` on unique `IndexBuilder` emits PostgreSQL 15+ `NULLS NOT DISTINCT`.
  - `.OnAlterCastDirectly()` / `.OnAlterCastUsing(c => c.Trim().NullIfEmpty().Coalesce(...) | c.FromUnixEpoch() | c.Expression(...))` on `ColumnBuilder` emits PostgreSQL `ALTER COLUMN ... TYPE ... USING ...` during column type changes.
  - `.ValidateExistingRows(false)` on `ForeignKeyBuilder`, `CheckConstraintBuilder`, and required `ColumnBuilder` emits two-phase `NOT VALID` / `VALIDATE CONSTRAINT` (PostgreSQL; `NOT NULL ... NOT VALID` requires PG 18+) or `ENABLE NOVALIDATE` / `ENABLE VALIDATE` (Oracle).
  - `opt.ConfigureMigrationExecution(exec => exec.WithLockWaitTimeout(...).WithStatementTimeout(...).WithMaxLockRetries(3).WithInitialRetryDelay(...))` configures PostgreSQL `lock_timeout`/`statement_timeout` (bypassing `statement_timeout` on `CONCURRENTLY` ops) and Oracle `DDL_LOCK_TIMEOUT`, with exponential backoff + jitter retries on PG `55P03` and Oracle `ORA-00054` / `ORA-04021` / `ORA-30006`.

## Global Conventions & Entity Replacements

- Use `ConfigureEntities(ModelCreationPhase.BeforeEntityConfigClass, m => ...)` / `ConfigureEntities(ModelCreationPhase.AfterEntityConfigClass, m => ...)` and `ConfigureProperties<T>(ModelCreationPhase.BeforeEntityConfigClass, c => ...)` / `ConfigureProperties<T>(ModelCreationPhase.AfterEntityConfigClass, c => ...)` on either `DbMigratorOptionsBuilder` (global) or `IEntityRegistryBuilder` (registry-scoped, overriding global property defaults for that registry). Inside `ConfigureEntities`, narrow with `m.Entity<T>(e => ...)` or `m.SatisfiesType<T>()`, skip read-only/excluded entities with `m.IsExcludedFromMigrations`, or inspect via `m.ClrType`, `m.Properties`, `m.FindProperty(...)`, and `GetAnnotation<T>` / `TryGetAnnotation<T>` / `HasAnnotation`. `BeforeEntityConfigClass` runs before `IEntityConfiguration<T>` (overridable defaults); `AfterEntityConfigClass` runs after `IEntityConfiguration<T>` (reads per-entity annotations). Registering the same check constraint name twice in the same rule callback (same phase rule) throws `InvalidOperationException`.
- Use `MapTableNames(Func<TableNameContext, string>)` (composable `ctx => ...` with `EntityType`, `CurrentTableName`, `SchemaName`, `NamingConvention`, `SatisfiesType`; format names via `ctx.NamingConvention.Transform(...)`) for custom table prefixes (e.g., `lk_` for lookup entities).
- `EntityBuilder<T>` and `EntityBuilder` expose `NamingConvention`, `SqlIdentifierCase.Transform(string)`, and `SatisfiesType<T>()` / `SatisfiesType(Type)` (closed or open-generic). Format explicit table, key, index, and column names via `e.NamingConvention.Transform(...)` instead of hardcoding case, and prefer `nameof(...)` when the property exists on the class (e.g., `e.HasKey(x => x.Id).HasName(e.NamingConvention.Transform("PkRefDataH"))`, `e.Property(x => x.Code).HasColumnName(e.NamingConvention.Transform(nameof(RefData.Code)))`).
- Point external FKs to local `Ref*` types (`[Entity(ReadOnly = true)]` + `References<RefUser>(u => u.Id)`) and declare `[ReplaceEntity<RefUser, User>]` on the owning `[EntityRegistry]` (which auto-emits `ReplaceEntityTypes(...)` in `AddGeneratedEntityRegistries()` and omits `RefUser` from `[BindEntityRegistry]` `DbContext`s that also bind `User`), or call `ReplaceEntityTypes(r => r.Replace<RefUser, User>())` directly in the startup project, so registries sort accurately and FKs target the owning table without leaking domain entities across assemblies. When a consumer `DbContext` also needs to query a replaced twin (`Set<RefUser>()`), declare `public IQueryable<RefUser> RefUsers => Set<RefUser>().AsNoTracking();` (or `DbSet<RefUser>`) directly on the `partial DbContext`: `DbContextBindingGenerator` includes it in `includedEntityTypes` automatically, and the EF Core bridge maps only its declared properties onto the owning table (`HasNoKey()` if the PK is omitted).

## Compile-Time Discovery Attributes & Diagnostics

- **Domain (`SharpPersistence.Abstractions`):** `[Entity]` (default ungrouped) and `[Entity<TGroup>]` where `TGroup : struct, IEntityGroup` (e.g., `public readonly record struct SalesGroup : IEntityGroup;`) - both support `ReadOnly = true` to auto-exclude stub/view entities from migrations; `[assembly: DisableEntityDiscovery]` (or `<DisableEntityDiscovery>true</DisableEntityDiscovery>`).
- **Migrator (`SharpPersistence.Migrator`):** `[EntityRegistry]`, `[EntityRegistry<TGroup>]` (`Configure(IEntityRegistryBuilder)` is optional - empty registries can be a single line `public sealed partial class SalesRegistry : IEntityRegistry;`), `[ReplaceEntity<TStub, TOwner>]` (on the owning `[EntityRegistry]`; auto-emits `ReplaceEntityTypes(...)` in `AddGeneratedEntityRegistries()` and omits `TStub` on any `[BindEntityRegistry]` `DbContext` that binds `TOwner`), `[EntityConfiguration<TEntity>]`, `[assembly: EntityRegistryRoot]` (or `<EntityRegistryRoot>true</EntityRegistryRoot>`).
- **Diagnostics:**
  - `SPM001`-`SPM003`, `SPM005`-`SPM007`: registry/configuration declaration (including duplicate `[EntityRegistry]` attributes), duplicate config, duplicate entity across registries, non-public entity/marker (including generic type arguments), orphan config warning (`SPM006` ships in `SharpPersistence.Abstractions`).
  - `SPM008`-`SPM013`: `[BindEntityRegistry<TRegistry>]` / `[EntityRegistryItem<TEntity>]` validation (`sealed partial DbContext`, `SPM009` invalid `Exclude`+`ReadOnly`/`Pluralize` combination, duplicate bindings/items, unknown item, property collision, `DbMigratorModel`/`ApplyDatabaseModelForPostgreSql`/`ApplyDatabaseModelForOracle` wiring). Most `SPM` diagnostics include bundled IDE Roslyn CodeFixes.
  - `SPM014`: `.IsRequired()` inside an optional `OwnsOne(...)`.
  - `SPM015`: invalid `[ReplaceEntity<TStub, TOwner>]` or `ReplaceEntityTypes(...)` mapping (self-replacement, `ReadOnly = true` target, `TOwner` not belonging to the declaring `[EntityRegistry]`, conflicting owners, inaccessible types, or replacement cycles).
  - `SPM016`: concrete entity type referenced in `[EntityRegistry]` `Configure(...)` (`registry.Map<T>()` or `m.Entity<T>(...)` inside `registry.ConfigureEntities(...)`) does not belong to that registry.
  - `SPM017`: `[BindEntityRegistry<TRegistry>]` cannot auto-generate `OnModelCreating` because neither (or both) `SharpPersistence.Migrator.EfCore.PostgreSql` and `SharpPersistence.Migrator.EfCore.Oracle` are referenced.

## EF Core Bridge & `DbContext` Registry Binding (`SharpPersistence.Migrator.EfCore.PostgreSql` / `.Oracle`)

- Install `SharpPersistence.Migrator.EfCore.PostgreSql` (PostgreSQL) or `SharpPersistence.Migrator.EfCore.Oracle` (Oracle); both transitively reference `SharpPersistence.Migrator.EfCore` and configure provider-native identity columns (`UseIdentityByDefaultColumn`/`UseIdentityAlwaysColumn`/`HasIdentityOptions` on PostgreSQL; `UseIdentityColumn` on Oracle).
- **`DbMigratorModel` & `DbMigratorModel.Build(...)`:** `AddDbMigrator(...)` registers the compiled `DbMigratorModel` singleton in DI. Outside DI (e.g., unit tests or standalone tools), build one directly via `var model = DbMigratorModel.Build(opt => opt.UsePostgreSql(...).AddGeneratedEntityRegistries());`.
- Manual wiring: inject `DbMigratorModel` into `DbContext` and call `modelBuilder.ApplyDatabaseModelForPostgreSql(model);` or `modelBuilder.ApplyDatabaseModelForOracle(model);` in `OnModelCreating`.
- Source-generated wiring: decorate a `sealed partial` `DbContext` with `[BindEntityRegistry<TRegistry>]` to generate `DbSet<T>` / `IQueryable<T>` properties, a single non-nullable `(DbContextOptions<TContext>, DbMigratorModel)` constructor (compatible with both `AddDbContext<T>()` and `AddDbContextPool<T>()`, skipped if you declare your own), and `OnModelCreating` calling `modelBuilder.ApplyDatabaseModelForPostgreSql(...)` or `modelBuilder.ApplyDatabaseModelForOracle(...)` (auto-detected from the referenced provider package) + `partial void OnModelCreatingPartial(ModelBuilder modelBuilder)`:

```csharp
[BindEntityRegistry<SalesRegistry>]
[BindEntityRegistry<IdentityRegistry>(ReadOnly = true)] // generates IQueryable<T> (.AsNoTracking())
[EntityRegistryItem<AuditLog>(Exclude = true)]
public sealed partial class SalesDbContext : DbContext
{
    // Optional hook that runs right after modelBuilder.ApplyDatabaseModelForPostgreSql(...) / ApplyDatabaseModelForOracle(...)
    partial void OnModelCreatingPartial(ModelBuilder modelBuilder)
    {
    }
}
```

- `HasConversion<TProvider>()` and `HasConversion(Type)` are built into `ColumnBuilder` (`SharpPersistence.Migrator`); use `SharpPersistence.Migrator.EfCore`'s `.HasConversion(ValueConverter)` when you need a custom EF Core `ValueConverter` at runtime.
- Identity columns: configure `UseIdentityByDefaultColumn()`, `UseIdentityAlwaysColumn()`, and `HasIdentityOptions(new IdentityColumnOptions { StartValue = ..., IncrementBy = ..., MinValue = ..., MaxValue = ..., Cyclic = ..., NumbersToCache = ... })` on `Property(...)`. Get-only properties (`public long Id { get; }`) are ignored by convention like EF Core, and mapped when explicitly referenced via `HasKey(...)` or `Property(...)`.

## Script Naming Convention, Runlist & History Table

- **Public constants (`DbMigratorConsts`)**: All fixed convention names and paths are exposed on `SharpPersistence.Migrator.DbMigratorConsts` (`HistoryTableName`, `BaseDirectory`, `ScriptsDirectoryName`, `RepairsDirectoryName`, `SnapshotsDirectoryName`, `BaselineSnapshotsDirectoryName`, `RuntimeStateDirectoryName`, `ScriptsDirectory`, `RepairsDirectory`, `SnapshotsDirectory`, `RunlistFileName`, `RunlistOverridesFileName`, `UndoScriptSuffix`, `UndoSnapshotsDirectoryName`, `UndoLockFileName`, `IoTrxLockFileName`, `IoTrxBackupDirectoryName`, `UndoNotSupportedMarker`, `UndoCorrelationPrefix`).
- **Dev-time Undo Migrations (`AllowMigrationUndoIf` & `db-migrator undo`)**: `generate` automatically creates side-by-side idempotent `*.undo.sql` scripts (excluded from publish output) and alphabetically-sorted `DbMigrator/Snapshots/_undo/<id>.undo.json` reverse patches (including `previousLastScriptId`). When a valid forward operation cannot be reversed automatically (e.g., Oracle `DROP IDENTITY`), `generate` preserves reversible undo statements and links each irreversible statement with a 32-char UUIDv7 comment (`-- undo: <uuidv7>` in UP `.sql`, `-- UNDO_NOT_SUPPORTED_OR_DETERMINISTIC` + `-- undo: <uuidv7>` in `.undo.sql`). `db-migrator undo` unconditionally blocks while `-- UNDO_NOT_SUPPORTED_OR_DETERMINISTIC` remains in `.undo.sql` (protecting against Oracle partial DDL auto-commits). Undo is fail-closed by default - enable with `opt.AllowMigrationUndoIf(() => ...)` (or `opt.AllowMigrationUndoIf(sp => ...)`). Always scoped to a required `--registry` (or `--resume` from `DbMigrator/.db-migrator-runtime-state/.undo.lock`), with interactive Spectre.Console confirmation, snapshot checksum drift checks, hand-edited SQL warnings, overrides reference checks, and cross-module dependency blocking.
- **Crash-Proof Disk Transactions (`.io-trx.lock`) & Snapshot `lastScriptId`**: Every per-registry snapshot (`DbMigrator/Snapshots/<Registry>.json`) and `_global.json` records a top-level `"lastScriptId"` right before `"tables"` (forcing a Git merge conflict when two branches edit the same registry, while `doctor` flags invalid/dangling/cross-registry IDs as `Error` and behind IDs in base runlist order as `Warning`; `runlist sync --prune` warns without silently overwriting `lastScriptId`). File-mutating commands (`generate`, `runlist sync`, `ef translate-migrations`) compute outputs in memory and commit disk writes through `FileOperationJournal` (`DbMigrator/.db-migrator-runtime-state/.io-trx.lock` + `.io-trx.bak/` + workspace mutex); any interrupted transaction is automatically rolled back on the next `generate`, `migrate`, `undo`, or `runlist sync` run.
- **Convention folders (`DbMigrator/`)**: Generated SQL scripts and runlists always live in `DbMigrator/Scripts/`, and `camelCase` SQL-first per-registry JSON snapshots (`snapshotVersion`, `dialect`, SQL DDL + `entityName`/`propertyName` rename anchors, sorted deterministically) live in `DbMigrator/Snapshots/`. `generate` interactively prompts to rename orphaned snapshots on registry renames (failing fast in `--ci`), aborts on cross-registry table moves before writing files, and reports all script/snapshot/runlist side effects in both real and `--dry-run` modes.
- **Script filenames**: Every generated `.sql` file (registry, `_global` for `CREATE`/`ALTER` extensions and enums, and `_deferred` for circular FKs and `DROP EXTENSION`/`DROP TYPE`) uses `{guid_without_hyphens}_{yyyyMMddHHmmss}_{lower_snake_name}.sql` (e.g., `019ac0e8b3a27f1d9c4e5b2a1f8d3c01_20261126062500_add_trading_type.sql`).
  - Prefix is a 32-char lowercase hex UUIDv7 (`Guid.CreateVersion7().ToString("N")`) with no hyphens, so files sort chronologically and script IDs are read directly from filenames without opening `.sql` files.
  - Migration names are normalized to `lower_snake_case` (spaces, hyphens, and PascalCase become `_`).
  - Translated EF Core scripts in `_translated/` use `{guid_without_hyphens}_{normalized_ef_migration_id}.sql`.
- **Runlist (`db-migrator-runlist.jsonc` & `db-migrator-runlist.overrides.jsonc`)**: Stores script IDs as 32-char lowercase hex GUID strings without hyphens. To override execution order (e.g., inserting an `--allow-empty` backfill between expand/contract scripts or fixing parallel branch order), create `DbMigrator/Scripts/db-migrator-runlist.overrides.jsonc` as a JSONC array of ordered GUID sequences (`string[][]`, min 2 existing script IDs per sequence, `//` comments and trailing commas allowed). Effective order is resolved via deterministic topological sort (enforcing override edges strictly while preserving base runlist order for unconstrained scripts, failing fast on cycles/missing/duplicate IDs, and warning in `doctor --check-db` if an unapplied script precedes an already-applied script); `generate` and `runlist sync` never overwrite `db-migrator-runlist.overrides.jsonc`.
- **History table columns** (`__db_migrator_logs`, schema configurable via `UseHistorySchema(schema)`):
  - `script_id` *(PK)*: `uuid NOT NULL` (PostgreSQL) / `VARCHAR2(36) NOT NULL` (Oracle, 32-char hex without hyphens) - identifies scripts independently of registry/folder/filename renames.
  - `script_name`: `varchar(512) NOT NULL` (PostgreSQL) / `NVARCHAR2(512) NOT NULL` (Oracle) - informational relative path under the migrations directory.
  - `checksum_sha256`: `varchar(64) NOT NULL` (PostgreSQL & Oracle) - lowercase hex SHA-256 of the normalized SQL body for tamper detection.
  - `applied_at`: `timestamp with time zone NOT NULL DEFAULT now()` (PostgreSQL) / `TIMESTAMP(7) WITH TIME ZONE DEFAULT SYSTIMESTAMP NOT NULL` (Oracle).

## `db-migrator` CLI Commands

- **Global flags & MSBuild**: pass `--project <PATH>`, `--no-build`, `--ci` (`--non-interactive`), `--verbose` (or `DB_MIGRATOR_VERBOSE=1`), or `--ignore-version-mismatch` (or `DB_MIGRATOR_IGNORE_VERSION_MISMATCH=1` to bypass `CliVersionGuard`). Common short aliases: `-g` (`--generate`), `-s` (`--source-path`), `-o` (`--output-path`), `-f` (`--force`), `-p` (`--port` / `--password`), `-d` (`--dialect` / `--directory`), `-r` (`--registry`). MSBuild automatically copies `DbMigrator/Scripts/**/*.sql` (excluding `*.undo.sql`) and runlists unless `<SharpPersistenceAutoCopyMigrationScripts>false</SharpPersistenceAutoCopyMigrationScripts>` is set.
- `db-migrator config --generate | --set-default [PATH] | --show` - scans the solution and writes, updates (interactive picker if path omitted), or inspects `db-migrator-config.json`.
- `db-migrator ui [--port <PORT>] [--no-open]` (default port `5077`, auto-probing `5077`-`5087` if busy) - launches the local read-only browser UI with a light/dark theme toggle, Doctor Markdown/text copy exports, Oracle **Invalid Routines** panel (`InvalidRoutinesPanel` via `OracleInvalidRoutineReader`), ERD table/entity search box (for 30k-40k class schemas), Entities explorer, Dependencies graph, Migrations (**Runlist**, **Pending Model Changes**, **Repair**, **Adapt**, **Idempotent SQL**), and `Ctrl/Cmd+K` search.
- `db-migrator sql migrator-user --dialect oracle [--user <USER>] [--password <PASSWORD>] [--tablespace <TS>]` & `db-migrator sql crud-user --dialect oracle [--user <USER>] [--password <PASSWORD>]` - prints one-time DBA bootstrap SQL to stdout (validates `--user`/`--tablespace` as safe unquoted SQL identifiers and rejects `"`/control chars/newlines in `--password`).
- `db-migrator sql idempotent -f|--file <PATH> [-d|--dialect postgresql|oracle] [-o|--output <PATH> | --in-place]` - converts raw PostgreSQL or Oracle DDL scripts (including hand-written `--allow-empty` scripts) into idempotent SQL while preserving comment headers and outer `BEGIN; ... COMMIT;` blocks, passing through already-idempotent and DML statements, and warning on `CONCURRENTLY` inside a transaction.
- `db-migrator doctor [--registry [Name]] [--check-db] [--runlist]` - validates DI wiring, entity configs, FK types, cross-registry collisions, runlist/override integrity, SQL DDL dependencies, and migration script coverage; with `--check-db`, also verifies live DB connectivity, `__db_migrator_logs`, user permissions, server version compatibility, live schema drift, and on Oracle `INVALID` PL/SQL routines (`OracleInvalidRoutineReader`).
- `db-migrator generate --name <Name> [--registry <Name>]... [--all] [--dry-run] [--ci] [--allow-empty] [--force-initial]` - generates idempotent SQL scripts named `{guidN}_{timestamp}_{lower_snake_name}.sql` and appends their 32-char GUIDs to `db-migrator-runlist.jsonc`. Falls back to `DbMigrator/Snapshots/_baseline/<Registry>.json` when no active snapshot exists; aborts if `Scripts/_translated/` exists without a baseline unless `--force-initial` is passed.
- `db-migrator runlist show [--recent <N>] [--checksums] [--script <ID_OR_NAME>]` & `db-migrator runlist sync [--prune] [--dry-run]` - inspects effective execution order (optionally computing normalized SHA-256 checksums and dialect-aware `UPDATE` SQL offline for matching scripts) or prefixes unprefixed `.sql` files with a 32-char UUIDv7 and repairs `db-migrator-runlist.jsonc`.
- `db-migrator migrate [--steps <COUNT> | --to [SCRIPT_ID]] [--dry-run] [--sync-ef-history] [--skip-permission-check] [--skip-data-check]` - runs catalog permission preflight and 5-check live data safety preflight (NOT NULL without DEFAULT, SET/MODIFY NOT NULL, string shrink, numeric narrowing, UNIQUE duplicates; also runs on `--dry-run`, 5s timeout per probe), then applies pending scripts under distributed lock (interactive picker if `--to` value is omitted).
- `db-migrator undo [--registry <Name>] [--steps <N> | --to [SCRIPT_ID]] [--dry-run] [--offline]` / `db-migrator undo --resume [--offline]` - interactive dev-time undo (requires `AllowMigrationUndoIf(...)`; prompts for registry/target when omitted interactively; `--offline` skips DB connectivity and reverts local files, snapshots, and runlist only; `_translated` legacy EF Core scripts are excluded from undo).
- `db-migrator repair [--name <Name>] [--registry [Name]] [--dry-run]` - scans applied migration scripts in effective runlist order against the live database (re-keying renamed objects instead of dropping them) and writes an idempotent repair SQL script to `DbMigrator/Scripts/_repairs/`.
- `db-migrator adapt [--registry [Name]] [--only-issues] [--json]` - read-only DB-to-C# adaptation report including case-mismatch detection (`.ToTable`/`.HasColumnName`/`.HasDatabaseName` snippets), unmapped columns/tables, and Markdown/text exports.
- `db-migrator status [--show-checksums]`, `db-migrator pending-scripts [--fail]`, & `db-migrator pending-model-changes [--registry [Name]] [--show-sql] [--fail]` (`status` automatically prints DB vs. disk SHA-256 hashes and dialect-aware `UPDATE __db_migrator_logs` SQL on checksum mismatches).
- `db-migrator annotate-entities --directory <DIR> [--entity-group-name <NAME> --entity-group-namespace <NAMESPACE>] [--read-only] [--dry-run]`.
- `db-migrator ef translate-configs --source-path <DIR> [--output-path <DIR>] [--namespace <NAMESPACE>] [--dry-run] [--no-attribute] [--force]` - converts `IEntityTypeConfiguration<T>` to `IEntityConfiguration<T>`, upgrades `HasFilter`/`HasCheckConstraint` expressions to `expr => ...`, and generates stub helpers for custom `.Metadata.*` calls.
- `db-migrator ef translate-migrations --source-path <DIR> [--dry-run] [--idempotent]` & `db-migrator ef sync-history [--schema <SCHEMA>] [--ef-history-table <TABLE>] [--dry-run]`.
- `db-migrator ef baseline -s|--source-path <DIR> [--registry <Name>]... [--force] [--dry-run]` - writes offline baseline snapshots under `DbMigrator/Snapshots/_baseline/<Registry>.json` (and `_baseline/_global.json`) without creating fake `.sql` files or runlist entries; `-s|--source-path` (required) builds the baseline from the last compiled EF Core `Migration.TargetModel` per `DbContext` so pending C# changes are excluded and emitted by `generate`; undo for the first post-baseline migration preserves `_baseline/` without dropping baseline tables.
