using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Tests;

public sealed class EfBaselineAndColumnOrderTests
{
    private abstract class OrderBaseEntity
    {
        public Guid Id { get; init; }
        public DateTime CreatedAtUtc { get; init; }
        public DateTime? UpdatedAtUtc { get; set; }
    }

    private sealed class OwnedAddress
    {
        public string ZipCode { get; set; } = string.Empty;
        public string City { get; set; } = string.Empty;
    }

    private sealed class DerivedOrderEntity : OrderBaseEntity
    {
        public string UniqueCode { get; set; } = string.Empty;
        public OwnedAddress Address { get; set; } = new();
        public bool IsActive { get; set; }
    }

    private sealed class CompositePkOrderEntity
    {
        public string SecondKey { get; set; } = string.Empty;
        public string AlphaPayload { get; set; } = string.Empty;
        public Guid FirstKey { get; set; }
        public string ZetaPayload { get; set; } = string.Empty;
    }

    private sealed class OrderTestRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder builder)
        {
            builder.Entity<DerivedOrderEntity>(e =>
            {
                e.ToTable("derived_order_entities");
                e.HasKey(x => x.Id);
                e.OwnsOne(x => x.Address);
                e.Definition.GetOrAddColumn("tenant_shadow", typeof(string));
            });

            builder.Entity<CompositePkOrderEntity>(e =>
            {
                e.ToTable("composite_pk_order_entities");
                e.HasKey(x => new { x.FirstKey, x.SecondKey });
                e.Property(x => x.ZetaPayload).HasColumnOrder(-1);
            });
        }
    }

    [Fact]
    public void ColumnOrder_PkFirst_ThenDerived_ThenOwnedInline_ThenBase_ThenShadow_AndExplicitOrderWins()
    {
        var optionsBuilder = new DbMigratorOptionsBuilder();
        optionsBuilder.UsePostgreSql().AddRegistry<OrderTestRegistry>();
        var options = optionsBuilder.Build();

        var model = RegistryDependencyResolver.SortAndScanTopologically(options).Single().Model;
        var derived = model.Tables.Single(t => t.TableName == "derived_order_entities");
        Assert.Equal(
            ["id", "unique_code", "address_zip_code", "address_city", "is_active", "created_at_utc", "updated_at_utc", "tenant_shadow"],
            derived.Columns.Select(c => c.ColumnName).ToArray());

        var composite = model.Tables.Single(t => t.TableName == "composite_pk_order_entities");
        Assert.Equal(
            ["zeta_payload", "first_key", "second_key", "alpha_payload"],
            composite.Columns.Select(c => c.ColumnName).ToArray());
    }

    private sealed class LegacyDeviceV1
    {
        public Guid Id { get; init; }
        public string IpAddress { get; set; } = string.Empty;
    }

    private sealed class LegacyDeviceV2
    {
        public Guid Id { get; init; }
        public string? IpAddress { get; set; }
        public string UniqueCode { get; set; } = string.Empty;
    }

    private sealed class NewRelayEntity
    {
        public Guid Id { get; init; }
        public string Code { get; set; } = string.Empty;
    }

    private sealed class BaselineRegistryV1 : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder builder)
        {
            builder.Entity<LegacyDeviceV1>(e =>
            {
                e.ToTable("attendance_devices");
                e.HasKey(x => x.Id).HasName("PK_attendance_devices");
            });
        }
    }

    private sealed class BaselineRegistryV2 : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder builder)
        {
            builder.Entity<LegacyDeviceV2>(e =>
            {
                e.ToTable("attendance_devices");
                e.HasKey(x => x.Id); // normalizes to pk_attendance_devices
            });
            builder.Entity<NewRelayEntity>(e =>
            {
                e.ToTable("attendance_data_relays");
                e.HasKey(x => x.Id);
            });
        }
    }

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private static DbMigrator CreateMigrator<TRegistry>(string tempDir)
        where TRegistry : class, IEntityRegistry, new()
    {
        var builder = new DbMigratorOptionsBuilder();
        builder.UsePostgreSql()
            .UseRootPath(tempDir)
            .AddRegistry<TRegistry>();
        return new DbMigrator(builder.Build(), new EmptyServiceProvider());
    }

    [Fact]
    public async Task Generate_WithTranslatedScriptsAndNoBaseline_ThrowsUnlessForceInitial()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), $"sp_baseline_guard_{Guid.NewGuid():N}");
        try
        {
            var translatedDir = Path.Combine(tempDir, "DbMigrator", "Scripts", "_translated", "AppDbContext");
            Directory.CreateDirectory(translatedDir);
            await File.WriteAllTextAsync(Path.Combine(translatedDir, "01a27b1d12177a4ea3521744705fc78b_20260112183926_initial.sql"), "BEGIN; COMMIT;", ct);
            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "DbMigrator", "Scripts", DbMigratorConsts.RunlistFileName),
                "[\n  \"01a27b1d12177a4ea3521744705fc78b\"\n]\n",
                ct);

            var migrator = CreateMigrator<BaselineRegistryV1>(tempDir);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                migrator.GenerateAsync("add_relay", interactiveRenamePrompt: false, ct: ct));
            Assert.Contains("db-migrator ef baseline", ex.Message, StringComparison.Ordinal);

            var forced = await migrator.GenerateAsync("add_relay", interactiveRenamePrompt: false, dryRun: true, forceInitial: true, ct: ct);
            Assert.Single(forced);
            Assert.Contains("CREATE TABLE IF NOT EXISTS \"attendance_devices\"", forced[0].SqlScript, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Baseline_ThenGenerateDelta_EmitsAlterAndRenameOnly_AndUndoPreservesBaseline()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), $"sp_baseline_delta_{Guid.NewGuid():N}");
        try
        {
            var m1 = CreateMigrator<BaselineRegistryV1>(tempDir);
            var dry = await m1.CreateBaselineAsync(dryRun: true, ct: ct);
            Assert.Single(dry);
            Assert.False(File.Exists(dry[0].SnapshotPath));

            var written = await m1.CreateBaselineAsync(ct: ct);
            Assert.Single(written);
            Assert.True(File.Exists(written[0].SnapshotPath));
            Assert.Contains(DbMigratorConsts.BaselineSnapshotsDirectoryName, written[0].SnapshotPath, StringComparison.Ordinal);

            // Second baseline without --force fails; with --force succeeds.
            await Assert.ThrowsAsync<InvalidOperationException>(() => m1.CreateBaselineAsync(ct: ct));
            var overwritten = await m1.CreateBaselineAsync(force: true, ct: ct);
            Assert.True(overwritten[0].Overwritten);

            // Immediately after baseline, generate reports 0 pending changes.
            var noChanges = await m1.GenerateAsync("noop", interactiveRenamePrompt: false, ct: ct);
            Assert.Empty(noChanges);

            // Rename baseline file to match BaselineRegistryV2 storage name to simulate evolving the same registry.
            var v2BaselinePath = Path.Combine(Path.GetDirectoryName(written[0].SnapshotPath)!, $"{nameof(BaselineRegistryV2)}.json");
            File.Move(written[0].SnapshotPath, v2BaselinePath);

            var m2 = CreateMigrator<BaselineRegistryV2>(tempDir);
            var generated = await m2.GenerateAsync("add_relay", interactiveRenamePrompt: false, ct: ct);
            var item = Assert.Single(generated);

            Assert.DoesNotContain("CREATE TABLE IF NOT EXISTS \"attendance_devices\"", item.SqlScript, StringComparison.Ordinal);
            Assert.Contains("CREATE TABLE IF NOT EXISTS \"attendance_data_relays\"", item.SqlScript, StringComparison.Ordinal);
            Assert.Contains("ADD COLUMN IF NOT EXISTS \"unique_code\"", item.SqlScript, StringComparison.Ordinal);
            Assert.Contains("DROP NOT NULL", item.SqlScript, StringComparison.Ordinal);
            Assert.Contains("RENAME CONSTRAINT \"PK_attendance_devices\" TO \"pk_attendance_devices\"", item.SqlScript, StringComparison.Ordinal);

            // Verify undo SQL does NOT drop the baseline table and undo patch marks SnapshotExistedBefore = false.
            var undoSqlPath = MigrationScriptGenerator.GetUndoSqlPath(item.ScriptPath!);
            var undoSql = await File.ReadAllTextAsync(undoSqlPath, ct);
            Assert.DoesNotContain("DROP TABLE IF EXISTS \"attendance_devices\"", undoSql, StringComparison.Ordinal);
            Assert.Contains("DROP TABLE IF EXISTS \"attendance_data_relays\"", undoSql, StringComparison.Ordinal);

            var undoPatchPath = Directory.GetFiles(Path.Combine(tempDir, "DbMigrator", "Snapshots", "_undo"), "*.undo.json").Single();
            var undoPatchJson = await File.ReadAllTextAsync(undoPatchPath, ct);
            Assert.Contains("\"snapshotExistedBefore\": false", undoPatchJson, StringComparison.Ordinal);
            Assert.True(File.Exists(v2BaselinePath));

            // Active snapshot now exists -> re-baselining is refused.
            await Assert.ThrowsAsync<InvalidOperationException>(() => m2.CreateBaselineAsync(force: true, ct: ct));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class BaselineRegistrySecondary : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder builder)
        {
            builder.Entity<NewRelayEntity>(e =>
            {
                e.ToTable("attendance_data_relays");
                e.HasKey(x => x.Id);
            });
        }
    }

    [Fact]
    public async Task Baseline_WithFilteredRegistryAndPostgresExtensions_WritesGlobalBaselineAndSequentialFilterSkipsIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), $"sp_baseline_global_{Guid.NewGuid():N}");
        try
        {
            var builder = new DbMigratorOptionsBuilder();
            builder.UsePostgreSql()
                .HasPostgresExtension("uuid-ossp")
                .UseRootPath(tempDir)
                .AddRegistry<BaselineRegistryV1>()
                .AddRegistry<BaselineRegistrySecondary>();
            var options = builder.Build();
            var migrator = new DbMigrator(options, new EmptyServiceProvider());

            var first = await migrator.CreateBaselineAsync(nameof(BaselineRegistryV1), ct: ct);
            Assert.Contains(first, i => i.RegistryName == nameof(BaselineRegistryV1));
            Assert.Contains(first, i => i.RegistryName == "_global" && i.GlobalObjectCount == 1);

            // Second filtered registry baseline skips existing _baseline/_global.json without throwing.
            var second = await migrator.CreateBaselineAsync(nameof(BaselineRegistrySecondary), ct: ct);
            var secondaryItem = Assert.Single(second);
            Assert.Equal(nameof(BaselineRegistrySecondary), secondaryItem.RegistryName);

            var pending = await migrator.GenerateAsync("noop", interactiveRenamePrompt: false, ct: ct);
            Assert.Empty(pending);

            var scanned = RegistryDependencyResolver.SortAndScanTopologically(options)
                .Select(s => (s.Registry.GetType().Name, s.Model))
                .ToList();
            var uiDryRun = SharpPersistence.Migrator.Cli.Ui.UiDryRunBuilder.Build(scanned, options);
            Assert.DoesNotContain(uiDryRun.Registries, r => r.RegistryName == "_global");
            Assert.All(uiDryRun.Registries, r => Assert.False(r.HasChanges));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Doctor_WithBaseline_ValidatesCoverageMissingWarningAndCorruptJson()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), $"sp_baseline_doctor_{Guid.NewGuid():N}");
        try
        {
            var translatedDir = Path.Combine(tempDir, "DbMigrator", "Scripts", "_translated", "AppDbContext");
            Directory.CreateDirectory(translatedDir);
            await File.WriteAllTextAsync(Path.Combine(translatedDir, "01a27b1d12177a4ea3521744705fc78b_20260112183926_initial.sql"), "BEGIN; COMMIT;", ct);
            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "DbMigrator", "Scripts", DbMigratorConsts.RunlistFileName),
                "[\n  \"01a27b1d12177a4ea3521744705fc78b\"\n]\n",
                ct);

            var migrator = CreateMigrator<BaselineRegistryV1>(tempDir);

            var before = await migrator.DiagnoseAsync(checkDatabase: false, ct: ct);
            Assert.Contains(before.MigrationCoverageChecks, c =>
                c.Severity == SharpPersistence.Migrator.Models.DoctorSeverity.Warning &&
                c.Message.Contains("no snapshot or baseline snapshot", StringComparison.Ordinal));

            var written = await migrator.CreateBaselineAsync(ct: ct);
            var after = await migrator.DiagnoseAsync(checkDatabase: false, ct: ct);
            Assert.DoesNotContain(after.MigrationCoverageChecks, c =>
                c.Severity == SharpPersistence.Migrator.Models.DoctorSeverity.Error);
            Assert.Contains(after.MigrationCoverageChecks, c =>
                c.Severity == SharpPersistence.Migrator.Models.DoctorSeverity.Pass &&
                c.Message.Contains("All entity changes are covered", StringComparison.Ordinal));

            await File.WriteAllTextAsync(written[0].SnapshotPath, "{ not valid json", ct);
            var corrupt = await migrator.DiagnoseAsync(checkDatabase: false, ct: ct);
            Assert.Contains(corrupt.MigrationCoverageChecks, c =>
                c.Severity == SharpPersistence.Migrator.Models.DoctorSeverity.Error &&
                c.Message.Contains("Baseline snapshot", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Undo_TranslatedRegistry_IsRejectedAsNonUndoable()
    {
        Assert.True(MigrationUndoService.IsNonUndoableRegistry("_translated"));
        Assert.True(MigrationUndoService.IsNonUndoableRegistry("_translated/AppDbContext"));
        Assert.True(MigrationUndoService.IsNonUndoableRegistry("_TRANSLATED\\AppDbContext"));
        Assert.False(MigrationUndoService.IsNonUndoableRegistry("AppEntityRegistry"));
        Assert.False(MigrationUndoService.IsNonUndoableRegistry("_global"));

        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), $"sp_undo_translated_{Guid.NewGuid():N}");
        try
        {
            var builder = new DbMigratorOptionsBuilder();
            builder.UsePostgreSql()
                .UseRootPath(tempDir)
                .AllowMigrationUndoIf(static _ => true)
                .AddRegistry<BaselineRegistryV1>();
            var migrator = new DbMigrator(builder.Build(), new EmptyServiceProvider());

            var ex1 = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                migrator.PlanUndoAsync("_translated", steps: 1, cancellationToken: ct));
            Assert.Contains("immutable historical migrations", ex1.Message, StringComparison.OrdinalIgnoreCase);

            var ex2 = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                migrator.PlanUndoAsync("_translated/AppDbContext", steps: 1, cancellationToken: ct));
            Assert.Contains("immutable historical migrations", ex2.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
