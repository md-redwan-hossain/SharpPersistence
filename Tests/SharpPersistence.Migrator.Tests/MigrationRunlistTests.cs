using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Tests;

public sealed class MigrationRunlistTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        "SharpPersistence_RunlistTests_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private sealed class User
    {
        public long Id { get; set; }
    }

    private sealed class Order
    {
        public long Id { get; set; }
        public long UserId { get; set; }
    }

    private sealed class UsersRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Entity<User>(b => b.ToTable("users"));
        }
    }

    private sealed class OrdersRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Entity<Order>(b =>
            {
                b.ToTable("orders");
                b.HasForeignKey(x => x.UserId).References<User>(u => u.Id);
            });
        }
    }

    private DbMigrator CreateManager()
    {
        var builder = new DbMigratorOptionsBuilder();
        builder.UsePostgreSql()
            .UseRootPath(_tempDir)
            .AddRegistry<OrdersRegistry>()
            .AddRegistry<UsersRegistry>();
        return new DbMigrator(builder.Build(), new EmptyServiceProvider());
    }

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    [Fact]
    public void FormatScriptFileName_AndTryParseIdFromFileName_RoundTrip()
    {
        var id = Guid.CreateVersion7();
        var fileName = MigrationScriptHeader.FormatScriptFileName(id, "20261130120000", "AddOrdersTable");
        Assert.Equal($"{id:N}_20261130120000_add_orders_table.sql", fileName);
        Assert.True(MigrationScriptHeader.TryParseIdFromFileName(fileName, out var parsed));
        Assert.Equal(id, parsed);
    }

    [Fact]
    public async Task GenerateAsync_PrefixesFilenamesWithUuidN_NormalizesSnakeCase_AndWritesHyphenlessRunlist()
    {
        var manager = CreateManager();
        var generated = await manager.GenerateAsync("Add Trading Type", ct: TestContext.Current.CancellationToken);

        Assert.Equal(2, generated.Count);
        Assert.All(generated, g =>
        {
            Assert.NotNull(g.ScriptPath);
            Assert.True(MigrationScriptHeader.TryParseIdFromFileName(g.ScriptPath!, out _));
            Assert.EndsWith("_add_trading_type.sql", Path.GetFileName(g.ScriptPath!), StringComparison.Ordinal);
            Assert.DoesNotContain("-- migration-script-id:", g.SqlScript, StringComparison.Ordinal);
        });

        var runlist = manager.CreateRunlistManager();
        Assert.True(File.Exists(runlist.RunlistPath));
        var runlistJsonc = await File.ReadAllTextAsync(runlist.RunlistPath, TestContext.Current.CancellationToken);
        var idLines = runlistJsonc.Split('\n', StringSplitOptions.TrimEntries)
            .Where(l => l.StartsWith('"'))
            .ToList();
        Assert.Equal(2, idLines.Count);
        Assert.All(idLines, l => Assert.DoesNotContain("-", l, StringComparison.Ordinal));
        Assert.Contains("// UsersRegistry [add_trading_type] [", runlistJsonc, StringComparison.Ordinal);
        Assert.Contains("// OrdersRegistry [add_trading_type] [", runlistJsonc, StringComparison.Ordinal);

        var effective = runlist.ResolveEffectiveOrder();
        Assert.Equal(2, effective.Count);
        Assert.Equal("UsersRegistry", effective[0].RegistryName);
        Assert.Equal("OrdersRegistry", effective[1].RegistryName);

        // Deleting db-migrator-runlist.jsonc must fail (no fallback ordering)
        File.Delete(runlist.RunlistPath);
        var ex = Assert.Throws<InvalidOperationException>(() => runlist.ResolveEffectiveOrder());
        Assert.Contains("db-migrator-runlist.jsonc", ex.Message);

        // doctor also reports missing runlist as an error
        var checks = runlist.Validate();
        Assert.Contains(checks, c => c.Severity == DoctorSeverity.Error && c.Message.Contains("db-migrator-runlist.jsonc"));

        // runlist sync regenerates it
        var syncResult = await runlist.SyncAsync(ct: TestContext.Current.CancellationToken);
        Assert.Equal(2, syncResult.AddedCount);
        Assert.Equal(0, syncResult.StampedCount);
        Assert.True(File.Exists(runlist.RunlistPath));
    }

    [Fact]
    public async Task OverridesJson_ReordersSubsetOfScripts_SupportsComments_AndValidatesErrors()
    {
        var manager = CreateManager();
        await manager.GenerateAsync("Initial", ct: TestContext.Current.CancellationToken);

        // Add 3 empty scripts so we have 5 total scripts
        var empty1 = await manager.GenerateAsync("StepOne", allowEmpty: true, ct: TestContext.Current.CancellationToken);
        await Task.Delay(1100, TestContext.Current.CancellationToken); // ensure distinct timestamp
        var empty2 = await manager.GenerateAsync("StepTwo", allowEmpty: true, ct: TestContext.Current.CancellationToken);

        var runlist = manager.CreateRunlistManager();
        var baseOrder = runlist.ResolveEffectiveOrder();
        Assert.True(baseOrder.Count >= 4);

        var idA = baseOrder[2].Id;
        var idB = baseOrder[3].Id;

        // 1. Valid override with JSONC comments: place idB before idA
        await File.WriteAllTextAsync(
            runlist.OverridesPath,
            $$"""
            [
              // Swap StepTwo before StepOne
              [
                "{{idB:D}}",
                "{{idA:D}}", // trailing comma
              ],
            ]
            """,
            TestContext.Current.CancellationToken);

        var overridden = runlist.ResolveEffectiveOrder();
        var idxB = overridden.ToList().FindIndex(s => s.Id == idB);
        var idxA = overridden.ToList().FindIndex(s => s.Id == idA);
        Assert.True(idxB < idxA);
        Assert.True(overridden[idxB].IsOverridden);
        Assert.True(overridden[idxA].IsOverridden);
        Assert.False(overridden[0].IsOverridden);

        // 2. Less than 2 IDs in an override sequence must fail
        await File.WriteAllTextAsync(runlist.OverridesPath, $"[[\"{idA:D}\"]]", TestContext.Current.CancellationToken);
        var shortChecks = runlist.Validate();
        Assert.Contains(shortChecks, c => c.Severity == DoctorSeverity.Error && c.Message.Contains("at least 2"));

        // 3. Non-existent ID in override must fail
        await File.WriteAllTextAsync(
            runlist.OverridesPath,
            $"[[\"{idA:D}\", \"{Guid.NewGuid():D}\"]]",
            TestContext.Current.CancellationToken);
        var missingChecks = runlist.Validate();
        Assert.Contains(missingChecks, c => c.Severity == DoctorSeverity.Error && c.Message.Contains("non-existent"));

        // 4. Cyclic override must fail
        await File.WriteAllTextAsync(
            runlist.OverridesPath,
            $"[[\"{idA:D}\", \"{idB:D}\"], [\"{idB:D}\", \"{idA:D}\"]]",
            TestContext.Current.CancellationToken);
        var cycleChecks = runlist.Validate();
        Assert.Contains(cycleChecks, c => c.Severity == DoctorSeverity.Error && c.Message.Contains("cyclic", StringComparison.OrdinalIgnoreCase));

        // 5. Override putting Orders (with FK -> users) before Users must be flagged by SQL DDL dependency analyzer
        var usersId = baseOrder[0].Id;
        var ordersId = baseOrder[1].Id;
        await File.WriteAllTextAsync(
            runlist.OverridesPath,
            $"[[\"{ordersId:D}\", \"{usersId:D}\"]]",
            TestContext.Current.CancellationToken);
        var ddlChecks = runlist.Validate();
        Assert.Contains(ddlChecks, c => c.Severity == DoctorSeverity.Error && c.Message.Contains("before it is created"));
    }

    [Fact]
    public void ComputeSha256_NormalizesLineEndingsAndBom()
    {
        const string crlfSql = "\uFEFFBEGIN;\r\nCREATE TABLE users (id bigint);\r\nCOMMIT;\r\n";
        const string lfSql = "BEGIN;\nCREATE TABLE users (id bigint);\nCOMMIT;\n";

        var crlfHash = MigrationScriptStore.ComputeSha256(crlfSql);
        var lfHash = MigrationScriptStore.ComputeSha256(lfSql);

        Assert.Equal(crlfHash, lfHash);
    }

    [Fact]
    public async Task Overrides_PreservesUntouchedBaseOrder_WhenMovingLaterItemEarlier()
    {
        var manager = CreateManager();
        var runlist = manager.CreateRunlistManager();
        var dir = Path.Combine(_tempDir, "DbMigrator", "Scripts", "Custom");
        Directory.CreateDirectory(dir);

        var ids = Enumerable.Range(0, 5).Select(_ => Guid.CreateVersion7()).ToArray();
        var names = new[]
        {
            $"{ids[0]:N}_01_a.sql",
            $"{ids[1]:N}_02_b.sql",
            $"{ids[2]:N}_03_c.sql",
            $"{ids[3]:N}_04_d.sql",
            $"{ids[4]:N}_05_e.sql"
        };
        for (var i = 0; i < 5; i++)
        {
            // Include SQL comments mentioning REFERENCES to confirm comment stripping works too
            var content = $"-- REFERENCES non_existent_table\nSELECT {i + 1};\n";
            await File.WriteAllTextAsync(Path.Combine(dir, names[i]), content, TestContext.Current.CancellationToken);
        }

        await runlist.AppendNewScriptsAsync(ids, TestContext.Current.CancellationToken);

        // Move E before B: expected [A, E, B, C, D] (B -> C -> D must stay intact)
        await File.WriteAllTextAsync(
            runlist.OverridesPath,
            $"[[\"{ids[4]:N}\", \"{ids[1]:N}\"]]",
            TestContext.Current.CancellationToken);

        var effective = runlist.ResolveEffectiveOrder();
        Assert.Equal(
            [names[0], names[4], names[1], names[2], names[3]],
            effective.Select(e => e.ScriptName).ToArray());

        var checks = runlist.Validate();
        Assert.DoesNotContain(checks, c => c.Severity == DoctorSeverity.Error);
    }

    [Fact]
    public async Task CanConnectToDatabaseAsync_ReturnsFalse_WhenDatabaseUnreachable()
    {
        var builder = new DbMigratorOptionsBuilder();
        builder.UsePostgreSql(() => new Npgsql.NpgsqlConnection("Host=127.0.0.1;Port=1;Database=nonexistent;Timeout=1"))
            .UseRootPath(_tempDir);
        var migrator = new DbMigrator(builder.Build(), new EmptyServiceProvider());

        var canConnect = await migrator.CanConnectToDatabaseAsync(TestContext.Current.CancellationToken);
        Assert.False(canConnect);
    }

    [Fact]
    public async Task HasPendingMigrationAsync_ReturnsFalse_WhenNoScriptsExist()
    {
        var manager = CreateManager();
        var hasPending = await manager.HasPendingMigrationAsync(TestContext.Current.CancellationToken);
        Assert.False(hasPending);
    }

    [Fact]
    public void DbMigratorState_IsDesignTime_ReflectsAppContextSwitch()
    {
        var original = AppContext.GetData(DbMigratorState.DesignTimeDataKey);
        try
        {
            AppContext.SetData(DbMigratorState.DesignTimeDataKey, null);
            Assert.False(DbMigratorState.IsDesignTime);

            AppContext.SetData(DbMigratorState.DesignTimeDataKey, true);
            Assert.True(DbMigratorState.IsDesignTime);
        }
        finally
        {
            AppContext.SetData(DbMigratorState.DesignTimeDataKey, original);
        }
    }

    [Fact]
    public void ContainsNonOuterTransactionalControl_IgnoresCommentsLiteralsAndDollarBlocks_DetectsConcurrentlyAndInnerTx()
    {
        Assert.False(DbMigrator.ContainsNonOuterTransactionalControl("""
            -- BEGIN; CREATE INDEX CONCURRENTLY ix ON t(c); COMMIT;
            /* COMMIT; CONCURRENTLY */
            SELECT 'CONCURRENTLY BEGIN COMMIT';
            DO $$ BEGIN RAISE NOTICE 'ok'; END $$;
            CREATE TABLE items (id bigint PRIMARY KEY);
            """));

        Assert.True(DbMigrator.ContainsNonOuterTransactionalControl(
            "CREATE INDEX CONCURRENTLY ix_items_id ON items (id);"));

        Assert.True(DbMigrator.ContainsNonOuterTransactionalControl("""
            BEGIN;
            CREATE TABLE a (id int);
            COMMIT;
            """));
    }

    [Fact]
    public async Task DependencyAnalyzer_HandlesQuotedPostgresEnums_AndIgnoresStringLiterals()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_tempDir);
        var typePath = Path.Combine(_tempDir, "01_type.sql");
        var tablePath = Path.Combine(_tempDir, "02_table.sql");

        await File.WriteAllTextAsync(typePath, """
            CREATE TYPE "billing"."OrderStatus" AS ENUM ('pending', 'paid');
            """, ct);

        await File.WriteAllTextAsync(tablePath, """
            CREATE TABLE "billing"."orders" (
                "id" bigint PRIMARY KEY,
                "note" text DEFAULT 'CREATE TYPE "billing"."FakeStatus"',
                "status" "billing"."OrderStatus" NOT NULL
            );
            """, ct);

        var idType = Guid.CreateVersion7();
        var idTable = Guid.CreateVersion7();
        var ordered = SqlScriptDependencyAnalyzer.SortByDependenciesAndTimestamp(
            [
                new RunlistScriptEntry(idTable, "BillingRegistry", "02_table.sql", tablePath),
                new RunlistScriptEntry(idType, "BillingRegistry", "01_type.sql", typePath)
            ],
            [new UsersRegistry()]);

        Assert.Equal([idType, idTable], ordered.Select(s => s.Id).ToArray());
        Assert.Empty(SqlScriptDependencyAnalyzer.ValidateOrder(ordered));
    }

    [Fact]
    public async Task ValidateOrder_ColumnSharingNameWithLaterEnumType_DoesNotReportFalseDependency()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Path.Combine(_tempDir, "enum_col_name_collision");
        Directory.CreateDirectory(root);

        var tablePath = Path.Combine(root, "01_orders.sql");
        var enumPath = Path.Combine(root, "02_enum.sql");

        await File.WriteAllTextAsync(tablePath, """
            CREATE TABLE "sales"."orders" (
                "id" bigint PRIMARY KEY,
                "status" varchar(32) NOT NULL
            );
            """, ct);

        await File.WriteAllTextAsync(enumPath, """
            CREATE TYPE "status" AS ENUM ('open', 'closed');
            """, ct);

        var idTable = Guid.CreateVersion7();
        var idEnum = Guid.CreateVersion7();
        var entries = new[]
        {
            new RunlistScriptEntry(idTable, "SalesRegistry", "01_orders.sql", tablePath),
            new RunlistScriptEntry(idEnum, "_global", "02_enum.sql", enumPath)
        };

        Assert.Empty(SqlScriptDependencyAnalyzer.ValidateOrder(entries));
    }

    [Fact]
    public async Task RunlistJsonc_WritesRegistryNameTimestampComments_WithBlankLines_AndSpecialFolders()
    {
        var ct = TestContext.Current.CancellationToken;
        var manager = CreateManager();
        var runlist = manager.CreateRunlistManager();
        var scriptsDir = Path.GetDirectoryName(runlist.RunlistPath)!;

        var idCore = Guid.CreateVersion7();
        var idTranslated = Guid.CreateVersion7();
        var idDeferred = Guid.CreateVersion7();
        var idCustom = Guid.CreateVersion7();

        var coreDir = Path.Combine(scriptsDir, "UsersRegistry");
        var translatedDir = Path.Combine(scriptsDir, "_translated", "AppDbContext");
        var deferredDir = Path.Combine(scriptsDir, "_deferred");
        Directory.CreateDirectory(coreDir);
        Directory.CreateDirectory(translatedDir);
        Directory.CreateDirectory(deferredDir);

        await File.WriteAllTextAsync(Path.Combine(coreDir, $"{idCore:N}_20261130142205_initial_schema.sql"), "SELECT 1;", ct);
        await File.WriteAllTextAsync(Path.Combine(translatedDir, $"{idTranslated:N}_20261130142310_legacy_init.sql"), "SELECT 1;", ct);
        await File.WriteAllTextAsync(Path.Combine(deferredDir, $"{idDeferred:N}_20261130150140_drop_legacy_enum.sql"), "SELECT 1;", ct);
        await File.WriteAllTextAsync(Path.Combine(coreDir, $"{idCustom:N}_seed_roles.sql"), "SELECT 1;", ct);

        await runlist.SyncAsync(ct: ct);

        var content = await File.ReadAllTextAsync(runlist.RunlistPath, ct);
        Assert.Contains($"  // UsersRegistry [initial_schema] [2026-11-30 14:22:05 UTC]{Environment.NewLine}  \"{idCore:N}\"", content, StringComparison.Ordinal);
        Assert.Contains($"  // _translated/AppDbContext [legacy_init] [2026-11-30 14:23:10 UTC]{Environment.NewLine}  \"{idTranslated:N}\"", content, StringComparison.Ordinal);
        Assert.Contains($"  // _deferred [drop_legacy_enum] [2026-11-30 15:01:40 UTC]{Environment.NewLine}  \"{idDeferred:N}\"", content, StringComparison.Ordinal);
        Assert.Contains($"  // UsersRegistry [seed_roles]{Environment.NewLine}  \"{idCustom:N}\"", content, StringComparison.Ordinal);
        Assert.Contains($",{Environment.NewLine}{Environment.NewLine}  // ", content, StringComparison.Ordinal);

        // Round-trip read works cleanly with comments
        var resolved = runlist.ResolveEffectiveOrder();
        Assert.Equal(4, resolved.Count);
    }

    [Fact]
    public async Task Overrides_AcceptsBothJsoncAndJson_AndRejectsWhenBothExist()
    {
        var ct = TestContext.Current.CancellationToken;
        var manager = CreateManager();
        await manager.GenerateAsync("Initial", ct: ct);

        var runlist = manager.CreateRunlistManager();
        var baseOrder = runlist.ResolveEffectiveOrder();
        Assert.Equal(2, baseOrder.Count);

        var first = baseOrder[0].Id;
        var second = baseOrder[1].Id;
        var scriptsDir = Path.GetDirectoryName(runlist.RunlistPath)!;
        var jsonOverridesPath = Path.Combine(scriptsDir, "db-migrator-runlist.overrides.json");
        var jsoncOverridesPath = runlist.OverridesPath;

        // 1. Plain .json overrides file is accepted (with comments & trailing commas)
        await File.WriteAllTextAsync(jsonOverridesPath, $$"""
            [
              // reverse order via .json
              ["{{second:N}}", "{{first:N}}",],
            ]
            """, ct);

        var orderedFromJson = runlist.ResolveEffectiveOrder();
        Assert.Equal([second, first], orderedFromJson.Select(e => e.Id).ToArray());

        // 2. Having both .json and .jsonc overrides files simultaneously is rejected
        await File.WriteAllTextAsync(jsoncOverridesPath, $$"""
            [
              ["{{second:N}}", "{{first:N}}"]
            ]
            """, ct);

        var conflictEx = Assert.Throws<InvalidOperationException>(() => runlist.ResolveEffectiveOrder());
        Assert.Contains("Keep only one overrides file", conflictEx.Message);
        var conflictChecks = runlist.Validate();
        Assert.Contains(conflictChecks, c => c.Severity == DoctorSeverity.Error && c.Message.Contains("Keep only one overrides file"));

        // 3. Keeping only .jsonc works
        File.Delete(jsonOverridesPath);
        var orderedFromJsonc = runlist.ResolveEffectiveOrder();
        Assert.Equal([second, first], orderedFromJsonc.Select(e => e.Id).ToArray());
    }

    [Fact]
    public async Task SyncAsync_Prune_DetectsAndClearsStaleUndoSnapshots_UnlessUndoLockIsActive()
    {
        var ct = TestContext.Current.CancellationToken;
        var manager = CreateManager();
        await manager.GenerateAsync("Initial", ct: ct);

        var runlist = manager.CreateRunlistManager();
        var entries = runlist.ResolveEffectiveOrder();
        var validId = entries[0].Id;

        var snapshotsDir = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(runlist.RunlistPath)!)!, DbMigratorConsts.SnapshotsDirectoryName);
        var undoDir = Path.Combine(snapshotsDir, DbMigratorConsts.UndoSnapshotsDirectoryName);
        Directory.CreateDirectory(undoDir);

        var validUndoPath = Path.Combine(undoDir, $"{validId:N}.undo.json");
        var staleId = Guid.CreateVersion7();
        var staleUndoPath = Path.Combine(undoDir, $"{staleId:N}.undo.json");
        await File.WriteAllTextAsync(validUndoPath, "{}", ct);
        await File.WriteAllTextAsync(staleUndoPath, "{}", ct);

        // 1. Without --prune: detects stale undo snapshot and warns in Validate(), does not delete
        var noPruneResult = await runlist.SyncAsync(prune: false, dryRun: false, ct: ct);
        Assert.Equal([staleUndoPath], noPruneResult.StaleUndoSnapshotFiles);
        Assert.Empty(noPruneResult.PrunedUndoSnapshotFiles ?? []);
        Assert.True(File.Exists(staleUndoPath));
        Assert.True(File.Exists(validUndoPath));

        var doctorChecks = runlist.Validate();
        Assert.Contains(doctorChecks, c =>
            c.Severity == DoctorSeverity.Warning &&
            c.Message.Contains("orphaned undo snapshot(s)", StringComparison.Ordinal));

        // 2. With --prune --dry-run: previews deletion without deleting
        var dryRunResult = await runlist.SyncAsync(prune: true, dryRun: true, ct: ct);
        Assert.Equal([staleUndoPath], dryRunResult.PrunedUndoSnapshotFiles);
        Assert.True(File.Exists(staleUndoPath));

        // 3. With active .undo.lock: SyncAsync throws and preserves stale undo snapshot
        var baseDir = Path.GetDirectoryName(Path.GetDirectoryName(runlist.RunlistPath)!)!;
        var lockPath = Path.Combine(baseDir, DbMigratorConsts.RuntimeStateDirectoryName, DbMigratorConsts.UndoLockFileName);
        await File.WriteAllTextAsync(lockPath, "{}", ct);
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => runlist.SyncAsync(prune: true, dryRun: false, ct: ct));
            Assert.True(File.Exists(staleUndoPath));
        }
        finally
        {
            File.Delete(lockPath);
        }

        // 4. With --prune (no lock): deletes stale undo snapshot while keeping valid one
        var pruneResult = await runlist.SyncAsync(prune: true, dryRun: false, ct: ct);
        Assert.Equal([staleUndoPath], pruneResult.PrunedUndoSnapshotFiles);
        Assert.False(File.Exists(staleUndoPath));
        Assert.True(File.Exists(validUndoPath));
    }

    [Fact]
    public async Task SnapshotJsonSerializer_WithLastScriptId_IsByteIdenticalToCanonicalSerialize()
    {
        var ct = TestContext.Current.CancellationToken;
        var id1 = Guid.CreateVersion7().ToString("N");
        var id2 = Guid.CreateVersion7().ToString("N");
        var model = new DbMigratorModel
        {
            SnapshotVersion = DbMigratorModel.CurrentSnapshotVersion,
            Dialect = SharpPersistence.Enums.SqlDialect.PostgreSql,
            Tables =
            [
                new TableSchema { EntityName = "Order", TableName = "orders", Schema = "public" }
            ]
        };

        var withoutId = SnapshotJsonSerializer.SerializeSnapshot(model);
        Assert.Null(SnapshotJsonSerializer.TryReadLastScriptId(withoutId));

        // Insert from null
        var stamped1 = SnapshotJsonSerializer.WithLastScriptId(withoutId, id1);
        model.LastScriptId = id1;
        Assert.Equal(SnapshotJsonSerializer.SerializeSnapshot(model), stamped1);
        Assert.Equal(id1, SnapshotJsonSerializer.TryReadLastScriptId(stamped1));

        // Update existing
        var stamped2 = SnapshotJsonSerializer.WithLastScriptId(stamped1, id2);
        model.LastScriptId = id2;
        Assert.Equal(SnapshotJsonSerializer.SerializeSnapshot(model), stamped2);
        Assert.Equal(id2, SnapshotJsonSerializer.TryReadLastScriptId(stamped2));

        // Streaming file reader
        var tempFile = Path.Combine(Path.GetTempPath(), $"sp_last_script_id_{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(tempFile, stamped2, ct);
            Assert.Equal(id2, SnapshotJsonSerializer.TryReadLastScriptIdFromFile(tempFile));
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }

        // Remove back to null
        var cleared = SnapshotJsonSerializer.WithLastScriptId(stamped2, null);
        model.LastScriptId = null;
        Assert.Equal(SnapshotJsonSerializer.SerializeSnapshot(model), cleared);
        Assert.Null(SnapshotJsonSerializer.TryReadLastScriptId(cleared));
    }

    [Fact]
    public async Task Generate_And_Undo_MaintainLastScriptId_AndIgnoreMetadataInPendingCheck()
    {
        var ct = TestContext.Current.CancellationToken;
        var manager = CreateManager();
        await manager.GenerateAsync("Initial", ct: ct);

        var runlist = manager.CreateRunlistManager();
        var entries1 = runlist.ResolveEffectiveOrder();
        Assert.Equal(2, entries1.Count);
        var first = entries1.Single(e => e.RegistryName == "UsersRegistry");
        var other = entries1.Single(e => e.RegistryName == "OrdersRegistry");
        var snapshotsDir = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(runlist.RunlistPath)!)!, DbMigratorConsts.SnapshotsDirectoryName);
        var snapshotPath = Path.Combine(snapshotsDir, $"{first.RegistryName}.json");
        var otherSnapshotPath = Path.Combine(snapshotsDir, $"{other.RegistryName}.json");

        Assert.Equal(first.Id.ToString("N"), SnapshotJsonSerializer.TryReadLastScriptIdFromFile(snapshotPath));
        Assert.Equal(other.Id.ToString("N"), SnapshotJsonSerializer.TryReadLastScriptIdFromFile(otherSnapshotPath));
        Assert.DoesNotContain(runlist.Validate(), c => c.Severity is DoctorSeverity.Error or DoctorSeverity.Warning);

        // No-op generate (without allowEmpty) must not touch lastScriptId
        await manager.GenerateAsync("NoOp", ct: ct);
        Assert.Equal(first.Id.ToString("N"), SnapshotJsonSerializer.TryReadLastScriptIdFromFile(snapshotPath));

        // Empty migration updates target registry lastScriptId without touching other registry, and undo restores it cleanly
        await manager.GenerateAsync("EmptyStep", registryFilter: "UsersRegistry", allowEmpty: true, ct: ct);
        var entries2 = runlist.ResolveEffectiveOrder();
        Assert.Equal(3, entries2.Count);
        var second = entries2.Last(e => e.RegistryName == "UsersRegistry");
        Assert.Equal(second.Id.ToString("N"), SnapshotJsonSerializer.TryReadLastScriptIdFromFile(snapshotPath));
        Assert.Equal(other.Id.ToString("N"), SnapshotJsonSerializer.TryReadLastScriptIdFromFile(otherSnapshotPath));

        var patchPath = Path.Combine(snapshotsDir, DbMigratorConsts.UndoSnapshotsDirectoryName, $"{second.Id:N}.undo.json");
        var patch = UndoSnapshotPatchBuilder.DeserializePatch(await File.ReadAllTextAsync(patchPath, ct));
        Assert.Equal(first.Id.ToString("N"), patch.PreviousLastScriptId);
        Assert.Equal(SnapshotJsonSerializer.ComputeSha256(await File.ReadAllTextAsync(snapshotPath, ct)), patch.PostSnapshotChecksum);

        var restoredJson = UndoSnapshotPatchBuilder.ApplyPatchInMemory(patch, await File.ReadAllTextAsync(snapshotPath, ct), SharpPersistence.Migrator.Dialects.MigrationDialectRegistry.Get(SharpPersistence.Enums.SqlDialect.PostgreSql));
        Assert.Equal(first.Id.ToString("N"), SnapshotJsonSerializer.TryReadLastScriptId(restoredJson));
    }

    [Fact]
    public async Task Validate_And_SyncPrune_DetectDanglingBehindAndLegacyLastScriptId()
    {
        var ct = TestContext.Current.CancellationToken;
        var manager = CreateManager();
        await manager.GenerateAsync("Initial", ct: ct);

        var runlist = manager.CreateRunlistManager();
        var first = runlist.ResolveEffectiveOrder().Single(e => e.RegistryName == "UsersRegistry");
        var snapshotsDir = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(runlist.RunlistPath)!)!, DbMigratorConsts.SnapshotsDirectoryName);
        var snapshotPath = Path.Combine(snapshotsDir, $"{first.RegistryName}.json");
        var originalSnapshot = await File.ReadAllTextAsync(snapshotPath, ct);

        // 1. Legacy snapshot (no lastScriptId) passes cleanly
        await File.WriteAllTextAsync(snapshotPath, SnapshotJsonSerializer.WithLastScriptId(originalSnapshot, null), ct);
        Assert.DoesNotContain(runlist.Validate(), c => c.Message.Contains("lastScriptId", StringComparison.Ordinal));
        await File.WriteAllTextAsync(snapshotPath, originalSnapshot, ct);

        // 2. Manual script added after lastScriptId -> Warning in base order
        var secondId = Guid.CreateVersion7();
        var secondPath = Path.Combine(Path.GetDirectoryName(first.FullPath)!, $"{secondId:N}_20261208000001_manual.sql");
        await File.WriteAllTextAsync(secondPath, "-- manual data fix\n", ct);
        await runlist.SyncAsync(prune: false, dryRun: false, ct: ct);

        var behindChecks = runlist.Validate();
        Assert.Contains(behindChecks, c => c.Severity == DoctorSeverity.Warning && c.Message.Contains("is behind latest script", StringComparison.Ordinal));

        // 3. Reordering via overrides.jsonc does NOT falsely warn when snapshot points to latest base script
        await File.WriteAllTextAsync(snapshotPath, SnapshotJsonSerializer.WithLastScriptId(originalSnapshot, secondId.ToString("N")), ct);
        var overridesPath = Path.Combine(Path.GetDirectoryName(runlist.RunlistPath)!, DbMigratorConsts.RunlistOverridesFileName);
        await File.WriteAllTextAsync(overridesPath, $"[[\"{secondId:N}\", \"{first.Id:N}\"]]", ct);
        Assert.DoesNotContain(runlist.Validate(), c => c.Message.Contains("is behind latest script", StringComparison.Ordinal));
        File.Delete(overridesPath);

        // 4. Manually deleting script referenced by lastScriptId -> Error in Validate() and Warning in SyncAsync(--prune) without overwriting snapshot
        File.Delete(secondPath);
        Assert.Contains(runlist.Validate(), c => c.Severity == DoctorSeverity.Error && c.Message.Contains("missing or untracked lastScriptId", StringComparison.Ordinal));

        var pruneResult = await runlist.SyncAsync(prune: true, dryRun: false, ct: ct);
        Assert.NotNull(pruneResult.DanglingSnapshotLastScriptIds);
        Assert.Single(pruneResult.DanglingSnapshotLastScriptIds);
        Assert.Equal(secondId.ToString("N"), SnapshotJsonSerializer.TryReadLastScriptIdFromFile(snapshotPath));

        // After prune, Validate() must emit Error and NOT also emit Pass
        var postPruneChecks = runlist.Validate();
        Assert.Contains(postPruneChecks, c => c.Severity == DoctorSeverity.Error && c.Message.Contains("missing or untracked lastScriptId", StringComparison.Ordinal));
        Assert.DoesNotContain(postPruneChecks, c => c.Severity == DoctorSeverity.Pass);

        // 5. Cross-registry lastScriptId mismatch -> Error (and no Pass)
        var other = runlist.ResolveEffectiveOrder().Single(e => e.RegistryName == "OrdersRegistry");
        await File.WriteAllTextAsync(snapshotPath, SnapshotJsonSerializer.WithLastScriptId(originalSnapshot, other.Id.ToString("N")), ct);
        var crossRegistryChecks = runlist.Validate();
        Assert.Contains(crossRegistryChecks, c => c.Severity == DoctorSeverity.Error && c.Message.Contains("owned by different registry", StringComparison.Ordinal));
        Assert.DoesNotContain(crossRegistryChecks, c => c.Severity == DoctorSeverity.Pass);

        // 6. Merge-conflicted / invalid JSON snapshot -> Error (and no Pass)
        await File.WriteAllTextAsync(snapshotPath, "{\n<<<<<<< HEAD\n  \"lastScriptId\": \"abc\"\n=======\n}\n", ct);
        var corruptChecks = runlist.Validate();
        Assert.Contains(corruptChecks, c => c.Severity == DoctorSeverity.Error && c.Message.Contains("invalid JSON", StringComparison.Ordinal));
        Assert.DoesNotContain(corruptChecks, c => c.Severity == DoctorSeverity.Pass);
    }

    [Fact]
    public async Task SnapshotJsonSerializer_HandlesBomLargeHeaderCorruptAndNonCanonicalJson()
    {
        var ct = TestContext.Current.CancellationToken;
        var id1 = Guid.CreateVersion7().ToString("N");
        var id2 = Guid.CreateVersion7().ToString("N");

        // >4 KB enums array before lastScriptId + UTF-8 BOM
        var bigModel = new DbMigratorModel
        {
            SnapshotVersion = DbMigratorModel.CurrentSnapshotVersion,
            Dialect = SharpPersistence.Enums.SqlDialect.PostgreSql,
            LastScriptId = id1,
            Enums = Enumerable.Range(0, 120)
                .Select(i => new PostgresEnumSchema { Schema = "public", Name = $"status_enum_{i:D3}", Labels = ["a", "b", "c"] })
                .ToList(),
            Tables = []
        };
        var bigJson = SnapshotJsonSerializer.SerializeSnapshot(bigModel);
        Assert.True(bigJson.IndexOf("\"lastScriptId\"", StringComparison.Ordinal) > 4096);

        var tempFile = Path.Combine(Path.GetTempPath(), $"sp_bom_large_{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(tempFile, bigJson, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true), ct);
            var readId = SnapshotJsonSerializer.TryReadLastScriptIdFromFile(tempFile, out var isInvalid);
            Assert.False(isInvalid);
            Assert.Equal(id1, readId);

            // Corrupt file fails fast with isInvalid == true
            await File.WriteAllTextAsync(tempFile, "{\n<<<<<<< HEAD\n  \"dialect\": \"PostgreSql\"\n", ct);
            var corruptId = SnapshotJsonSerializer.TryReadLastScriptIdFromFile(tempFile, out var corruptInvalid);
            Assert.True(corruptInvalid);
            Assert.Null(corruptId);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }

        // Out-of-order JSON (lastScriptId after tables) must not create duplicate keys
        var outOfOrder = "{\n  \"dialect\": \"PostgreSql\",\n  \"snapshotVersion\": 1,\n  \"tables\": [],\n  \"lastScriptId\": \"" + id1 + "\"\n}";
        var updatedOutOfOrder = SnapshotJsonSerializer.WithLastScriptId(outOfOrder, id2);
        Assert.Equal(1, updatedOutOfOrder.Split("\"lastScriptId\"").Length - 1);
        Assert.Equal(id2, SnapshotJsonSerializer.TryReadLastScriptId(updatedOutOfOrder));

        var clearedOutOfOrder = SnapshotJsonSerializer.WithLastScriptId(outOfOrder, null);
        Assert.DoesNotContain("\"lastScriptId\"", clearedOutOfOrder, StringComparison.Ordinal);

        // Paired _global + _deferred_drop_global undo restores globalId (not older S0)
        var s0 = Guid.CreateVersion7().ToString("N");
        var globalId = Guid.CreateVersion7();
        var deferredDropId = Guid.CreateVersion7();
        var dialect = SharpPersistence.Migrator.Dialects.MigrationDialectRegistry.Get(SharpPersistence.Enums.SqlDialect.PostgreSql);
        var prevGlobalJson = SnapshotJsonSerializer.SerializeSnapshot(new DbMigratorModel
        {
            SnapshotVersion = 1,
            Dialect = SharpPersistence.Enums.SqlDialect.PostgreSql,
            LastScriptId = s0,
            Enums = [new PostgresEnumSchema { Schema = "public", Name = "old_enum", Labels = ["x"] }]
        });
        var nextGlobalJson = SnapshotJsonSerializer.SerializeSnapshot(new DbMigratorModel
        {
            SnapshotVersion = 1,
            Dialect = SharpPersistence.Enums.SqlDialect.PostgreSql,
            LastScriptId = deferredDropId.ToString("N"),
            Enums = [new PostgresEnumSchema { Schema = "public", Name = "new_enum", Labels = ["y"] }]
        });

        var deferredPatch = UndoSnapshotPatchBuilder.BuildGlobalObjectsPatch(
            deferredDropId, prevGlobalJson, nextGlobalJson, "DROP TYPE old_enum;",
            isDeferredDropScript: true, pairedWithOtherGlobalScript: true, dialect,
            pairedPreGlobalScriptId: globalId);
        Assert.Equal(globalId.ToString("N"), deferredPatch.PreviousLastScriptId);

        var afterDeferredUndo = UndoSnapshotPatchBuilder.ApplyPatchInMemory(deferredPatch, nextGlobalJson, dialect);
        Assert.Equal(globalId.ToString("N"), SnapshotJsonSerializer.TryReadLastScriptId(afterDeferredUndo));

        // Empty patch when no prior snapshot exists
        var noPriorEmpty = UndoSnapshotPatchBuilder.BuildEmptyPatch(Guid.CreateVersion7(), "BrandNewRegistry", null, "-- empty");
        Assert.False(noPriorEmpty.SnapshotExistedBefore);
        Assert.Null(noPriorEmpty.PreviousLastScriptId);
    }

    [Fact]
    public async Task FileOperationJournal_RollsBackUncommittedChanges_AndAutoRecoversAbandonedJournal()
    {
        var ct = TestContext.Current.CancellationToken;
        var manager = CreateManager();
        var store = manager.ScriptStore;
        var scriptsDir = store.ResolveMigrationsDirectory();
        var baseDir = FileOperationJournal.ResolveBaseDir(store);
        Directory.CreateDirectory(scriptsDir);

        var existingFile = Path.Combine(scriptsDir, "existing.txt");
        var moveSrc = Path.Combine(scriptsDir, "move_src.txt");
        var moveDst = Path.Combine(scriptsDir, "move_dst.txt");
        var deleteTarget = Path.Combine(scriptsDir, "to_delete.txt");
        var newFile = Path.Combine(scriptsDir, "created.sql");

        await File.WriteAllTextAsync(existingFile, "original-content", ct);
        await File.WriteAllTextAsync(moveSrc, "move-content", ct);
        await File.WriteAllTextAsync(deleteTarget, "delete-content", ct);

        // 1. Uncommitted DisposeAsync automatically rolls back all 4 operations
        await using (var trx = await FileOperationJournal.BeginAsync(store, "test-rollback", checkUndoLock: false, ct))
        {
            await trx.WriteFileAsync(newFile, "-- new sql", ct);
            await trx.WriteFileAsync(existingFile, "mutated-content", ct);
            trx.MoveFile(moveSrc, moveDst);
            trx.DeleteFile(deleteTarget);

            Assert.True(File.Exists(newFile));
            Assert.Equal("mutated-content", await File.ReadAllTextAsync(existingFile, ct));
            Assert.True(File.Exists(moveDst));
            Assert.False(File.Exists(deleteTarget));
            // intentionally no trx.Commit()
        }

        Assert.False(File.Exists(newFile));
        Assert.Equal("original-content", await File.ReadAllTextAsync(existingFile, ct));
        Assert.True(File.Exists(moveSrc));
        Assert.False(File.Exists(moveDst));
        Assert.True(File.Exists(deleteTarget));
        Assert.False(File.Exists(Path.Combine(baseDir, DbMigratorConsts.RuntimeStateDirectoryName, DbMigratorConsts.IoTrxLockFileName)));
        Assert.False(Directory.Exists(Path.Combine(baseDir, DbMigratorConsts.RuntimeStateDirectoryName, DbMigratorConsts.IoTrxBackupDirectoryName)));

        // 2. Simulated hard crash (abandoned .io-trx.lock + .io-trx.bak/) is auto-recovered
        var bakDir = Path.Combine(baseDir, DbMigratorConsts.RuntimeStateDirectoryName, DbMigratorConsts.IoTrxBackupDirectoryName);
        Directory.CreateDirectory(bakDir);
        var bakFile = Path.Combine(bakDir, "0.bak");
        await File.WriteAllTextAsync(bakFile, "original-content", ct);
        await File.WriteAllTextAsync(existingFile, "crashed-half-write", ct);
        await File.WriteAllTextAsync(newFile, "-- orphaned sql", ct);

        var abandonedJournal = System.Text.Json.JsonSerializer.Serialize(new
        {
            operation = "generate",
            processId = 999999,
            entries = new object[]
            {
                new { kind = "Create", path = newFile },
                new { kind = "Overwrite", path = existingFile, backupPath = bakFile }
            }
        });
        await File.WriteAllTextAsync(Path.Combine(baseDir, DbMigratorConsts.RuntimeStateDirectoryName, DbMigratorConsts.IoTrxLockFileName), abandonedJournal, ct);

        var recovered = await FileOperationJournal.RecoverIfNeededAsync(store, ct);
        Assert.True(recovered);
        Assert.False(File.Exists(newFile));
        Assert.Equal("original-content", await File.ReadAllTextAsync(existingFile, ct));
        Assert.False(File.Exists(Path.Combine(baseDir, DbMigratorConsts.RuntimeStateDirectoryName, DbMigratorConsts.IoTrxLockFileName)));
        Assert.False(Directory.Exists(bakDir));
    }

    [Fact]
    public void BuildUndoSqlWithCorrelation_OracleDropIdentity_PreservesReversibleOps_AndCorrelates32CharUuidV7()
    {
        var oldCol = new ColumnSchema
        {
            PropertyName = "SpecId",
            ColumnName = "SPEC_ID",
            SqlType = "NUMBER(19)",
            IsNullable = false,
            IsIdentity = true
        };
        var newCol = new ColumnSchema
        {
            PropertyName = "SpecId",
            ColumnName = "SPEC_ID",
            SqlType = "NUMBER(19)",
            IsNullable = false,
            IsIdentity = false
        };
        var notesCol = new ColumnSchema
        {
            PropertyName = "Notes",
            ColumnName = "NOTES",
            SqlType = "NVARCHAR2(200)",
            IsNullable = true
        };

        var prevModel = new DbMigratorModel
        {
            SnapshotVersion = 1,
            Dialect = SharpPersistence.Enums.SqlDialect.Oracle,
            Tables =
            [
                new TableSchema { EntityName = "Spec", TableName = "SPEC_TBL", Schema = "SMM", Columns = [oldCol] }
            ]
        };
        var nextModel = new DbMigratorModel
        {
            SnapshotVersion = 1,
            Dialect = SharpPersistence.Enums.SqlDialect.Oracle,
            Tables =
            [
                new TableSchema { EntityName = "Spec", TableName = "SPEC_TBL", Schema = "SMM", Columns = [newCol, notesCol] }
            ]
        };

        var prevJson = SnapshotJsonSerializer.SerializeSnapshot(prevModel);
        var forwardDiff = SharpPersistence.Migrator.Diffing.StandaloneSchemaDiffer.GenerateDiff(
            nextModel, prevJson, SharpPersistence.Enums.SqlDialect.Oracle, interactiveRenamePrompt: false);

        Assert.True(forwardDiff.HasChanges);
        var (undoSql, annotatedUpSql) = UndoSnapshotPatchBuilder.BuildUndoSqlWithCorrelation(
            prevJson,
            forwardDiff.UpdatedSnapshotJson,
            forwardDiff.SqlScript,
            SharpPersistence.Enums.SqlDialect.Oracle,
            SharpPersistence.Migrator.Enums.OracleDbCompatibility.Oracle19,
            forwardDiff.Operations);

        // Reversible op (DROP COLUMN "NOTES") is preserved
        Assert.Contains("DROP COLUMN \"NOTES\"", undoSql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(DbMigratorConsts.UndoNotSupportedMarker, undoSql, StringComparison.Ordinal);

        var unresolvedIds = UndoSnapshotPatchBuilder.FindUnresolvedUndoNotSupportedIds(undoSql);
        var id = Assert.Single(unresolvedIds);
        Assert.True(Guid.TryParseExact(id, "N", out _), $"Expected 32-char hex GUID, got '{id}'");
        Assert.Contains($"{DbMigratorConsts.UndoCorrelationPrefix}{id}", undoSql, StringComparison.Ordinal);
        Assert.Contains($"{DbMigratorConsts.UndoCorrelationPrefix}{id}", annotatedUpSql, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MigrationUndoService_BlocksOnUnresolvedUndoNotSupportedMarker_AndAllowsOnceRemoved()
    {
        var ct = TestContext.Current.CancellationToken;
        var manager = CreateManager();
        manager.Options.AllowMigrationUndoPredicate = _ => true;
        await manager.GenerateAsync("Initial", ct: ct);

        var runlist = manager.CreateRunlistManager();
        var first = runlist.ResolveEffectiveOrder().Single(e => e.RegistryName == "OrdersRegistry");
        var undoSqlPath = MigrationScriptGenerator.GetUndoSqlPath(first.FullPath);
        var originalUndoSql = await File.ReadAllTextAsync(undoSqlPath, ct);
        var markerId = Guid.CreateVersion7().ToString("N");

        await File.WriteAllTextAsync(
            undoSqlPath,
            $"{DbMigratorConsts.UndoNotSupportedMarker}{Environment.NewLine}{DbMigratorConsts.UndoCorrelationPrefix}{markerId}{Environment.NewLine}{originalUndoSql}",
            ct);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => manager.PlanUndoAsync("OrdersRegistry", steps: 1, toScriptId: null, resume: false, cancellationToken: ct));
        Assert.Contains(DbMigratorConsts.UndoNotSupportedMarker, ex.Message, StringComparison.Ordinal);
        Assert.Contains(markerId, ex.Message, StringComparison.Ordinal);

        // Removing the marker unblocks undo planning
        await File.WriteAllTextAsync(undoSqlPath, originalUndoSql, ct);
        var plan = await manager.PlanUndoAsync("OrdersRegistry", steps: 1, toScriptId: null, resume: false, cancellationToken: ct);
        Assert.Single(plan.Items);

        // Resume at DbPending also blocks if marker is present
        var baseDir = FileOperationJournal.ResolveBaseDir(manager.ScriptStore);
        var lockPath = Path.Combine(baseDir, DbMigratorConsts.RuntimeStateDirectoryName, DbMigratorConsts.UndoLockFileName);
        await File.WriteAllTextAsync(
            undoSqlPath,
            $"{DbMigratorConsts.UndoNotSupportedMarker}{Environment.NewLine}{DbMigratorConsts.UndoCorrelationPrefix}{markerId}{Environment.NewLine}{originalUndoSql}",
            ct);
        var lockJson = System.Text.Json.JsonSerializer.Serialize(new UndoLockState
        {
            ScriptId = first.Id.ToString("N"),
            Registry = "OrdersRegistry",
            Stage = UndoLockStage.DbPending,
            SqlPath = first.FullPath,
            UndoSqlPath = undoSqlPath,
            PatchPath = Path.Combine(manager.ScriptStore.ResolveSnapshotDirectory(), DbMigratorConsts.UndoSnapshotsDirectoryName, $"{first.Id:N}.undo.json"),
            ProcessId = Environment.ProcessId,
            StartedAtUtc = DateTimeOffset.UtcNow
        }, SnapshotJsonSerializer.Options);
        await File.WriteAllTextAsync(lockPath, lockJson, ct);
        try
        {
            var resumeEx = await Assert.ThrowsAsync<InvalidOperationException>(
                () => manager.PlanUndoAsync(null, steps: null, toScriptId: null, resume: true, cancellationToken: ct));
            Assert.Contains(DbMigratorConsts.UndoNotSupportedMarker, resumeEx.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (File.Exists(lockPath)) File.Delete(lockPath);
        }
    }

    [Fact]
    public async Task FileOperationJournal_MoveOverwriteRollback_AndConcurrentGenerateSync_DoNotDeadlock()
    {
        var ct = TestContext.Current.CancellationToken;
        var manager = CreateManager();
        var store = manager.ScriptStore;
        var scriptsDir = store.ResolveMigrationsDirectory();
        Directory.CreateDirectory(scriptsDir);

        // 1. MoveFile overwriting an existing destination restores both source and destination on rollback
        var src = Path.Combine(scriptsDir, "mv_src.txt");
        var dst = Path.Combine(scriptsDir, "mv_dst.txt");
        await File.WriteAllTextAsync(src, "src-original", ct);
        await File.WriteAllTextAsync(dst, "dst-original", ct);

        await using (var trx = await FileOperationJournal.BeginAsync(store, "test-move-overwrite", checkUndoLock: false, ct))
        {
            trx.MoveFile(src, dst);
            Assert.False(File.Exists(src));
            Assert.Equal("src-original", await File.ReadAllTextAsync(dst, ct));
            // intentionally uncommitted
        }

        Assert.Equal("src-original", await File.ReadAllTextAsync(src, ct));
        Assert.Equal("dst-original", await File.ReadAllTextAsync(dst, ct));
        File.Delete(src);
        File.Delete(dst);

        // 2. Concurrent generate + runlist sync serialize cleanly without AB-BA deadlock
        await manager.GenerateAsync("Initial", ct: ct);
        var runlist = manager.CreateRunlistManager();
        var t1 = Task.Run(() => manager.GenerateAsync("EmptyA", registryFilter: "OrdersRegistry", allowEmpty: true, ct: ct), ct);
        var t2 = Task.Run(() => runlist.SyncAsync(prune: false, dryRun: false, ct: ct), ct);
        await Task.WhenAll(t1, t2);
        Assert.DoesNotContain(runlist.Validate(), c => c.Severity == DoctorSeverity.Error);
    }

    [Fact]
    public void PostgresDialectGenerator_LeadingComments_PreservesSingleTransactionBlock()
    {
        var pg = SharpPersistence.Migrator.Dialects.MigrationDialectRegistry.Get(SharpPersistence.Enums.SqlDialect.PostgreSql).CreateDdlGenerator();
        var op1 = new SharpPersistence.Migrator.Diffing.AddColumnOp("public", "orders", new ColumnSchema { PropertyName = "A", ColumnName = "a", SqlType = "text", IsNullable = true });
        var op2 = new SharpPersistence.Migrator.Diffing.AddColumnOp("public", "orders", new ColumnSchema { PropertyName = "B", ColumnName = "b", SqlType = "text", IsNullable = true });
        var comments = new Dictionary<SharpPersistence.Migrator.Diffing.SchemaOperation, string>(ReferenceEqualityComparer.Instance)
        {
            [op2] = "-- undo: 019b8c2a4f107a3b9e2d1c4a5b6e7f80"
        };

        var sql = pg.GenerateSql([op1, op2], comments);
        Assert.Equal(1, sql.Split("BEGIN;").Length - 1);
        Assert.Equal(1, sql.Split("COMMIT;").Length - 1);
        Assert.Contains("-- undo: 019b8c2a4f107a3b9e2d1c4a5b6e7f80", sql, StringComparison.Ordinal);
    }
}
