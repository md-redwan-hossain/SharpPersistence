# Abstractions & Discovery Attributes

`SharpPersistence.Abstractions` is a **zero-dependency** package designed for your Domain and Application layers. It provides repository/unit-of-work contracts and compile-time entity discovery attributes without pulling EF Core or database drivers into your domain.

## Repository & Unit of Work Contracts

| Interface | Role |
| --- | --- |
| `IRepositoryCore<TEntity>` | Composable, non-tracking-by-default repository (`Query()`, writes, bulk deletes) |
| `IEntityQuery<T>` | Fluent query pipeline (`.Where`, `.OrderBy`, `.OrderByDesc`, `.ThenBy`, `.ThenByDesc`, `.OffsetPaginate`, `.Select`, `.EnableTracking`, `.IgnoreQueryFilters`, async terminals) |
| `IUnitOfWork` | `Save()`, `SaveAsync(ct)`, `BeginTransaction(...)`, `BeginTransactionAsync(...)` (returning `IUnitOfWorkTransaction`), `UseTransactionAsync(...)`, `CurrentTransaction` |
| `IRepositoryBase<TEntity>` | Legacy overload-based repository interface (prefer `IRepositoryCore<TEntity>` for new code) |

See [EF Core Repositories & Unit of Work](/core/efcore-repositories) for full usage examples.

## Entity Discovery Attributes

`SharpPersistence.Abstractions` includes the compile-time entity discovery generator automatically for every project that references it (`using SharpPersistence.Attributes;`):

### Built-in `[Entity]` Marker

For single-registry apps, mark domain classes with `[Entity]` (pass `ReadOnly = true` to automatically exclude read-only reference entities or views from migrations):

```csharp
using SharpPersistence.Attributes;

namespace MyApp.Domain;

[Entity]
public sealed class Invoice
{
    public Guid Id { get; set; }
    public string Number { get; set; } = string.Empty;
}
```

### Per-Module Entity Groups (`[Entity<TGroup>]`)

In a modular monolith, declare an empty `readonly record struct` implementing `IEntityGroup` and pair `[Entity<TGroup>]` 1-to-1 with `[EntityRegistry<TGroup>]`:

```csharp
using SharpPersistence.Attributes;

// Billing.Domain/BillingGroup.cs
public readonly record struct BillingGroup : IEntityGroup;

// Billing.Domain/Payment.cs
[Entity<BillingGroup>]
public sealed class Payment
{
    public Guid Id { get; set; }
    public decimal Amount { get; set; }
}

// Read-only cross-module reference stub (excluded from migrations)
[Entity<BillingGroup>(ReadOnly = true)]
public sealed class RefUser
{
    public Guid Id { get; set; }
}
```

### Disabling Discovery in an Assembly

If an assembly (such as a test or shared DTO project) should opt out of entity discovery, add this to its `AssemblyInfo.cs`:

```csharp
// AssemblyInfo.cs
using SharpPersistence.Attributes;

[assembly: DisableEntityDiscovery]
```

You can also disable it via MSBuild: `<DisableEntityDiscovery>true</DisableEntityDiscovery>`.

## JSON Payload Discovery & Bindings

`SharpPersistence.Abstractions` includes a compile-time source generator for discovering JSON payload types across assemblies without runtime reflection (`Assembly.LoadFrom`, `MakeGenericType`, or `Activator.CreateInstance`). It is completely persistence-agnostic, so Domain projects can mark payloads without referencing Dapper or any database driver.

### 1. Mark Domain Payloads & External Types

Mark your own `public` concrete classes, structs, or records with `[JsonPayload]`, and register external or BCL types at the assembly level with `[assembly: RegisterJsonPayload<T>]`:

```csharp
using SharpPersistence.Attributes;
using SharpPersistence.ValueObjects;

// External / BCL types (e.g., in Common.Domain/AssemblyInfo.cs)
[assembly: RegisterJsonPayload<DateOnly>]
[assembly: RegisterJsonPayload<KeyData<long, string>>]

namespace MyApp.Sales.Domain;

[JsonPayload]
public sealed record OrderMetadata(string Channel, string? CouponCode);
```

### 2. Define Your Type Handler

Implement your persistence type mapper (for example, a Dapper `SqlMapper.TypeHandler<T>` in your Infrastructure layer):

```csharp
using System.Data;
using System.Text.Json;
using Dapper;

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
```

### 3. Add a Host Binder in Your Composition Root

Decorate a `static partial class` with `[GenerateJsonPayloadBindings]` and provide a `private static void Bind<T>()` method. The generator emits `BindAll()` invoking `Bind<T>()` for every discovered payload across the current and referenced assemblies (deduplicated and deterministically sorted):

```csharp
using Dapper;
using SharpPersistence.Attributes;

namespace MyApp.AppRoot;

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

// Program.cs
DapperJsonBinder.BindAll();
```

If your binder needs a runtime parameter (such as `JsonSerializerOptions` or a builder), use `[GenerateJsonPayloadBindings<TContext>]` with `private static void Bind<T>(TContext context)` and call `BindAll(context)`.

### 4. Disabling Discovery & Diagnostics

To opt an assembly out of JSON payload discovery, add `[assembly: DisableJsonPayloadDiscovery]` or set `<DisableJsonPayloadDiscovery>true</DisableJsonPayloadDiscovery>` in MSBuild.

| Diagnostic | Meaning |
| --- | --- |
| `SPJP001` | Type marked with `[JsonPayload]` or `[RegisterJsonPayload<T>]` must be a `public`, non-abstract, non-`ref struct`, closed concrete class or struct. |
| `SPJP002` | Type marked with `[GenerateJsonPayloadBindings]` must be a non-generic, non-`file`-local `static partial class`. |
| `SPJP003` | Binder class is missing a matching `static void Bind<T>([TContext context])` method (an Alt+Enter CodeFix generates the stub automatically). |

## SQL Parser, Keys, & Utility Types

`SharpPersistence.Abstractions` also includes:
* `IParsedSqlStorage` (see [SQL Parser & ParsedSqlStorage](/core/sql-parser)) and SQL value objects (`ParsedSql`, `SqlFile`, `SqlLine`, `SqlBlockInfo`).
* Query/projection DTO helpers: `EntityKey<TKey>`, `KeyData<TKey, TData>`, and `PagedData<T>`, plus `[HideFromDbContextAssemblyScan]` (paired with `ModelBuilder.ApplyScannedConfigurationsFromAssembly(...)` / `ApplyScannedConfigurationsFromAssemblies(...)` in `SharpPersistence.EfCore`).
* Pagination: `IOrderedEntityQuery<T>` and `IOrderedProjectedEntityQuery<T>` expose `.OffsetPaginate(page, limit)` returning `IPaginatedEntityQuery<T>` (which also exposes `.TryGetFirstAsync(ct)`). Standalone `.EnumerableOffsetPaginate(page, limit)` and `.QueryableOffsetPaginate(page, limit)` extensions live in the `SharpPersistence` package under `SharpPersistence.Extensions`).
