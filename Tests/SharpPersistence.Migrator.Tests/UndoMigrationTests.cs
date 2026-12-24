using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.PostgreSql;
using SharpPersistence.Migrator.Services;
using Testcontainers.PostgreSql;

namespace SharpPersistence.Migrator.Tests;

public sealed class UndoMigrationTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        "SharpPersistence_UndoTests_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private sealed class UndoOrderV1
    {
        public long Id { get; set; }
        public decimal Total { get; set; }
    }

    private sealed class UndoOrderV2
    {
        public long Id { get; set; }
        public decimal Total { get; set; }
        public string? Note { get; set; }
    }

    private sealed class UndoOrderV3
    {
        public long Id { get; set; }
        public decimal Total { get; set; }
        public string? Note { get; set; }
        public string Code { get; set; } = string.Empty;
    }

    private sealed class UndoWarehouse
    {
        public long Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    private sealed class UndoInvoice
    {
        public long Id { get; set; }
        public long OrderId { get; set; }
    }

    private sealed class SalesRegistryV1 : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.HasDefaultSchema("sales");
            registry.Entity<UndoOrderV1>(b =>
            {
                b.ToTable("orders");
                b.HasKey(x => x.Id);
            });
        }
    }

    private sealed class SalesRegistryV2 : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.HasDefaultSchema("sales");
            registry.Entity<UndoOrderV2>(b =>
            {
                b.ToTable("orders");
                b.HasKey(x => x.Id);
                b.Property(x => x.Note).IsRequired(false);
            });
        }
    }

    private sealed class SalesRegistryV3 : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.HasDefaultSchema("sales");
            registry.Entity<UndoOrderV3>(b =>
            {
                b.ToTable("orders");
                b.HasKey(x => x.Id);
                b.Property(x => x.Note).IsRequired(false);
                b.Property(x => x.Code).HasMaxLength(64);
                b.HasFunctionalIndex("ix_orders_lower_code", expr => expr.Column(x => x.Code).Lower())
                    .IsCreatedConcurrently();
            });
        }
    }

    private sealed class InventoryRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.HasDefaultSchema("inventory");
            registry.Entity<UndoWarehouse>(b =>
            {
                b.ToTable("warehouses");
                b.HasKey(x => x.Id);
            });
        }
    }

    private sealed class BillingRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.HasDefaultSchema("billing");
            registry.Entity<UndoInvoice>(b =>
            {
                b.ToTable("invoices");
                b.HasKey(x => x.Id);
                b.HasForeignKey(x => x.OrderId)
                    .References<UndoOrderV1>(o => o.Id);
            });
        }
    }

    private DbMigrator CreateManager(
        Action<DbMigratorOptionsBuilder> configure,
        string? connectionString = null)
    {
        var services = new ServiceCollection();
        services.AddDbMigrator(opt =>
        {
            if (connectionString is not null)
            {
                opt.UsePostgreSql(() => new NpgsqlConnection(connectionString));
            }
            else
            {
                opt.UsePostgreSql();
            }

            opt.UseRootPath(_tempDir);
            configure(opt);
        });

        var sp = services.BuildServiceProvider();
        return (DbMigrator)sp.GetRequiredService<IDbMigrator>();
    }

    [Fact]
    public async Task AllowMigrationUndoIf_FailClosedByDefault_AndRespectsPredicate()
    {
        var ct = TestContext.Current.CancellationToken;

        var disallowedDefault = CreateManager(opt => opt.AddRegistry<SalesRegistryV1>());
        await disallowedDefault.GenerateAsync("Init", interactiveRenamePrompt: false, ct: ct);

        var ex1 = await Assert.ThrowsAsync<InvalidOperationException>(
            () => disallowedDefault.UndoAsync(new UndoOptions { RegistryName = "SalesRegistryV1", Steps = 1 }, cancellationToken: ct));
        Assert.Contains("AllowMigrationUndoIf", ex1.Message);

        var disallowedFalse = CreateManager(opt =>
        {
            opt.AddRegistry<SalesRegistryV1>();
            opt.AllowMigrationUndoIf(() => false);
        });
        var ex2 = await Assert.ThrowsAsync<InvalidOperationException>(
            () => disallowedFalse.UndoAsync(new UndoOptions { RegistryName = "SalesRegistryV1", Steps = 1 }, cancellationToken: ct));
        Assert.Contains("AllowMigrationUndoIf", ex2.Message);

        var allowed = CreateManager(opt =>
        {
            opt.AddRegistry<SalesRegistryV1>();
            opt.AllowMigrationUndoIf(() => true);
        });
        var result = await allowed.UndoAsync(new UndoOptions { RegistryName = "SalesRegistryV1", Steps = 1 }, cancellationToken: ct);
        Assert.Single(result.UndoneScripts);
    }

    [Fact]
    public async Task Generate_SortsSnapshotAndUndoPatchJsonKeysAlphabetically()
    {
        var ct = TestContext.Current.CancellationToken;
        var mgr = CreateManager(opt =>
        {
            opt.AddRegistry<SalesRegistryV1>();
            opt.AllowMigrationUndoIf(() => true);
        });

        await mgr.GenerateAsync("Init", interactiveRenamePrompt: false, ct: ct);

        var snapshotPath = Path.Combine(_tempDir, DbMigratorConsts.SnapshotsDirectory, "SalesRegistryV1.json");
        var snapshotJson = await File.ReadAllTextAsync(snapshotPath, ct);
        using (var doc = JsonDocument.Parse(snapshotJson))
        {
            var keys = doc.RootElement.EnumerateObject().Select(p => p.Name).ToList();
            Assert.Equal(keys.OrderBy(k => k, StringComparer.Ordinal).ToList(), keys);
        }

        var patchDir = Path.Combine(_tempDir, DbMigratorConsts.SnapshotsDirectory, DbMigratorConsts.UndoSnapshotsDirectoryName);
        var patchFiles = Directory.GetFiles(patchDir, "*.undo.json");
        Assert.Single(patchFiles);
        var patchJson = await File.ReadAllTextAsync(patchFiles[0], ct);
        using (var doc = JsonDocument.Parse(patchJson))
        {
            var keys = doc.RootElement.EnumerateObject().Select(p => p.Name).ToList();
            Assert.Equal(keys.OrderBy(k => k, StringComparer.Ordinal).ToList(), keys);
        }
    }

    [Fact]
    public async Task Undo_ScopedToRegistry_LeavesOtherRegistriesIntact_AndBlocksCrossModuleDependency()
    {
        var ct = TestContext.Current.CancellationToken;
        var mgr = CreateManager(opt =>
        {
            opt.AddRegistry<SalesRegistryV1>();
            opt.AddRegistry<InventoryRegistry>();
            opt.AddRegistry<BillingRegistry>();
            opt.AllowMigrationUndoIf(() => true);
        });

        await mgr.GenerateAsync("Init", interactiveRenamePrompt: false, ct: ct);

        // Undoing SalesRegistryV1 must be blocked because BillingRegistry references sales.orders
        var depEx = await Assert.ThrowsAsync<InvalidOperationException>(
            () => mgr.UndoAsync(new UndoOptions { RegistryName = "SalesRegistryV1", Steps = 1 }, cancellationToken: ct));
        Assert.Contains("BillingRegistry", depEx.Message);
        Assert.Contains("sales.orders", depEx.Message);

        // Undoing InventoryRegistry (independent module) succeeds and leaves Sales + Billing untouched
        var invResult = await mgr.UndoAsync(new UndoOptions { RegistryName = "InventoryRegistry", Steps = 1 }, cancellationToken: ct);
        Assert.Single(invResult.UndoneScripts);
        Assert.False(File.Exists(Path.Combine(_tempDir, DbMigratorConsts.SnapshotsDirectory, "InventoryRegistry.json")));
        Assert.True(File.Exists(Path.Combine(_tempDir, DbMigratorConsts.SnapshotsDirectory, "SalesRegistryV1.json")));
        Assert.True(File.Exists(Path.Combine(_tempDir, DbMigratorConsts.SnapshotsDirectory, "BillingRegistry.json")));
        Assert.Equal(2, mgr.CreateRunlistManager().ResolveEffectiveOrder().Count);
    }

    [Fact]
    public async Task Undo_Guards_HandEditedSqlWarning_SnapshotDrift_AndOverridesReference()
    {
        var ct = TestContext.Current.CancellationToken;
        var mgr = CreateManager(opt =>
        {
            opt.AddRegistry<SalesRegistryV1>();
            opt.AllowMigrationUndoIf(() => true);
        });

        await mgr.GenerateAsync("Init", interactiveRenamePrompt: false, ct: ct);
        await mgr.GenerateAsync("ManualSeed", allowEmpty: true, interactiveRenamePrompt: false, ct: ct);

        var runlist = mgr.CreateRunlistManager();
        var entries = runlist.ResolveEffectiveOrder();
        Assert.Equal(2, entries.Count);

        // 1. Hand-edit the second script -> PlanUndoAsync emits a warning
        await File.AppendAllTextAsync(entries[1].FullPath, "\n-- manual edit\nSELECT 1;", ct);
        var plan = await mgr.PlanUndoAsync("SalesRegistryV1", steps: 1, cancellationToken: ct);
        Assert.Single(plan.Items);
        Assert.Contains(plan.Items[0].Warnings, w => w.Contains("manually edited", StringComparison.OrdinalIgnoreCase));

        // 2. Reference the script in overrides -> rejected before touching DB/files
        await File.WriteAllTextAsync(
            runlist.OverridesPath,
            $$"""[["{{entries[0].Id:N}}", "{{entries[1].Id:N}}"]]""",
            ct);
        var overrideEx = await Assert.ThrowsAsync<InvalidOperationException>(
            () => mgr.UndoAsync(new UndoOptions { RegistryName = "SalesRegistryV1", Steps = 1 }, cancellationToken: ct));
        Assert.Contains("overrides", overrideEx.Message, StringComparison.OrdinalIgnoreCase);
        File.Delete(runlist.OverridesPath);

        // 3. Drift the snapshot file -> rejected before touching DB/files
        var snapshotPath = Path.Combine(_tempDir, DbMigratorConsts.SnapshotsDirectory, "SalesRegistryV1.json");
        var originalSnapshot = await File.ReadAllTextAsync(snapshotPath, ct);
        await File.WriteAllTextAsync(snapshotPath, originalSnapshot + "\n ", ct);
        var driftEx = await Assert.ThrowsAsync<InvalidOperationException>(
            () => mgr.UndoAsync(new UndoOptions { RegistryName = "SalesRegistryV1", Steps = 1 }, cancellationToken: ct));
        Assert.Contains("drifted", driftEx.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Undo_LockFile_BlocksGenerateAndDoctor_AndResumesCleanlyAfterCrash()
    {
        var ct = TestContext.Current.CancellationToken;
        var mgr = CreateManager(opt =>
        {
            opt.AddRegistry<SalesRegistryV1>();
            opt.AllowMigrationUndoIf(() => true);
        });

        await mgr.GenerateAsync("Init", interactiveRenamePrompt: false, ct: ct);
        var entry = mgr.CreateRunlistManager().ResolveEffectiveOrder().Single();
        var undoSqlPath = MigrationScriptGenerator.GetUndoSqlPath(entry.FullPath);
        var patchPath = Path.Combine(
            _tempDir,
            DbMigratorConsts.SnapshotsDirectory,
            DbMigratorConsts.UndoSnapshotsDirectoryName,
            $"{entry.Id:N}.undo.json");

        // Simulate a crash right after DB commit by writing DbMigrator/.undo.lock at stage DbCommitted
        var lockPath = Path.Combine(_tempDir, DbMigratorConsts.BaseDirectory, DbMigratorConsts.RuntimeStateDirectoryName, DbMigratorConsts.UndoLockFileName);
        var lockState = new UndoLockState
        {
            ScriptId = entry.Id.ToString("N"),
            Registry = entry.RegistryName,
            Stage = UndoLockStage.DbCommitted,
            SqlPath = entry.FullPath,
            UndoSqlPath = undoSqlPath,
            PatchPath = patchPath,
            ProcessId = Environment.ProcessId,
            StartedAtUtc = DateTimeOffset.UtcNow
        };
        await File.WriteAllTextAsync(lockPath, JsonSerializer.Serialize(lockState, SnapshotJsonSerializer.Options), ct);

        // generate must refuse while lock exists
        var genEx = await Assert.ThrowsAsync<InvalidOperationException>(
            () => mgr.GenerateAsync("Blocked", allowEmpty: true, interactiveRenamePrompt: false, ct: ct));
        Assert.Contains("--resume", genEx.Message);

        // doctor must report lock file as an error
        var doctor = await mgr.DiagnoseAsync(checkDatabase: false, ct: ct);
        Assert.Contains(doctor.MigrationCoverageChecks, c => c.Severity == DoctorSeverity.Error && c.Message.Contains(".undo.lock"));

        // resume finishes snapshot restore, runlist cleanup, file deletion, and removes .undo.lock
        var resumed = await mgr.UndoAsync(new UndoOptions { Resume = true }, cancellationToken: ct);
        Assert.Single(resumed.UndoneScripts);
        Assert.False(File.Exists(lockPath));
        Assert.False(File.Exists(entry.FullPath));
        Assert.False(File.Exists(undoSqlPath));
        Assert.False(File.Exists(patchPath));
        Assert.False(File.Exists(Path.Combine(_tempDir, DbMigratorConsts.SnapshotsDirectory, "SalesRegistryV1.json")));
        Assert.Empty(mgr.CreateRunlistManager().ResolveEffectiveOrder());
    }

    [Fact]
    public async Task LivePostgres_MultiStepUndoWithConcurrentIndex_RestoresDbAndSnapshot_AndAllowsCleanRegenerate()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var pg = new PostgreSqlBuilder("postgres:17-alpine")
            .WithDatabase("undo_test_db")
            .WithUsername("undo_test_user")
            .WithPassword("undo_test_pass")
            .Build();
        await pg.StartAsync(ct);
        var cs = pg.GetConnectionString();

        // Step 1: Generate V1 and migrate
        var mgrV1 = CreateManager(opt =>
        {
            opt.AddRegistry<SalesRegistryV1>();
            opt.AllowMigrationUndoIf(() => true);
        }, cs);
        await mgrV1.GenerateAsync("InitOrders", interactiveRenamePrompt: false, ct: ct);
        await mgrV1.MigrateAsync(new MigrateOptions { SkipPermissionCheck = true }, cancellationToken: ct);
        var baseId = mgrV1.CreateRunlistManager().ResolveEffectiveOrder().Single().Id;

        // Step 2: Evolve V1 -> V2 (rename snapshot for V2 class so it shares the same registry name?
        // Instead, use dynamic registry wrapper with stable name!)
        // Verify undo of V1 directly via UndoAsync --steps 1 first, then re-test multi-step with a stable registry name
        var step2Dir = Path.Combine(_tempDir, "multi_step");
        Directory.CreateDirectory(step2Dir);

        var currentPhase = 1;
        DbMigrator BuildStableManager(int phase)
        {
            currentPhase = phase;
            var services = new ServiceCollection();
            services.AddDbMigrator(opt =>
            {
                opt.UsePostgreSql(() => new NpgsqlConnection(cs));
                opt.UseRootPath(step2Dir);
                opt.UseHistorySchema("public");
                opt.AllowMigrationUndoIf(() => true);
                opt.AddRegistry(new DynamicSalesRegistry(() => currentPhase));
            });
            return (DbMigrator)services.BuildServiceProvider().GetRequiredService<IDbMigrator>();
        }

        // Clean DB schema from V1 test above by undoing V1
        var undoV1 = await mgrV1.UndoAsync(new UndoOptions { RegistryName = "SalesRegistryV1", Steps = 1 }, cancellationToken: ct);
        Assert.Single(undoV1.UndoneScripts);

        // Now run V1 -> V2 -> V3 (CONCURRENTLY functional index) on a single stable registry name
        var m1 = BuildStableManager(1);
        await m1.GenerateAsync("CreateOrders", interactiveRenamePrompt: false, ct: ct);
        await m1.MigrateAsync(new MigrateOptions { SkipPermissionCheck = true }, cancellationToken: ct);
        var v1Id = m1.CreateRunlistManager().ResolveEffectiveOrder().Single().Id;

        await Task.Delay(1100, ct);
        var m2 = BuildStableManager(2);
        await m2.GenerateAsync("AddNote", interactiveRenamePrompt: false, ct: ct);
        await m2.MigrateAsync(new MigrateOptions { SkipPermissionCheck = true }, cancellationToken: ct);

        await Task.Delay(1100, ct);
        var m3 = BuildStableManager(3);
        await m3.GenerateAsync("AddCodeAndConcurrentIndex", interactiveRenamePrompt: false, ct: ct);
        await m3.MigrateAsync(new MigrateOptions { SkipPermissionCheck = true }, cancellationToken: ct);

        Assert.Equal(3, m3.CreateRunlistManager().ResolveEffectiveOrder().Count);

        // Undo everything after V1 (--to v1Id) -> undoes V3 (CONCURRENTLY index + code) and V2 (note)
        var undoResult = await m3.UndoAsync(new UndoOptions { RegistryName = "DynamicSalesRegistry", ToScriptId = v1Id }, cancellationToken: ct);
        Assert.Equal(2, undoResult.UndoneScripts.Count);
        Assert.Single(m3.CreateRunlistManager().ResolveEffectiveOrder());

        // Verify DB: orders table still exists, but note/code columns & ix_orders_lower_code are gone, and only 1 history row remains
        await using (var conn = new NpgsqlConnection(cs))
        {
            await conn.OpenAsync(ct);
            await using var colCmd = conn.CreateCommand();
            colCmd.CommandText = "SELECT column_name FROM information_schema.columns WHERE table_schema = 'sales' AND table_name = 'orders'";
            var cols = new List<string>();
            await using (var reader = await colCmd.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    cols.Add(reader.GetString(0));
                }
            }

            Assert.Contains("id", cols);
            Assert.Contains("total", cols);
            Assert.DoesNotContain("note", cols);
            Assert.DoesNotContain("code", cols);

            await using var histCmd = conn.CreateCommand();
            histCmd.CommandText = "SELECT COUNT(*) FROM \"public\".\"__db_migrator_logs\"";
            var histCount = Convert.ToInt64(await histCmd.ExecuteScalarAsync(ct));
            Assert.Equal(1L, histCount);
        }

        // Now regenerate V3 directly on top of V1 -> produces 1 compact migration with both note + code + concurrent index!
        var compact = await m3.GenerateAsync("AddNoteAndCodeCompact", interactiveRenamePrompt: false, ct: ct);
        Assert.Single(compact);
        Assert.Contains("\"note\"", compact[0].SqlScript);
        Assert.Contains("\"code\"", compact[0].SqlScript);
        Assert.Contains("ix_orders_lower_code", compact[0].SqlScript);

        await m3.MigrateAsync(new MigrateOptions { SkipPermissionCheck = true }, cancellationToken: ct);
        Assert.Equal(2, m3.CreateRunlistManager().ResolveEffectiveOrder().Count);
    }

    private sealed class DynamicSalesRegistry(Func<int> getPhase) : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.HasDefaultSchema("sales");
            var phase = getPhase();
            if (phase == 1)
            {
                registry.Entity<UndoOrderV1>(b =>
                {
                    b.ToTable("orders");
                    b.HasKey(x => x.Id);
                });
            }
            else if (phase == 2)
            {
                registry.Entity<UndoOrderV2>(b =>
                {
                    b.ToTable("orders");
                    b.HasKey(x => x.Id);
                    b.Property(x => x.Note).IsRequired(false);
                });
            }
            else
            {
                registry.Entity<UndoOrderV3>(b =>
                {
                    b.ToTable("orders");
                    b.HasKey(x => x.Id);
                    b.Property(x => x.Note).IsRequired(false);
                    b.Property(x => x.Code).HasMaxLength(64);
                    b.HasFunctionalIndex("ix_orders_lower_code", expr => expr.Column(x => x.Code).Lower())
                        .IsCreatedConcurrently();
                });
            }
        }
    }

    private sealed class InventorySameNameOrder
    {
        public long Id { get; set; }
    }

    private sealed class InventoryOrdersRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.HasDefaultSchema("inventory");
            registry.Entity<InventorySameNameOrder>(b =>
            {
                b.ToTable("orders");
                b.HasKey(x => x.Id);
            });
        }
    }

    private sealed class CircularDept
    {
        public long Id { get; set; }
        public long? ManagerId { get; set; }
    }

    private sealed class CircularEmp
    {
        public long Id { get; set; }
        public long DeptId { get; set; }
    }

    private sealed class CircularRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.HasDefaultSchema("hr");
            registry.Entity<CircularDept>(b =>
            {
                b.ToTable("departments");
                b.HasKey(x => x.Id);
                b.Property(x => x.ManagerId).IsRequired(false);
                b.HasForeignKey(x => x.ManagerId)
                    .References<CircularEmp>(e => e.Id)
                    .IsCircular();
            });
            registry.Entity<CircularEmp>(b =>
            {
                b.ToTable("employees");
                b.HasKey(x => x.Id);
                b.HasForeignKey(x => x.DeptId)
                    .References<CircularDept>(d => d.Id);
            });
        }
    }

    private sealed class RenamedSalesRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.HasDefaultSchema("sales");
            registry.Entity<UndoOrderV2>(b =>
            {
                b.ToTable("orders");
                b.HasKey(x => x.Id);
                b.Property(x => x.Note).IsRequired(false);
            });
        }
    }

    private enum DemoStatusV1 { Pending, Paid }
    private enum DemoStatusV2 { Pending, Paid, Cancelled }

    [Fact]
    public async Task CrossSchemaSameTableName_AndSqlComments_DoNotFalselyBlockUndo()
    {
        var ct = TestContext.Current.CancellationToken;
        var mgr = CreateManager(opt =>
        {
            opt.AddRegistry<SalesRegistryV1>();
            opt.AddRegistry<InventoryOrdersRegistry>();
            opt.AllowMigrationUndoIf(() => true);
        });

        await mgr.GenerateAsync("Init", interactiveRenamePrompt: false, ct: ct);

        // Add a comment mentioning sales.orders inside InventoryOrdersRegistry's script; must NOT block Sales undo
        var invEntry = mgr.CreateRunlistManager().ResolveEffectiveOrder()
            .Single(e => e.RegistryName == "InventoryOrdersRegistry");
        await File.AppendAllTextAsync(invEntry.FullPath, "\n-- comment referencing sales.orders and 'sales.orders'", ct);

        var result = await mgr.UndoAsync(new UndoOptions { RegistryName = "SalesRegistryV1", Steps = 1 }, cancellationToken: ct);
        Assert.Single(result.UndoneScripts);
        Assert.Single(mgr.CreateRunlistManager().ResolveEffectiveOrder());
    }

    [Fact]
    public async Task MultiStepUndo_DetectsCorruptedEarlierPatchBeforeTouchingFiles()
    {
        var ct = TestContext.Current.CancellationToken;
        var phase = 1;
        DbMigrator BuildMgr(int p)
        {
            phase = p;
            return CreateManager(opt =>
            {
                opt.AddRegistry(new DynamicSalesRegistry(() => phase));
                opt.AllowMigrationUndoIf(() => true);
            });
        }

        await BuildMgr(1).GenerateAsync("V1", interactiveRenamePrompt: false, ct: ct);
        await Task.Delay(1100, ct);
        var m2 = BuildMgr(2);
        await m2.GenerateAsync("V2", interactiveRenamePrompt: false, ct: ct);

        var entries = m2.CreateRunlistManager().ResolveEffectiveOrder();
        Assert.Equal(2, entries.Count);

        // Corrupt the earlier (V1) patch's postSnapshotChecksum
        var v1PatchPath = Path.Combine(
            _tempDir,
            DbMigratorConsts.SnapshotsDirectory,
            DbMigratorConsts.UndoSnapshotsDirectoryName,
            $"{entries[0].Id:N}.undo.json");
        var v1PatchJson = await File.ReadAllTextAsync(v1PatchPath, ct);
        var v1Patch = UndoSnapshotPatchBuilder.DeserializePatch(v1PatchJson);
        v1Patch.PostSnapshotChecksum = "0000000000000000000000000000000000000000000000000000000000000000";
        await File.WriteAllTextAsync(v1PatchPath, UndoSnapshotPatchBuilder.SerializePatch(v1Patch), ct);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => m2.UndoAsync(new UndoOptions { RegistryName = "DynamicSalesRegistry", Steps = 2 }, cancellationToken: ct));
        Assert.Contains("drifted", ex.Message, StringComparison.OrdinalIgnoreCase);

        // Neither V2 nor V1 was deleted because pre-flight failed before touching anything
        Assert.Equal(2, m2.CreateRunlistManager().ResolveEffectiveOrder().Count);
    }

    [Fact]
    public async Task LivePostgres_CircularFk_GlobalEnumAndDeferred_AndRegistryRename_UndoEndToEnd()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var pg = new PostgreSqlBuilder("postgres:17-alpine")
            .WithDatabase("undo_adv_db")
            .WithUsername("undo_adv_user")
            .WithPassword("undo_adv_pass")
            .Build();
        await pg.StartAsync(ct);
        var cs = pg.GetConnectionString();

        // 1. Circular FK undo: _deferred drops circular FK first, then CircularRegistry drops both tables cleanly
        var circDir = Path.Combine(_tempDir, "circular");
        Directory.CreateDirectory(circDir);
        var circServices = new ServiceCollection();
        circServices.AddDbMigrator(opt =>
        {
            opt.UsePostgreSql(() => new NpgsqlConnection(cs));
            opt.UseRootPath(circDir);
            opt.AddRegistry<CircularRegistry>();
            opt.AllowMigrationUndoIf(() => true);
        });
        var circMgr = (DbMigrator)circServices.BuildServiceProvider().GetRequiredService<IDbMigrator>();
        await circMgr.GenerateAsync("InitCircular", interactiveRenamePrompt: false, ct: ct);
        await circMgr.MigrateAsync(new MigrateOptions { SkipPermissionCheck = true }, cancellationToken: ct);
        Assert.Equal(2, circMgr.CreateRunlistManager().ResolveEffectiveOrder().Count);

        var undoDeferredFk = await circMgr.UndoAsync(new UndoOptions { RegistryName = "_deferred", Steps = 1 }, cancellationToken: ct);
        Assert.Single(undoDeferredFk.UndoneScripts);
        var undoCircular = await circMgr.UndoAsync(new UndoOptions { RegistryName = "CircularRegistry", Steps = 1 }, cancellationToken: ct);
        Assert.Single(undoCircular.UndoneScripts);
        Assert.Empty(circMgr.CreateRunlistManager().ResolveEffectiveOrder());

        // 2. Global enum + ADD VALUE warning + _deferred drop undo on live Postgres
        var globalDir = Path.Combine(_tempDir, "global");
        Directory.CreateDirectory(globalDir);

        DbMigrator BuildGlobalMgr(bool includeV2, bool dropEnum)
        {
            var services = new ServiceCollection();
            services.AddDbMigrator(opt =>
            {
                var pgOpt = opt.UsePostgreSql(() => new NpgsqlConnection(cs));
                if (!dropEnum)
                {
                    if (includeV2)
                    {
                        pgOpt.HasPostgresEnum<DemoStatusV2>("demo_status", schema: "public");
                    }
                    else
                    {
                        pgOpt.HasPostgresEnum<DemoStatusV1>("demo_status", schema: "public");
                    }
                }

                opt.UseRootPath(globalDir);
                opt.AddRegistry<SalesRegistryV1>();
                opt.AllowMigrationUndoIf(() => true);
            });
            return (DbMigrator)services.BuildServiceProvider().GetRequiredService<IDbMigrator>();
        }

        var g1 = BuildGlobalMgr(includeV2: false, dropEnum: false);
        await g1.GenerateAsync("AddEnum", interactiveRenamePrompt: false, ct: ct);
        await g1.MigrateAsync(new MigrateOptions { SkipPermissionCheck = true }, cancellationToken: ct);

        await Task.Delay(1100, ct);
        var g2 = BuildGlobalMgr(includeV2: true, dropEnum: false);
        await g2.GenerateAsync("AddEnumValue", interactiveRenamePrompt: false, ct: ct);
        await g2.MigrateAsync(new MigrateOptions { SkipPermissionCheck = true }, cancellationToken: ct);

        // Plan undo of ADD VALUE -> must include PostgreSQL enum-value warning
        var addValPlan = await g2.PlanUndoAsync("_global", steps: 1, cancellationToken: ct);
        Assert.Contains(addValPlan.Items[0].Warnings, w => w.Contains("PostgreSQL does not support dropping enum values", StringComparison.OrdinalIgnoreCase));

        await Task.Delay(1100, ct);
        var g3 = BuildGlobalMgr(includeV2: true, dropEnum: true);
        await g3.GenerateAsync("DropEnum", interactiveRenamePrompt: false, ct: ct);
        await g3.MigrateAsync(new MigrateOptions { SkipPermissionCheck = true }, cancellationToken: ct);

        // Undo _deferred (re-creates enum) then undo _global (ADD VALUE + CREATE TYPE)
        await g3.UndoAsync(new UndoOptions { RegistryName = "_deferred", Steps = 1 }, cancellationToken: ct);
        var globalSnapshotPath = Path.Combine(globalDir, DbMigratorConsts.SnapshotsDirectory, "_global.json");
        Assert.True(File.Exists(globalSnapshotPath));
        await g3.UndoAsync(new UndoOptions { RegistryName = "_global", Steps = 2 }, cancellationToken: ct);
        Assert.False(File.Exists(globalSnapshotPath));

        // 3. Registry rename undo: SalesRegistryV1 -> RenamedSalesRegistry (adds Note column) -> undo restores SalesRegistryV1.json
        var renameDir = Path.Combine(_tempDir, "rename");
        Directory.CreateDirectory(renameDir);
        var r1Services = new ServiceCollection();
        r1Services.AddDbMigrator(opt =>
        {
            opt.UsePostgreSql(() => new NpgsqlConnection(cs));
            opt.UseRootPath(renameDir);
            opt.UseHistorySchema("public");
            opt.AddRegistry<SalesRegistryV1>();
            opt.AllowMigrationUndoIf(() => true);
        });
        var r1 = (DbMigrator)r1Services.BuildServiceProvider().GetRequiredService<IDbMigrator>();
        await r1.GenerateAsync("InitSales", interactiveRenamePrompt: false, ct: ct);
        await r1.MigrateAsync(new MigrateOptions { SkipPermissionCheck = true }, cancellationToken: ct);

        await Task.Delay(1100, ct);
        var r2Services = new ServiceCollection();
        r2Services.AddDbMigrator(opt =>
        {
            opt.UsePostgreSql(() => new NpgsqlConnection(cs));
            opt.UseRootPath(renameDir);
            opt.UseHistorySchema("public");
            opt.AddRegistry<RenamedSalesRegistry>();
            opt.AllowMigrationUndoIf(() => true);
        });
        var r2 = (DbMigrator)r2Services.BuildServiceProvider().GetRequiredService<IDbMigrator>();
        await r2.GenerateAsync("RenameAndAddNote", interactiveRenamePrompt: true, confirmRename: _ => true, ct: ct);
        await r2.MigrateAsync(new MigrateOptions { SkipPermissionCheck = true }, cancellationToken: ct);

        var oldSnap = Path.Combine(renameDir, DbMigratorConsts.SnapshotsDirectory, "SalesRegistryV1.json");
        var newSnap = Path.Combine(renameDir, DbMigratorConsts.SnapshotsDirectory, "RenamedSalesRegistry.json");
        Assert.False(File.Exists(oldSnap));
        Assert.True(File.Exists(newSnap));

        var undoRename = await r2.UndoAsync(new UndoOptions { RegistryName = "RenamedSalesRegistry", Steps = 1 }, cancellationToken: ct);
        Assert.Single(undoRename.UndoneScripts);
        Assert.True(File.Exists(oldSnap));
        Assert.False(File.Exists(newSnap));
    }

    [Fact]
    public async Task Undo_BlocksMainScript_WhenPairedDeferredScriptStillInRunlist()
    {
        var ct = TestContext.Current.CancellationToken;
        var manager = CreateManager(opt =>
        {
            opt.AddRegistry<SalesRegistryV1>();
            opt.AllowMigrationUndoIf(() => true);
        });
        await manager.GenerateAsync("Init", interactiveRenamePrompt: false, ct: ct);

        var runlist = manager.CreateRunlistManager();
        var mainEntry = Assert.Single(runlist.ResolveEffectiveOrder());

        // Simulate a paired _deferred script in the runlist linked via PairedDeferredScriptId
        var deferredId = Guid.CreateVersion7();
        var deferredDir = Path.Combine(_tempDir, DbMigratorConsts.ScriptsDirectory, "_deferred");
        Directory.CreateDirectory(deferredDir);
        var deferredPath = Path.Combine(deferredDir, $"{deferredId:N}_20260101000000_CircularFk.sql");
        await File.WriteAllTextAsync(deferredPath, "ALTER TABLE \"public\".\"sales_orders\" ADD CONSTRAINT \"fk_c\" FOREIGN KEY (\"id\") REFERENCES \"public\".\"sales_orders\" (\"id\");", ct);
        await runlist.SyncAsync(prune: false, dryRun: false, ct: ct);

        var patchPath = Path.Combine(_tempDir, DbMigratorConsts.SnapshotsDirectory, DbMigratorConsts.UndoSnapshotsDirectoryName, $"{mainEntry.Id:N}.undo.json");
        var patch = UndoSnapshotPatchBuilder.DeserializePatch(await File.ReadAllTextAsync(patchPath, ct));
        patch.PairedDeferredScriptId = deferredId.ToString("N");
        await File.WriteAllTextAsync(patchPath, UndoSnapshotPatchBuilder.SerializePatch(patch), ct);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.PlanUndoAsync("SalesRegistryV1", steps: 1, cancellationToken: ct));
        Assert.Contains("paired deferred script", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("_deferred", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunlistSync_BlocksWhenActiveUndoLockExists()
    {
        var ct = TestContext.Current.CancellationToken;
        var manager = CreateManager(opt =>
        {
            opt.AddRegistry<SalesRegistryV1>();
            opt.AllowMigrationUndoIf(() => true);
        });
        await manager.GenerateAsync("Init", interactiveRenamePrompt: false, ct: ct);

        var lockPath = Path.Combine(_tempDir, "DbMigrator", DbMigratorConsts.RuntimeStateDirectoryName, DbMigratorConsts.UndoLockFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        await File.WriteAllTextAsync(lockPath, "{}", ct);

        var runlist = manager.CreateRunlistManager();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => runlist.SyncAsync(prune: false, dryRun: false, ct: ct));
        Assert.Contains("--resume", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class PublicOrdersRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Entity<UndoOrderV1>(b =>
            {
                b.ToTable("orders");
                b.HasKey(x => x.Id);
            });
        }
    }

    [Fact]
    public async Task Undo_BlocksWhenLaterScriptReferencesTableViaColumnQualification()
    {
        var ct = TestContext.Current.CancellationToken;
        var manager = CreateManager(opt =>
        {
            opt.AddRegistry<PublicOrdersRegistry>();
            opt.AllowMigrationUndoIf(() => true);
        });
        await manager.GenerateAsync("Init", interactiveRenamePrompt: false, ct: ct);

        var runlist = manager.CreateRunlistManager();
        var laterId = Guid.CreateVersion7();
        var laterDir = Path.Combine(_tempDir, DbMigratorConsts.ScriptsDirectory, "OtherRegistry");
        Directory.CreateDirectory(laterDir);
        var laterPath = Path.Combine(laterDir, $"{laterId:N}_20260102000000_LaterCheck.sql");
        await File.WriteAllTextAsync(laterPath, "DO $$ BEGIN IF EXISTS (SELECT 1 WHERE orders.id > 0) THEN PERFORM 1; END IF; END $$;", ct);
        await runlist.SyncAsync(prune: false, dryRun: false, ct: ct);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.PlanUndoAsync("PublicOrdersRegistry", steps: 1, cancellationToken: ct));
        Assert.Contains("orders", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Undo_BlocksWhenLaterOracleScriptReferencesTableInsideExecuteImmediate()
    {
        var ct = TestContext.Current.CancellationToken;
        var manager = CreateManager(opt =>
        {
            opt.AddRegistry<PublicOrdersRegistry>();
            opt.AllowMigrationUndoIf(() => true);
        });
        await manager.GenerateAsync("Init", interactiveRenamePrompt: false, ct: ct);

        var runlist = manager.CreateRunlistManager();
        var laterId = Guid.CreateVersion7();
        var laterDir = Path.Combine(_tempDir, DbMigratorConsts.ScriptsDirectory, "DependentOracleRegistry");
        Directory.CreateDirectory(laterDir);
        var laterPath = Path.Combine(laterDir, $"{laterId:N}_20260102000000_AddFk.sql");
        await File.WriteAllTextAsync(
            laterPath,
            """
            DECLARE
                v_cnt NUMBER;
            BEGIN
                SELECT COUNT(*) INTO v_cnt FROM ALL_CONSTRAINTS WHERE CONSTRAINT_NAME = 'FK_CHILD_ORDERS';
                IF v_cnt = 0 THEN
                    EXECUTE IMMEDIATE 'ALTER TABLE "CHILD_ITEMS" ADD CONSTRAINT "FK_CHILD_ORDERS" FOREIGN KEY ("ORDER_ID") REFERENCES "ORDERS" ("ID")';
                END IF;
            END;
            /
            """,
            ct);
        await runlist.SyncAsync(prune: false, dryRun: false, ct: ct);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.PlanUndoAsync("PublicOrdersRegistry", steps: 1, cancellationToken: ct));
        Assert.Contains("DependentOracleRegistry", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Undo 'DependentOracleRegistry' first", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Undo_DoesNotFalsePositiveWhenLaterScriptOnlyHasMatchingColumnName()
    {
        var ct = TestContext.Current.CancellationToken;
        var manager = CreateManager(opt =>
        {
            opt.AddRegistry<PublicOrdersRegistry>();
            opt.AllowMigrationUndoIf(() => true);
        });
        await manager.GenerateAsync("Init", interactiveRenamePrompt: false, ct: ct);

        var runlist = manager.CreateRunlistManager();
        var laterId = Guid.CreateVersion7();
        var laterDir = Path.Combine(_tempDir, DbMigratorConsts.ScriptsDirectory, "UnrelatedRegistry");
        Directory.CreateDirectory(laterDir);
        var laterPath = Path.Combine(laterDir, $"{laterId:N}_20260102000000_Unrelated.sql");
        await File.WriteAllTextAsync(
            laterPath,
            """CREATE TABLE "audit_logs" ("id" uuid NOT NULL, "orders" text);""",
            ct);
        await runlist.SyncAsync(prune: false, dryRun: false, ct: ct);

        var plan = await manager.PlanUndoAsync("PublicOrdersRegistry", steps: 1, cancellationToken: ct);
        Assert.Single(plan.Items);
    }

    [Fact]
    public void SqlScriptDependencyAnalyzer_GrantReferencesOn_DoesNotAddPhantomOnTable()
    {
        var profile = SqlScriptDependencyAnalyzer.AnalyzeScript(
            """
            DECLARE
                v_cnt NUMBER := 0;
            BEGIN
                SELECT COUNT(*) INTO v_cnt FROM ALL_TAB_PRIVS WHERE GRANTEE = 'FAM' AND TABLE_SCHEMA = 'CNFG' AND TABLE_NAME = 'WORKFLOW_ACTIONS' AND PRIVILEGE = 'REFERENCES';
                IF v_cnt = 0 THEN
                    EXECUTE IMMEDIATE 'GRANT REFERENCES ON "CNFG"."WORKFLOW_ACTIONS" TO "FAM"';
                END IF;
            END;
            /
            """);

        Assert.DoesNotContain("ON", profile.RequiresTables, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("CNFG.WORKFLOW_ACTIONS", profile.RequiresTables, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Undo_OfflineTrue_SkipsConnectionFactoryAndRevertsLocalArtifacts()
    {
        var ct = TestContext.Current.CancellationToken;
        var connectionFactoryCalls = 0;
        var manager = CreateManager(opt =>
        {
            opt.AddRegistry<PublicOrdersRegistry>();
            opt.AllowMigrationUndoIf(() => true);
            opt.UsePostgreSql(() =>
            {
                connectionFactoryCalls++;
                throw new InvalidOperationException("Simulated unreachable database");
            });
        });

        await manager.GenerateAsync("Init", interactiveRenamePrompt: false, ct: ct);

        var result = await manager.UndoAsync(new UndoOptions { RegistryName = "PublicOrdersRegistry", Steps = 1, Offline = true }, cancellationToken: ct);

        Assert.Equal(0, connectionFactoryCalls);
        Assert.Single(result.UndoneScripts);
        Assert.Empty(manager.CreateRunlistManager().ResolveEffectiveOrder());
    }

    [Fact]
    public async Task PlanUndo_OnlineWithUnreachableDatabase_ThrowsUndoDatabaseUnavailableException()
    {
        var ct = TestContext.Current.CancellationToken;
        var manager = CreateManager(opt =>
        {
            opt.AddRegistry<PublicOrdersRegistry>();
            opt.AllowMigrationUndoIf(() => true);
            opt.UsePostgreSql(() => throw new InvalidOperationException("Failed to connect to 100.0.0.1"));
        });

        await manager.GenerateAsync("Init", interactiveRenamePrompt: false, ct: ct);

        var ex = await Assert.ThrowsAsync<UndoDatabaseUnavailableException>(() =>
            manager.PlanUndoAsync("PublicOrdersRegistry", steps: 1, cancellationToken: ct, offline: false));
        Assert.Contains("Failed to connect to 100.0.0.1", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UndoCommand_NonInteractiveWithUnreachableDb_ReturnsExitCodeOne()
    {
        var ct = TestContext.Current.CancellationToken;
        var connectionFactoryCalls = 0;
        var manager = CreateManager(opt =>
        {
            opt.AddRegistry<PublicOrdersRegistry>();
            opt.AllowMigrationUndoIf(() => true);
            opt.UsePostgreSql(() =>
            {
                connectionFactoryCalls++;
                throw new InvalidOperationException("Failed to connect to 100.0.0.1");
            });
        });

        await manager.GenerateAsync("Init", interactiveRenamePrompt: false, ct: ct);

        var settings = new SharpPersistence.Migrator.Cli.UndoSettings
        {
            Registry = "PublicOrdersRegistry",
            Steps = 1,
            DryRun = true,
            NonInteractive = true,
            Offline = false
        };

        var exitCode = await SharpPersistence.Migrator.Cli.UndoCommand.ExecuteWithManagerAsync(
            manager,
            settings,
            isInteractive: false,
            steps: 1,
            toScriptId: null,
            needsInteractiveToPicker: false,
            ct);

        Assert.Equal(1, exitCode);
        Assert.Equal(1, connectionFactoryCalls);
    }

    [Fact]
    public async Task UndoCommand_OfflineDryRunWithUnreachableDb_SkipsDatabaseAndReturnsZero()
    {
        var ct = TestContext.Current.CancellationToken;
        var connectionFactoryCalls = 0;
        var manager = CreateManager(opt =>
        {
            opt.AddRegistry<PublicOrdersRegistry>();
            opt.AllowMigrationUndoIf(() => true);
            opt.UsePostgreSql(() =>
            {
                connectionFactoryCalls++;
                throw new InvalidOperationException("Failed to connect to 100.0.0.1");
            });
        });

        await manager.GenerateAsync("Init", interactiveRenamePrompt: false, ct: ct);

        var settings = new SharpPersistence.Migrator.Cli.UndoSettings
        {
            Registry = "PublicOrdersRegistry",
            Steps = 1,
            DryRun = true,
            NonInteractive = true,
            Offline = true
        };

        var exitCode = await SharpPersistence.Migrator.Cli.UndoCommand.ExecuteWithManagerAsync(
            manager,
            settings,
            isInteractive: false,
            steps: 1,
            toScriptId: null,
            needsInteractiveToPicker: false,
            ct);

        Assert.Equal(0, exitCode);
        Assert.Equal(0, connectionFactoryCalls);
    }
}
