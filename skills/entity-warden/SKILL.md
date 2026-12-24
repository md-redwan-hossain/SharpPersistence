---
name: entity-warden
description: >-
  Generate type-safe, dialect-aware SQL CHECK constraint expressions in C# using
  EntityWarden's SqlCheckConstraintBuilder across PostgreSQL, SQL Server, MySQL, Oracle, and SQLite,
  and load tagged SQL queries with SqlParser and generated IParsedSqlStorage extensions.
---

# EntityWarden Check Constraints (`SqlCheckConstraintBuilder`)

Use `SqlCheckConstraintBuilder` (`using EntityWarden;` + `using EntityWarden.Enums;`).
Never use the obsolete `SqlCheckConstraintGenerator`, `Rdbms`, or `SqlNamingConvention`.

## Setup

```csharp
// Non-generic (multi-entity)
var cc = new SqlCheckConstraintBuilder
{
    Dialect = SqlDialect.PostgreSql,            // PostgreSql | MySql | SqlServer | Oracle | Sqlite
    IdentifierCase = SqlIdentifierCase.LowerSnakeCase, // LowerSnakeCase | UpperSnakeCase | PascalCase | CamelCase | LowerCase | UpperCase
    DelimitIdentifiers = true,                  // required
    NestedSeparator = "_"                       // optional, default "_"
};

// Entity-scoped generic (single entity — combines cc + cc.For<Order>() into one object)
var orderCc = new SqlCheckConstraintBuilder<Order>
{
    Dialect = SqlDialect.PostgreSql,
    IdentifierCase = SqlIdentifierCase.LowerSnakeCase,
    DelimitIdentifiers = true
};
```

Every predicate/built expression implicitly converts to `string` (`HasCheckConstraint("name", expr)` or `string sql = expr;`)—there is no `.Build()` method.

## Column Selection Rules

- **Avoid lambda parameter shadowing:** When nesting inside `builder.ToTable(t => ...)`, use a distinct parameter name in `Column(...)` (e.g. `t` for the table builder and `x` or `e` for the entity) instead of reusing `x` in both lambdas.

- **`order.Column(x => x.Prop)`**: Single-level properties only (throws `ArgumentException` on nested chains).
- **`order.NestedColumn(x => x.Address.Country)`**: Owned/nested properties, joined with `NestedSeparator` and transformed by `IdentifierCase`.
- **`cc.RawColumn<TProp>("col_name")`**: Shadow or custom-named DB columns. **Ignores `IdentifierCase`** (preserves exact casing; still respects `DelimitIdentifiers` / `.WithDelimiter()` / `.WithoutDelimiter()`).

## Fluent Operations

- **Comparisons (value, lambda/column, or `SqlBuiltExpression`):** `EqualTo`, `NotEqualTo`, `GreaterThan`, `GreaterThanOrEqual`, `LessThan`, `LessThanOrEqual`, `Between` / `NotBetween` (values, column lambdas `Between(x => x.Min, x => x.Max)`, or `SqlColumnBuilder` pairs; use `BetweenRawColumns` / `NotBetweenRawColumns` for raw column names), `In` / `NotIn` (`params TProp[]` or `IEnumerable<TProp>`), `IsNull`, `IsNotNull`.
  - `EqualTo(null)` / `NotEqualTo(null)` render `IS NULL` / `IS NOT NULL`.
  - Use `*RawColumn` / `*RawColumns` when comparing against a raw string column name (`EqualToRawColumn("usr_Email")`).
  - `SqlBuiltExpression` (from `Case()` or `Raw(...)`) also supports `EqualTo`, `NotEqualTo`, `GreaterThan`, `GreaterThanOrEqual`, `LessThan`, `LessThanOrEqual`, `IsNull`, and `IsNotNull`, returning a `SqlPredicate`.
  - Custom column mapping: set `ColumnNameResolver` on `SqlCheckConstraintBuilder`; `cc.For<Order>()` returns `SqlEntityScope<Order>`.
- **Column-level raw predicates:**
  - `col.RawPredicate("~ '^ORD-[0-9]+$'")` — appends a postfix/infix raw condition after the rendered column (`"code" ~ '^ORD-[0-9]+$'`).
  - `col.RawPredicate(c => $"REGEXP_LIKE({c}, '^ORD-[0-9]+$')")` — formats a function-wrapped or multi-reference raw predicate using the rendered column without magic placeholders.
- **String (`string` columns only):** `.Length()` (returns comparisons only—no math), `.Trim()`, `.Lower()`, `.Upper()`, `.Like(pattern)`, `.NotLike(pattern)`.
  - Reject whitespace: `col.Trim().Length().GreaterThan(0)` (for **Oracle**, use `col.Trim().IsNotNull()` because Oracle treats `''` as `NULL`).
- **Arithmetic (`INumber<T>` / `INumber<T>?` columns only):** `.Math()` unlocks `.Plus(...)`, `.Minus(...)`, `.MultiplyBy(...)`, `.DivideBy(...)`, `.Modulo(...)` (emits `MOD(a, b)` on Oracle), and `.Abs()`, plus numeric comparisons.
- **Coalesce:** `.Coalesce(fallbackValue)` or `.Coalesce(x => x.FallbackColumn)`.
- **Value-converter helpers:**
  - Enums: `.EnumAsString()` (`'Draft'`) / `.EnumAsNumeric()` (`1`, default).
  - Booleans: `.BoolAsNumeric()` (re-types `bool` to `int` for `.EqualTo(1)` / `.EqualTo(0)`) / `.BoolAsString()` (re-types `bool` to `string` for `.EqualTo("Y")`). Note: both `SqlDialect.SqlServer` and `SqlDialect.Oracle` emit `1`/`0` for `bool` literals by default.
- **Logical, Conditional & `CASE`:** `cc.And(...)`, `cc.Or(...)`, `.And(...)`, `.Or(...)`, `.Not()`, `cc.If(condition).Then(requirement)` (renders `(NOT (condition) OR requirement)`, works in all dialects including Oracle), `cc.RawPredicate("...")`, and `cc.Case().When(predicate).Then(then).EndWithElse(elseExpr)` / `.End()`.

## Examples

```csharp
// EF Core HasCheckConstraint (implicit string conversion, no .Build())
var order = cc.For<Order>();

builder.ToTable(t =>
{
    t.HasCheckConstraint("ck_order_country",
        order.NestedColumn(x => x.ShippingAddress.Country).Length().In(2, 3));

    t.HasCheckConstraint("ck_order_net_total",
        order.Column(x => x.Subtotal).Math().Minus(order.Column(x => x.Discount).Coalesce(0m).Math()).GreaterThan(0));

    // DateOnly day-span arithmetic (renders dialect-appropriate date diff; returns SqlNumericExpression)
    t.HasCheckConstraint("ck_order_window",
        order.Column(x => x.DueDate).Minus(x => x.OrderDate).Between(0, 90));

    t.HasCheckConstraint("ck_order_status",
        order.Column(x => x.Status).EnumAsString().In(OrderStatus.Draft, OrderStatus.Confirmed));

    t.HasCheckConstraint("ck_order_priority",
        order.Column(x => x.IsPriority).BoolAsNumeric().EqualTo(1));

    t.HasCheckConstraint(
        "ck_order_shipped_at",
        cc.If(order.Column(x => x.Status).EqualTo(OrderStatus.Shipped))
          .Then(order.Column(x => x.ShippedAt).IsNotNull())
    );

    t.HasCheckConstraint(
        "ck_order_status_timestamps",
        cc.And(
            cc.If(order.Column(x => x.Status).EqualTo(OrderStatus.Shipped))
              .Then(order.Column(x => x.ShippedAt).IsNotNull()),
            cc.If(order.Column(x => x.Status).EqualTo(OrderStatus.Cancelled))
              .Then(order.Column(x => x.CancelledAt).IsNotNull())
        )
    );

    // Multi-branch CASE (for PostgreSQL/MySQL; for Oracle prefer cc.If(...).Then(...))
    t.HasCheckConstraint(
        "ck_order_discount_tier",
        cc.Case()
            .When(order.Column(x => x.Total).GreaterThan(100m))
            .Then(order.Column(x => x.Discount).LessThanOrEqual(50m))
            .EndWithElse(order.Column(x => x.Discount).LessThanOrEqual(10m))
    );

    t.HasCheckConstraint("ck_order_tenant",
        cc.RawColumn<Guid>("tenant_id").NotEqualTo(Guid.Empty));
});
```

## Using with `EntityWarden`

`EntityBuilder<TEntity>.HasCheckConstraint`, `PostgreSqlIndexBuilderExtensions.HasFilter` (`EntityWarden.PostgreSql`), and `PostgresExclusionConstraintBuilder<TEntity>.HasFilter` accept `Func<ISqlPredicateBuilder<TEntity>, SqlPredicate>`, and `ColumnBuilder<TEntity>.HasComputedColumnSql`, `EntityBuilder<TEntity>.HasFunctionalIndex`, and `PostgresExclusionConstraintBuilder<TEntity>.WithExpression` accept `Func<ISqlExpressionBuilder<TEntity>, SqlBuiltExpression>` (all backed by `SqlExpressionBuilder<TEntity>`, inheriting `Dialect` and `IdentifierCase` automatically). For full migrator setup, registries, and CLI usage, see the `entity-warden` skill.

```csharp
// Global defaults in AddDbMigrator (defaults: DelimitIdentifiers = true, NestedColumnSeparator = "_")
options.ConfigureSqlExpressionBuilder(cc => cc
    .UseDelimitedIdentifiers(false)
    .UseNestedColumnSeparator("__"));

// Entity configuration
builder.HasCheckConstraint(
    "ck_orders_discount",
    cc => cc.Column(x => x.Discount).LessThanOrEqual(
        cc.Case()
            .When(cc.Column(x => x.IsVip).EqualTo(true)).Then(50m)
            .EndWithElse(10m)));

builder.HasCheckConstraint(
        "ck_orders_shipping_zip",
        cc => cc.NestedColumn(x => x.Shipping.ZipCode).IsNotNull())
    .UseDelimitedIdentifiers(true)
    .UseNestedColumnSeparator("__");

builder.HasCheckConstraint(
    "ck_orders_code",
    cc => cc.Column(x => x.Code).RawPredicate("~ '^ORD-[0-9]+$'"));
```

## Migrating from `SqlCheckConstraintGenerator`

| Legacy (`SqlCheckConstraintGenerator`) | New (`SqlCheckConstraintBuilder`) |
| :--- | :--- |
| `new SqlCheckConstraintGenerator(Rdbms.PostgreSql, SqlNamingConvention.LowerSnakeCase, delimitString: false)` | `new SqlCheckConstraintBuilder { Dialect = SqlDialect.PostgreSql, IdentifierCase = SqlIdentifierCase.LowerSnakeCase, DelimitIdentifiers = false }` |
| `cc.EqualTo(nameof(T.Prop), "val", SqlOperandType.Value)` | `entity.Column(x => x.Prop).EqualTo("val")` |
| `cc.EqualTo(nameof(T.A), nameof(T.B), SqlOperandType.Column)` | `entity.Column(x => x.A).EqualTo(x => x.B)` |
| `cc.GreaterThan(nameof(T.Name), 3, SqlDataType.VarChar)` | `entity.Column(x => x.Name).Length().GreaterThan(3)` |
| `cc.EqualTo(nameof(T.Flag), 1, SqlDataType.Int)` *(on `bool` with `0`/`1` converter)* | `entity.Column(x => x.Flag).BoolAsNumeric().EqualTo(1)` |
| `cc.EqualTo("col", true, useIsOperator: true)` | `entity.Column(x => x.Col).EqualTo(true)` *(or `cc.RawPredicate("col IS TRUE")`)* |
| `cc.Math([(nameof(T.A), SqlMathOperator.Add), (nameof(T.B), null)], SqlComparisonOperator.Equal, 50)` | `entity.Column(x => x.A).Math().Plus(x => x.B).EqualTo(50)` |
| `cc.Math([(nameof(T.EndDate), SqlMathOperator.Subtract), (nameof(T.StartDate), null)], SqlComparisonOperator.LessThan, 364)` *(on `DateOnly` / `DateOnly?`)* | `entity.Column(x => x.EndDate).Minus(x => x.StartDate).LessThan(364)` *(PostgreSQL/Oracle `a - b`, SQL Server `DATEDIFF(day, b, a)`, MySQL `DATEDIFF(a, b)`, SQLite `(julianday(a) - julianday(b))`)* |
| `cc.Case().When(cond, then).EndWithElse(1)` | `cc.If(cond).Then(then)` *(preferred for conditional rules, Oracle-safe)* or `cc.Case().When(cond).Then(then).EndWithElse(1)` |
| `delimitLeftOperand: false` / `delimitColumnName: true` | `.WithoutDelimiter()` / `.WithDelimiter()` |

## SQL File Auto-Copy & Generated `IParsedSqlStorage` Extensions

`EntityWarden` automatically copies non-migration `.sql` files to `entity_warden_sql_files/<AssemblyName>/` in the build/publish output and runs `SqlStorageExtensionGenerator` to emit strongly typed `Get<PascalTag>Sql()` extension methods on `IParsedSqlStorage`:

```sql
-- Queries/Orders.sql
-- #start# get_active_orders
SELECT id, total FROM orders WHERE status = 'active';
-- #end# get_active_orders
```

```csharp
// Compile-time generated extension method (no magic strings):
string sql = parsedSqlStorage.GetActiveOrdersSql();
```

- **Diagnostics (`EWSQL001`–`EWSQL005`):** Flags empty/unclosed blocks, duplicate `#end#`, duplicate tags across files, and generated C# method name collisions.
- **Runtime parsing (`SqlParser`) & validation (`SqlCheckRenderer`):** Load tagged SQL blocks via `SqlParser.ParseFromStorage(directoryName: "entity_warden_sql_files", throwIfDirectoryNotExists: false)` or `SqlParser.ParseFromString(sqlContent)`. Unquoted column identifiers (including dot-qualified `table.column` / `schema.table.column`) must match `^[A-Za-z_][A-Za-z0-9_$]*$` per segment; null bytes (`\0`) and non-finite `Half`/`float`/`double` literals throw.
- **MSBuild properties:** `<EntityWardenAutoCopySqlFiles>` (default `true`), `<EntityWardenGenerateSqlExtensions>` (default `true`), `<EntityWardenSqlOutputFolder>` (default `entity_warden_sql_files`), and `<EntityWardenSqlExclude>`.

---

# EntityWarden

Use `EntityWarden.PostgreSql` or `EntityWarden.Oracle` (which transitively include `EntityWarden`, plus `EntityWarden.EfCore.PostgreSql` or `EntityWarden.EfCore.Oracle` when bridging to `DbContext`) for C#-first schema definitions, idempotent SQL migration scripts, and compile-time entity discovery across PostgreSQL and Oracle.

## Dedicated Migrator Project Architecture

- **Single dedicated migrator console project** (e.g., `src/MyApp.DbMigrator`) - do **not** split into separate startup vs. destination projects or embed migration scripts in an application host unless explicitly requested.
- That migrator project declares `[assembly: EntityRegistryRoot]` (or `<EntityRegistryRoot>true</EntityRegistryRoot>`), configures `AddDbMigrator(...)` or `IDesignTimeDbMigratorFactory`, references all module assemblies, and owns `DbMigrator/` (`Scripts/` including `entity-warden-runlist.jsonc`, and `Snapshots/`).
- `entity-warden` targets this single project via `entity-warden-config.json` (`defaultProject`) or `--project <PATH>`.
- **PostgreSQL pooling & Oracle lock timeouts:** PostgreSQL migrations use session-level `pg_advisory_lock` and session timeouts (never use PgBouncer `pool_mode = transaction`; use a direct or session-pooled connection). `UseCommandTimeout` also governs Oracle `DBMS_LOCK.REQUEST` wait time (`<= 0` waits indefinitely).

## DI & Setup (`AddDbMigrator`)

```csharp
// AssemblyInfo.cs (place assembly-level attributes in AssemblyInfo.cs, not Program.cs)
using EntityWarden.Attributes;
[assembly: EntityRegistryRoot]

// Program.cs
using Npgsql;
using EntityWarden.Enums;
using EntityWarden.Configuration;
using EntityWarden.Enums;
using EntityWarden.Generated;

builder.Services.AddDbMigrator(opt =>
{
    // PostgreSQL (defaults: LowerSnakeCase, history table __entity_warden_logs in public)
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
- Inject `IDbMigrator` at runtime (`CanConnectToDatabaseAsync(CancellationToken cancellationToken = default)`, `HasPendingMigrationAsync(CancellationToken cancellationToken = default)`, `MigrateAsync(MigrateOptions? options = null, CancellationToken cancellationToken = default)`, `UndoAsync(UndoOptions options, CancellationToken cancellationToken = default)`, `GetStatusAsync(CancellationToken cancellationToken = default)`, `GetPendingMigrationsAsync(CancellationToken cancellationToken = default)`, `GetAppliedMigrationsAsync(CancellationToken cancellationToken = default)`, `EnsureHistoryTableAsync(CancellationToken cancellationToken = default)`), and check `DbMigratorState.IsDesignTime` (equivalent to `EF.IsDesignTime`) to skip runtime migrations during `entity-warden` CLI bootstrapping.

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
- **Index creation is explicit (not automatic like EF Core):** `EntityWarden` does **not** auto-create indexes on foreign keys. Chain `.HasIndex()` / `.HasIndex("custom_name")` on `HasForeignKey(...)` (or call `builder.HasIndex(...)`) whenever you want an index on the FK columns (especially on Oracle to avoid parent-table locks).
- Use `OwnsOne(x => x.Nav, a => ...)` for inline table-split owned value objects (supports `Property`, `Ignore`, `HasIndex`, and nested `OwnsOne`; nullable navigations automatically make all owned columns nullable and reject `.IsRequired()`).
- Use `IsUnique()`, `HasDatabaseName(...)` on `IndexBuilder`, `IsDescending(...)` for per-column sort order, and `HasName(...)` on `KeyBuilder`.
- Common entity/column/sequence/options APIs: `ExcludeFromMigrations()` (read-only/external tables), `HasPreviousTableName(...)` & `HasPreviousColumnName(...)` (explicit rename hints), `HasColumnName(...)`, `HasColumnOrder(int)` (explicit `CREATE TABLE` column position), `HasColumnType(...)`, `HasComment(...)`, `HasDefaultValueSql(...)`, `IsUnicode(...)`, `ValueGeneratedOnAdd()` / `ValueGeneratedOnAddOrUpdate()` / `ValueGeneratedNever()`, `IsRowVersion()` (auto-maps `uint` properties to PostgreSQL `xmin` system column), `SetAnnotation(key, value)`, `WithExpression(...)` (exclusion constraint expression elements), sequence bounds (`HasMin(...)`, `HasMax(...)`, `IsCyclic(...)`), and `DbMigratorOptionsBuilder.UseCommandTimeout(...)`.
- **Deterministic `CREATE TABLE` column order**: Columns are ordered in 5 tiers: (1) explicit `.HasColumnOrder(int)` ascending, (2) primary key columns in `HasKey(...)` order, (3) non-PK CLR properties on the derived class in declaration order (`MetadataToken`) with owned-navigation columns inline, (4) base-class properties walking up the inheritance chain, and (5) shadow properties alphabetically.
- **EF Core runtime-only extensions (`EntityWarden.EfCore`):** Use `.Ef` on `ColumnBuilder` / `ColumnBuilder<T>` (`col.Ef.HasSentinel(true)`, `col.Ef.IsConcurrencyToken()`, chainable without lambdas) and on `EntityBuilder<T>` (`builder.Ef.HasQueryFilter(e => !e.IsDeleted)`, `builder.Ef.HasQueryFilter("Tenant", ...)`). These are `[JsonIgnore]` runtime settings with zero SQL DDL or snapshot impact.
- Use `HasFunctionalIndex("ix_name", expr => ...)` (single expression) or `HasFunctionalIndex("ix_name", ix => { ix.Column(...); ix.Expression(...).Descending().HasOperator(...); })` (mixed columns + expressions) for PostgreSQL expression indexes and Oracle function-based indexes (skipped by EF Core bridge; verified by name + uniqueness in `doctor --check-db`).
- **Zero-downtime & PostgreSQL fluent extensions (`EntityWarden.PostgreSql`):**
  - `.HasFilter(string?)` / `.HasFilter(expr => ...)` on `IndexBuilder` / `FunctionalIndexBuilder` is PostgreSQL-only (requires `EntityWarden.PostgreSql`; on Oracle, use `HasFunctionalIndex` with `Case().When(...).Then(...).End()`). Installing both `EntityWarden.PostgreSql` and `EntityWarden.Oracle` in the same project fails build with `EW099` unless `<EntityWardenAllowMultipleDialects>true</EntityWardenAllowMultipleDialects>` is explicitly set.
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

- **Domain (`EntityWarden.Abstractions`):** `[Entity]` (default ungrouped) and `[Entity<TGroup>]` where `TGroup : struct, IEntityGroup` (e.g., `public readonly record struct SalesGroup : IEntityGroup;`) - both support `ReadOnly = true` to auto-exclude stub/view entities from migrations; `[assembly: DisableEntityDiscovery]` (or `<DisableEntityDiscovery>true</DisableEntityDiscovery>`).
- **Migrator (`EntityWarden`):** `[EntityRegistry]`, `[EntityRegistry<TGroup>]` (`Configure(IEntityRegistryBuilder)` is optional - empty registries can be a single line `public sealed partial class SalesRegistry : IEntityRegistry;`), `[ReplaceEntity<TStub, TOwner>]` (on the owning `[EntityRegistry]`; auto-emits `ReplaceEntityTypes(...)` in `AddGeneratedEntityRegistries()` and omits `TStub` on any `[BindEntityRegistry]` `DbContext` that binds `TOwner`), `[EntityConfiguration<TEntity>]`, `[assembly: EntityRegistryRoot]` (or `<EntityRegistryRoot>true</EntityRegistryRoot>`).
- **Diagnostics:**
  - `EW001`-`EW003`, `EW005`-`EW007`: registry/configuration declaration (including duplicate `[EntityRegistry]` attributes), duplicate config, duplicate entity across registries, non-public entity/marker (including generic type arguments), orphan config warning (`EW006` ships in `EntityWarden.Abstractions`).
  - `EW008`-`EW013`: `[BindEntityRegistry<TRegistry>]` / `[EntityRegistryItem<TEntity>]` validation (`sealed partial DbContext`, `EW009` invalid `Exclude`+`ReadOnly`/`Pluralize` combination, duplicate bindings/items, unknown item, property collision, `DbMigratorModel`/`ApplyDatabaseModelForPostgreSql`/`ApplyDatabaseModelForOracle` wiring). Most `SPM` diagnostics include bundled IDE Roslyn CodeFixes.
  - `EW014`: `.IsRequired()` inside an optional `OwnsOne(...)`.
  - `EW015`: invalid `[ReplaceEntity<TStub, TOwner>]` or `ReplaceEntityTypes(...)` mapping (self-replacement, `ReadOnly = true` target, `TOwner` not belonging to the declaring `[EntityRegistry]`, conflicting owners, inaccessible types, or replacement cycles).
  - `EW016`: concrete entity type referenced in `[EntityRegistry]` `Configure(...)` (`registry.Map<T>()` or `m.Entity<T>(...)` inside `registry.ConfigureEntities(...)`) does not belong to that registry.
  - `EW017`: `[BindEntityRegistry<TRegistry>]` cannot auto-generate `OnModelCreating` because neither (or both) `EntityWarden.EfCore.PostgreSql` and `EntityWarden.EfCore.Oracle` are referenced.

## EF Core Bridge & `DbContext` Registry Binding (`EntityWarden.EfCore.PostgreSql` / `.Oracle`)

- Install `EntityWarden.EfCore.PostgreSql` (PostgreSQL) or `EntityWarden.EfCore.Oracle` (Oracle); both transitively reference `EntityWarden.EfCore` and configure provider-native identity columns (`UseIdentityByDefaultColumn`/`UseIdentityAlwaysColumn`/`HasIdentityOptions` on PostgreSQL; `UseIdentityColumn` on Oracle).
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

- `HasConversion<TProvider>()` and `HasConversion(Type)` are built into `ColumnBuilder` (`EntityWarden`); use `EntityWarden.EfCore`'s `.HasConversion(ValueConverter)` when you need a custom EF Core `ValueConverter` at runtime.
- Identity columns: configure `UseIdentityByDefaultColumn()`, `UseIdentityAlwaysColumn()`, and `HasIdentityOptions(new IdentityColumnOptions { StartValue = ..., IncrementBy = ..., MinValue = ..., MaxValue = ..., Cyclic = ..., NumbersToCache = ... })` on `Property(...)`. Get-only properties (`public long Id { get; }`) are ignored by convention like EF Core, and mapped when explicitly referenced via `HasKey(...)` or `Property(...)`.

## Script Naming Convention, Runlist & History Table

- **Public constants (`DbMigratorConsts`)**: All fixed convention names and paths are exposed on `EntityWarden.DbMigratorConsts` (`HistoryTableName`, `BaseDirectory`, `ScriptsDirectoryName`, `RepairsDirectoryName`, `SnapshotsDirectoryName`, `BaselineSnapshotsDirectoryName`, `RuntimeStateDirectoryName`, `ScriptsDirectory`, `RepairsDirectory`, `SnapshotsDirectory`, `RunlistFileName`, `RunlistOverridesFileName`, `UndoScriptSuffix`, `UndoSnapshotsDirectoryName`, `UndoLockFileName`, `IoTrxLockFileName`, `IoTrxBackupDirectoryName`, `UndoNotSupportedMarker`, `UndoCorrelationPrefix`).
- **Dev-time Undo Migrations (`AllowMigrationUndoIf` & `entity-warden undo`)**: `generate` automatically creates side-by-side idempotent `*.undo.sql` scripts (excluded from publish output) and alphabetically-sorted `EntityWarden/Snapshots/_undo/<id>.undo.json` reverse patches (including `previousLastScriptId`). When a valid forward operation cannot be reversed automatically (e.g., Oracle `DROP IDENTITY`), `generate` preserves reversible undo statements and links each irreversible statement with a 32-char UUIDv7 comment (`-- undo: <uuidv7>` in UP `.sql`, `-- UNDO_NOT_SUPPORTED_OR_DETERMINISTIC` + `-- undo: <uuidv7>` in `.undo.sql`). `entity-warden undo` unconditionally blocks while `-- UNDO_NOT_SUPPORTED_OR_DETERMINISTIC` remains in `.undo.sql` (protecting against Oracle partial DDL auto-commits). Undo is fail-closed by default - enable with `opt.AllowMigrationUndoIf(() => ...)` (or `opt.AllowMigrationUndoIf(sp => ...)`). Always scoped to a required `--registry` (or `--resume` from `DbMigrator/.entity-warden-runtime-state/.undo.lock`), with interactive Spectre.Console confirmation, snapshot checksum drift checks, hand-edited SQL warnings, overrides reference checks, and cross-module dependency blocking.
- **Crash-Proof Disk Transactions (`.io-trx.lock`) & Snapshot `lastScriptId`**: Every per-registry snapshot (`EntityWarden/Snapshots/<Registry>.json`) and `_global.json` records a top-level `"lastScriptId"` right before `"tables"` (forcing a Git merge conflict when two branches edit the same registry, while `doctor` flags invalid/dangling/cross-registry IDs as `Error` and behind IDs in base runlist order as `Warning`; `runlist sync --prune` warns without silently overwriting `lastScriptId`). File-mutating commands (`generate`, `runlist sync`, `ef translate-migrations`) compute outputs in memory and commit disk writes through `FileOperationJournal` (`DbMigrator/.entity-warden-runtime-state/.io-trx.lock` + `.io-trx.bak/` + workspace mutex); any interrupted transaction is automatically rolled back on the next `generate`, `migrate`, `undo`, or `runlist sync` run.
- **Convention folders (`DbMigrator/`)**: Generated SQL scripts and runlists always live in `EntityWarden/Scripts/`, and `camelCase` SQL-first per-registry JSON snapshots (`snapshotVersion`, `dialect`, SQL DDL + `entityName`/`propertyName` rename anchors, sorted deterministically) live in `EntityWarden/Snapshots/`. `generate` interactively prompts to rename orphaned snapshots on registry renames (failing fast in `--ci`), aborts on cross-registry table moves before writing files, and reports all script/snapshot/runlist side effects in both real and `--dry-run` modes.
- **Script filenames**: Every generated `.sql` file (registry, `_global` for `CREATE`/`ALTER` extensions and enums, and `_deferred` for circular FKs and `DROP EXTENSION`/`DROP TYPE`) uses `{guid_without_hyphens}_{yyyyMMddHHmmss}_{lower_snake_name}.sql` (e.g., `019ac0e8b3a27f1d9c4e5b2a1f8d3c01_20261126062500_add_trading_type.sql`).
  - Prefix is a 32-char lowercase hex UUIDv7 (`Guid.CreateVersion7().ToString("N")`) with no hyphens, so files sort chronologically and script IDs are read directly from filenames without opening `.sql` files.
  - Migration names are normalized to `lower_snake_case` (spaces, hyphens, and PascalCase become `_`).
  - Translated EF Core scripts in `_translated/` use `{guid_without_hyphens}_{normalized_ef_migration_id}.sql`.
- **Runlist (`entity-warden-runlist.jsonc` & `entity-warden-runlist.overrides.jsonc`)**: Stores script IDs as 32-char lowercase hex GUID strings without hyphens. To override execution order (e.g., inserting an `--allow-empty` backfill between expand/contract scripts or fixing parallel branch order), create `EntityWarden/Scripts/entity-warden-runlist.overrides.jsonc` as a JSONC array of ordered GUID sequences (`string[][]`, min 2 existing script IDs per sequence, `//` comments and trailing commas allowed). Effective order is resolved via deterministic topological sort (enforcing override edges strictly while preserving base runlist order for unconstrained scripts, failing fast on cycles/missing/duplicate IDs, and warning in `doctor --check-db` if an unapplied script precedes an already-applied script); `generate` and `runlist sync` never overwrite `entity-warden-runlist.overrides.jsonc`.
- **History table columns** (`__entity_warden_logs`, schema configurable via `UseHistorySchema(schema)`):
  - `script_id` *(PK)*: `uuid NOT NULL` (PostgreSQL) / `VARCHAR2(36) NOT NULL` (Oracle, 32-char hex without hyphens) - identifies scripts independently of registry/folder/filename renames.
  - `script_name`: `varchar(512) NOT NULL` (PostgreSQL) / `NVARCHAR2(512) NOT NULL` (Oracle) - informational relative path under the migrations directory.
  - `checksum_sha256`: `varchar(64) NOT NULL` (PostgreSQL & Oracle) - lowercase hex SHA-256 of the normalized SQL body for tamper detection.
  - `applied_at`: `timestamp with time zone NOT NULL DEFAULT now()` (PostgreSQL) / `TIMESTAMP(7) WITH TIME ZONE DEFAULT SYSTIMESTAMP NOT NULL` (Oracle).

## `entity-warden` CLI Commands

- **Global flags & MSBuild**: pass `--project <PATH>`, `--no-build`, `--ci` (`--non-interactive`), `--verbose` (or `ENTITY_WARDEN_VERBOSE=1`), or `--ignore-version-mismatch` (or `ENTITY_WARDEN_IGNORE_VERSION_MISMATCH=1` to bypass `CliVersionGuard`). Common short aliases: `-g` (`--generate`), `-s` (`--source-path`), `-o` (`--output-path`), `-f` (`--force`), `-p` (`--port` / `--password`), `-d` (`--dialect` / `--directory`), `-r` (`--registry`). MSBuild automatically copies `EntityWarden/Scripts/**/*.sql` (excluding `*.undo.sql`) and runlists unless `<EntityWardenAutoCopyMigrationScripts>false</EntityWardenAutoCopyMigrationScripts>` is set.
- `entity-warden config --generate | --set-default [PATH] | --show` - scans the solution and writes, updates (interactive picker if path omitted), or inspects `entity-warden-config.json`.
- `entity-warden ui [--port <PORT>] [--no-open]` (default port `5077`, auto-probing `5077`-`5087` if busy) - launches the local read-only browser UI with a light/dark theme toggle, Doctor Markdown/text copy exports, Oracle **Invalid Routines** panel (`InvalidRoutinesPanel` via `OracleInvalidRoutineReader`), ERD table/entity search box (for 30k-40k class schemas), Entities explorer, Dependencies graph, Migrations (**Runlist**, **Pending Model Changes**, **Repair**, **Adapt**, **Idempotent SQL**), and `Ctrl/Cmd+K` search.
- `entity-warden sql migrator-user --dialect oracle [--user <USER>] [--password <PASSWORD>] [--tablespace <TS>]` & `entity-warden sql crud-user --dialect oracle [--user <USER>] [--password <PASSWORD>]` - prints one-time DBA bootstrap SQL to stdout (validates `--user`/`--tablespace` as safe unquoted SQL identifiers and rejects `"`/control chars/newlines in `--password`).
- `entity-warden sql idempotent -f|--file <PATH> [-d|--dialect postgresql|oracle] [-o|--output <PATH> | --in-place]` - converts raw PostgreSQL or Oracle DDL scripts (including hand-written `--allow-empty` scripts) into idempotent SQL while preserving comment headers and outer `BEGIN; ... COMMIT;` blocks, passing through already-idempotent and DML statements, and warning on `CONCURRENTLY` inside a transaction.
- `entity-warden doctor [--registry [Name]] [--check-db] [--runlist]` - validates DI wiring, entity configs, FK types, cross-registry collisions, runlist/override integrity, SQL DDL dependencies, and migration script coverage; with `--check-db`, also verifies live DB connectivity, `__entity_warden_logs`, user permissions, server version compatibility, live schema drift, and on Oracle `INVALID` PL/SQL routines (`OracleInvalidRoutineReader`).
- `entity-warden generate --name <Name> [--registry <Name>]... [--all] [--dry-run] [--ci] [--allow-empty] [--force-initial]` - generates idempotent SQL scripts named `{guidN}_{timestamp}_{lower_snake_name}.sql` and appends their 32-char GUIDs to `entity-warden-runlist.jsonc`. Falls back to `EntityWarden/Snapshots/_baseline/<Registry>.json` when no active snapshot exists; aborts if `Scripts/_translated/` exists without a baseline unless `--force-initial` is passed.
- `entity-warden runlist show [--recent <N>] [--checksums] [--script <ID_OR_NAME>]` & `entity-warden runlist sync [--prune] [--dry-run]` - inspects effective execution order (optionally computing normalized SHA-256 checksums and dialect-aware `UPDATE` SQL offline for matching scripts) or prefixes unprefixed `.sql` files with a 32-char UUIDv7 and repairs `entity-warden-runlist.jsonc`.
- `entity-warden migrate [--steps <COUNT> | --to [SCRIPT_ID]] [--dry-run] [--sync-ef-history] [--skip-permission-check] [--skip-data-check]` - runs catalog permission preflight and 5-check live data safety preflight (NOT NULL without DEFAULT, SET/MODIFY NOT NULL, string shrink, numeric narrowing, UNIQUE duplicates; also runs on `--dry-run`, 5s timeout per probe), then applies pending scripts under distributed lock (interactive picker if `--to` value is omitted).
- `entity-warden undo [--registry <Name>] [--steps <N> | --to [SCRIPT_ID]] [--dry-run] [--offline]` / `entity-warden undo --resume [--offline]` - interactive dev-time undo (requires `AllowMigrationUndoIf(...)`; prompts for registry/target when omitted interactively; `--offline` skips DB connectivity and reverts local files, snapshots, and runlist only; `_translated` legacy EF Core scripts are excluded from undo).
- `entity-warden repair [--name <Name>] [--registry [Name]] [--dry-run]` - scans applied migration scripts in effective runlist order against the live database (re-keying renamed objects instead of dropping them) and writes an idempotent repair SQL script to `EntityWarden/Scripts/_repairs/`.
- `entity-warden adapt [--registry [Name]] [--only-issues] [--json]` - read-only DB-to-C# adaptation report including case-mismatch detection (`.ToTable`/`.HasColumnName`/`.HasDatabaseName` snippets), unmapped columns/tables, and Markdown/text exports.
- `entity-warden status [--show-checksums]`, `entity-warden pending-scripts [--fail]`, & `entity-warden pending-model-changes [--registry [Name]] [--show-sql] [--fail]` (`status` automatically prints DB vs. disk SHA-256 hashes and dialect-aware `UPDATE __entity_warden_logs` SQL on checksum mismatches).
- `entity-warden annotate-entities --directory <DIR> [--entity-group-name <NAME> --entity-group-namespace <NAMESPACE>] [--read-only] [--dry-run]`.
- `entity-warden ef translate-configs --source-path <DIR> [--output-path <DIR>] [--namespace <NAMESPACE>] [--dry-run] [--no-attribute] [--force]` - converts `IEntityTypeConfiguration<T>` to `IEntityConfiguration<T>`, upgrades `HasFilter`/`HasCheckConstraint` expressions to `expr => ...`, and generates stub helpers for custom `.Metadata.*` calls.
- `entity-warden ef translate-migrations --source-path <DIR> [--dry-run] [--idempotent]` & `entity-warden ef sync-history [--schema <SCHEMA>] [--ef-history-table <TABLE>] [--dry-run]`.
- `entity-warden ef baseline -s|--source-path <DIR> [--registry <Name>]... [--force] [--dry-run]` - writes offline baseline snapshots under `EntityWarden/Snapshots/_baseline/<Registry>.json` (and `_baseline/_global.json`) without creating fake `.sql` files or runlist entries; `-s|--source-path` (required) builds the baseline from the last compiled EF Core `Migration.TargetModel` per `DbContext` so pending C# changes are excluded and emitted by `generate`; undo for the first post-baseline migration preserves `_baseline/` without dropping baseline tables.
