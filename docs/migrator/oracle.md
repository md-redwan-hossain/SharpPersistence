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
        .WithCompatibility(OracleDbCompatibility.Oracle23) // Oracle19 (default), Oracle21, or Oracle23
        .WithReferenceGrants(true); // Default: true — emits guarded GRANT REFERENCES before cross-schema FKs

    opt.AddGeneratedEntityRegistries();
});
```

* **`OracleDbCompatibility.Oracle19`** *(default)* — Wraps DDL in catalog-guarded `DECLARE ... BEGIN ... END; /` PL/SQL blocks for safe re-runs.
* **`OracleDbCompatibility.Oracle23`** — Uses native `IF NOT EXISTS` / `IF EXISTS` syntax supported in Oracle 23ai.
* **`WithReferenceGrants(bool enabled = true)`** *(default: `true`)* — Automatically emits an idempotent `ALL_TAB_PRIVS`-guarded `GRANT REFERENCES ON "<principal_schema>"."<principal_table>" TO "<dependent_schema>"` PL/SQL block immediately before cross-schema foreign keys (including `_deferred.sql`), preventing `ORA-00942` in multi-schema modular monoliths. Pass `.WithReferenceGrants(false)` if your DBA manages `REFERENCES` grants externally.

## Dedicated Migrator & Runtime User Bootstrap (`sql migrator-user` / `sql crud-user`)

Generate the one-time DBA setup SQL for a global migrator user (defaults to `DB_MIGRATOR` with a random 24-character secure password, cross-schema DDL/DML, `GRANT ANY OBJECT PRIVILEGE`, `SYS.DBMS_LOCK`, `SYS.V_$PARAMETER`, and `SYS.DBA_TAB_PRIVS`) or a zero-DDL global runtime CRUD user (defaults to `APP_USER`):

```powershell
db-migrator sql migrator-user --dialect oracle
db-migrator sql crud-user --dialect oracle --user APP_USER
```

## Validation Guards (`ORA-02327` & `ORA-01408`)

* **Unindexable LOB/LONG Columns (`ORA-02327` / `ORA-00997`):** `string` without `.HasMaxLength(...)` maps to `NCLOB`/`CLOB`, and `byte[]` maps to `BLOB`. Both `db-migrator doctor` and `generate` fail fast if a primary key or index references a `CLOB`, `NCLOB`, `BLOB`, `BFILE`, `LONG`, `LONG RAW`, or `XMLTYPE` column—add `.HasMaxLength(...)` on indexed `string` properties so Oracle emits `NVARCHAR2`/`VARCHAR2`.
* **Same-Column Index Name Clashes (`ORA-01408`):** `db-migrator doctor --check-db` (`IndexNameMismatch`, `Error`) and `db-migrator adapt` detect when the live database already indexes the exact same columns under a different name (e.g., legacy EF Core `IX_*` vs migrator `UQ_*`) and suggest `.HasDatabaseName("<live_name>")`.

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
* **Live Compatibility & Hybrid Permission Preflight (`SESSION_PRIVS` + `V$PARAMETER`):**
  * **Hybrid Privileges (`migrate` & `doctor --check-db`):** Before statement #1 (unless `--skip-permission-check` is passed), `migrate` and `db-migrator doctor --check-db` verify `DBMS_LOCK` and, when pending scripts target schemas other than the connected user, the core cross-schema DDL baseline (`CREATE/ALTER/DROP ANY TABLE`, `CREATE/ALTER/DROP ANY INDEX`, `CREATE/ALTER/DROP ANY SEQUENCE`, `SELECT ANY TABLE`, `REFERENCES` / `CREATE ANY TRIGGER` as needed) plus script-driven non-core DDL/DML privileges (views, procedures, types, triggers, `GENERATED ... AS IDENTITY` sequences, and `INSERT`/`UPDATE`/`DELETE` on existing tables). Use `db-migrator sql migrator-user --dialect oracle` to generate the DBA bootstrap script (or `db-migrator sql crud-user --dialect oracle` for a zero-DDL runtime account).
  * **Live Data Preflight (`migrate` & `migrate --dry-run`):** Before statement #1 (unless `--skip-data-check` is passed), `OracleDataPreflightChecker` inspects Oracle column metadata and runs short-circuiting first-row probes (5s timeout per probe) for `ADD ... NOT NULL` without `DEFAULT` on non-empty tables, `MODIFY ... NOT NULL` with existing `NULL` rows, `VARCHAR2`/`NVARCHAR2`/`CHAR` length shrinks (`LENGTHB` for `BYTE`, `LENGTH` for `CHAR`/`NCHAR`/`NVARCHAR2`), `NUMBER(p,s)` narrowing, and `UNIQUE` constraint/index duplicates. Earlier `UPDATE`/`DELETE` statements on the same table or probe timeouts downgrade to yellow warnings.
  * **Compatibility (`doctor --check-db` via `V$PARAMETER`):** Granting `GRANT SELECT ON SYS.V_$PARAMETER TO "<user>";` enables `db-migrator doctor --check-db` to verify `OracleDbCompatibility` (`Oracle19` / `Oracle21` / `Oracle23`) vs effective `min(serverVersion, COMPATIBLE)`, native `JSON` on `< 21c`, native `BOOLEAN` on `< 23ai`, `VARCHAR2 > 4000`, `NVARCHAR2 > 2000` (4000 bytes in `AL16UTF16`), or `RAW > 2000` when `MAX_STRING_SIZE = STANDARD`, and identifier byte-length limits (`30` bytes when `COMPATIBLE < 12.2`, `128` bytes on `12.2+`). Missing `V$PARAMETER` access emits a warning and does not block `migrate`.
* **Statement Splitting:** `OracleMigrationDialect` splits SQL statements and PL/SQL `/` blocks automatically during `MigrateAsync`, including `BEGIN ... END; /` blocks.
* **Unsupported PostgreSQL Features:** Features without an Oracle equivalent (like `HasExclusionConstraint` or `DbReferentialAction.SetDefault`, which throws `NotSupportedException`) fail fast with a clear error during `db-migrator doctor` and `generate`.

## Invalid Routines Inspection (`OracleInvalidRoutineReader`)

When running `db-migrator doctor --check-db` or inspecting Doctor in `db-migrator ui`, `OracleInvalidRoutineReader` queries Oracle dictionary views (`ALL_OBJECTS` / `ALL_ERRORS`) across your configured schemas to surface `INVALID` PL/SQL objects (procedures, functions, packages, package bodies, triggers, and views) along with their exact line/position compiler error messages. In `db-migrator ui`, these appear in the dedicated **Invalid Routines** panel (`InvalidRoutinesPanel`) with schema/type filtering and pagination via `/api/doctor/invalid-routines`.
