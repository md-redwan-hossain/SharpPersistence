# Installation and Packages

`SharpPersistence` targets **.NET 10 (`net10.0`)** and **.NET 11 (`net11.0`)**. The library is distributed as modular NuGet packages so domain, application, and infrastructure layers maintain clean dependency boundaries.

## Package Matrix

| Package | Target Layer | Purpose |
| --- | --- | --- |
| `SharpPersistence.Abstractions` | Domain / Application | Zero-dependency repository, query, and unit-of-work contracts (`IRepositoryCore<T>`, `IEntityQuery<T>`, `IProjectedEntityQuery<T>`, `IUnitOfWork`, `IUnitOfWorkTransaction`), compile-time entity discovery attributes (`[Entity]`, `[Entity<TGroup>]`, `IEntityGroup`), and JSON payload discovery/binding attributes (`[JsonPayload]`, `[RegisterJsonPayload<T>]`, `[GenerateJsonPayloadBindings]`). Bundles `SharpPersistence.Abstractions.Generators.dll` and `SharpPersistence.Abstractions.CodeFixes.dll`. |
| `SharpPersistence` | Shared / Infrastructure | Dialect-aware `SqlCheckConstraintBuilder`, `SqlParser`, and collection/queryable helpers. Bundles `SharpPersistence.Generators.dll` (typed `SqlStorage` extensions and `SPSQL001`-`SPSQL005` diagnostics). |
| `SharpPersistence.EfCore` | Infrastructure | EF Core implementations of `RepositoryCore<T, TDbContext>` and `UnitOfWork<TDbContext>`. |
| `SharpPersistence.Migrator.PostgreSql` | Infrastructure / Migrator Console (PostgreSQL) | PostgreSQL dialect, DDL generator, live catalog reader, advisory locking, and fluent PostgreSQL schema extensions (`UsePostgreSql(...)`). Transitively includes `SharpPersistence.Migrator`. |
| `SharpPersistence.Migrator.Oracle` | Infrastructure / Migrator Console (Oracle) | Oracle dialect, DDL generator, live catalog reader, distributed locking, and Oracle compatibility options (`UseOracle(...)`). Transitively includes `SharpPersistence.Migrator`. |
| `SharpPersistence.Migrator` | Shared Base (Transitive) | EF Core-free schema scanner, differ, migration runner, and core abstractions. Bundles `SharpPersistence.Migrator.Generators.dll` and `SharpPersistence.Migrator.CodeFixes.dll`. Installed automatically by `SharpPersistence.Migrator.PostgreSql` or `SharpPersistence.Migrator.Oracle`. |
| `SharpPersistence.Migrator.EfCore.PostgreSql` | Infrastructure (PostgreSQL) | PostgreSQL EF Core runtime model bridge (`ApplyDatabaseModelForPostgreSql`), configuring Npgsql identity columns (`UseIdentityByDefaultColumn`, `UseIdentityAlwaysColumn`, `HasIdentityOptions`). Transitively includes `SharpPersistence.Migrator.EfCore` and `SharpPersistence.Migrator.PostgreSql`. |
| `SharpPersistence.Migrator.EfCore.Oracle` | Infrastructure (Oracle, `net10.0`) | Oracle EF Core runtime model bridge (`ApplyDatabaseModelForOracle`), configuring Oracle identity columns (`UseIdentityColumn`). Transitively includes `SharpPersistence.Migrator.EfCore` and `SharpPersistence.Migrator.Oracle`. |
| `SharpPersistence.Migrator.EfCore` | Shared Base (Transitive) | Shared EF Core bridge abstractions (`[BindEntityRegistry<TRegistry>]`, `[EntityRegistryItem<TEntity>]`, `.Ef` runtime extensions (`HasSentinel`, `IsConcurrencyToken`, `HasQueryFilter`), and EF Core `ValueConverter` extensions). Installed automatically by the PostgreSQL or Oracle bridge package. |
| `SharpPersistence.Migrator.Cli` | Global / Local .NET Tool (`net10.0`) | `db-migrator` CLI (`config`, `ui`, `doctor`, `generate`, `migrate`, `undo`, `repair`, `adapt`, `runlist`, `status`, `pending-scripts`, `pending-model-changes`, `sql`, `annotate-entities`, `translate-ef-configs`, `translate-ef-migrations`, `sync-ef-history`). |

## Install NuGet Packages

::: code-group

```powershell [Domain / Application]
dotnet add package SharpPersistence.Abstractions
```

```powershell [Repositories & Check Constraints]
dotnet add package SharpPersistence
dotnet add package SharpPersistence.EfCore
```

```powershell [Database Migrator (PostgreSQL)]
dotnet add package SharpPersistence.Migrator.PostgreSql
# If bridging schemas to EF Core DbContext at runtime:
dotnet add package SharpPersistence.Migrator.EfCore.PostgreSql
```

```powershell [Database Migrator (Oracle)]
dotnet add package SharpPersistence.Migrator.Oracle
# If bridging schemas to EF Core DbContext at runtime (net10.0):
dotnet add package SharpPersistence.Migrator.EfCore.Oracle
```

```powershell [CLI Tool]
dotnet tool install --global SharpPersistence.Migrator.Cli
# Or as a local tool manifest:
dotnet new tool-manifest
dotnet tool install SharpPersistence.Migrator.Cli
```

:::

## Database Drivers (Migrator Without EF Core)

`SharpPersistence.Migrator` intentionally has no direct dependency on PostgreSQL or Oracle drivers—you pass your own connection factory (`() => new NpgsqlConnection(...)` or `() => new OracleConnection(...)`) so the choice is explicit, compile-time checked, and AOT-safe.

- **Standalone migrator project (no EF Core bridge):** Install the ADO.NET driver for your database below.
- **Using `SharpPersistence.Migrator.EfCore.PostgreSql` or `.Oracle`:** Skip this step—those packages already pull `Npgsql` / `Oracle.ManagedDataAccess.Core` transitively.

::: code-group

```powershell [PostgreSQL]
dotnet add package Npgsql
```

```powershell [Oracle]
dotnet add package Oracle.ManagedDataAccess.Core
```

:::

## See Also

- [Quick Start: Database Migrator](/getting-started/quick-start-migrator)
- [Quick Start: Repositories & Unit of Work](/getting-started/quick-start-repositories)
- [Quick Start: SQL Expressions](/getting-started/quick-start-expressions)
- [EF Core Runtime Model Bridge](/migrator-efcore/model-bridge)
