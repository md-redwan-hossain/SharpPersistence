# Runlist & Execution Order Overrides

EntityWarden executes SQL scripts in an explicit, deterministic order governed by two files in `EntityWarden/Scripts/`:

| File | Constant | Managed By | Purpose |
| :--- | :--- | :--- | :--- |
| `entity-warden-runlist.jsonc` | `DbMigratorConsts.RunlistFileName` | CLI (`generate`, `runlist sync`) | Primary ordered list of all migration script IDs, annotated with `// <Registry> [<name>] [<timestamp>]` comments. |
| `entity-warden-runlist.overrides.jsonc` *(or `.json`)* | `DbMigratorConsts.RunlistOverridesFileName` | You (optional, manual) | Explicit ordering constraints applied on top of the base runlist (both `.jsonc` and `.json` extensions are accepted; keep only one). |

Both file names and their location (`EntityWarden/Scripts/`) are fixed by convention. `entity-warden generate` and `entity-warden runlist sync` update `entity-warden-runlist.jsonc` automatically and **never modify or overwrite** your overrides file.

Each entry in `entity-warden-runlist.jsonc` is written with a comment above its 32-character UUIDv7 ID so git diffs and PR reviews stay readable at a glance:

```jsonc
[
  // CoreRegistry [initial_schema] [2026-11-30 14:22:05 UTC]
  "019ac0e8b3a27f1d9c4e5b2a1f8d3c01",

  // _translated/AppDbContext [legacy_init] [2026-11-30 14:23:10 UTC]
  "019ac0ec44107b2c9911223344556677",

  // SalesRegistry [add_orders_table] [2026-11-30 14:25:18 UTC]
  "019ac0f122407a8b8123456789abcdef",

  // _deferred [drop_legacy_enum] [2026-11-30 15:01:40 UTC]
  "019ac0f991014a118877665544332211"
]
```

---

## Why Execution Order Overrides Exist

In small single-branch repos, chronological append order in `entity-warden-runlist.jsonc` is usually enough. In production modular monoliths with multiple teams and zero-downtime deployments, you regularly need to override the default order without renaming files or editing auto-generated runlist arrays:

- **Expand → Backfill → Contract deployments:** You generate a schema expansion script, then write a custom `--allow-empty` data backfill script later, and need the backfill to run *before* a subsequent `NOT NULL` or `DROP COLUMN` script.
- **Parallel feature branches:** Two developers generate migrations on separate branches; after merging, Module B's migration depends on a table, column, or schema created by Module A's slightly newer script.
- **Custom SQL prerequisites:** A manual SQL script (creating an extension, custom type, or lookup seed) must execute ahead of a generated DDL script that references it.

Keeping those ordering rules in `entity-warden-runlist.overrides.jsonc` isolates human intent from auto-generated runlist diffs and prevents merge conflicts in `entity-warden-runlist.jsonc`.

---

## File Format & Rules

Create `EntityWarden/Scripts/entity-warden-runlist.overrides.jsonc` (plain `entity-warden-runlist.overrides.json` is also accepted, though both cannot coexist) as a JSONC array of **ordered script-ID sequences** (`string[][]`). Each inner array declares that its scripts must execute in that exact order (`seq[0]` before `seq[1]`, `seq[1]` before `seq[2]`, and so on).

The parser supports **JSONC** (`//` line comments, `/* ... */` block comments, and trailing commas), so you should annotate every GUID with its script name for PR readability:

```jsonc
[
  // Sequence 1: Ensure backfill runs between adding the new column and dropping the legacy column
  [
    "019ac0e8b3a27f1d9c4e5b2a1f8d3c01", // add_normalized_code_column
    "019ac0e8b3a57f1d9c4e5b2a1f8d3c05", // backfill_normalized_code (created later via --allow-empty)
    "019ac0e8b3a37f1d9c4e5b2a1f8d3c02", // enforce_normalized_code_not_null
  ],

  // Sequence 2: Independent cross-module dependency after a branch merge
  [
    "019ac0e8b3a67f1d9c4e5b2a1f8d3c06", // create_shared_currency_table
    "019ac0e8b3a47f1d9c4e5b2a1f8d3c04", // add_invoice_currency_fk
  ],
]
```

### Validation Rules

Every sequence in `entity-warden-runlist.overrides.jsonc` must satisfy all of the following:

1. **Minimum length of 2:** Every inner array must contain at least 2 script IDs.
2. **Valid, non-empty GUIDs:** Every entry must parse as a valid non-empty `Guid` (32-character lowercase hex without hyphens matching the script filename prefix is recommended, though hyphenated GUIDs also parse).
3. **Existing scripts only:** Every referenced script ID must exist as a `.sql` file in `EntityWarden/Scripts/`.
4. **No duplicates within a sequence:** A script ID cannot appear twice in the same inner array.
5. **Acyclic across all sequences:** Combined sequences must not form a cycle (for example, `[A, B]` together with `[B, A]`, or `[A, B]`, `[B, C]`, `[C, A]`).

---

## How Effective Order Is Resolved (Detailed Breakdown)

At runtime (`MigrateAsync`) and in the CLI (`runlist show`, `doctor`, `ui`), `MigrationRunlistManager` computes the effective execution order in four deterministic steps:

1. **Load base order:** Reads all script IDs from `entity-warden-runlist.jsonc` in order (`index 0 .. n-1`).
2. **Add strict override edges:** For every sequence `[S0, S1, S2, ...]` in `entity-warden-runlist.overrides.jsonc`, adds a mandatory directed dependency edge `S0 -> S1 -> S2 -> ...` and marks each participating script as **Overridden**.
3. **Preserve base order wherever possible:** For each adjacent pair `(base[i], base[i + 1])` in `entity-warden-runlist.jsonc`, adds the soft edge `base[i] -> base[i + 1]` **only if** `base[i + 1]` cannot already reach `base[i]` via the override edges. This keeps unrelated scripts in their original order while allowing overrides to move constrained scripts cleanly.
4. **Deterministic topological sort:** Runs Kahn's algorithm using a priority queue ordered by each script's original index in `entity-warden-runlist.jsonc`. If any cycle exists, resolution fails fast with an error before any SQL executes.

### Concrete Walkthrough

Suppose `entity-warden-runlist.jsonc` has five scripts in the order they were generated:

```json
[
  "019ac0e8000100000000000000000001",
  "019ac0e8000200000000000000000002",
  "019ac0e8000300000000000000000003",
  "019ac0e8000400000000000000000004",
  "019ac0e8000500000000000000000005"
]
```

| Index | Short Name | Script |
| :---: | :--- | :--- |
| 0 | `S1` | `019ac0e80001..._create_customers.sql` |
| 1 | `S2` | `019ac0e80002..._add_email_nullable.sql` |
| 2 | `S3` | `019ac0e80003..._set_email_not_null.sql` |
| 3 | `S4` | `019ac0e80004..._create_orders.sql` |
| 4 | `S5` | `019ac0e80005..._backfill_customer_emails.sql` *(added later with `--allow-empty`)* |

Running in base order would fail at `S3` (`SET NOT NULL`) because `S5` hasn't backfilled existing rows yet. Add `EntityWarden/Scripts/entity-warden-runlist.overrides.jsonc`:

```jsonc
[
  [
    "019ac0e8000200000000000000000002", // S2: add_email_nullable
    "019ac0e8000500000000000000000005", // S5: backfill_customer_emails
    "019ac0e8000300000000000000000003"  // S3: set_email_not_null
  ]
]
```

**How the engine resolves it:**
- Strict override edges: `S2 -> S5` and `S5 -> S3`.
- Base edges kept: `S1 -> S2`, `S3 -> S4`.
- Base edges skipped (would conflict with overrides): `S2 -> S3` (redundant with `S2 -> S5 -> S3`) and `S4 -> S5` (because `S5 -> S3 -> S4` already reaches `S4`, so `S4 -> S5` would create a cycle).
- **Resulting effective execution order:**

| Order | Short Name | Script | Overridden |
| :---: | :--- | :--- | :---: |
| 1 | `S1` | `create_customers.sql` | No |
| 2 | `S2` | `add_email_nullable.sql` | **Yes** |
| 3 | `S5` | `backfill_customer_emails.sql` | **Yes** |
| 4 | `S3` | `set_email_not_null.sql` | **Yes** |
| 5 | `S4` | `create_orders.sql` | No |

Notice that `S1` stays first, `S4` stays after `S3`, and `S5` moves cleanly into the exact slot between `S2` and `S3`.

---

## CLI Commands & UI Inspection

### Preview Effective Order (`runlist show`)

Always verify the resolved order after editing `entity-warden-runlist.overrides.jsonc`:

```powershell
# Show the full effective execution order (highlighting overridden scripts)
entity-warden runlist show

# Show only the last 20 scripts in effective order
entity-warden runlist show --recent 20
```

### Repair & Check for Stale Overrides (`runlist sync`)

```powershell
# Preview sync changes without modifying files
entity-warden runlist sync --dry-run

# Prefix unprefixed .sql files, update entity-warden-runlist.jsonc, and warn about stale override IDs
entity-warden runlist sync

# Also remove entries from entity-warden-runlist.jsonc whose .sql files were deleted,
# and clean up orphaned EntityWarden/Snapshots/_undo/<id>.undo.json files
entity-warden runlist sync --prune
```

`runlist sync` never edits `entity-warden-runlist.overrides.jsonc` automatically; if a deleted script ID is still referenced in your overrides file, it reports the stale IDs so you can clean them up deliberately. When `--prune` is passed, orphaned `Snapshots/_undo/*.undo.json` files whose `.sql` scripts no longer exist are also deleted (skipped automatically if an interrupted `undo` lock is present).

### Validate Overrides & Production History (`doctor`)

```powershell
# Offline check: validates runlist, override syntax, missing IDs, duplicates, and cycles
entity-warden doctor --runlist

# Live DB check: also warns if an already-applied script is ordered after an unapplied script
entity-warden doctor --check-db
```

::: warning Never Insert Unapplied Scripts Before Already-Applied Production Scripts
If `S3` has already been applied to your staging or production database, adding an override that places a brand-new unapplied script `S5` before `S3` will trigger a `doctor --check-db` warning:

> `Already-applied script '...' is ordered after unapplied script '...'`

Treat applied migrations as immutable history—use overrides only among **unapplied** migrations before they are deployed.
:::

### Visual Inspection (`entity-warden ui`)

In `entity-warden ui`, open **Migrations → Runlist** to inspect the resolved execution order, see which scripts are marked as overridden, and preview each script's syntax-highlighted SQL before running `migrate`.

---

## Best Practices

- **Keep sequences minimal:** Only include the exact scripts that have a real dependency (usually 2–3 IDs). Do not copy the entire runlist into `entity-warden-runlist.overrides.jsonc`.
- **Comment every GUID:** Add `// script_name` next to every ID so code reviewers can verify the dependency at a glance.
- **Verify in CI:** Run `entity-warden doctor --runlist` in pull request checks to catch typos, missing IDs, or conflicting override cycles before merging.
- **Clean up stale IDs if you delete unapplied local scripts:** If you discard an unapplied local migration script before pushing, remove its ID from `entity-warden-runlist.overrides.jsonc` and run `entity-warden runlist sync --prune`.

## Snapshot Branch-Divergence Guard (`lastScriptId`)

Every per-registry snapshot (`EntityWarden/Snapshots/<Registry>.json`) and `_global.json` records a top-level `"lastScriptId"` property right before `"tables"`.

- **Git merge conflict protection:** When two developers generate migrations for the **same** registry on separate branches, both branches update `"lastScriptId"` on the same line, forcing a Git merge conflict so divergent trees are caught immediately. Developers editing **different** registries never conflict on snapshots.
- **Validation (`entity-warden doctor`):**
  - Emits an **Error** if a snapshot contains invalid/merge-conflicted JSON, references a missing or untracked `lastScriptId`, or points to a script owned by a different registry.
  - Emits a **Warning** if `lastScriptId` is behind the registry's latest script in base `entity-warden-runlist.jsonc` order (unaffected by `overrides.jsonc`).
  - Legacy snapshots without `"lastScriptId"` remain valid until the next `generate` backfills them.
- **Prune safety:** `entity-warden runlist sync --prune` never silently overwrites `lastScriptId`; it warns if a pruned script leaves a snapshot's `lastScriptId` dangling (use `entity-warden undo` instead of deleting `.sql` files manually).

## Crash-Proof Disk Transactions (`.io-trx.lock`)

File-mutating commands (`generate`, `runlist sync`, and `ef translate-migrations`) stage all writes, moves, and deletes through an all-or-nothing `FileOperationJournal` backed by an OS-level mutex and a recovery journal (`DbMigrator/.entity-warden-runtime-state/.io-trx.lock` + `DbMigrator/.entity-warden-runtime-state/.io-trx.bak/`):

- All SQL, undo SQL, undo patches, and snapshots are computed in memory before touching disk.
- On normal completion, `.io-trx.lock` and `.io-trx.bak/` are deleted automatically.
- If a process fails or is hard-killed mid-write (power loss / `Ctrl+C`), the next `generate`, `migrate`, `undo`, or `runlist sync` run automatically rolls back the incomplete disk transaction so no half-written untracked `.sql` files remain on disk.

## Irreversible Undo Operations (`-- UNDO_NOT_SUPPORTED_OR_DETERMINISTIC`)

When a valid forward DDL operation cannot be reversed automatically by the target dialect (for example, Oracle `DROP IDENTITY`, because Oracle does not allow adding `IDENTITY` back via `ALTER TABLE MODIFY`), `entity-warden generate` still succeeds:

- Reversible operations in the same migration still get their generated reverse SQL in `.undo.sql`.
- Each irreversible operation is linked with a 32-char UUIDv7 comment in both files:
  - In UP `.sql`: `-- undo: <32-char-uuidv7>` directly above the matching statement.
  - In `.undo.sql`:
    ```sql
    -- UNDO_NOT_SUPPORTED_OR_DETERMINISTIC
    -- undo: <32-char-uuidv7>
    ```
- `entity-warden undo` unconditionally blocks whenever `.undo.sql` still contains `-- UNDO_NOT_SUPPORTED_OR_DETERMINISTIC` (protecting against Oracle partial DDL auto-commits). Replace the block with manual reverse SQL (or verify DB state) and remove the `-- UNDO_NOT_SUPPORTED_OR_DETERMINISTIC` line(s) before running `undo`.
