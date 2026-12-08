# Runtime Model Bridge

`SharpPersistence.Migrator.EfCore.PostgreSql` and `SharpPersistence.Migrator.EfCore.Oracle` let your EF Core `DbContext` reuse the exact `DbMigratorModel` built by `AddDbMigrator(...)`, so you never maintain duplicate entity configurations for queries vs. migrations.

Both provider packages transitively reference `SharpPersistence.Migrator.EfCore` (which holds `[BindEntityRegistry<TRegistry>]`, `[EntityRegistryItem<TEntity>]`, and the `HasConversion(ValueConverter)` extension). The shared base bridge is `internal`, so you always install the provider package matching your database.

## Packages

::: code-group

```powershell [PostgreSQL (net10.0 / net11.0)]
dotnet add package SharpPersistence.Migrator.EfCore.PostgreSql
```

```powershell [Oracle (net10.0)]
dotnet add package SharpPersistence.Migrator.EfCore.Oracle
```

:::

## Applying `DbMigratorModel` to `DbContext`

`AddDbMigrator(...)` registers `DbMigratorModel` as a singleton in DI. Inject it into your `DbContext` and call the provider-specific bridge method:

::: code-group

```csharp [PostgreSQL]
using Microsoft.EntityFrameworkCore;
using SharpPersistence.Migrator.EfCore.PostgreSql;
using SharpPersistence.Migrator.Models;

public sealed class AppDbContext(
    DbContextOptions<AppDbContext> options,
    DbMigratorModel model) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<Customer> Customers => Set<Customer>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplyDatabaseModelForPostgreSql(model);
    }
}
```

```csharp [Oracle]
using Microsoft.EntityFrameworkCore;
using SharpPersistence.Migrator.EfCore.Oracle;
using SharpPersistence.Migrator.Models;

public sealed class AppDbContext(
    DbContextOptions<AppDbContext> options,
    DbMigratorModel model) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<Customer> Customers => Set<Customer>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplyDatabaseModelForOracle(model);
    }
}
```

:::

### What the Bridge Transfers

* Table names, schemas, comments, ignored properties, and sequences
* Inline owned value objects (`OwnsOne`, including nested `OwnsOne` and owned indexes)
* Global and named query filters (`builder.Ef.HasQueryFilter(...)`)
* Primary keys, column names, types, nullability, max length, precision/scale, defaults, computed columns, EF runtime options (`col.Ef.HasSentinel(...)`, `col.Ef.IsConcurrencyToken()`), row versions (`IsRowVersion`), and `ValueConverter`s
* **Provider-native identity columns:** `UseIdentityByDefaultColumn()` / `UseIdentityAlwaysColumn()` + `HasIdentityOptions(...)` on PostgreSQL; `UseIdentityColumn()` on Oracle
* Foreign keys (with `OnDelete` behavior), indexes (unique, filtered, included columns), and check constraints

## Compile-Time `DbContext` Registry Binding (`[BindEntityRegistry<TRegistry>]`)

Instead of manually declaring `DbSet<T>` properties and filtering entities per `DbContext`, decorate a `sealed partial` `DbContext` with `[BindEntityRegistry<TRegistry>]`.

The Roslyn generator automatically inspects your referenced provider bridge package (`SharpPersistence.Migrator.EfCore.PostgreSql` or `SharpPersistence.Migrator.EfCore.Oracle`) and emits:

* `DbSet<T>` (or `IQueryable<T>` with `.AsNoTracking()` when `ReadOnly = true`) properties
* A single non-nullable `(DbContextOptions<TContext>, DbMigratorModel)` constructor (unless you declare your own)—compatible with both `AddDbContext<T>` and `AddDbContextPool<T>`, and for non-DI instantiation you can construct the model once via `DbMigratorModel.Build(opt => ...)`
* `OnModelCreating` wired to `modelBuilder.ApplyDatabaseModelForPostgreSql(...)` or `modelBuilder.ApplyDatabaseModelForOracle(...)`
* A `partial void OnModelCreatingPartial(ModelBuilder modelBuilder)` hook

```csharp
using Microsoft.EntityFrameworkCore;
using SharpPersistence.Migrator.EfCore.Attributes;

[BindEntityRegistry<SalesRegistry>]
[BindEntityRegistry<IdentityRegistry>(ReadOnly = true)] // emits IQueryable<User> Users => Set<User>().AsNoTracking();
[EntityRegistryItem<AuditLog>(Exclude = true)]          // omit specific entity from this DbContext
[EntityRegistryItem<Order>(Pluralize = false)]          // override property name (Order instead of Orders)
public sealed partial class SalesDbContext : DbContext
{
    // Optional hook that runs right after ApplyDatabaseModelForPostgreSql(...) / ApplyDatabaseModelForOracle(...)
    partial void OnModelCreatingPartial(ModelBuilder modelBuilder)
    {
    }
}
```

- **Registry-level options**: `[BindEntityRegistry<TRegistry>(ReadOnly = false, Pluralize = true)]`.
- **Cross-module stub replacement**: Declare `[ReplaceEntity<TStub, TOwner>]` on the owning `[EntityRegistry]` so `AddGeneratedEntityRegistries()` emits `ReplaceEntityTypes(...)` automatically and `[BindEntityRegistry]` omits `TStub` on any `DbContext` that already binds `TOwner` (while keeping `TStub` as a read-only projection on non-owning `DbContext`s).
- **Per-entity overrides**: `[EntityRegistryItem<TEntity>(ReadOnly = ..., Pluralize = ..., Exclude = ...)]`.
- **Compile-time diagnostics & IDE CodeFixes (`SPM008`–`SPM013`, `SPM017`)**:
  - `SPM008`–`SPM012`: Validates `sealed partial DbContext`, mutually exclusive `Exclude = true` with `ReadOnly`/`Pluralize`, duplicate bindings/items, unknown `[EntityRegistryItem<T>]`, and property name collisions.
  - `SPM013`: Ensures custom constructors or `OnModelCreating` overrides wire `DbMigratorModel` via `ApplyDatabaseModelForPostgreSql(...)` or `ApplyDatabaseModelForOracle(...)`.
  - `SPM017`: Reports a compile-time error if neither—or both—provider bridge packages are referenced when auto-generating `OnModelCreating`.

## Value Converters (`HasConversion`)

`HasConversion<TProvider>()` and `HasConversion(Type)` are built directly into `ColumnBuilder` (`SharpPersistence.Migrator`). When you also need an EF Core `ValueConverter` at runtime, `SharpPersistence.Migrator.EfCore` adds `HasConversion(ValueConverter)` so both SQL generation and `DbContext` stay in sync:

```csharp
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using SharpPersistence.Migrator.EfCore;

// 1. Provider-type conversion (built into SharpPersistence.Migrator, e.g. enum -> string)
builder.Property(x => x.Status)
    .HasConversion<string>()
    .HasMaxLength(32);

// 2. Custom EF Core ValueConverter instance (via SharpPersistence.Migrator.EfCore)
builder.Property(x => x.Money)
    .HasConversion(new ValueConverter<Money, decimal>(
        m => m.Amount,
        d => new Money(d)))
    .HasPrecision(18, 2);
```
