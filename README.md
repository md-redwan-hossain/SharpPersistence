# EntityWarden

A modular .NET 10 / .NET 11 persistence and SQL-first database migration toolkit for PostgreSQL and Oracle.

**[Read the Documentation →](https://md-redwan-hossain.github.io/EntityWarden/)**

## Packages

| Package | Purpose |
| --- | --- |
| `EntityWarden.Abstractions` | Zero-dependency repository, query, and unit-of-work contracts, plus compile-time entity discovery and JSON payload binding generators |
| `EntityWarden` | Dialect-aware `SqlCheckConstraintBuilder`, `SqlParser`, and `SqlStorage` source generator |
| `EntityWarden.EfCore` | EF Core implementations of `RepositoryCore<T, TDbContext>` and `UnitOfWork<TDbContext>` |
| `EntityWarden.PostgreSql` | PostgreSQL schema scanner, differ, SQL migration generator/runner, advisory locking, and fluent schema extensions |
| `EntityWarden.Oracle` | Oracle schema scanner, differ, SQL migration generator/runner, and distributed locking |
| `EntityWarden.EfCore.PostgreSql` | PostgreSQL EF Core runtime model bridge (`ApplyDatabaseModelForPostgreSql`) |
| `EntityWarden.EfCore.Oracle` | Oracle EF Core runtime model bridge (`ApplyDatabaseModelForOracle`, `net10.0`) |
| `EntityWarden.Cli` | `entity-warden` .NET CLI tool (`doctor`, `generate`, `migrate`, `undo`, `repair`, `adapt`, `runlist`, `ui`, and more) |

## Quick Install

```bash
dotnet add package EntityWarden.Abstractions
dotnet add package EntityWarden.EfCore
dotnet add package EntityWarden.PostgreSql
dotnet tool install --global EntityWarden.Cli
```
