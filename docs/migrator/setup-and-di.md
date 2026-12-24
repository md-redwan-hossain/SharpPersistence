# Setup, DI & Runtime Execution

## Philosophy: Dedicated Migrator Console App

`SharpPersistence.Migrator` follows the **DbUp-style** single-project model: keep migrations in a **small, dedicated console project** (e.g., `src/DbMigrator` or `src/AppToolbox`) rather than embedding migration scripts in your Web API or splitting startup and destination projects.

- **One home for migrations:** That console project holds `[assembly: EntityRegistryRoot]`, `AddDbMigrator(...)` (or `IDesignTimeDbMigratorFactory`), references your module assemblies, and owns `DbMigrator/` (`Scripts/`, `Snapshots/`, `db-migrator-runlist.jsonc`).
- **Clean runtime hosts & CI/CD:** Your Web API stays focused on serving traffic, while deployments, CI pipelines, and local dev run migrations from the lightweight console app (or via `db-migrator --project <PATH>`).
- **Single-project CLI:** `db-migrator` targets this single migrator project directly (saved as `defaultProject` in `db-migrator-config.json`), with no separate startup vs. destination split.

> **Prerequisite:** Add `[assembly: EntityRegistryRoot]` to your migrator project's `AssemblyInfo.cs` (or `<EntityRegistryRoot>true</EntityRegistryRoot>` in its `.csproj`) so `.AddGeneratedEntityRegistries()` is generated for you.

## Basic DI Setup

::: code-group

```csharp [PostgreSQL]
using Npgsql;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Generated;

builder.Services.AddDbMigrator(opt =>
{
    var connectionString = builder.Configuration.GetConnectionString("Default")!;
    opt.UsePostgreSql(() => new NpgsqlConnection(connectionString))
        .HasPostgresExtension("pg_trgm")
        .HasPostgresEnum<OrderStatus>("order_status");

    opt.UseHistorySchema("public")
        .AddGeneratedEntityRegistries();
});
```

```csharp [Oracle]
using Oracle.ManagedDataAccess.Client;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Generated;

builder.Services.AddDbMigrator(opt =>
{
    var connectionString = builder.Configuration.GetConnectionString("Oracle")!;
    opt.UseOracle(() => new OracleConnection(connectionString))
        .WithCompatibility(OracleDbCompatibility.Oracle23);

    opt.UseNamingConvention(SqlIdentifierCase.UpperSnakeCase)
        .PluralizeTableNames()
        .AddGeneratedEntityRegistries();
});
```

:::

## All `DbMigratorOptionsBuilder` Options

| Method | Default | Purpose |
| --- | --- | --- |
| `UsePostgreSql(factory)` | — | Sets dialect to `PostgreSql` and identifier case to `LowerSnakeCase` (`Func<DbConnection>` or `Func<IServiceProvider, DbConnection>`) |
| `UseOracle(factory)` | — | Sets dialect to `Oracle` and identifier case to `UpperSnakeCase` (`Func<DbConnection>` or `Func<IServiceProvider, DbConnection>`) |
| `UseNamingConvention(case)` | Dialect default | `LowerSnakeCase`, `UpperSnakeCase`, `PascalCase`, `CamelCase`, `LowerCase`, or `UpperCase` |
| `PluralizeTableNames(bool)` | `false` | Pluralizes convention-derived table names (`Order` → `orders`, `OrderCategory` → `order_categories`) |
| `UseHistorySchema(schema)` | `public` (PG) / current user (Oracle) | Customizes the schema for the fixed `__db_migrator_logs` tracking table |
| `MapTableNames(fn)` | — | Composable table name mapper (`ctx => ...` with `EntityType`, `CurrentTableName`, `SchemaName`, `NamingConvention`, `SatisfiesType`; format via `ctx.NamingConvention.Transform(...)`) |
| `UseCommandTimeout(seconds)` | `300` | Per-statement DDL execution timeout in seconds (`0` for unlimited) |
| `ConfigureMigrationExecution(cfg)` | — | Lock wait timeout (`WithLockWaitTimeout` -> PG `lock_timeout` / Oracle `DDL_LOCK_TIMEOUT`), per-statement timeout (`WithStatementTimeout`, bypassed for `CONCURRENTLY` index ops), and lock-timeout retries (`WithMaxLockRetries`, `WithInitialRetryDelay` on PG `55P03` / Oracle `ORA-00054` / `ORA-04021` / `ORA-30006`) |
| `ConfigureProperties<T>(phase, action)` | — | Global CLR-type conventions (e.g. all `string` max length `255`, or `Enum`) |
| `ConfigureEntities(phase, action)` | — | Global entity/interface conventions (e.g. shared audit FKs, keys, schemas) |
| `ReplaceEntityTypes(cfg)` | — | Replaces cross-module `Ref*` types with their owning entity (`r.Replace<RefUser, User>()`) |
| `ConfigureSqlExpressionBuilder(cfg)` | `DelimitIdentifiers = true`, `NestedColumnSeparator = "_"` | Global defaults for typed `HasCheckConstraint`, `HasFilter`, `HasComputedColumnSql`, `HasFunctionalIndex`, and `HasExclusionConstraint` |
| `AllowMigrationUndoIf(predicate)` | Disallowed (fail-closed) | Enables dev-time `db-migrator undo` and `IDbMigrator.UndoAsync` only when the predicate returns `true` (`Func<bool>` or `Func<IServiceProvider, bool>`) |
| `AddRegistry<T>()` | — | Manually register an `IEntityRegistry` (prefer `AddGeneratedEntityRegistries()`) |

## Migration Execution Timeouts & Lock Retries

Prevent waiting `ALTER TABLE` statements from queueing live application traffic (PostgreSQL) or failing immediately on transient DML locks (Oracle `ORA-00054` / `ORA-04021` / `ORA-30006`) with `ConfigureMigrationExecution(...)`:

```csharp
builder.Services.AddDbMigrator(opt =>
{
    opt.UsePostgreSql(() => new NpgsqlConnection(connectionString));
    // or opt.UseOracle(() => new OracleConnection(connectionString));

    opt.ConfigureMigrationExecution(exec => exec
        .WithLockWaitTimeout(TimeSpan.FromSeconds(5))     // PG: lock_timeout | Oracle: DDL_LOCK_TIMEOUT
        .WithStatementTimeout(TimeSpan.FromMinutes(2))    // PG: statement_timeout (bypassed on CONCURRENTLY)
        .WithMaxLockRetries(3)                            // Retries PG 55P03 / Oracle ORA-00054
        .WithInitialRetryDelay(TimeSpan.FromSeconds(2))); // Optional (defaults to 2s, exponential backoff + jitter)
});
```

## Global SQL Expression Builder Configuration

Control how typed SQL expressions (`HasCheckConstraint`, `HasFilter`, `HasComputedColumnSql`, `HasFunctionalIndex`, and `HasExclusionConstraint`) quote identifiers and join owned/nested column names globally via `ConfigureSqlExpressionBuilder(...)`:

```csharp
builder.Services.AddDbMigrator(opt =>
{
    opt.UsePostgreSql(() => new NpgsqlConnection(connectionString))
        .ConfigureSqlExpressionBuilder(expr => expr
            .UseDelimitedIdentifiers(true)   // Quote column identifiers ("order_code"); default: true
            .UseNestedColumnSeparator("_"))  // Owned/nested separator ("shipping_address_city"); default: "_"
        .AddGeneratedEntityRegistries();
});
```

You can also override these defaults per check constraint when needed:

```csharp
builder.HasCheckConstraint("ck_orders_zip",
        expr => expr.NestedColumn(x => x.ShippingAddress.ZipCode).IsNotNull())
    .UseDelimitedIdentifiers(true)
    .UseNestedColumnSeparator("__");
```

## Global Property Conventions

Apply defaults across every entity by CLR type (including `typeof(Enum)` for all enums):

```csharp
opt.ConfigureProperties<string>(ModelCreationPhase.BeforeEntityConfigClass, c => c.HasMaxLength(200))
   .ConfigureProperties<decimal>(ModelCreationPhase.BeforeEntityConfigClass, c => c.HasPrecision(18, 4))
   .ConfigureProperties<Enum>(ModelCreationPhase.BeforeEntityConfigClass, c => c.HasMaxLength(50));
```

## Global Entity Conventions & Entity Replacements

Apply shared foreign keys, primary keys, lookup indexes, or table-naming rules across interfaces and base classes without reflection—and replace `Ref*` types in your startup project so modules stay isolated:

```csharp
opt.MapTableNames(ctx =>
    ctx.SatisfiesType<ILookupEntity>() ? $"{ctx.NamingConvention.Transform("lk_")}{ctx.CurrentTableName}" : ctx.CurrentTableName);

opt.ConfigureEntities(ModelCreationPhase.BeforeEntityConfigClass, m =>
    m.Entity<ICreateTracking>(e =>
        e.HasForeignKey(x => x.CreatedByUserId)
            .References<RefUser>(u => u.Id)
            .OnDelete(DbReferentialAction.Restrict)));

opt.ReplaceEntityTypes(r =>
{
    r.Replace<RefUser, User>();
    r.Replace<RefCompany, Company>();
});
```

See [Global Conventions & Entity Replacements](/migrator/conventions-and-entity-replacements) for full examples covering audit/bookkeeping contracts, lookup table policies, per-entity overrides, and modular-monolith wiring.

## Custom Connection Factory

If you manage `DbDataSource` or `DbConnection` creation in DI, use the `(sp, opt)` overload:

```csharp
builder.Services.AddDbMigrator((sp, opt) =>
{
    var dataSource = sp.GetRequiredService<NpgsqlDataSource>();
    opt.UsePostgreSql(_ => dataSource.OpenConnection())
        .AddGeneratedEntityRegistries();
});
```

## Design-Time Factory (Class Libraries)

If your migrations live in a class library without `Program.cs`, implement `IDesignTimeDbMigratorFactory`:

```csharp
using Npgsql;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Configuration;

public sealed class DesignTimeDbMigratorFactory : IDesignTimeDbMigratorFactory
{
    public ValueTask ConfigureAsync(
        DbMigratorOptionsBuilder options,
        string[] args,
        CancellationToken cancellationToken = default)
    {
        options.UsePostgreSql(() => new NpgsqlConnection("Host=localhost;Database=app_dev;Username=postgres;Password=postgres"))
            .AddRegistry<AppEntityRegistry>();
        return ValueTask.CompletedTask;
    }
}
```

Optionally implement `IAsyncDisposable` or `IDisposable` on `IDesignTimeDbMigratorFactory` if you allocate async resources during `ConfigureAsync` (such as disposable Testcontainers); the CLI disposes the factory automatically after the command completes.

## Convention Constants (`DbMigratorConsts`)

All fixed convention names and default paths are exposed publicly on `SharpPersistence.Migrator.DbMigratorConsts` so your tests, scripts, and tooling never need hardcoded strings:

| Member | Value |
| --- | --- |
| `DbMigratorConsts.HistoryTableName` | `"__db_migrator_logs"` |
| `DbMigratorConsts.BaseDirectory` | `"DbMigrator"` |
| `DbMigratorConsts.ScriptsDirectoryName` | `"Scripts"` |
| `DbMigratorConsts.RepairsDirectoryName` | `"_repairs"` |
| `DbMigratorConsts.SnapshotsDirectoryName` | `"Snapshots"` |
| `DbMigratorConsts.ScriptsDirectory` | `Path.Combine("DbMigrator", "Scripts")` |
| `DbMigratorConsts.RepairsDirectory` | `Path.Combine("DbMigrator", "Scripts", "_repairs")` |
| `DbMigratorConsts.SnapshotsDirectory` | `Path.Combine("DbMigrator", "Snapshots")` |
| `DbMigratorConsts.RunlistFileName` | `"db-migrator-runlist.jsonc"` |
| `DbMigratorConsts.RunlistOverridesFileName` | `"db-migrator-runlist.overrides.jsonc"` |
| `DbMigratorConsts.UndoScriptSuffix` | `".undo.sql"` |
| `DbMigratorConsts.UndoSnapshotsDirectoryName` | `"_undo"` |
| `DbMigratorConsts.RuntimeStateDirectoryName` | `".db-migrator-runtime-state"` |
| `DbMigratorConsts.UndoLockFileName` | `".undo.lock"` |
| `DbMigratorConsts.UndoNotSupportedMarker` | `"-- UNDO_NOT_SUPPORTED_OR_DETERMINISTIC"` |
| `DbMigratorConsts.UndoCorrelationPrefix` | `"-- undo: "` |
| `DbMigratorConsts.IoTrxLockFileName` | `".io-trx.lock"` |
| `DbMigratorConsts.IoTrxBackupDirectoryName` | `".io-trx.bak"` |

### MSBuild Auto-Copy of Migration Scripts

`SharpPersistence.Migrator` ships MSBuild targets that automatically copy `DbMigrator/Scripts/**/*.sql` (excluding `*.undo.sql`) and `db-migrator-runlist*.jsonc` to your build and publish output directories (`CopyToOutputDirectory=PreserveNewest`). To opt out (for example, when packaging scripts separately), set:

```xml
<PropertyGroup>
  <SharpPersistenceAutoCopyMigrationScripts>false</SharpPersistenceAutoCopyMigrationScripts>
</PropertyGroup>
```

### `IDbMigrator` Runtime Surface

In addition to `MigrateAsync(...)` and `UndoAsync(...)`, `IDbMigrator` exposes `GetStatusAsync(...)`, `CanConnectToDatabaseAsync(...)`, `HasPendingMigrationAsync(...)`, `EnsureHistoryTableAsync(...)`, `GetAppliedMigrationsAsync(...)`, and `GetPendingMigrationsAsync(...)` for embedding migration orchestration, health checks, and CI gates directly in C# hosts.

See [Runlist & Execution Order Overrides](/migrator/runlist-and-overrides) for a detailed guide and examples of reordering scripts with `db-migrator-runlist.overrides.jsonc`.

## Dev-Time Undo Guard (`AllowMigrationUndoIf`)

Migration undo (`db-migrator undo` and `IDbMigrator.UndoAsync`) is **fail-closed by default**. To enable undo in local/dev environments, register a predicate via `AllowMigrationUndoIf(...)`:

```csharp
services.AddDbMigrator(opt =>
{
    opt.UsePostgreSql(() => new NpgsqlConnection(cs));

    // Plain predicate (zero framework/environment dependency inside SharpPersistence.Migrator)
    opt.AllowMigrationUndoIf(() => builder.Environment.IsDevelopment());

    // Or resolve a service from DI
    // opt.AllowMigrationUndoIf(sp => sp.GetRequiredService<MySettings>().AllowDbUndo);
});
```

## Runtime `IDbMigrator`

Inject `IDbMigrator` to check status or apply migrations on startup:

```csharp
using SharpPersistence.Migrator;
using SharpPersistence.Migrator.Abstractions;

await using var scope = app.Services.CreateAsyncScope();
var migrator = scope.ServiceProvider.GetRequiredService<IDbMigrator>();

if (DbMigratorState.IsDesignTime)
{
    return;
}

if (!await migrator.CanConnectToDatabaseAsync(cancellationToken))
{
    return;
}

if (await migrator.HasPendingMigrationAsync(cancellationToken))
{
    await migrator.MigrateAsync(cancellationToken: cancellationToken);
}
```

`MigrateAsync` automatically acquires a distributed lock (`pg_advisory_lock` on PostgreSQL, `DBMS_LOCK` on Oracle) so multiple app instances starting concurrently never race, and runs a read-only database permission preflight against pending scripts before executing any DDL (pass `new MigrateOptions { SkipPermissionCheck = true }` to opt out in disposable integration-test databases).

## EF Core `DbContext` Binding (`[BindEntityRegistry<TRegistry>]`)

Install the provider-specific EF Core bridge package for your database:

- **PostgreSQL:** `SharpPersistence.Migrator.EfCore.PostgreSql` (exposes `modelBuilder.ApplyDatabaseModelForPostgreSql(schema, includedEntityTypes)`)
- **Oracle:** `SharpPersistence.Migrator.EfCore.Oracle` (exposes `modelBuilder.ApplyDatabaseModelForOracle(schema, includedEntityTypes)`)

Both packages transitively reference `SharpPersistence.Migrator.EfCore` (which provides `[BindEntityRegistry<TRegistry>]`, `[EntityRegistryItem<TEntity>]`, and EF Core `ValueConverter` extensions) and configure provider-native identity columns (`UseIdentityByDefaultColumn` / `UseIdentityAlwaysColumn` / `HasIdentityOptions` on PostgreSQL; `UseIdentityColumn` on Oracle).

Bind one or more `[EntityRegistry]` classes directly to a `sealed partial` `DbContext` to auto-generate `DbSet<T>` / `IQueryable<T>` (`AsNoTracking`) properties, constructor, and scoped `OnModelCreating`:

```csharp
using Microsoft.EntityFrameworkCore;
using SharpPersistence.Migrator.EfCore.Attributes;

[BindEntityRegistry<BillingRegistry>]
[BindEntityRegistry<LookupDataRegistry>(ReadOnly = true)]
[EntityRegistryItem<AuditLog>(ReadOnly = true)]
[EntityRegistryItem<InventoryData>(Pluralize = false)]
[EntityRegistryItem<OutboxMessage>(Exclude = true)]
public sealed partial class BillingDbContext : DbContext
{
    // Manual properties for an entity automatically suppress duplicate generation.
    // Declaring DbSet<T> or IQueryable<T> for an [Entity]/[Entity<TGroup>] twin
    // (such as AcmUser mapped via ReplaceEntityTypes) also includes it in OnModelCreating
    // and projects only its declared columns onto the owning table at runtime.
    public IQueryable<AcmUser> AcmUsers => Set<AcmUser>().AsNoTracking();
    public DbSet<PortfolioProduct> ProductPortfolios => Set<PortfolioProduct>();

    // Optional hook called at the end of generated OnModelCreating
    partial void OnModelCreatingPartial(ModelBuilder modelBuilder)
    {
        modelBuilder.HasPostgresExtension("pg_trgm");
    }
}
```

- Entities decorated with `[Entity(ReadOnly = true)]` or `[Entity<TGroup>(ReadOnly = true)]` automatically get `ExcludeFromMigrations = true` in `SchemaScanner` and generate `IQueryable<T> => Set<T>().AsNoTracking();` on bound `DbContext` classes.
- The source generator automatically detects whether `SharpPersistence.Migrator.EfCore.PostgreSql` or `SharpPersistence.Migrator.EfCore.Oracle` is referenced and emits `modelBuilder.ApplyDatabaseModelForPostgreSql(...)` or `modelBuilder.ApplyDatabaseModelForOracle(...)`. If neither (or both) are referenced, it reports compile-time error `SPM017`.
- If you declare your own constructor or `OnModelCreating`, the generator automatically skips emitting its own (and emits `SPM013` if `DbMigratorModel` / `ApplyDatabaseModelForPostgreSql` or `ApplyDatabaseModelForOracle` does not appear wired).
- Compile-time rules `SPM008`–`SPM013` and `SPM017` validate `sealed partial DbContext`, mutually exclusive `Exclude = true` with `ReadOnly`/`Pluralize`, duplicates, unmatched `[EntityRegistryItem<T>]`, property name collisions, provider bridge package presence, and schema wiring.
