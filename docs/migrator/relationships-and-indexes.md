# Relationships & Indexes

## Foreign Keys

Define foreign keys fluently with `HasForeignKey(...).References<TPrincipal>(...)`:

```csharp
using SharpPersistence.Migrator.Enums;

// Standard many-to-one foreign key
builder.HasForeignKey(x => x.AssignedUserId)
    .References<User>(u => u.Id)
    .HasConstraintName("fk_todos_users_assigned_user_id")
    .OnDelete(DbReferentialAction.Restrict);

// Composite foreign key
builder.HasForeignKey(x => new { x.TenantId, x.CustomerId })
    .References<Customer>(c => new { c.TenantId, c.Id })
    .HasConstraintName("fk_orders_customers")
    .OnDelete(DbReferentialAction.Cascade);

// Many-to-one foreign key with covering index (auto-named ix_{table}_{cols}, or pass an explicit name)
builder.HasForeignKey(x => x.CustomerId)
    .References<Customer>(c => c.Id)
    .OnDelete(DbReferentialAction.Restrict)
    .HasIndex(); // or .HasIndex("ix_orders_customer")

// One-to-one foreign key (unique index auto-named uq_{table}_{cols}, or pass an explicit name)
builder.HasForeignKey(x => x.UserId)
    .References<User>(u => u.Id)
    .HasConstraintName("fk_profiles_users_user_id")
    .HasUniqueIndex(); // or .HasUniqueIndex("uk_profiles_user")
```

### Circular Foreign Keys (Deferred Scripts)

When two registries or tables reference each other in a cycle, mark one side with `.IsCircular()`:

```csharp
builder.HasForeignKey(x => x.PrimaryAddressId)
    .References<Address>(a => a.Id)
    .IsCircular();
```

`db-migrator generate` separates circular foreign keys into `DbMigrator/Scripts/_deferred/` so both tables are created before the circular `ALTER TABLE ... ADD CONSTRAINT` runs.

### Referential Actions (`DbReferentialAction`)

* `DbReferentialAction.NoAction` *(default)*
* `DbReferentialAction.Restrict`
* `DbReferentialAction.Cascade`
* `DbReferentialAction.SetNull`
* `DbReferentialAction.SetDefault` *(PostgreSQL only; throws `NotSupportedException` on Oracle because Oracle foreign keys do not support `ON DELETE SET DEFAULT`)*

## Indexes

::: tip Explicit Index Creation (Unlike EF Core)
Unlike EF Core, `SharpPersistence.Migrator` **does not** automatically create indexes on foreign keys. Chain `.HasIndex()` / `.HasIndex("custom_name")`—or `.HasUniqueIndex()` / `.HasUniqueIndex("custom_name")` for 1:1 relationships—directly on `HasForeignKey(...).References<T>(...)` on any foreign key you want indexed (especially on Oracle, where unindexed foreign keys can cause table locks on parent deletes/updates):

```csharp
builder.HasForeignKey(x => x.CustomerId)
    .References<Customer>(c => c.Id)
    .OnDelete(DbReferentialAction.Restrict)
    .HasIndex();
```

*(When migrating from EF Core with `db-migrator translate-ef-configs`, the translator automatically emits explicit `builder.HasIndex(...)` statements for uncovered `N:1` foreign keys so your translated configs match EF Core's existing database indexes.)*
:::

```csharp
// Simple index with explicit name
builder.HasIndex(x => x.CustomerId)
    .HasDatabaseName("ix_orders_customer_id");

// Unique filtered index (type-safe filter expression)
builder.HasIndex(x => x.Email)
    .IsUnique()
    .HasDatabaseName("uq_users_active_email")
    .HasFilter(expr => expr.Column(x => x.IsDeleted).EqualTo(false));

// Composite covering index with sort direction
builder.HasIndex(x => new { x.TenantId, x.CreatedAt })
    .HasDatabaseName("ix_orders_tenant_created")
    .IsDescending(false, true)
    .IncludeProperties(x => new { x.Total, x.Status });
```

### Index Methods Reference

| Method | Purpose |
| --- | --- |
| `HasDatabaseName(name)` | Explicit index name (auto-truncated to dialect max identifier length) |
| `IsUnique(bool = true)` | Creates `UNIQUE INDEX` |
| `HasFilter(sql)` | PostgreSQL-only (`SharpPersistence.Migrator.PostgreSql`): raw partial index `WHERE` predicate |
| `HasFilter(expr => ...)` | PostgreSQL-only (`SharpPersistence.Migrator.PostgreSql`): type-safe partial index `WHERE` predicate using `ISqlPredicateBuilder<TEntity>` (on Oracle, use `HasFunctionalIndex` with `Case().When(...).Then(...).End()` instead) |
| `IncludeProperties(x => ...)` | Covering index `INCLUDE (...)` columns |
| `IsDescending(params bool[])` | Per-column `ASC` / `DESC` sort order |
| `HasMethod(...)` | PostgreSQL index method (`BTree`, `Gin`, `Gist`, `Hash`, etc.) |
| `UseTablespace(name)` | PostgreSQL index tablespace |
| `HasStorageParameter(...)` | PostgreSQL index `WITH (...)` parameters |

## Functional / Expression Indexes (`HasFunctionalIndex`)

Create PostgreSQL expression indexes and Oracle function-based indexes using the type-safe `ISqlExpressionBuilder<TEntity>` syntax. Functional indexes require an explicit index name as the first parameter and support all standard index modifiers (`IsUnique`, `HasFilter`, `IncludeProperties`, `HasMethod`, `IsCreatedConcurrently`, `IsDroppedConcurrently`, `AreNullsDistinct`, `UseTablespace`, `HasStorageParameter`).

```csharp
// Single expression (e.g. case-insensitive unique email)
builder.HasFunctionalIndex("ix_users_lower_email",
        expr => expr.Column(x => x.Email).Lower())
    .IsUnique()
    .IsCreatedConcurrently();

// Mixed columns + expressions (statement block)
builder.HasFunctionalIndex("ix_orders_tenant_code_total", ix =>
{
    ix.Column(x => x.TenantId);
    ix.Expression(expr => expr.Column(x => x.Code).Trim().Upper()).Descending();
    ix.Expression(expr => expr.Column(x => x.UnitPrice).Math().MultiplyBy(x => x.Quantity));
})
.IncludeProperties(x => x.Status)
.HasFilter(expr => expr.Column(x => x.IsDeleted).EqualTo(false));

// PostgreSQL trigram / operator class on an expression
builder.HasFunctionalIndex("ix_users_lower_name_trgm", ix =>
{
    ix.Expression(expr => expr.Column(x => x.FullName).Lower())
      .HasOperator("gin_trgm_ops");
})
.HasMethod(PostgresIndexMethod.Gin);
```

::: tip EF Core Bridge & Drift Checks
Functional indexes are skipped automatically by the EF Core runtime model bridge (EF Core does not support expression indexes) and are verified by name and uniqueness during `db-migrator doctor --check-db`.
:::
