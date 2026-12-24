# Entities and Configurations

`EntityWarden` splits table setup into three focused pieces—wired together automatically at compile time with zero startup reflection.

## The Three Building Blocks

* **Entity (`[Entity]` or `[Entity<TGroup>]`)** — Your plain domain class. Marking it tells the compiler it maps to a database table without pulling EF Core or migration packages into your Domain project.
* **Entity Configuration (`[EntityConfiguration<T>]` + `IEntityConfiguration<T>`)** — Holds one table's mapping rules (table name, columns, keys, foreign keys, indexes) so domain classes stay clean. Entities without one still map by convention (`Id` as primary key).
* **Entity Registry (`[EntityRegistry]` + `IEntityRegistry`)** — Groups related tables into a module/schema, defines sequences, and lets `entity-warden` order or target registries (`--registry SalesRegistry`).

## How They Connect

1. **Domain:** Mark entities with `[Entity]` (ungrouped) or `[Entity<TGroup>]` (with a `readonly record struct ... : IEntityGroup` tag).
2. **Infrastructure:** Add `[EntityConfiguration<T>]` classes and a `sealed partial` `[EntityRegistry]` class.
3. **Migrator console project (`AssemblyInfo.cs`):** Add `[assembly: EntityRegistryRoot]` in `AssemblyInfo.cs`, then call `.AddGeneratedEntityRegistries()` in `Program.cs`.
4. **Build & Run:** The source generator pairs every entity with its config, wires your registries, and catches mistakes (`EW001`–`EW017`) at compile time.

::: info Optional `Configure(IEntityRegistryBuilder)`
For `[EntityRegistry]` and `[EntityRegistry<TGroup>]` classes, implementing `Configure(IEntityRegistryBuilder registry)` is **optional**. If your registry doesn't need a custom default schema, sequences, or registry-level conventions, declare it on a single line (`public sealed partial class BillingRegistry : IEntityRegistry;`).
:::

::: tip Put Assembly Attributes in `AssemblyInfo.cs`
Keep `[assembly: EntityRegistryRoot]` and `[assembly: DisableEntityDiscovery]` in each project's `AssemblyInfo.cs` so they are easy to find instead of buried in `Program.cs` or entity files.
:::

## Single-Project vs. Modular Monolith

::: code-group

```csharp [Single Project]
// AssemblyInfo.cs
[assembly: EntityRegistryRoot]

// Domain
[Entity]
public sealed class TodoItem
{
    public long Id { get; set; }
    public string Title { get; set; } = string.Empty;
}

// Infrastructure
[EntityConfiguration<TodoItem>]
public sealed class TodoItemConfiguration : IEntityConfiguration<TodoItem>
{
    public void Configure(EntityBuilder<TodoItem> builder) => builder.ToTable("todos");
}

[EntityRegistry]
public sealed partial class AppRegistry : IEntityRegistry
{
    public void Configure(IEntityRegistryBuilder registry) => registry.HasDefaultSchema("public");
}
```

```csharp [Modular Monolith]
// Billing.Domain/BillingGroup.cs
public readonly record struct BillingGroup : IEntityGroup;

// Billing.Domain/Invoice.cs
[Entity<BillingGroup>]
public sealed class Invoice { public Guid Id { get; set; } }

// Billing.Infrastructure/BillingRegistry.cs (no Configure needed when defaults suffice)
[EntityRegistry<BillingGroup>]
public sealed partial class BillingRegistry : IEntityRegistry;

// DbMigrator/AssemblyInfo.cs
[assembly: EntityRegistryRoot]
```

:::

## `AssemblyInfo.cs` vs. `.csproj` Options

| Goal | `AssemblyInfo.cs` *(Recommended)* | `.csproj` Property |
| --- | --- | --- |
| Mark migrator root project | `[assembly: EntityRegistryRoot]` | `<EntityRegistryRoot>true</EntityRegistryRoot>` |
| Disable discovery | `[assembly: DisableEntityDiscovery]` | `<DisableEntityDiscovery>true</DisableEntityDiscovery>` |

## Build-Time Diagnostics (`EW001`-`EW017`, `EW099`)

| Code | Severity | Meaning |
| --- | --- | --- |
| `EW001` | Error | `[EntityRegistry]` class (and enclosing types) must be `sealed`, `partial`, and implement `IEntityRegistry` |
| `EW002` | Error | `[EntityConfiguration<T>]` class must be `sealed`, have a public parameterless constructor, and implement `IEntityConfiguration<T>` |
| `EW003` | Error | Multiple `[EntityConfiguration<T>]` classes target the same `TEntity` |
| `EW005` | Error | Same entity is matched by multiple `[EntityRegistry]` classes in the same project |
| `EW006` | Error | Discovered entity or `IEntityGroup` struct must be `public` |
| `EW007` | Warning | `[EntityConfiguration<T>]` is not matched by any `[EntityRegistry]` in this project |
| `EW008` | Error | `[BindEntityRegistry]` type must be `sealed`, `partial`, and inherit `DbContext` |
| `EW009` | Error | `[EntityRegistryItem<TEntity>]` cannot combine `Exclude = true` with `ReadOnly` or `Pluralize` |
| `EW010` | Error | `[BindEntityRegistry]` or `[EntityRegistryItem]` targets an invalid or duplicate registry/entity |
| `EW011` | Error | `[EntityRegistryItem<TEntity>]` targets an entity not found in any bound `[BindEntityRegistry]` |
| `EW012` | Error | Generated `DbSet<T>` / `IQueryable<T>` property name collides with an existing member on the `DbContext` |
| `EW013` | Error | Manual `OnModelCreating` or constructor on a bound `DbContext` is missing `EntityWardenModel` / `ApplyDatabaseModelForPostgreSql` / `ApplyDatabaseModelForOracle` wiring |
| `EW014` | Error | `.IsRequired()` cannot be called inside an optional `OwnsOne(...)` navigation |
| `EW015` | Error | `ReplaceEntityTypes` / `[ReplaceEntity<TStub, TOwner>]` cannot replace a type with itself, target a `ReadOnly = true`, inaccessible, or non-member `TOwner`, or declare conflicting/cyclic owners |
| `EW016` | Error | Concrete entity type referenced in `[EntityRegistry]` `Configure(...)` does not belong to that registry |
| `EW017` | Error | `[BindEntityRegistry]` requires referencing either `EntityWarden.EfCore.PostgreSql` or `.Oracle` (not neither or both) |
| `EW099` | Error | Both `EntityWarden.PostgreSql` and `EntityWarden.Oracle` are referenced in the same project (set `<EntityWardenAllowMultipleDialects>true</EntityWardenAllowMultipleDialects>` to opt in) |

## Manual Registration & Registry Conventions (Optional)

You can also register entities manually or apply registry-scoped rules directly inside `Configure(IEntityRegistryBuilder registry)`:

```csharp
public void Configure(IEntityRegistryBuilder registry)
{
    registry.HasDefaultSchema("sales");
    registry.Map<Order, OrderConfiguration>();
    registry.Map<Customer>();

    registry.ConfigureProperties<decimal>(ModelCreationPhase.BeforeEntityConfigClass, c => c.HasPrecision(18, 6));
    registry.ConfigureEntities(ModelCreationPhase.BeforeEntityConfigClass, m =>
        m.Entity<Customer>(e => e.ToTable("customers")));
}
```

## Table & Key Methods

```csharp
// Table name, chained schema, comment, and rename hint
builder.ToTable("orders")
    .HasSchema("sales")
    .HasComment("Customer purchase orders")
    .HasPreviousTableName("customer_orders", previousSchema: "dbo");

// Set only the schema while keeping the convention table name
builder.HasSchema("sales");

// Exclude a read-only ref stub or database view from migration SQL generation
builder.ToTable("products").HasSchema("inventory").ExcludeFromMigrations();

// Attach custom runtime metadata annotations (forwarded by ApplyDatabaseModelForPostgreSql / ApplyDatabaseModelForOracle)
builder.SetAnnotation("Audit:TrackChanges", true);

// Ignore non-database properties (single or multiple via anonymous type)
builder.Ignore(x => x.TransientDisplayTotal);
builder.Ignore(x => new { x.CachedLabel, x.UiSelected });

// Default OR named EF Core query filters (requires EntityWarden.EfCore)
// Single anonymous filter:
// builder.Ef.HasQueryFilter(x => !x.IsDeleted);
// Or multiple named filters:
builder.Ef
    .HasQueryFilter("SoftDelete", x => !x.IsDeleted)
    .HasQueryFilter("Tenant", x => x.TenantId == currentTenantId);

// Single-column primary key with explicit constraint name
builder.HasKey(x => x.Id)
    .HasName("pk_orders");

// Composite primary key
builder.HasKey(x => new { x.OrderId, x.LineNumber })
    .HasName("pk_order_lines");
```

| Method | Purpose |
| --- | --- |
| `ToTable(name, schema?)` | Sets physical table name (and optional schema) |
| `HasSchema(schema)` | Sets schema (chained after `ToTable(...)` or standalone) |
| `HasPreviousTableName(oldName, oldSchema?)` | Hints table rename during `generate` |
| `HasComment(comment)` | Emits `COMMENT ON TABLE` |
| `ExcludeFromMigrations(bool = true)` | Keeps entity for queries/FKs and EF Core bridge (`ApplyDatabaseModelForPostgreSql` / `ApplyDatabaseModelForOracle`), but skips migration SQL |
| `SetAnnotation<TValue>(name, value)` / `GetAnnotation<TValue>(name)` / `HasAnnotation(name)` | Attaches or reads custom entity/column metadata (forwarded by EF Core bridge) |
| `Ignore(x => x.Prop)` | Excludes property from schema & SQL |
| `Ef.HasQueryFilter(x => ...)` / `Ef.HasQueryFilter(key, x => ...)` | EF Core runtime query filters (`EntityWarden.EfCore`, zero DDL impact) |
| `HasKey(x => x.Id)` / `HasKey(...).HasName("pk_...")` | Single or composite PK and explicit constraint name |
| `OwnsOne(x => x.Nav, owned => ...)` | Inline table-split owned value objects (supports nested `OwnsOne`, `Property`, `Ignore`, `HasIndex`) |

## Owned Value Objects (`OwnsOne`)

Map value objects inline onto the owner's table using `OwnsOne` (columns default to `{Nav}_{Prop}` formatted with your naming convention):

```csharp
builder.OwnsOne(x => x.BillingAddress, a =>
{
    a.Property(x => x.City).HasMaxLength(100);
    a.Property(x => x.ZipCode).HasMaxLength(20);
    a.HasIndex(x => x.ZipCode);
    a.Ignore(x => x.DisplayLine);
});

// Nullable navigation (Address? ShippingAddress): all owned columns default to NULL
builder.OwnsOne(x => x.ShippingAddress, a =>
{
    a.Property(x => x.City).HasColumnName("ship_city").HasMaxLength(100);
    a.OwnsOne(x => x.Coordinates, g =>
    {
        g.Property(x => x.Latitude).HasPrecision(9, 6);
        g.Property(x => x.Longitude).HasPrecision(9, 6);
    });
});
```

When the navigation property is nullable (`Address?`), all mapped owned columns automatically default to `NULL` in SQL (even if the value object's C# properties are non-nullable). Explicitly calling `.IsRequired()` inside a nullable owned navigation is rejected by both `SchemaFinalizer` and `entity-warden doctor`.

## Column Configuration (`Property(x => x.Prop)`)

```csharp
builder.Property(x => x.Code)
    .HasColumnName("order_code")
    .HasMaxLength(32)
    .IsRequired()
    .HasDefaultValue("ORD-NEW");

builder.Property(x => x.FullTotal)
    .HasComputedColumnSql(expr => expr.Column(x => x.Subtotal).Math().Plus(x => x.Tax))
    .IsStored();

builder.Property(x => x.RowVersion)
    .IsRowVersion(); // Uses PostgreSQL xmin when property is uint
```

| Category | Methods |
| --- | --- |
| **Naming & Types** | `HasColumnName`, `HasPreviousColumnName`, `HasColumnType`, `HasMaxLength`, `HasPrecision(p)` / `HasPrecision(p, s)`, `IsUnicode(bool)`, `IsRequired(bool)`, `ValidateExistingRows(bool)` |
| **Defaults & Generation** | `HasDefaultValue<TValue>(value)`, `HasDefaultValueSql(sql)`, `HasComputedColumnSql(expr / sql)`, `IsStored(bool stored = true)`, `ValueGeneratedOnAdd(isIdentity: true)`, `UseIdentityByDefaultColumn()`, `UseIdentityAlwaysColumn()`, `HasIdentityOptions(IdentityColumnOptions)`, `ValueGeneratedOnAddOrUpdate()`, `ValueGeneratedNever()` |
| **Concurrency & Metadata** | `IsRowVersion()`, `HasComment(text)`, `SetAnnotation<TValue>(name, value)` |
| **EF Core Runtime-Only (`.Ef`)** | `Ef.HasSentinel(value)`, `Ef.IsConcurrencyToken(bool = true)` (in `EntityWarden.EfCore`, chainable with zero DDL/snapshot impact) |
| **Type Conversions** | `HasConversion<TProvider>()` / `HasConversion(Type)`, plus `HasConversion(ValueConverter)` in `EntityWarden.EfCore` |

### Identity Columns

Configure database-generated identity columns using `UseIdentityByDefaultColumn()` (`GENERATED BY DEFAULT AS IDENTITY`), `UseIdentityAlwaysColumn()` (`GENERATED ALWAYS AS IDENTITY`), and optional sequence settings via `HasIdentityOptions(IdentityColumnOptions)`:

```csharp
builder.HasKey(x => x.Id);
builder.Property(x => x.Id)
    .UseIdentityAlwaysColumn()
    .HasIdentityOptions(new IdentityColumnOptions
    {
        StartValue = 1000,
        IncrementBy = 1,
        MinValue = 1,
        MaxValue = 9_999_999,
        Cyclic = false,
        NumbersToCache = 20
    });
```

Properties without a setter (such as `public long Id { get; }`) are ignored by convention, matching EF Core. Explicitly referencing them via `HasKey(...)` or `Property(...)` includes them in the schema.

### Virtual vs. Stored Computed Columns

Chain `.IsStored(bool stored = true)` after `HasComputedColumnSql(...)` to control persistence. Pass `.IsStored(false)` to emit `GENERATED ALWAYS AS (...) VIRTUAL` (Oracle, PostgreSQL 18+), or `.IsStored()` / `.IsStored(true)` for `STORED`:

```csharp
builder.Property(x => x.FullName)
    .HasComputedColumnSql("first_name || ' ' || last_name")
    .IsStored(false); // VIRTUAL computed column
```

### Untyped `EntityBuilder` & Standalone Model Building

When writing reflection-free convention callbacks in `ConfigureEntities(...)`, the non-generic `EntityBuilder` exposes string-based overloads (`FindProperty(string name)`, `Property(string name)`, and `HasIndex(params string[] propertyNames)`).

To inspect or build a `EntityWardenModel` directly in tests or tooling without running the full DI container, call `EntityWardenModel.Build(Action<EntityWardenOptionsBuilder>)`.

### Column Ordering (`CREATE TABLE`)

Columns in `CREATE TABLE` follow EF Core's deterministic order: explicit `.HasColumnOrder(int)` first, then primary key columns (in `HasKey(...)` order), then non-PK properties on the derived class in C# declaration order (with owned-navigation columns inline), then base-class properties walking up the inheritance chain, and finally shadow properties sorted alphabetically.
