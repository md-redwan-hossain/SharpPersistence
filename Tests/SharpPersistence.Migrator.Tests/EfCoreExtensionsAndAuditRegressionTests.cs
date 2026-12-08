using Microsoft.EntityFrameworkCore;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Diffing;
using SharpPersistence.Migrator.EfCore;
using SharpPersistence.Migrator.EfCore.PostgreSql;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.PostgreSql;
using SharpPersistence.Migrator.Services;
using Shouldly;

namespace SharpPersistence.Migrator.Tests;

public sealed class EfCoreExtensionsAndAuditRegressionTests
{
    private sealed class PolicyEntity
    {
        public int Id { get; set; }
        public bool IsActive { get; set; } = true;
        public bool IsOverridable { get; set; } = true;
        public int Version { get; set; }
        public bool IsDeleted { get; set; }
        public int TenantId { get; set; }
    }

    private sealed class PolicyEntityConfig : IEntityConfiguration<PolicyEntity>
    {
        public void Configure(EntityBuilder<PolicyEntity> builder)
        {
            builder.ToTable("policies");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.IsActive)
                .HasDefaultValue(true)
                .Ef.HasSentinel(true);

            builder.Property(x => x.IsOverridable)
                .HasDefaultValue(true);

            builder.Property(x => x.Version)
                .HasDefaultValue(1)
                .Ef.IsConcurrencyToken()
                   .HasSentinel(0);

            builder.Ef
                .HasQueryFilter("SoftDelete", x => !x.IsDeleted)
                .HasQueryFilter("Tenant", x => x.TenantId == 42);
        }
    }

    private sealed class AuditLogEntity
    {
        public int Id { get; set; }
        public bool IsArchived { get; set; }
    }

    private sealed class AuditLogEntityConfig : IEntityConfiguration<AuditLogEntity>
    {
        public void Configure(EntityBuilder<AuditLogEntity> builder)
        {
            builder.ToTable("audit_logs");
            builder.HasKey(x => x.Id);
            builder.Ef.HasQueryFilter(x => !x.IsArchived);
        }
    }

    private sealed class PolicyRegistry : IEntityRegistry
    {
        public string Name => "PolicyRegistry";
        public string? DefaultSchema => "public";

        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Map<PolicyEntity, PolicyEntityConfig>();
            registry.Map<AuditLogEntity, AuditLogEntityConfig>();
            registry.ConfigureProperties<bool>(col =>
            {
                if (col.Name == nameof(PolicyEntity.IsOverridable))
                {
                    col.HasDefaultValue(true);
                    if (col.DefaultValue is true)
                    {
                        col.Ef.HasSentinel(true);
                    }
                }
            });
        }
    }

    private sealed class PolicyTestDbContext(
        DbContextOptions<PolicyTestDbContext> options,
        DbMigratorModel model) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ApplyDatabaseModelForPostgreSql(model, [typeof(PolicyEntity), typeof(AuditLogEntity)]);
        }
    }

    [Fact]
    public void EfExtensions_ApplySentinelConcurrencyTokenAndQueryFilters_WithoutAffectingSnapshotOrDiff()
    {
        var opts = new DbMigratorOptionsBuilder()
            .UsePostgreSql()
            .AddRegistry<PolicyRegistry>()
            .Build();

        var model = SchemaScanner.ScanRegistries(
            opts.Dialect,
            opts.IdentifierCase,
            opts.PropertyConventions,
            opts.PostgreSql.Enums,
            opts.SqlExpressionOptions,
            opts.PluralizeTableNames,
            opts.EntityConventions,
            opts.TableNameConventions,
            opts.EntityReplacements,
            [.. opts.Registries]);

        // Snapshot JSON must not include EF-only metadata (HasSentinel / SentinelValue / IsConcurrencyToken)
        var init = StandaloneSchemaDiffer.GenerateDiff(model, null, SqlDialect.PostgreSql, interactiveRenamePrompt: false);
        init.UpdatedSnapshotJson.ShouldNotContain("hasSentinel", Case.Insensitive);
        init.UpdatedSnapshotJson.ShouldNotContain("sentinelValue", Case.Insensitive);
        init.UpdatedSnapshotJson.ShouldNotContain("isConcurrencyToken", Case.Insensitive);

        // Diff against deserialized snapshot must produce zero operations
        var next = StandaloneSchemaDiffer.GenerateDiff(model, init.UpdatedSnapshotJson, SqlDialect.PostgreSql, interactiveRenamePrompt: false);
        next.HasChanges.ShouldBeFalse();

        // Build EF Core IModel and verify Sentinel, ConcurrencyToken, and QueryFilters
        var dbOpts = new DbContextOptionsBuilder<PolicyTestDbContext>()
            .UseNpgsql("Host=localhost;Database=unused;Username=u;Password=p")
            .Options;

        using var ctx = new PolicyTestDbContext(dbOpts, model);
        var entityType = ctx.Model.FindEntityType(typeof(PolicyEntity));
        entityType.ShouldNotBeNull();

        var isActiveProp = entityType.FindProperty(nameof(PolicyEntity.IsActive));
        isActiveProp.ShouldNotBeNull();
        isActiveProp.Sentinel.ShouldBe(true);

        // Set via convention (ConfigureProperties<bool>)
        var isOverridableProp = entityType.FindProperty(nameof(PolicyEntity.IsOverridable));
        isOverridableProp.ShouldNotBeNull();
        isOverridableProp.Sentinel.ShouldBe(true);

        var versionProp = entityType.FindProperty(nameof(PolicyEntity.Version));
        versionProp.ShouldNotBeNull();
        versionProp.IsConcurrencyToken.ShouldBeTrue();
        versionProp.Sentinel.ShouldBe(0);

        var namedFilters = entityType.GetDeclaredQueryFilters();
        namedFilters.Count.ShouldBe(2);

        var auditEntityType = ctx.Model.FindEntityType(typeof(AuditLogEntity));
        auditEntityType.ShouldNotBeNull();
        auditEntityType.GetDeclaredQueryFilters().Count.ShouldBe(1);
    }

    [Fact]
    public void DefaultEfBuilders_ThrowInvalidOperationException()
    {
        Should.Throw<InvalidOperationException>(() => default(EfColumnBuilder).HasSentinel(true));
        Should.Throw<InvalidOperationException>(() => default(EfColumnBuilder).IsConcurrencyToken());
        Should.Throw<InvalidOperationException>(() => default(EfEntityBuilder<PolicyEntity>).HasQueryFilter(x => !x.IsDeleted));
        Should.Throw<InvalidOperationException>(() => default(EfEntityBuilder<PolicyEntity>).HasQueryFilter("k", x => !x.IsDeleted));
    }

    [Fact]
    public void OracleMigrationDialect_IsLockTimeoutException_DetectsAllOracleLockTimeoutCodes()
    {
        var dialect = new OracleMigrationDialect();
        dialect.IsLockTimeoutException(new Exception("ORA-00054: resource busy")).ShouldBeTrue();
        dialect.IsLockTimeoutException(new Exception("ORA-04021: timeout occurred while waiting to lock object")).ShouldBeTrue();
        dialect.IsLockTimeoutException(new Exception("outer", new Exception("ORA-30006: resource busy; acquire with WAIT timeout expired"))).ShouldBeTrue();
        dialect.IsLockTimeoutException(new Exception("ORA-00942: table or view does not exist")).ShouldBeFalse();
    }

    private sealed class GeoPoint
    {
        public double Lat { get; set; }
    }

    private sealed class SiteAddress
    {
        public string Code { get; set; } = string.Empty;
        public string City { get; set; } = string.Empty;
        public GeoPoint Geo { get; set; } = new();
    }

    private sealed class SiteEntity
    {
        public int Id { get; set; }
        public SiteAddress Address { get; set; } = new();
    }

    private sealed class SiteVisitEntity
    {
        public int Id { get; set; }
        public string SiteCode { get; set; } = string.Empty;
    }

    private sealed class SiteRegistry : IEntityRegistry
    {
        public string Name => "SiteRegistry";
        public string? DefaultSchema => "public";

        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Map<SiteEntity, SiteConfig>();
            registry.Map<SiteVisitEntity, SiteVisitConfig>();
        }
    }

    private sealed class SiteConfig : IEntityConfiguration<SiteEntity>
    {
        public void Configure(EntityBuilder<SiteEntity> builder)
        {
            builder.ToTable("sites");
            builder.HasKey(x => x.Id);
            builder.OwnsOne(x => x.Address, addr =>
            {
                addr.Property(a => a.Code).HasMaxLength(32).IsRequired();
                addr.Property(a => a.City).HasMaxLength(64);
                addr.HasIndex(a => a.Code).IsUnique();
                addr.OwnsOne(a => a.Geo, g => g.Property(p => p.Lat));
            });
            builder.HasIndex(x => x.Address.City)
                .IncludeProperties(x => new { x.Address.Code, x.Address.Geo.Lat });
        }
    }

    private sealed class SiteVisitConfig : IEntityConfiguration<SiteVisitEntity>
    {
        public void Configure(EntityBuilder<SiteVisitEntity> builder)
        {
            builder.ToTable("site_visits");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.SiteCode).HasMaxLength(32).IsRequired();
            builder.HasForeignKey(x => x.SiteCode)
                .References<SiteEntity>(s => s.Address.Code);
        }
    }

    private sealed class SiteTestDbContext(
        DbContextOptions<SiteTestDbContext> options,
        DbMigratorModel model) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ApplyDatabaseModelForPostgreSql(model, [typeof(SiteEntity), typeof(SiteVisitEntity)]);
        }
    }

    [Fact]
    public void EfCoreModelBridge_OwnedNestedIncludedProperties_AndOwnedPrincipalFk_BuildCleanly()
    {
        var opts = new DbMigratorOptionsBuilder()
            .UsePostgreSql()
            .AddRegistry<SiteRegistry>()
            .Build();

        var model = SchemaScanner.ScanRegistries(
            opts.Dialect,
            opts.IdentifierCase,
            opts.PropertyConventions,
            opts.PostgreSql.Enums,
            opts.SqlExpressionOptions,
            opts.PluralizeTableNames,
            opts.EntityConventions,
            opts.TableNameConventions,
            opts.EntityReplacements,
            [.. opts.Registries]);

        var dbOpts = new DbContextOptionsBuilder<SiteTestDbContext>()
            .UseNpgsql("Host=localhost;Database=unused;Username=u;Password=p")
            .Options;

        using var ctx = new SiteTestDbContext(dbOpts, model);
        var siteType = ctx.Model.FindEntityType(typeof(SiteEntity));
        siteType.ShouldNotBeNull();
        // No bogus shadow property named "Address.Code" should be created on SiteEntity
        siteType.FindProperty("Address.Code").ShouldBeNull();

        // Physical SQL DDL still enforces the FK against the owned column
        var sqlDiff = StandaloneSchemaDiffer.GenerateDiff(model, null, SqlDialect.PostgreSql, interactiveRenamePrompt: false);
        sqlDiff.SqlScript.ShouldContain("FOREIGN KEY");
        sqlDiff.SqlScript.ShouldContain("address_code");
    }

    [Fact]
    public void EfCoreConfigTranslator_RewritesEfOnlyMethods_ToEfExtensionAndAddsUsing()
    {
        const string efConfig = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            namespace Sample.Configs;

            public sealed class PolicyConfiguration : IEntityTypeConfiguration<Policy>
            {
                public void Configure(EntityTypeBuilder<Policy> builder)
                {
                    builder.ToTable("policies");
                    builder.Property(x => x.IsActive).HasDefaultValue(true).HasSentinel(true);
                    builder.Property(x => x.Version).IsConcurrencyToken().HasDefaultValue(1).HasSentinel(0);
                    builder.HasQueryFilter(x => !x.IsDeleted);
                }
            }
            """;

        var result = SharpPersistence.Migrator.Cli.Translators.EfCoreConfigTranslator.TranslateSource(
            efConfig,
            "PolicyConfiguration.cs",
            addEntityConfigurationAttribute: false);

        result.ShouldNotBeNull();
        result.TranslatedSource.ShouldNotBeNull();
        result.TranslatedSource.ShouldContain("using SharpPersistence.Migrator.EfCore;");
        result.TranslatedSource.ShouldContain(".HasDefaultValue(true).Ef.HasSentinel(true);");
        result.TranslatedSource.ShouldContain(".HasDefaultValue(1).Ef.IsConcurrencyToken().HasSentinel(0);");
        result.TranslatedSource.ShouldContain("builder.Ef.HasQueryFilter(x => !x.IsDeleted);");
    }
}
