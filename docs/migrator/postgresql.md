# PostgreSQL Features

`SharpPersistence.Migrator.PostgreSql` provides first-class PostgreSQL DDL support.

```csharp
using SharpPersistence.Migrator.PostgreSql;
```

## Extensions & Native Enums

Register PostgreSQL extensions and enums inside `UsePostgreSql(...)`:

```csharp
builder.Services.AddDbMigrator(opt =>
{
    opt.UsePostgreSql(() => new NpgsqlConnection(connectionString))
        .HasPostgresExtension("btree_gist")
        .HasPostgresExtension("pg_trgm", schema: "extensions")
        .HasPostgresEnum<BookingStatus>("booking_status");

    opt.AddGeneratedEntityRegistries();
});
```

Global `CREATE`/`ALTER` statements for extensions and enums are emitted into `DbMigrator/Scripts/_global/` before registry tables are created, while `DROP EXTENSION` and `DROP TYPE` are deferred to `DbMigrator/Scripts/_deferred/` so dependent tables, columns, and indexes drop first.

## Tables: Unlogged, Tablespace & Storage Parameters

```csharp
builder.ToTable("session_cache")
    .IsUnlogged()
    .UseTablespace("fast_ssd")
    .HasStorageParameter(PostgresStorageParameter.Fillfactor, 80)
    .HasStorageParameter(PostgresStorageParameter.AutovacuumEnabled, true);
```

## Indexes: Methods, Operator Classes, Tablespace & Storage Parameters

```csharp
// GIN index for full-text search or JSONB
builder.HasIndex(x => x.Metadata)
    .HasDatabaseName("ix_events_metadata_gin")
    .HasMethod(PostgresIndexMethod.Gin)
    .HasOperator("jsonb_path_ops")
    .HasStorageParameter(PostgresIndexStorageParameter.FastUpdate, true)
    .UseTablespace("fast_ssd");
```

Available `PostgresIndexMethod` values: `BTree`, `Hash`, `Gist`, `SpGist`, `Gin`, `Brin`. Note that PostgreSQL does not support default B-tree indexes on `json` or `xml` columns—`db-migrator doctor` flags these as errors (use `jsonb` or an explicit GIN/expression index instead).


## Concurrent Indexes (`CREATE INDEX CONCURRENTLY`)

Mark an index with `.IsCreatedConcurrently()` so PostgreSQL builds it without write-locking the table:

```csharp
builder.HasIndex(x => x.CreatedAt)
    .HasDatabaseName("ix_orders_created_at")
    .IsCreatedConcurrently();

// Unique index treating NULL values as equal (PostgreSQL 15+ NULLS NOT DISTINCT)
builder.HasIndex(x => new { x.TenantId, x.DeletedAt })
    .IsUnique()
    .AreNullsDistinct(false);
```

To drop indexes without blocking concurrent table access (`DROP INDEX CONCURRENTLY IF EXISTS ...` emitted **before** `BEGIN;`), opt in per entity with `.UseConcurrentIndexDropStrategy()` (recommended for hot tables, including dropping older indexes) or per index with `.IsDroppedConcurrently()`:

```csharp
// Entity-level: any index dropped from this table uses DROP INDEX CONCURRENTLY
builder.UseConcurrentIndexDropStrategy();

// Index-level: mark a specific index to drop concurrently when modified or removed
builder.HasIndex(x => x.CreatedAt)
    .IsCreatedConcurrently()
    .IsDroppedConcurrently();
```

`PostgresDialectGenerator` automatically emits `CREATE [UNIQUE] INDEX CONCURRENTLY IF NOT EXISTS ...` **outside** the `BEGIN; ... COMMIT;` transaction block, and `PostgresMigrationDialect` executes each statement separately so PostgreSQL never rejects it with `25001`.
## Exclusion Constraints (`EXCLUDE USING`)

Create PostgreSQL exclusion constraints fluently with `HasExclusionConstraint(name)`:

```csharp
builder.HasExclusionConstraint("excl_bookings_room_slot")
    .HasMethod(PostgresIndexMethod.Gist)
    .WithElement(x => x.RoomId, PostgresExclusionOperator.Equals)
    .WithRange(x => x.StartsAt, x => x.EndsAt, PostgresExclusionOperator.Overlaps, PostgresRangeBounds.InclusiveLowerExclusiveUpper)
    .IncludeProperties(x => x.CustomerId)
    .HasFilter(expr => expr.Column(x => x.IsCancelled).EqualTo(false))
    .HasStorageParameter(PostgresIndexStorageParameter.Fillfactor, 90)
    .UseTablespace("fast_ssd");
```

You can also use `WithExpression` with `ISqlExpressionBuilder<TEntity>` for custom functions or raw SQL:

```csharp
builder.HasExclusionConstraint("excl_bookings_lower_code")
    .WithExpression(expr => expr.Column(x => x.Code).Lower(), PostgresExclusionOperator.Equals)
    .WithRange(x => x.StartsAt, x => x.EndsAt, PostgresExclusionOperator.Overlaps);
```

::: warning Requires `btree_gist` for Scalar Columns
When combining scalar equality (`=`) with GiST range overlaps (`&&`), add `.HasPostgresExtension("btree_gist")`. `db-migrator doctor` automatically warns if `btree_gist` is missing.
:::

## `xmin` System Concurrency Token

Properties of type `uint` marked with `.IsRowVersion()` automatically map to PostgreSQL's built-in `xmin` (`xid`) system column without creating an extra physical column.

## Alter Column Type Conversions (`ALTER COLUMN ... TYPE ... USING`)

PostgreSQL requires an explicit `USING` clause when altering a column between types without an implicit cast (such as `text` → `jsonb`, `varchar` → `integer`, or `bigint` → `timestamptz`). Use `OnAlterCastDirectly()` or `OnAlterCastUsing(...)` on any column builder (ignored during `CREATE TABLE` and `[JsonIgnore]` in snapshots):

```csharp
// Direct cast: USING "payload"::jsonb
builder.Property(x => x.Payload)
    .HasColumnType("jsonb")
    .OnAlterCastDirectly();

// Fluent transforms (auto-casts to target SQL type):
// USING COALESCE(NULLIF(LOWER(TRIM("status")), ''), 'pending')::"order_status"
builder.Property(x => x.Status)
    .OnAlterCastUsing(c => c.Trim().Lower().NullIfEmpty().Coalesce("pending").CastToTargetType());

// Case transforms (.Lower() / .Upper()) and Unix epoch conversion: USING to_timestamp("created_at")
builder.Property(x => x.CreatedAt)
    .OnAlterCastUsing(c => c.FromUnixEpoch());

// Custom expression (column identifier is injected safely):
builder.Property(x => x.IsActive)
    .OnAlterCastUsing(c => c.Expression(col => $"CASE WHEN {col} = 'Y' THEN TRUE ELSE FALSE END"));
```

### Composite Indexes with Operator Classes (`HasOperator`)

Attach PostgreSQL operator classes (`text_pattern_ops`, `jsonb_path_ops`, `gist_trgm_ops`, etc.) to individual keys in a composite index using `HasOperator(...)`:

```csharp
builder.HasIndex(x => new { x.TenantId, x.Email })
    .HasOperator(x => x.Email, "varchar_pattern_ops");
```

## Pre-Migration Permission Preflight

Before applying pending scripts, `db-migrator migrate` (and `db-migrator doctor --check-db`) inspects the pending SQL—including statements inside `DO $$ ... $$` blocks—and verifies required PostgreSQL privileges via read-only catalog checks:

- **Database & schemas**: `CREATE` on the current database when scripts create schemas; `CREATE` (and `USAGE` for referenced schemas) on target schemas for tables, indexes, sequences, types, views, functions, and procedures.
- **History table**: `SELECT` and `INSERT` on an existing `__db_migrator_logs` table (or `CREATE` on the history schema when it does not exist yet).
- **Existing tables**: table ownership (or superuser / owning role membership) for `ALTER TABLE` / `DROP TABLE` / `CREATE INDEX` / `DROP INDEX`, plus `INSERT`, `UPDATE`, `DELETE`, `TRUNCATE`, or `SELECT` privileges when pending scripts run DML on existing tables.
- **Extensions**: superuser or trusted-extension eligibility when scripts run `CREATE EXTENSION`.

Pass `--skip-permission-check` to `db-migrator migrate` to opt out in ephemeral test containers.

## Live Data Preflight

Before applying pending scripts (and during `db-migrator migrate --dry-run`), `PostgresDataPreflightChecker` inspects `pg_catalog` and runs short-circuiting `SELECT EXISTS (...)` probes (5s timeout per probe) to catch data violations before any DDL executes:

- `ADD COLUMN ... NOT NULL` without `DEFAULT`/`GENERATED` on a non-empty table.
- `ALTER COLUMN ... SET NOT NULL` when existing rows contain `NULL`.
- `varchar`/`char` length shrinks when existing rows exceed the new `char_length` (widenings are skipped).
- Numeric narrowing (`bigint` -> `int`/`smallint`, `numeric(p,s)`) when out-of-range values exist.
- `UNIQUE` constraints and unfiltered unique indexes when duplicate non-null values exist.

Violations fail fast before touching the database (or emit a yellow warning when an earlier `UPDATE`/`DELETE` modifies the table or a probe times out). Pass `--skip-data-check` to bypass.