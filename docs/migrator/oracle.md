# Oracle Features

`SharpPersistence.Migrator.Oracle` generates idempotent Oracle DDL and handles Oracle-specific limits, PL/SQL blocks, and locking automatically.

## Setup & Compatibility Level

```csharp
using Oracle.ManagedDataAccess.Client;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Enums;

builder.Services.AddDbMigrator(opt =>
{
    // Requires package: SharpPersistence.Migrator.Oracle
    opt.UseOracle(() => new OracleConnection(connectionString))
        .UseSqlCompatibility(OracleDbCompatibility.Oracle23); // Oracle19 (default), Oracle21, or Oracle23

    opt.AddGeneratedEntityRegistries();
});
```

* **`OracleDbCompatibility.Oracle19`** *(default)* — Wraps DDL in `BEGIN EXECUTE IMMEDIATE '...'; EXCEPTION WHEN OTHERS THEN IF SQLCODE != -955 ... END; /` PL/SQL blocks for safe re-runs.
* **`OracleDbCompatibility.Oracle23`** — Uses native `IF NOT EXISTS` / `IF EXISTS` syntax supported in Oracle 23ai.

## Identifier Casing & 30/128-Byte Truncation

`UseOracle(...)` defaults `IdentifierCase` to `SqlIdentifierCase.UpperSnakeCase` and automatically truncates long constraint/index identifiers (while appending a deterministic hash suffix) so Oracle never rejects long generated names.

## Unicode & String Types

```csharp
// Default: NVARCHAR2(100) / NCLOB
builder.Property(x => x.DisplayName).HasMaxLength(100);

// Non-Unicode: VARCHAR2(50) / CLOB
builder.Property(x => x.IsoCode).HasMaxLength(50).IsUnicode(false);
```

## Concurrency & Execution

* **Distributed Lock:** `MigrateAsync` acquires an Oracle `DBMS_LOCK` (`lockmode => 6`, `release_on_commit => FALSE`) so concurrent instances wait safely (`GRANT EXECUTE ON SYS.DBMS_LOCK TO "<user>";`).
* **Live Compatibility & Permission Preflight (`V$PARAMETER`):** The migration user must also have `GRANT SELECT ON SYS.V_$PARAMETER TO "<user>";`. Both `migrate` (permission preflight) and `db-migrator doctor --check-db` verify `V$PARAMETER` access (`compatible`, `max_string_size`) and report incompatibilities before DDL runs—including `OracleDbCompatibility` mismatches (`Oracle19` / `Oracle21` / `Oracle23` vs effective `min(serverVersion, COMPATIBLE)`), native `JSON` on `< 21c`, native `BOOLEAN` on `< 23ai`, `VARCHAR2 > 4000`, `NVARCHAR2 > 2000` (4000 bytes in `AL16UTF16`), or `RAW > 2000` when `MAX_STRING_SIZE = STANDARD`, and identifier byte-length limits (`30` bytes when `COMPATIBLE < 12.2`, `128` bytes on `12.2+`).
* **Statement Splitting:** `OracleMigrationDialect` splits SQL statements and PL/SQL `/` blocks automatically during `MigrateAsync`—including `BEGIN ... END; /` blocks.
* **Unsupported PostgreSQL Features:** Features without an Oracle equivalent (like `HasExclusionConstraint`) fail fast with a clear error during `db-migrator doctor` and `generate`.
