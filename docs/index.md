# Installation and Packages

`EntityWarden` targets **.NET 10 (`net10.0`)** and **.NET 11 (`net11.0`)**. The library is distributed as modular NuGet packages so domain, application, and infrastructure layers maintain clean dependency boundaries.

## Package Matrix

| Package | Target Layer | Purpose |
| --- | --- | --- |
| `EntityWarden.Abstractions` | Domain / Application | Zero-dependency repository, query, and unit-of-work contracts (`IRepositoryCore<T>`, `IEntityQuery<T>`, `IProjectedEntityQuery<T>`, `IUnitOfWork`, `IUnitOfWorkTransaction`), compile-time entity discovery attributes (`[Entity]`, `[Entity<TGroup>]`, `IEntityGroup`), and JSON payload discovery/binding attributes (`[JsonPayload]`, `[RegisterJsonPayload<T>]`, `[GenerateJsonPayloadBindings]`). Bundles `EntityWarden.Abstractions.Generators.dll` and `EntityWarden.Abstractions.CodeFixes.dll`. |
| `EntityWarden` | Shared / Infrastructure | Dialect-aware `SqlCheckConstraintBuilder`, `SqlParser`, and collection/queryable helpers. Bundles `EntityWarden.Generators.dll` (typed `SqlStorage` extensions and `EWSQL001`-`EWSQL005` diagnostics). |
| `EntityWarden.EfCore` | Infrastructure | EF Core implementations of `RepositoryCore<T, TDbContext>` and `UnitOfWork<TDbContext>`. |
| `EntityWarden.PostgreSql` | Infrastructure / Migrator Console (PostgreSQL) | PostgreSQL dialect, DDL generator, live catalog reader, advisory locking, and fluent PostgreSQL schema extensions (`UsePostgreSql(...)`). Transitively includes `EntityWarden`. |
| `EntityWarden.Oracle` | Infrastructure / Migrator Console (Oracle) | Oracle dialect, DDL generator, live catalog reader, distributed locking, and Oracle compatibility options (`UseOracle(...)`). Transitively includes `EntityWarden`. |
| `EntityWarden` | Shared Base (Transitive) | EF Core-free schema scanner, differ, migration runner, and core abstractions. Bundles `EntityWarden.Generators.dll` and `EntityWarden.CodeFixes.dll`. Installed automatically by `EntityWarden.PostgreSql` or `EntityWarden.Oracle`. |
| `EntityWarden.EfCore.PostgreSql` | Infrastructure (PostgreSQL) | PostgreSQL EF Core runtime model bridge (`ApplyDatabaseModelForPostgreSql`), configuring Npgsql identity columns (`UseIdentityByDefaultColumn`, `UseIdentityAlwaysColumn`, `HasIdentityOptions`). Transitively includes `EntityWarden.EfCore` and `EntityWarden.PostgreSql`. |
| `EntityWarden.EfCore.Oracle` | Infrastructure (Oracle, `net10.0`) | Oracle EF Core runtime model bridge (`ApplyDatabaseModelForOracle`), configuring Oracle identity columns (`UseIdentityColumn`). Transitively includes `EntityWarden.EfCore` and `EntityWarden.Oracle`. |
| `EntityWarden.EfCore` | Shared Base (Transitive) | Shared EF Core bridge abstractions (`[BindEntityRegistry<TRegistry>]`, `[EntityRegistryItem<TEntity>]`, `.Ef` runtime extensions (`HasSentinel`, `IsConcurrencyToken`, `HasQueryFilter`), and EF Core `ValueConverter` extensions). Installed automatically by the PostgreSQL or Oracle bridge package. |
| `EntityWarden.Cli` | Global / Local .NET Tool (`net10.0`) | `entity-warden` CLI (`config`, `ui`, `doctor`, `generate`, `migrate`, `undo`, `repair`, `adapt`, `runlist`, `status`, `pending-scripts`, `pending-model-changes`, `sql`, `annotate-entities`, `ef translate-configs`, `ef translate-migrations`, `ef sync-history`). |

## Install NuGet Packages

::: code-group

```powershell [Domain / Application]
dotnet add package EntityWarden.Abstractions
```

```powershell [Repositories & Check Constraints]
dotnet add package EntityWarden
dotnet add package EntityWarden.EfCore
```

```powershell [Database Migrator (PostgreSQL)]
dotnet add package EntityWarden.PostgreSql
# If bridging schemas to EF Core DbContext at runtime:
dotnet add package EntityWarden.EfCore.PostgreSql
```

```powershell [Database Migrator (Oracle)]
dotnet add package EntityWarden.Oracle
# If bridging schemas to EF Core DbContext at runtime (net10.0):
dotnet add package EntityWarden.EfCore.Oracle
```

```powershell [CLI Tool]
dotnet tool install --global EntityWarden.Cli
# Or as a local tool manifest:
dotnet new tool-manifest
dotnet tool install EntityWarden.Cli
```

:::

## Database Drivers (Migrator Without EF Core)

`EntityWarden` intentionally has no direct dependency on PostgreSQL or Oracle drivers—you pass your own connection factory (`() => new NpgsqlConnection(...)` or `() => new OracleConnection(...)`) so the choice is explicit, compile-time checked, and AOT-safe.

- **Standalone migrator project (no EF Core bridge):** Install the ADO.NET driver for your database below.
- **Using `EntityWarden.EfCore.PostgreSql` or `.Oracle`:** Skip this step—those packages already pull `Npgsql` / `Oracle.ManagedDataAccess.Core` transitively.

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
