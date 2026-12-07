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
        var lockPath = Path.Combine(baseDir, DbMigratorConsts.UndoLockFileName);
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
}
