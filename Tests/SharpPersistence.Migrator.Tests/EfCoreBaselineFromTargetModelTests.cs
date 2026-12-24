using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Cli.Translators;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.PostgreSql;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Tests;

public sealed class EfCoreBaselineFromTargetModelTests
{
    private sealed class FakeCatalogDbContext : DbContext { }

    private sealed class CatalogItem
    {
        public Guid Id { get; init; }
        public string Sku { get; set; } = string.Empty;
        public bool IsFeatured { get; set; }
    }

    private sealed class WebhookEndpoint
    {
        public Guid Id { get; init; }
        public string EndpointUrl { get; set; } = string.Empty;
    }

    private sealed class CatalogAppRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder builder)
        {
            builder.Entity<CatalogItem>(e =>
            {
                e.ToTable("catalog_items");
                e.HasKey(x => x.Id).HasName("pk_catalog_items");
                e.Property(x => x.Id).HasColumnName("id");
                e.Property(x => x.Sku).HasColumnName("sku").HasMaxLength(64).IsRequired();
                e.Property(x => x.IsFeatured).HasColumnName("is_featured").HasDefaultValue(false);
                e.HasIndex(x => x.Sku).HasDatabaseName("ix_catalog_items_sku").IsUnique();
                e.HasCheckConstraint("ck_catalog_items_sku", "length(sku) > 0");
            });

            builder.Entity<WebhookEndpoint>(e =>
            {
                e.ToTable("webhook_endpoints");
                e.HasKey(x => x.Id).HasName("pk_webhook_endpoints");
                e.Property(x => x.Id).HasColumnName("id");
                e.Property(x => x.EndpointUrl).HasColumnName("endpoint_url").HasMaxLength(512).IsRequired();
            });
        }
    }

    [DbContext(typeof(FakeCatalogDbContext))]
    [Migration("20260927173855_CatalogBeforeNewTables")]
    internal sealed class CatalogBeforeNewTablesMigration : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) { }

        protected override void BuildTargetModel(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity("TestApp.CatalogItem", b =>
            {
                b.Property<Guid>("Id").HasColumnName("id");
                b.Property<string>("Sku").IsRequired().HasMaxLength(64).HasColumnName("sku");
                b.HasKey("Id").HasName("pk_catalog_items");
                b.HasIndex("Sku").IsUnique().HasDatabaseName("ix_catalog_items_sku");
                b.ToTable("catalog_items", t =>
                {
                    t.HasCheckConstraint("ck_catalog_items_sku", "length(sku) > 0");
                });
            });
        }
    }

    private sealed class OwnedAndTphContext : DbContext { }

    [DbContext(typeof(OwnedAndTphContext))]
    [Migration("20260928000000_OwnedAndTphModel")]
    internal sealed class OwnedAndTphMigration : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) { }

        protected override void BuildTargetModel(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity("TestApp.BaseAccount", b =>
            {
                b.Property<Guid>("Id").HasColumnName("id");
                b.Property<string>("Discriminator").IsRequired().HasMaxLength(32).HasColumnName("discriminator");
                b.HasKey("Id").HasName("pk_accounts");
                b.ToTable("accounts");
                b.HasDiscriminator<string>("Discriminator").HasValue("Base");
            });

            modelBuilder.Entity("TestApp.PremiumAccount", b =>
            {
                b.HasBaseType("TestApp.BaseAccount");
                b.Property<int?>("TierLevel").HasColumnName("tier_level");
                b.HasDiscriminator().HasValue("Premium");
            });

            modelBuilder.Entity("TestApp.BaseAccount", b =>
            {
                b.OwnsOne("TestApp.BillingAddress", "Address", b1 =>
                {
                    b1.Property<Guid>("BaseAccountId").HasColumnName("id");
                    b1.Property<string>("City").HasMaxLength(100).HasColumnName("address_city");
                    b1.HasKey("BaseAccountId");
                    b1.ToTable("accounts");
                    b1.WithOwner().HasForeignKey("BaseAccountId");
                });
            });
        }
    }

    private sealed class RenameTestContext : DbContext { }

    private sealed class UserSession
    {
        public Guid Id { get; init; }
        public string Token { get; set; } = string.Empty;
    }

    private sealed class RenamedUserSessionRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder builder)
        {
            builder.Entity<UserSession>(e =>
            {
                e.ToTable("user_sessions");
                e.HasKey(x => x.Id).HasName("pk_user_sessions");
                e.Property(x => x.Id).HasColumnName("id");
                e.Property(x => x.Token).HasColumnName("token").HasMaxLength(128).IsRequired();
            });
        }
    }

    [DbContext(typeof(RenameTestContext))]
    [Migration("20260929000000_BeforeRename")]
    internal sealed class BeforeRenameMigration : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) { }

        protected override void BuildTargetModel(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity("Legacy.UserSession", b =>
            {
                b.Property<Guid>("Id").HasColumnName("id");
                b.Property<string>("Token").IsRequired().HasMaxLength(128).HasColumnName("token");
                b.HasKey("Id").HasName("pk_user_sessions");
                b.ToTable("user_sessions_old");
            });
        }
    }

    private sealed class MultiRegistryContext : DbContext { }

    private sealed class ExistingItem
    {
        public Guid Id { get; init; }
        public string Name { get; set; } = string.Empty;
    }

    private sealed class NewWebhookItem
    {
        public Guid Id { get; init; }
        public string Url { get; set; } = string.Empty;
    }

    private sealed class ExistingItemsRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder builder)
        {
            builder.Entity<ExistingItem>(e =>
            {
                e.ToTable("existing_items");
                e.HasKey(x => x.Id).HasName("pk_existing_items");
                e.Property(x => x.Id).HasColumnName("id");
                e.Property(x => x.Name).HasColumnName("name").HasMaxLength(100).IsRequired();
            });
        }
    }

    private sealed class BrandNewWebhookRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder builder)
        {
            builder.Entity<NewWebhookItem>(e =>
            {
                e.ToTable("new_webhooks");
                e.HasKey(x => x.Id).HasName("pk_new_webhooks");
                e.Property(x => x.Id).HasColumnName("id");
                e.Property(x => x.Url).HasColumnName("url").HasMaxLength(256).IsRequired();
            });
        }
    }

    [DbContext(typeof(MultiRegistryContext))]
    [Migration("20260930000000_MultiRegistrySnapshot")]
    internal sealed class MultiRegistrySnapshotMigration : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) { }

        protected override void BuildTargetModel(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity("Multi.ExistingItem", b =>
            {
                b.Property<Guid>("Id").HasColumnName("id");
                b.Property<string>("Name").IsRequired().HasMaxLength(100).HasColumnName("name");
                b.HasKey("Id").HasName("pk_existing_items");
                b.ToTable("existing_items");
            });

            modelBuilder.Entity("Multi.OrphanLegacy", b =>
            {
                b.Property<Guid>("Id").HasColumnName("id");
                b.HasKey("Id").HasName("pk_orphan_legacy");
                b.ToTable("orphan_legacy_table");
            });
        }
    }

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private static DbMigrator CreateMigrator(string tempDir, Action<DbMigratorOptionsBuilder> configure)
    {
        var builder = new DbMigratorOptionsBuilder();
        builder.UsePostgreSql().UseRootPath(tempDir);
        configure(builder);
        return new DbMigrator(builder.Build(), new EmptyServiceProvider());
    }

    private static string CreateTempEfMigrationsDir(string rootDir, string migrationId)
    {
        var efDir = Path.Combine(rootDir, "EfMigrations");
        Directory.CreateDirectory(efDir);
        File.WriteAllText(
            Path.Combine(efDir, $"{migrationId}.Designer.cs"),
            $"""[Migration("{migrationId}")]""");
        return efDir;
    }

    [Fact]
    public async Task CreateBaselineFromEfAsync_ExcludesNewCsharpTablesAndColumns_GenerateProducesExactDelta()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), $"sp_ef_tm_delta_{Guid.NewGuid():N}");
        try
        {
            var efDir = CreateTempEfMigrationsDir(tempDir, "20260927173855_CatalogBeforeNewTables");
            var migrator = CreateMigrator(tempDir, static b => b.AddRegistry<CatalogAppRegistry>());

            var baseline = await migrator.CreateBaselineFromEfAsync(efDir, registryFilters: null, ct: ct);

            var item = Assert.Single(baseline.Items);
            Assert.Equal("CatalogAppRegistry", item.RegistryName);
            Assert.Equal(1, item.TableCount);
            Assert.Empty(baseline.Warnings);
            Assert.Single(baseline.SourceMigrations);
            Assert.True(File.Exists(item.SnapshotPath));

            var generated = await migrator.GenerateAsync("added_webhooks", interactiveRenamePrompt: false, ct: ct);
            var script = Assert.Single(generated);

            Assert.Contains("CREATE TABLE IF NOT EXISTS \"webhook_endpoints\"", script.SqlScript, StringComparison.Ordinal);
            Assert.Contains("ALTER TABLE IF EXISTS \"catalog_items\" ADD COLUMN IF NOT EXISTS \"is_featured\"", script.SqlScript, StringComparison.Ordinal);
            Assert.DoesNotContain("CREATE TABLE IF NOT EXISTS \"catalog_items\"", script.SqlScript, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ExtractFromTargetModel_OwnsOneAndTph_MergesColumnsAndSkipsOwnershipSelfFk()
    {
        var migration = new OwnedAndTphMigration();
        var model = EfCoreBaselineSnapshotBuilder.ExtractFromTargetModel(
            migration.TargetModel,
            typeof(Migration).Assembly,
            SqlDialect.PostgreSql);

        var table = Assert.Single(model.Tables);
        Assert.Equal("accounts", table.TableName);

        var colNames = table.Columns.Select(static c => c.ColumnName).ToList();
        Assert.Equal(colNames.Count, colNames.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains("id", colNames, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("discriminator", colNames, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("tier_level", colNames, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("address_city", colNames, StringComparer.OrdinalIgnoreCase);

        var tierCol = Assert.Single(table.Columns, static c => c.ColumnName == "tier_level");
        Assert.True(tierCol.IsNullable);

        Assert.Empty(table.ForeignKeys);
        Assert.NotNull(table.PrimaryKey);
        Assert.Equal(["id"], table.PrimaryKey.ColumnNames);
    }

    [Fact]
    public async Task CreateBaselineFromEfAsync_TableRename_MatchesByEntityNameAndGenerateEmitsRenameTable()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), $"sp_ef_tm_rename_{Guid.NewGuid():N}");
        try
        {
            var efDir = CreateTempEfMigrationsDir(tempDir, "20260929000000_BeforeRename");
            var migrator = CreateMigrator(tempDir, static b => b.AddRegistry<RenamedUserSessionRegistry>());

            var baseline = await migrator.CreateBaselineFromEfAsync(efDir, registryFilters: null, ct: ct);
            var item = Assert.Single(baseline.Items);
            Assert.Equal(1, item.TableCount);
            Assert.Empty(baseline.Warnings);

            var generated = await migrator.GenerateAsync("rename_user_sessions", interactiveRenamePrompt: false, ct: ct);
            var script = Assert.Single(generated);

            Assert.Contains("RENAME TO \"user_sessions\"", script.SqlScript, StringComparison.Ordinal);
            Assert.DoesNotContain("DROP TABLE", script.SqlScript, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task CreateBaselineFromEfAsync_MultiRegistry_BrandNewRegistryGetsZeroTableBaseline_AndWarnsOnUnmatchedEfTable()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), $"sp_ef_tm_multi_{Guid.NewGuid():N}");
        try
        {
            var efDir = CreateTempEfMigrationsDir(tempDir, "20260930000000_MultiRegistrySnapshot");
            var migrator = CreateMigrator(tempDir, static b =>
            {
                b.AddRegistry<ExistingItemsRegistry>();
                b.AddRegistry<BrandNewWebhookRegistry>();
            });

            var baseline = await migrator.CreateBaselineFromEfAsync(efDir, registryFilters: null, ct: ct);

            Assert.Equal(2, baseline.Items.Count);
            var existingItem = Assert.Single(baseline.Items, static i => i.RegistryName == "ExistingItemsRegistry");
            var brandNewItem = Assert.Single(baseline.Items, static i => i.RegistryName == "BrandNewWebhookRegistry");

            Assert.Equal(1, existingItem.TableCount);
            Assert.Equal(0, brandNewItem.TableCount);
            Assert.True(File.Exists(brandNewItem.SnapshotPath));

            var warning = Assert.Single(baseline.Warnings);
            Assert.Contains("orphan_legacy_table", warning, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task CreateBaselineFromEfAsync_DryRunAndForce_RespectsOverwriteGuard()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), $"sp_ef_tm_force_{Guid.NewGuid():N}");
        try
        {
            var efDir = CreateTempEfMigrationsDir(tempDir, "20260927173855_CatalogBeforeNewTables");
            var migrator = CreateMigrator(tempDir, static b => b.AddRegistry<CatalogAppRegistry>());

            var dryRunResult = await migrator.CreateBaselineFromEfAsync(efDir, registryFilters: null, dryRun: true, ct: ct);
            var dryItem = Assert.Single(dryRunResult.Items);
            Assert.False(File.Exists(dryItem.SnapshotPath));
            Assert.False(dryItem.Overwritten);

            var firstWrite = await migrator.CreateBaselineFromEfAsync(efDir, registryFilters: null, ct: ct);
            Assert.True(File.Exists(firstWrite.Items[0].SnapshotPath));
            Assert.False(firstWrite.Items[0].Overwritten);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                migrator.CreateBaselineFromEfAsync(efDir, registryFilters: null, force: false, ct: ct));

            var forcedWrite = await migrator.CreateBaselineFromEfAsync(efDir, registryFilters: null, force: true, ct: ct);
            Assert.True(forcedWrite.Items[0].Overwritten);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class ModelLevelIdentityContext : DbContext { }

    [DbContext(typeof(ModelLevelIdentityContext))]
    [Migration("20261001000000_ModelLevelIdentityAndEnum")]
    internal sealed class ModelLevelIdentityAndEnumMigration : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) { }

        protected override void BuildTargetModel(ModelBuilder modelBuilder)
        {
            modelBuilder.HasAnnotation("Npgsql:ValueGenerationStrategy", "IdentityByDefaultColumn");
            modelBuilder.HasAnnotation("Npgsql:Enum:order_status", new[] { "pending", "shipped" });

            modelBuilder.Entity("TestApp.OrderRecord", b =>
            {
                b.Property<int>("Id").ValueGeneratedOnAdd().HasColumnName("id");
                b.Property<string>("Code").IsRequired().HasMaxLength(32).HasColumnName("code");
                b.HasKey("Id").HasName("pk_orders");
                b.ToTable("orders");
            });
        }
    }

    [Fact]
    public void ExtractFromTargetModel_ModelLevelIdentityAndPostgresEnumArray_ExtractsBothCleanly()
    {
        var migration = new ModelLevelIdentityAndEnumMigration();
        var model = EfCoreBaselineSnapshotBuilder.ExtractFromTargetModel(
            migration.TargetModel,
            typeof(Migration).Assembly,
            SqlDialect.PostgreSql);

        var table = Assert.Single(model.Tables);
        var idCol = Assert.Single(table.Columns, static c => c.ColumnName == "id");
        Assert.Null(idCol.DefaultValueSql);
        Assert.Equal("IdentityByDefaultColumn", EfCoreMigrationTranslator.GetAnnotation(migration.TargetModel, "Npgsql:ValueGenerationStrategy")?.ToString());
        Assert.Equal(SharpPersistence.Migrator.Enums.IdentityGenerationStrategy.ByDefault, idCol.IdentityStrategy);

        Assert.NotNull(model.Enums);
        var pgEnum = Assert.Single(model.Enums);
        Assert.Equal("order_status", pgEnum.Name);
        Assert.Equal(["pending", "shipped"], pgEnum.Labels);
    }

    private sealed class MultiContextAlpha : DbContext { }
    private sealed class MultiContextBeta : DbContext { }

    private sealed class AlphaItem { public Guid Id { get; init; } }
    private sealed class BetaItem { public Guid Id { get; init; } }
    private sealed class SharedSetting { public Guid Id { get; init; } }

    private sealed class CombinedMultiContextRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder builder)
        {
            builder.Entity<AlphaItem>(e => { e.ToTable("alpha_items"); e.HasKey(x => x.Id); e.Property(x => x.Id).HasColumnName("id"); });
            builder.Entity<BetaItem>(e => { e.ToTable("beta_items"); e.HasKey(x => x.Id); e.Property(x => x.Id).HasColumnName("id"); });
            builder.Entity<SharedSetting>(e => { e.ToTable("shared_settings"); e.HasKey(x => x.Id); e.Property(x => x.Id).HasColumnName("id"); });
        }
    }

    [DbContext(typeof(MultiContextAlpha))]
    [Migration("20261002000001_AlphaSnapshot")]
    internal sealed class AlphaSnapshotMigration : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) { }
        protected override void BuildTargetModel(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity("MultiCtx.AlphaItem", b => { b.Property<Guid>("Id").HasColumnName("id"); b.HasKey("Id"); b.ToTable("alpha_items"); });
            modelBuilder.Entity("MultiCtx.SharedSetting", b => { b.Property<Guid>("Id").HasColumnName("id"); b.HasKey("Id"); b.ToTable("shared_settings"); });
        }
    }

    [DbContext(typeof(MultiContextBeta))]
    [Migration("20261002000002_BetaSnapshot")]
    internal sealed class BetaSnapshotMigration : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) { }
        protected override void BuildTargetModel(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity("MultiCtx.BetaItem", b => { b.Property<Guid>("Id").HasColumnName("id"); b.HasKey("Id"); b.ToTable("beta_items"); });
            modelBuilder.Entity("MultiCtx.SharedSetting", b => { b.Property<Guid>("Id").HasColumnName("id"); b.HasKey("Id"); b.ToTable("shared_settings"); });
        }
    }

    [Fact]
    public async Task CreateBaselineFromEfAsync_MultipleDbContextsWithDuplicateTable_MergesAndWarns()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), $"sp_ef_tm_multictx_{Guid.NewGuid():N}");
        try
        {
            var efDir = Path.Combine(tempDir, "EfMigrations");
            Directory.CreateDirectory(efDir);
            File.WriteAllText(Path.Combine(efDir, "20261002000001_AlphaSnapshot.Designer.cs"), """[Migration("20261002000001_AlphaSnapshot")]""");
            File.WriteAllText(Path.Combine(efDir, "20261002000002_BetaSnapshot.Designer.cs"), """[Migration("20261002000002_BetaSnapshot")]""");

            var migrator = CreateMigrator(tempDir, static b => b.AddRegistry<CombinedMultiContextRegistry>());
            var result = await migrator.CreateBaselineFromEfAsync(efDir, registryFilters: null, ct: ct);

            Assert.Equal(2, result.SourceMigrations.Count);
            var item = Assert.Single(result.Items);
            Assert.Equal(3, item.TableCount);
            var warning = Assert.Single(result.Warnings);
            Assert.Contains("shared_settings", warning, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task CreateBaselineFromEfAsync_EmptySourcePath_ThrowsInvalidOperationException()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), $"sp_ef_tm_empty_{Guid.NewGuid():N}");
        try
        {
            var efDir = Path.Combine(tempDir, "EmptyMigrations");
            Directory.CreateDirectory(efDir);
            var migrator = CreateMigrator(tempDir, static b => b.AddRegistry<CatalogAppRegistry>());

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                migrator.CreateBaselineFromEfAsync(efDir, registryFilters: null, ct: ct));
            Assert.Contains("No compiled EF Core migrations were found", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class GlobalModuleAContext : DbContext { }
    private sealed class GlobalModuleBContext : DbContext { }

    [DbContext(typeof(GlobalModuleAContext))]
    [Migration("20261003000001_GlobalModuleA")]
    internal sealed class GlobalModuleAMigration : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) { }
        protected override void BuildTargetModel(ModelBuilder modelBuilder)
        {
            modelBuilder.HasAnnotation("Npgsql:PostgresExtension:uuid-ossp", ",,");
            modelBuilder.HasAnnotation("Npgsql:Enum:status_a", new[] { "open", "closed" });
            modelBuilder.Entity("ModA.ExistingItem", b => { b.Property<Guid>("Id").HasColumnName("id"); b.Property<string>("Name").IsRequired().HasMaxLength(100).HasColumnName("name"); b.HasKey("Id"); b.ToTable("existing_items"); });
        }
    }

    [DbContext(typeof(GlobalModuleBContext))]
    [Migration("20261003000002_GlobalModuleB")]
    internal sealed class GlobalModuleBMigration : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) { }
        protected override void BuildTargetModel(ModelBuilder modelBuilder)
        {
            modelBuilder.HasAnnotation("Npgsql:PostgresExtension:pg_trgm", ",,");
            modelBuilder.HasAnnotation("Npgsql:Enum:status_b", new[] { "active", "paused" });
            modelBuilder.Entity("ModB.NewWebhookItem", b => { b.Property<Guid>("Id").HasColumnName("id"); b.Property<string>("Url").IsRequired().HasMaxLength(256).HasColumnName("url"); b.HasKey("Id"); b.ToTable("new_webhooks"); });
        }
    }

    [Fact]
    public async Task CreateBaselineFromEfAsync_PerRegistryRuns_MergesGlobalBaselineExtensionsAndEnums()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), $"sp_ef_tm_global_merge_{Guid.NewGuid():N}");
        try
        {
            var dirA = Path.Combine(tempDir, "ModA");
            var dirB = Path.Combine(tempDir, "ModB");
            Directory.CreateDirectory(dirA);
            Directory.CreateDirectory(dirB);
            File.WriteAllText(Path.Combine(dirA, "20261003000001_GlobalModuleA.Designer.cs"), """[Migration("20261003000001_GlobalModuleA")]""");
            File.WriteAllText(Path.Combine(dirB, "20261003000002_GlobalModuleB.Designer.cs"), """[Migration("20261003000002_GlobalModuleB")]""");

            var migrator = CreateMigrator(tempDir, static b =>
            {
                b.AddRegistry<ExistingItemsRegistry>();
                b.AddRegistry<BrandNewWebhookRegistry>();
            });

            var first = await migrator.CreateBaselineFromEfAsync(dirA, registryFilters: ["ExistingItemsRegistry"], ct: ct);
            var second = await migrator.CreateBaselineFromEfAsync(dirB, registryFilters: ["BrandNewWebhookRegistry"], ct: ct);

            var globalItem = Assert.Single(second.Items, static i => i.RegistryName == "_global");
            Assert.True(globalItem.Overwritten);
            Assert.Equal(4, globalItem.GlobalObjectCount);

            var globalJson = await File.ReadAllTextAsync(globalItem.SnapshotPath, ct);
            Assert.Contains("uuid-ossp", globalJson, StringComparison.Ordinal);
            Assert.Contains("pg_trgm", globalJson, StringComparison.Ordinal);
            Assert.Contains("status_a", globalJson, StringComparison.Ordinal);
            Assert.Contains("status_b", globalJson, StringComparison.Ordinal);
            Assert.NotEmpty(first.Items);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void EfBaselineSettings_Validate_RequiresNonEmptySourcePath()
    {
        var missing = new SharpPersistence.Migrator.Cli.EfBaselineSettings().Validate();
        Assert.False(missing.Successful);
        Assert.Contains("--source-path", missing.Message, StringComparison.Ordinal);

        var blank = new SharpPersistence.Migrator.Cli.EfBaselineSettings { SourcePath = "   " }.Validate();
        Assert.False(blank.Successful);
        Assert.Contains("--source-path", blank.Message, StringComparison.Ordinal);

        var valid = new SharpPersistence.Migrator.Cli.EfBaselineSettings { SourcePath = "Migrations" }.Validate();
        Assert.True(valid.Successful);
    }

    [Fact]
    public void ResolveTargetRegistries_AllowAllFalse_NonInteractive_DoesNotSuggestAllFlag()
    {
        var registries = new[] { typeof(ExistingItemsRegistry), typeof(BrandNewWebhookRegistry) };
        var settings = new SharpPersistence.Migrator.Cli.DiffSettings
        {
            MigrationName = "baseline",
            AllRegistries = false
        };

        var resolution = SharpPersistence.Migrator.Cli.DiffCommand.ResolveTargetRegistries(
            registries,
            settings,
            isInteractive: false,
            allowAll: false);

        Assert.False(resolution.IsSuccess);
        Assert.NotNull(resolution.ErrorMessage);
        Assert.Contains("--registry", resolution.ErrorMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("--all", resolution.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveTargetRegistries_AllowAllFalse_Interactive_OmitsAllRegistriesChoice()
    {
        var registries = new[] { typeof(ExistingItemsRegistry), typeof(BrandNewWebhookRegistry) };
        var settings = new SharpPersistence.Migrator.Cli.DiffSettings
        {
            MigrationName = "baseline",
            AllRegistries = false
        };

        IReadOnlyList<SharpPersistence.Migrator.Cli.DiffCommand.RegistryChoice>? capturedChoices = null;
        var resolution = SharpPersistence.Migrator.Cli.DiffCommand.ResolveTargetRegistries(
            registries,
            settings,
            isInteractive: true,
            promptSelector: choices =>
            {
                capturedChoices = choices;
                return choices[0];
            },
            allowAll: false);

        Assert.True(resolution.IsSuccess);
        Assert.NotNull(capturedChoices);
        Assert.Equal(2, capturedChoices.Count);
        Assert.DoesNotContain(capturedChoices, static c => c.IsAll);
        Assert.NotNull(resolution.SelectedFilters);
        Assert.Single(resolution.SelectedFilters);
    }
}
