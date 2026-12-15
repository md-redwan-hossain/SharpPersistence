---
name: sharp-persistence-abstractions
description: >-
  Use SharpPersistence.Abstractions IRepositoryCore<TEntity> and IEntityQuery<T> for composable,
  type-safe repository queries, projections, pagination, write/tracking operations, compile-time
  entity discovery attributes, and compile-time JSON payload discovery/binding generation in C#.
---

# SharpPersistence.Abstractions (`IRepositoryCore<TEntity>`)

Use `IRepositoryCore<TEntity>` (`using SharpPersistence;`) for clean, composable repository queries and persistence operations instead of `IRepositoryBase<TEntity>`'s combinatorial overloads.

## Composable Reads (`Query()`)

`repo.Query()` returns `IEntityQuery<TEntity>` (non-tracking by default unless `.EnableTracking()` is called):

- **Filter & Sort:** `.Where(predicate)`, `.OrderBy(selector)` / `.OrderByDesc(selector)` *(returns `IOrderedEntityQuery<TEntity>`)*, `.ThenBy(selector)`, `.ThenByDesc(selector)`
- **Tracking & Filters:** `.EnableTracking()`, `.IgnoreQueryFilters()`, `.IgnoreQueryFilters(filterKeys)`
- **Pagination & Projection:** `.OffsetPaginate(page, limit)`, `.Select(selector)` *(returns `IProjectedEntityQuery<TResult>`)*
- **Terminals:**
  - `.GetFirstOrDefaultAsync(ct)` -> `Task<T?>` (or `.TryGetFirstAsync(ct)` -> `Task<(bool Found, T Value)>` and `.Select(x => x.ValueProp).GetFirstOrNullAsync(ct)` for value types)
  - `.GetAllAsync(ct)` -> `Task<IList<T>>`
  - `.GetCountAsync(ct)` -> `Task<long>`
  - `.ExistsAsync(ct)` / `.ExistsAsync(condition, ct)` -> `Task<bool>`
  - `.EveryAsync(condition, ct)` -> `Task<bool>`
  - `.SumAsync(selector, ct)` *(for `int`, `long`, `float`, `double`, `decimal`, and their nullable counterparts)*
  - `.MinAsync(selector, ct)` / `.MaxAsync(selector, ct)` *(plus `.MinOrNullAsync` / `.MaxOrNullAsync` for nullable struct results on empty queries)*

## Writes & Tracking

- **Create:** `Create(entity)`, `CreateMany(entities)`, `CreateAsync(entity, ct)`, `CreateManyAsync(entities, ct)`
- **Update:** `Update(entity)`, `UpdateMany(entities)`
- **Delete:** `Remove(entity)`, `RemoveMany(entities)`, `RemoveManyDirectAsync(condition, ct)`, `RemoveManyDirectIgnoringFiltersAsync(condition, ct)`, `RemoveManyDirectIgnoringFiltersAsync(condition, filterKeys, ct)` *(executes bulk delete directly without loading entities)*
- **Attach/Track:** `TrackEntity(entity)`, `TrackEntities(entities)`

## Examples

```csharp
// Filtered, sorted, paginated projection (no tracking)
var activeOrders = await orderRepo.Query()
    .Where(x => x.CustomerId == customerId && x.IsActive)
    .OrderByDesc(x => x.CreatedAt)
    .OffsetPaginate(page: 1, limit: 20)
    .Select(x => new OrderSummary(x.Id, x.Total))
    .GetAllAsync(ct);

// Single entity with change tracking for update
var order = await orderRepo.Query()
    .Where(x => x.Id == orderId)
    .EnableTracking()
    .GetFirstOrDefaultAsync(ct);

// Existence / universal check / bulk delete
bool hasPending = await orderRepo.Query()
    .Where(x => x.CustomerId == customerId)
    .ExistsAsync(x => x.Status == OrderStatus.Pending, ct);

int deleted = await orderRepo.RemoveManyDirectAsync(x => x.Status == OrderStatus.Draft, ct);

int purged = await orderRepo.RemoveManyDirectIgnoringFiltersAsync(
    x => x.IsDeleted,
    [AppDbContext.SoftDeleteFilter],
    ct);

// Aggregates (single column or computed expression)
decimal total = await orderRepo.Query()
    .Where(x => x.IsPaid)
    .SumAsync(x => x.Total, ct);

decimal netTotal = await orderRepo.Query()
    .Where(x => x.IsPaid)
    .SumAsync(x => x.Subtotal - x.Discount, ct);

DateTime? latestOrderAt = await orderRepo.Query()
    .Where(x => x.CustomerId == customerId)
    .MaxOrNullAsync(x => x.CreatedAt, ct);
```

## Migrating from `IRepositoryBase<TEntity>` / `RepositoryBase<TEntity, TDbContext>`

1. **Interface & Base Class:**
   - Replace `IRepositoryBase<TEntity>` with `IRepositoryCore<TEntity>`.
   - Replace `RepositoryBase<TEntity, TDbContext>` with `RepositoryCore<TEntity, TDbContext>`.
2. **Reads & Checks:**

| Legacy (`IRepositoryBase<TEntity>`) | New (`IRepositoryCore<TEntity>.Query()`) |
| :--- | :--- |
| `GetOneAsync(cond, ct)` | `Query().Where(cond).GetFirstOrDefaultAsync(ct)` |
| `GetOneAsync(cond, enableTracking: true, ct)` | `Query().Where(cond).EnableTracking().GetFirstOrDefaultAsync(ct)` |
| `GetOneSortedAsync(cond, (sort, true), ct)` | `Query().Where(cond).OrderByDesc(sort).GetFirstOrDefaultAsync(ct)` |
| `GetOneSubsetAsync(cond, sel, ct)` | `Query().Where(cond).Select(sel).GetFirstOrDefaultAsync(ct)` |
| `GetAllAsync(cond, ct)` | `Query().Where(cond).GetAllAsync(ct)` |
| `GetAllSortedAsync(cond, (sort, false), ct)` | `Query().Where(cond).OrderBy(sort).GetAllAsync(ct)` |
| `GetAllSortedAndPaginatedAsync(page, limit, cond, (sort, true), ct)` | `Query().Where(cond).OrderByDesc(sort).OffsetPaginate(page, limit).GetAllAsync(ct)` |
| `GetAllSortedAndPaginatedSubsetAsync(page, limit, cond, sel, (sort, false), ct)` | `Query().Where(cond).OrderBy(sort).OffsetPaginate(page, limit).Select(sel).GetAllAsync(ct)` |
| `GetCountAsync(cond, ct)` | `Query().Where(cond).GetCountAsync(ct)` |
| `ExistsAsync(filter, match, ct)` | `Query().Where(filter).ExistsAsync(match, ct)` |
| `EveryAsync(filter, match, ct)` | `Query().Where(filter).EveryAsync(match, ct)` |

## Unit of Work & Transactions (`IUnitOfWork`, `IUnitOfWorkTransaction`)

- `IUnitOfWork` does **not** inherit `IDisposable` or `IAsyncDisposable` (the DI container owns the `DbContext` lifetime).
- `BeginTransaction([IsolationLevel])` / `BeginTransactionAsync([IsolationLevel,] ct)` return `IUnitOfWorkTransaction` (EF-Core-free wrapper around `IDbContextTransaction` with `Commit`/`CommitAsync`, `Rollback`/`RollbackAsync`, `IDisposable`/`IAsyncDisposable`, and `DbTransaction UnderlyingTransaction` for Dapper/ADO.NET). `IUnitOfWork.CurrentTransaction` exposes the active `DbTransaction?`.
- `UseTransactionAsync` accepts either `IUnitOfWorkTransaction` or `DbTransaction`.

```csharp
await using var tx = await unitOfWork.BeginTransactionAsync(ct);
await otherUnitOfWork.UseTransactionAsync(tx, ct);
await orderRepo.CreateAsync(order, ct);
await unitOfWork.SaveAsync(ct);
await tx.CommitAsync(ct);

// Safe to query or start another transaction immediately after CommitAsync
var saved = await orderRepo.Query().Where(x => x.Id == order.Id).GetFirstOrDefaultAsync(ct);
```

## Compile-Time Entity Discovery Attributes

`SharpPersistence.Abstractions` provides zero-dependency domain attributes (and transitively includes the Roslyn entity manifest generator):

- `[Entity]` - built-in attribute for ungrouped / single-registry projects. Set `[Entity(ReadOnly = true)]` to automatically exclude read-only reference/view entities from migrations.
- `[Entity<TGroup>]` where `TGroup : struct, IEntityGroup` - typed per-module/group discovery (e.g., `public readonly record struct BillingGroup : IEntityGroup;`), paired 1-to-1 with `[EntityRegistry<TGroup>]` and also supporting `ReadOnly = true`.
- `[assembly: DisableEntityDiscovery]` (or MSBuild `<DisableEntityDiscovery>true</DisableEntityDiscovery>`) - opts an assembly out of source generation.
- `[HideFromDbContextAssemblyScan]` - excludes an EF Core entity configuration from `ModelBuilder.ApplyScannedConfigurationsFromAssembly(...)` / `ApplyScannedConfigurationsFromAssemblies(...)`.
- Value objects: `EntityKey<TKey>` (`Key`), `KeyData<TKey, TData>` (`Key`, `Data`), and `PagedData<T>` (`Payload`, `TotalCount`).

```csharp
using SharpPersistence.Attributes;

// Group tag in Billing.Domain
public readonly record struct BillingGroup : IEntityGroup;

[Entity<BillingGroup>]
public sealed class Invoice
{
    public Guid Id { get; set; }
}

// Read-only reference entity (automatically excluded from migrations)
[Entity<BillingGroup>(ReadOnly = true)]
public sealed class RefUser
{
    public Guid Id { get; set; }
}
```

## Compile-Time JSON Payload Discovery & Bindings

Replace runtime reflection scanning for JSON column type handlers (e.g., Dapper `SqlMapper.AddTypeHandler`) with zero-reflection compile-time source generation:

- `[JsonPayload]` - marks a public, non-abstract, non-ref-like, closed concrete `class`, `struct`, or `record` for compile-time discovery.
- `[assembly: RegisterJsonPayload<T>]` - registers external or BCL closed types (e.g., `DateOnly`, `KeyData<long, string>`) without modifying their source.
- `[GenerateJsonPayloadBindings]` / `[GenerateJsonPayloadBindings<TContext>]` - placed on a `static partial class` in your composition root. Declare `private static void Bind<T>()` (or `Bind<T>(TContext context)`), and the generator emits `BindAll()` (or `BindAll(TContext context)`) calling `Bind<T>(...)` for every discovered type across the current and referenced assemblies.
- `[assembly: DisableJsonPayloadDiscovery]` (or MSBuild `<DisableJsonPayloadDiscovery>true</DisableJsonPayloadDiscovery>`) - opts an assembly out of discovery and index emission.
- **Diagnostics & CodeFix:** `SPJP001` (invalid payload type), `SPJP002` (binder must be a non-generic `static partial class`, not `file`-local), `SPJP003` (missing/invalid `Bind<T>` method — includes an Alt+Enter CodeFix to generate the stub).

```csharp
using System.Data;
using System.Text.Json;
using Dapper;
using SharpPersistence.Attributes;
using SharpPersistence.ValueObjects;

// 1. Mark domain payloads in Domain projects (zero Dapper dependency)
[JsonPayload]
public sealed record OrderMetadata(string Channel, string? CouponCode);

// 2. Register external / BCL types at assembly level
[assembly: RegisterJsonPayload<DateOnly>]
[assembly: RegisterJsonPayload<KeyData<long, string>>]

// 3. Implement your type handler (e.g., in Common.Infrastructure)
public class JsonTypeHandler<T> : SqlMapper.TypeHandler<T>
{
    private static readonly JsonSerializerOptions JsonConfig = new(JsonSerializerDefaults.Web);

    public override T? Parse(object value)
    {
        switch (value)
        {
            case null or DBNull:
                break;
            case string str:
                return JsonSerializer.Deserialize<T>(str, JsonConfig);
        }

        return default;
    }

    public override void SetValue(IDbDataParameter parameter, T? value)
    {
        parameter.Value = value == null
            ? DBNull.Value
            : JsonSerializer.Serialize(value, JsonConfig);

        parameter.DbType = DbType.String;
    }
}

// 4. Add a host binder in AppRoot and call DapperJsonBinder.BindAll() at startup
[GenerateJsonPayloadBindings]
public static partial class DapperJsonBinder
{
    private static void Bind<T>()
    {
        SqlMapper.AddTypeHandler(new JsonTypeHandler<T>());
        SqlMapper.AddTypeHandler(new JsonTypeHandler<ICollection<T>>());
        SqlMapper.AddTypeHandler(new JsonTypeHandler<IReadOnlyCollection<T>>());
        SqlMapper.AddTypeHandler(new JsonTypeHandler<List<T>>());
        SqlMapper.AddTypeHandler(new JsonTypeHandler<IReadOnlyList<T>>());
    }
}
```
