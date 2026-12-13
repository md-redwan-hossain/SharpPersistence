# SharpPersistence

A modular .NET 10 / .NET 11 persistence and SQL-first database migration toolkit for PostgreSQL and Oracle.

**[Read the Documentation →](https://md-redwan-hossain.github.io/SharpPersistence/)**

## Packages

| Package | Purpose |
| --- | --- |
| `SharpPersistence.Abstractions` | Zero-dependency repository, query, and unit-of-work contracts, plus compile-time entity discovery and JSON payload binding generators |
| `SharpPersistence` | Dialect-aware `SqlCheckConstraintBuilder`, `SqlParser`, and `SqlStorage` source generator |
| `SharpPersistence.EfCore` | EF Core implementations of `RepositoryCore<T, TDbContext>` and `UnitOfWork<TDbContext>` |
| `SharpPersistence.Migrator.PostgreSql` | PostgreSQL schema scanner, differ, SQL migration generator/runner, advisory locking, and fluent schema extensions |
| `SharpPersistence.Migrator.Oracle` | Oracle schema scanner, differ, SQL migration generator/runner, and distributed locking |
| `SharpPersistence.Migrator.EfCore.PostgreSql` | PostgreSQL EF Core runtime model bridge (`ApplyDatabaseModelForPostgreSql`) |
| `SharpPersistence.Migrator.EfCore.Oracle` | Oracle EF Core runtime model bridge (`ApplyDatabaseModelForOracle`, `net10.0`) |
| `SharpPersistence.Migrator.Cli` | `db-migrator` .NET CLI tool (`doctor`, `generate`, `migrate`, `undo`, `repair`, `adapt`, `runlist`, `ui`, and more) |

## Quick Install

```bash
dotnet add package SharpPersistence.Abstractions
dotnet add package SharpPersistence.EfCore
dotnet add package SharpPersistence.Migrator.PostgreSql
dotnet tool install --global SharpPersistence.Migrator.Cli
```
