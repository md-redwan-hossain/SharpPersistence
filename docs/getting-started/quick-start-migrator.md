# Quick Start: Database Migrator

This guide walks you through installing `SharpPersistence.Migrator`, mapping entities, generating your first SQL migration script, and exploring every feature in the toolkit with working examples.

## Prerequisites

- .NET 10 or .NET 11 SDK
- A PostgreSQL or Oracle database instance
- The `db-migrator` CLI tool

## 1. Install the Packages and CLI Tool

Install `SharpPersistence.Abstractions` in your domain project, the provider package in your infrastructure and migrator console projects (plus the EF Core bridge package in infrastructure if you also use EF Core `DbContext`s), and the global `db-migrator` CLI:

::: code-group

```powershell [PostgreSQL]
dotnet add MyApp.Domain package SharpPersistence.Abstractions
dotnet add MyApp.Infrastructure package SharpPersistence.Migrator.PostgreSql
# Optional: if bridging schemas to EF Core DbContext at runtime:
dotnet add MyApp.Infrastructure package SharpPersistence.Migrator.EfCore.PostgreSql
dotnet add MyApp.DbMigrator package SharpPersistence.Migrator.PostgreSql
dotnet add MyApp.DbMigrator package Npgsql
dotnet tool install --global SharpPersistence.Migrator.Cli
```

```powershell [Oracle]
dotnet add MyApp.Domain package SharpPersistence.Abstractions
dotnet add MyApp.Infrastructure package SharpPersistence.Migrator.Oracle
# Optional: if bridging schemas to EF Core DbContext at runtime (net10.0):
dotnet add MyApp.Infrastructure package SharpPersistence.Migrator.EfCore.Oracle
dotnet add MyApp.DbMigrator package SharpPersistence.Migrator.Oracle
dotnet add MyApp.DbMigrator package Oracle.ManagedDataAccess.Core
dotnet tool install --global SharpPersistence.Migrator.Cli
```

:::

## 2. Mark Entities in the Domain Project

Use `[Entity]` for single-registry solutions, or `[Entity<TGroup>]` when each module has its own registry:

::: code-group

```csharp [Single App - Entity]
using SharpPersistence.Abstractions.Attributes;

namespace MyApp.Domain;

[Entity]
public sealed class User
{
    public Guid Id { get; set; }
    public string Email { get; set; } = string.Empty;
}

[Entity]
public sealed class TodoItem
{
    public long Id { get; set; }
    public Guid AssignedUserId { get; set; }
    public string Title { get; set; } = string.Empty;
    public int Priority { get; set; }
}
```

```csharp [Modular Monolith - Entity&lt;TGroup&gt;]
using SharpPersistence.Abstractions.Attributes;

namespace MyApp.Sales.Domain;

// Marker struct for the Sales module (must be a value type implementing IEntityGroup)
public readonly record struct SalesModule : IEntityGroup;

[Entity<SalesModule>]
public sealed class Order
{
    public Guid Id { get; set; }
    public Guid CustomerId { get; set; }
    public decimal Total { get; set; }
}
```

:::

## 3. Configure Entities and Declare a Registry

In `MyApp.Infrastructure`, create `IEntityConfiguration<T>` classes and a `sealed partial` registry:

::: code-group

```csharp [Single Registry - EntityRegistry]
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Attributes;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Enums;

namespace MyApp.Infrastructure.Persistence;

[EntityConfiguration<TodoItem>]
public sealed class TodoItemConfiguration : IEntityConfiguration<TodoItem>
{
    public void Configure(EntityBuilder<TodoItem> builder)
    {
        builder.ToTable("todos");
        builder.Property(x => x.Title).HasMaxLength(200);
        builder.HasIndex(x => x.AssignedUserId).HasDatabaseName("ix_todos_assigned_user_id");

        builder.HasForeignKey(x => x.AssignedUserId)
            .References<User>(u => u.Id)
            .HasConstraintName("fk_todos_users_assigned_user_id")
            .OnDelete(DbReferentialAction.Restrict);

        builder.HasCheckConstraint("ck_todos_priority",
            expr => expr.Column(x => x.Priority).Between(1, 5));
    }
}

[EntityRegistry]
public sealed partial class AppEntityRegistry : IEntityRegistry;
```

```csharp [Modular Registry - EntityRegistry&lt;TGroup&gt;]
using MyApp.Sales.Domain;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Attributes;
using SharpPersistence.Migrator.Builders;

namespace MyApp.Sales.Infrastructure.Persistence;

[EntityConfiguration<Order>]
public sealed class OrderConfiguration : IEntityConfiguration<Order>
{
    public void Configure(EntityBuilder<Order> builder)
    {
        builder.Property(x => x.Total).HasPrecision(18, 2);
    }
}

// Automatically includes all [Entity<SalesModule>] classes and their configs
[EntityRegistry<SalesModule>]
public sealed partial class SalesEntityRegistry : IEntityRegistry
{
    public void Configure(IEntityRegistryBuilder registry)
    {
        registry.HasDefaultSchema("sales");
    }
}
```

:::

## 4. Configure the Dedicated Migrator Console Project

In `MyApp.DbMigrator/AssemblyInfo.cs`, mark the assembly as the migrator root so `AddGeneratedEntityRegistries()` discovers all local and referenced registries at compile time:

```csharp
using SharpPersistence.Migrator.Attributes;

[assembly: EntityRegistryRoot]
```

In `MyApp.DbMigrator/Program.cs`, register `AddDbMigrator(...)` with your database provider:

::: code-group

```csharp [PostgreSQL]
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Generated;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddDbMigrator(opt =>
{
    var cs = builder.Configuration.GetConnectionString("Default")!;
    opt.UsePostgreSql(() => new NpgsqlConnection(cs))
        .UseNamingConvention(SqlIdentifierCase.LowerSnakeCase)
        .PluralizeTableNames()
        .AddGeneratedEntityRegistries();
});

using var host = builder.Build();
```

```csharp [Oracle]
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Oracle.ManagedDataAccess.Client;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Generated;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddDbMigrator(opt =>
{
    var cs = builder.Configuration.GetConnectionString("Default")!;
    opt.UseOracle(() => new OracleConnection(cs))
        .WithCompatibility(OracleDbCompatibility.Oracle19)
        .UseNamingConvention(SqlIdentifierCase.UpperSnakeCase)
        .PluralizeTableNames()
        .AddGeneratedEntityRegistries();
});

using var host = builder.Build();
```

:::

## 5. Validate, Generate, and Apply Migrations

```powershell
# Validate DI wiring, entity configs, and FK type compatibility offline
db-migrator doctor --project MyApp.DbMigrator/MyApp.DbMigrator.csproj

# Generate idempotent SQL scripts and update DbMigrator/Snapshots/*.json
db-migrator generate --name Initial --project MyApp.DbMigrator/MyApp.DbMigrator.csproj

# Verify permissions, server compatibility, and live drift, then apply pending scripts
db-migrator doctor --check-db --project MyApp.DbMigrator/MyApp.DbMigrator.csproj
db-migrator migrate --project MyApp.DbMigrator/MyApp.DbMigrator.csproj
```

---

## Explore All Migrator Features

Below is a quick hands-on tour of every feature in `SharpPersistence.Migrator` with a concrete example and a link to its full guide.

### Global SQL Expression Builder Configuration

Configure identifier quoting and owned/nested column separators once for all typed `HasCheckConstraint`, `HasFilter`, `HasComputedColumnSql`, `HasFunctionalIndex`, and `HasExclusionConstraint` expressions (with optional per-constraint overrides). See [Setup, DI & Runtime](/migrator/setup-and-di#global-sql-expression-builder-configuration).

```csharp
opt.ConfigureSqlExpressionBuilder(expr => expr
    .UseDelimitedIdentifiers(true)   // default: true ("order_code")
    .UseNestedColumnSeparator("_")); // default: "_" ("shipping_address_city")

// Optional per-constraint override in IEntityConfiguration<Order>:
builder.HasCheckConstraint("ck_orders_zip",
        expr => expr.NestedColumn(x => x.ShippingAddress.ZipCode).IsNotNull())
    .UseDelimitedIdentifiers(true)
    .UseNestedColumnSeparator("__");
```

### Migration Timeouts, Lock Retries & Zero-Downtime DDL

Prevent waiting DDL from blocking live traffic (PostgreSQL `lock_timeout` / `statement_timeout`) or failing on transient DML locks (Oracle `DDL_LOCK_TIMEOUT` / `ORA-00054`), combine with distributed locks (`pg_advisory_lock` / `DBMS_LOCK`), concurrent index create/drop, and two-phase `NOT VALID` / `ENABLE NOVALIDATE` constraint validation. See [Setup, DI & Runtime](/migrator/setup-and-di#migration-execution-timeouts-lock-retries) and [PostgreSQL Features](/migrator/postgresql).

```csharp
opt.ConfigureMigrationExecution(exec => exec
    .WithLockWaitTimeout(TimeSpan.FromSeconds(5))
    .WithStatementTimeout(TimeSpan.FromMinutes(2))
    .WithMaxLockRetries(3)
    .WithInitialRetryDelay(TimeSpan.FromSeconds(2)));

// Zero-downtime constraints & concurrent indexes in IEntityConfiguration<Order>:
builder.UseConcurrentIndexDropStrategy();
builder.HasIndex(x => x.CustomerId).IsCreatedConcurrently().IsDroppedConcurrently();
builder.HasForeignKey(x => x.CustomerId)
    .References<Customer>(c => c.Id)
    .ValidateExistingRows(false); // PG: NOT VALID + VALIDATE | Oracle: ENABLE NOVALIDATE + VALIDATE
```

### Runtime Migrations (`IDbMigrator`) & Design-Time Guard

Run migrations programmatically on startup with built-in distributed locking and permission preflight, while skipping runtime execution when invoked by `db-migrator` CLI via `DbMigratorState.IsDesignTime`. See [Setup, DI & Runtime](/migrator/setup-and-di).

```csharp
if (!DbMigratorState.IsDesignTime)
{
    var migrator = host.Services.GetRequiredService<IDbMigrator>();
    if (await migrator.CanConnectToDatabaseAsync(ct) &&
        await migrator.HasPendingMigrationAsync(ct))
    {
        await migrator.MigrateAsync(cancellationToken: ct);
    }
}
```

### Global Conventions & Entity Replacements

Apply property defaults across your entire solution (`ConfigureProperties<T>`), run `Before`/`After` entity conventions (`ConfigureEntities`), customize table naming (`MapTableNames`), or swap shared `Ref*` entity types across modules (`ReplaceEntityTypes`). See [Global Conventions & Entity Replacements](/migrator/conventions-and-entity-replacements).

```csharp
opt.MapTableNames(ctx =>
        ctx.SatisfiesType<ILookupEntity>() ? $"{ctx.NamingConvention.Transform("lk_")}{ctx.CurrentTableName}" : ctx.CurrentTableName)
    .ConfigureProperties<string>(ModelCreationPhase.BeforeEntityConfigClass, c => c.HasMaxLength(255))
    .ConfigureProperties<DateTime>(ModelCreationPhase.BeforeEntityConfigClass, c => c.HasDefaultValueSql("NOW()"))
    .ConfigureEntities(ModelCreationPhase.AfterEntityConfigClass, m =>
    {
        m.Entity<ISoftDeletable>(e =>
            e.Property(x => x.IsSoftDeleted).HasDefaultValue(false));
    })
    .ReplaceEntityTypes(r =>
    {
        r.Replace<LegacyUser, CoreUser>();
        r.Replace<RefCompany, Company>();
    });
```

### Read-Only External Tables, Owned Types, Identity, Renames & Computed Columns

Reference tables owned by another module without generating DDL (`ReadOnly = true`), flatten owned value objects (`OwnsOne`), configure identity sequences, track renames (`HasPreviousTableName` / `HasPreviousColumnName`), or define stored/virtual computed columns. See [Entities and Configurations](/migrator/entities-and-configurations).

```csharp
[Entity<SalesModule>(ReadOnly = true)]
public sealed class ExternalCustomer { public Guid Id { get; set; } }

// Inside IEntityConfiguration<Order>:
builder.ToTable("orders").HasPreviousTableName("legacy_orders");
builder.Property(x => x.Id)
    .UseIdentityAlwaysColumn()
    .HasIdentityOptions(new IdentityColumnOptions { StartValue = 1000, IncrementBy = 1 });
builder.Property(x => x.Code).HasPreviousColumnName("order_ref");
builder.OwnsOne(x => x.ShippingAddress, addr =>
{
    addr.Property(a => a.City).HasMaxLength(100);
});
builder.Property(x => x.LineTotal)
    .HasComputedColumnSql(expr => expr.Column(x => x.UnitPrice).Math().MultiplyBy(x => x.Quantity))
    .IsStored();
```

### Composite, Filtered & Functional Indexes, Foreign Keys

Build composite, descending, unique, partial (`HasFilter`), or functional/expression (`HasFunctionalIndex`) indexes with `IncludeProperties`, operator classes, and tablespace/storage options, plus cross-registry, indexed (`HasIndex`), 1-to-1 (`HasUniqueIndex`), and circular (`IsCircular`) foreign keys. See [Relationships & Indexes](/migrator/relationships-and-indexes).

```csharp
builder.HasIndex(x => new { x.TenantId, x.CreatedAtUtc })
    .IsDescending(false, true)
    .IncludeProperties(x => x.Status)
    .HasFilter(expr => expr.Column(x => x.IsDeleted).EqualTo(false))
    .HasDatabaseName("ix_orders_tenant_created");

// Functional / expression indexes (PostgreSQL & Oracle)
builder.HasFunctionalIndex("ix_users_lower_email",
        expr => expr.Column(x => x.Email).Lower())
    .IsUnique();

builder.HasFunctionalIndex("ix_orders_tenant_upper_code", ix =>
{
    ix.Column(x => x.TenantId);
    ix.Expression(expr => expr.Column(x => x.Code).Trim().Upper()).Descending();
});

// 1-to-1 and circular foreign keys
builder.HasForeignKey(x => x.InvoiceId).References<Invoice>(i => i.Id).HasUniqueIndex();
builder.HasForeignKey(x => x.ParentOrderId).References<Order>(o => o.Id).IsCircular();
```

### Check Constraints & Sequences

Write dialect-aware check constraints with the type-safe `expr => ...` builder and register standalone database sequences. See [Constraints & Sequences](/migrator/constraints-and-sequences).

```csharp
// In EntityConfiguration:
builder.HasCheckConstraint("ck_orders_total",
    expr => expr.Column(x => x.Total).GreaterThanOrEqual(0));

// In EntityRegistry:
builder.HasSequence<long>("order_number_seq", schema: "sales")
    .StartsAt(1000)
    .IncrementsBy(1);
```

### Runlist & Manual Overrides

Script execution order is tracked in `DbMigrator/Scripts/db-migrator-runlist.jsonc` (32-char UUIDv7 IDs annotated with `// <Registry> [<name>] [<timestamp>]` comments). Add `DbMigrator/Scripts/db-migrator-runlist.overrides.jsonc` (plain `.json` is also accepted) to enforce custom orderingâ€”such as placing a manual backfill script between expand and contract migrations. See [Runlist & Overrides](/migrator/runlist-and-overrides).

```jsonc
// DbMigrator/Scripts/db-migrator-runlist.overrides.jsonc
[
  // Run expand script -> manual backfill -> contract script
  [
    "019ac0e8b3a27f1d9c4e5b2a1f8d3c01",
    "019ac0f122407a8b8123456789abcdef",
    "019ac0f991007c339988776655443322"
  ]
]
```

### Dev-Time Undo Migrations

Every `generate` automatically creates a side-by-side idempotent `*.undo.sql` (excluded from publish output) and an alphabetically-sorted `DbMigrator/Snapshots/_undo/<id>.undo.json` snapshot patch. Undo is **disabled by default**â€”enable it explicitly with a predicate via `AllowMigrationUndoIf(...)`:

```csharp
services.AddDbMigrator(opt =>
{
    opt.UsePostgreSql(() => new NpgsqlConnection(cs));
    opt.AllowMigrationUndoIf(() => builder.Environment.IsDevelopment());
});
```

Use the interactive `db-migrator undo` CLI command (always scoped to a required `--registry`) to cleanly cut local branch migrations before pulling another developer's changes or collapsing local iterations:

```bash
# Undo the last 2 migrations in SalesRegistry (DB, __db_migrator_logs, snapshot, files, and runlist)
db-migrator undo --registry SalesRegistry --steps 2

# Undo all SalesRegistry migrations after a stable base script ID (before pulling main)
db-migrator undo --registry SalesRegistry --to 019ac0e8b3a27f1d9c4e5b2a1f8d3c01

# Preview without modifying DB or files
db-migrator undo --registry SalesRegistry --steps 2 --dry-run

# Resume if a previous undo was interrupted (recovers from DbMigrator/.db-migrator-runtime-state/.undo.lock)
db-migrator undo --resume
```

### PostgreSQL-Specific Features

Configure PostgreSQL extensions, native enums, `AreNullsDistinct(false)` unique indexes, GiST exclusion constraints, concurrent index drops, and PostgreSQL 18 `VIRTUAL` / `NOT VALID` features. See [PostgreSQL Features](/migrator/postgresql).

```csharp
opt.UsePostgreSql(() => new NpgsqlConnection(cs))
    .HasPostgresExtension("btree_gist")
    .HasPostgresEnum<OrderStatus>(schema: "sales");

// In EntityConfiguration:
builder.HasIndex(x => x.ExternalCode).IsUnique().AreNullsDistinct(false);
builder.HasExclusionConstraint("excl_room_booking")
    .WithElement(x => x.RoomId, PostgresExclusionOperator.Equals)
    .WithRange(x => x.StartsAt, x => x.EndsAt, PostgresExclusionOperator.Overlaps);
```

### Oracle-Specific Features

Target `Oracle19`, `Oracle21`, or `Oracle23` compatibility modes with automatic preflight checks for `SYS.DBMS_LOCK`, `SYS.V_$PARAMETER`, `MAX_STRING_SIZE` limits, and 30/128-byte identifier rules. See [Oracle Features](/migrator/oracle).

```csharp
opt.UseOracle(() => new OracleConnection(cs))
    .WithCompatibility(OracleDbCompatibility.Oracle19)
    .UseHistorySchema("APP_MIGRATOR")
    .ConfigureMigrationExecution(exec => exec
        .WithLockWaitTimeout(TimeSpan.FromSeconds(15))
        .WithMaxLockRetries(3));
```

### EF Core Runtime Model Bridge

Bind your generated `DbMigratorModel` directly to EF Core `DbContext` classes via `[BindEntityRegistry<TRegistry>]` so EF Core queries use the exact same table, column, FK, and filter metadata with zero duplicated `IEntityTypeConfiguration<T>` code. See [Runtime Model Bridge](/migrator-efcore/model-bridge).

```csharp
using SharpPersistence.Migrator.EfCore.Attributes;

// Source generator emits DbSet<T> properties, constructor, and OnModelCreating automatically
[BindEntityRegistry<SalesEntityRegistry>]
public sealed partial class SalesDbContext : DbContext;
```

### Migrating from EF Core

Translate existing EF Core `IEntityTypeConfiguration<T>` files (`cc.Case()`, `HasFilter`, non-`string` `.ToString()` cleanup), convert historical EF migrations 1-to-1 into `_translated/<DbContextName>/`, and sync `__EFMigrationsHistory` without re-running old SQL. See [Migrating from EF Core](/migrator-efcore/migrating-from-efcore).

```powershell
# 1. Translate EF Core IEntityTypeConfiguration<T> files
db-migrator translate-ef-configs --source-path src/MyApp.Infrastructure

# 2. Translate historical EF Core migrations (in DbContext dependency order)
db-migrator translate-ef-migrations --source-path src/MyApp.Infrastructure

# 3. Sync already-applied __EFMigrationsHistory rows into __db_migrator_logs
db-migrator sync-ef-history --project MyApp.DbMigrator/MyApp.DbMigrator.csproj
```

### CLI Diagnostics & Interactive Browser UI

Inspect schemas, trace lazy per-column/index/FK/constraint configuration sources (**Config Sources**), filter ERD read-only entities (**Regular / Read Only / All**), preview dry-run diffs, and verify live database drift (`doctor --check-db`). See [`db-migrator` CLI Reference](/cli/commands) and [Implementation Details](/migrator/implementation-details).

```powershell
# Launch the local browser UI (Entities + Config Sources, Dependencies, Migrations [Runlist, Pending Model Changes, Repair, Adapt], Doctor, ERD)
db-migrator ui --project MyApp.DbMigrator/MyApp.DbMigrator.csproj

# CI gates: fail if unapplied scripts or ungenerated model changes exist
db-migrator pending-scripts --fail --project MyApp.DbMigrator/MyApp.DbMigrator.csproj
db-migrator pending-model-changes --fail --project MyApp.DbMigrator/MyApp.DbMigrator.csproj
```
