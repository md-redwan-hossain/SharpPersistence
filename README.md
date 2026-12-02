# SharpPersistence

A modular .NET 10 / .NET 11 persistence and database migration toolkit for **PostgreSQL** and **Oracle**, engineered for large modular monoliths (30,000+ classes) with zero startup assembly scanning.

**[Read the full documentation →](https://md-redwan-hossain.github.io/SharpPersistence/)**

## Key Features

- **Database Migrator (`SharpPersistence.Migrator` + `PostgreSql` / `Oracle`)**: Idempotent SQL migration generation, per-registry JSON snapshots, annotated JSONC runlists (`db-migrator-runlist.jsonc`), execution-order overrides, functional/expression indexes (`HasFunctionalIndex`), zero-downtime lock timeouts/retries, live schema drift & permission `doctor`, and dev-time interactive undo (`AllowMigrationUndoIf` + `db-migrator undo` with `.undo.lock` crash recovery).
- **EF Core Bridge (`SharpPersistence.Migrator.EfCore`)**: Single-source-of-truth schema configurations shared directly with EF Core `DbContext`s via compile-time Roslyn source generators (`[BindEntityRegistry]`, `[Entity]`).
- **Type-Safe SQL Expressions & SQL File Parser (`SharpPersistence`)**: Dialect-aware check constraints, filters, computed columns, functional indexes, and Roslyn-generated typed SQL file storage.
- **Repositories & Unit of Work (`SharpPersistence.EfCore`)**: Clean `IRepositoryCore<T>`, `IUnitOfWork`, and fluent `IEntityQuery<T>` abstractions.
- **CLI & Browser UI (`SharpPersistence.Migrator.Cli`)**: `db-migrator` global tool (`generate`, `migrate`, `undo`, `repair`, `adapt`, `doctor`, `runlist`, `ui`, and EF Core config/migration translators).

## Quick Install

```bash
dotnet tool install --global SharpPersistence.Migrator.Cli
dotnet add package SharpPersistence.Migrator.PostgreSql
# or: dotnet add package SharpPersistence.Migrator.Oracle
```
