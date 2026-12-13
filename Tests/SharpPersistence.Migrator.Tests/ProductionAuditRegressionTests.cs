using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.EfCore;
using SharpPersistence.Migrator.EfCore.PostgreSql;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.PostgreSql;
using SharpPersistence.Migrator.Services;

namespace DuplicateRegNsA
{
    public sealed class EntityA
    {
        public int Id { get; set; }
    }

    public sealed class SharedSimpleRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Map<EntityA>();
        }
    }
}

namespace DuplicateRegNsB
{
    public sealed class EntityB
    {
        public int Id { get; set; }
    }

    public sealed class SharedSimpleRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Map<EntityB>();
        }
    }
}

namespace SharpPersistence.Migrator.Tests
{
public sealed class ProductionAuditRegressionTests
{
    private interface ISoftDeletableEntity
    {
        bool IsDeleted { get; set; }
    }

    private sealed class OwnedAddress
    {
        public string City { get; set; } = string.Empty;
    }

    private sealed class CustomerWithOwnedShadow : ISoftDeletableEntity
    {
        public int Id { get; set; }
        public string Code { get; set; } = string.Empty;
        public OwnedAddress Address { get; set; } = new();
        public bool IsDeleted { get; set; }
    }

    private sealed class RefCustomerStub : ISoftDeletableEntity
    {
        public int Id { get; set; }
        public bool IsDeleted { get; set; }
    }

    private sealed class OwnedShadowConfig : IEntityConfiguration<CustomerWithOwnedShadow>
    {
        public void Configure(EntityBuilder<CustomerWithOwnedShadow> builder)
        {
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Code).HasMaxLength(32);
            builder.OwnsOne(x => x.Address, a =>
            {
                a.Property(x => x.City).HasMaxLength(64);
            });
            var ownedNav = builder.Definition.OwnedNavigations.Single(n => n.PropertyPathPrefix == "Address");
            var shadowCol = builder.Definition.GetOrAddOwnedColumn(ownedNav, "AuditTag", typeof(string));
            shadowCol.MaxLength = 32;
            var idx = builder.Definition.AddIndex(["Code"]);
            idx.IncludedPropertyNames = ["Id", "Address.City"];
            builder.Ef.HasQueryFilter(e => !((ISoftDeletableEntity)e).IsDeleted);
        }
    }

    private sealed class OwnedShadowRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Map<CustomerWithOwnedShadow, OwnedShadowConfig>();
        }
    }

    private sealed class RefCustomerRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Map<RefCustomerStub>();
        }
    }

    private sealed class OwnerBridgeTestDbContext(DbContextOptions<OwnerBridgeTestDbContext> options, DbMigratorModel model)
        : DbContext(options)
    {
        public DbSet<CustomerWithOwnedShadow> Customers => Set<CustomerWithOwnedShadow>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ApplyDatabaseModelForPostgreSql(model, [typeof(CustomerWithOwnedShadow)]);
        }
    }

    private sealed class ConsumerBridgeTestDbContext(DbContextOptions<ConsumerBridgeTestDbContext> options, DbMigratorModel model)
        : DbContext(options)
    {
        public IQueryable<RefCustomerStub> RefCustomers => Set<RefCustomerStub>().AsNoTracking();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ApplyDatabaseModelForPostgreSql(model, [typeof(RefCustomerStub)]);
        }
    }

    [Fact]
    public void EfCoreModelBridge_OwnedShadowProperty_OwnedIncludedIndex_AndInterfaceCastFilter_BuildCleanly()
    {
        var model = DbMigratorModel.Build(opt => opt
            .UsePostgreSql(() => throw new NotSupportedException())
            .AddRegistry<OwnedShadowRegistry>()
            .AddRegistry<RefCustomerRegistry>()
            .ReplaceEntityTypes(r => r.Replace<RefCustomerStub, CustomerWithOwnedShadow>()));

        var ownerOptions = new DbContextOptionsBuilder<OwnerBridgeTestDbContext>()
            .UseNpgsql("Host=localhost;Database=test")
            .Options;

        using var ownerDb = new OwnerBridgeTestDbContext(ownerOptions, model);
        var ownerModel = ownerDb.Model;

        var customerType = ownerModel.FindEntityType(typeof(CustomerWithOwnedShadow));
        Assert.NotNull(customerType);

        var ownedNav = customerType!.FindNavigation(nameof(CustomerWithOwnedShadow.Address));
        Assert.NotNull(ownedNav);
        var shadowProp = ownedNav!.TargetEntityType.FindProperty("AuditTag");
        Assert.NotNull(shadowProp);
        Assert.Equal(typeof(string), shadowProp!.ClrType);

        var consumerOptions = new DbContextOptionsBuilder<ConsumerBridgeTestDbContext>()
            .UseNpgsql("Host=localhost;Database=test")
            .Options;

        using var consumerDb = new ConsumerBridgeTestDbContext(consumerOptions, model);
        var refType = consumerDb.Model.FindEntityType(typeof(RefCustomerStub));
        Assert.NotNull(refType);
        Assert.NotEmpty(refType!.GetDeclaredQueryFilters());
    }

    [Fact]
    public async Task MigrationDoctor_DuplicateSimpleRegistryNames_TracksSnapshotsSeparately()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), $"sp_dup_reg_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var services = new ServiceCollection();
            services.AddDbMigrator(opt => opt
                .UsePostgreSql((IServiceProvider _) => throw new NotSupportedException())
                .UseRootPath(tempDir)
                .AddRegistry<DuplicateRegNsA.SharedSimpleRegistry>()
                .AddRegistry<DuplicateRegNsB.SharedSimpleRegistry>());
            using var provider = services.BuildServiceProvider();
            var migrator = (DbMigrator)provider.GetRequiredService<IDbMigrator>();

            await migrator.GenerateAsync("Initial", interactiveRenamePrompt: false, ct: ct);

            var report = await migrator.DiagnoseAsync(registryFilter: null, checkDatabase: false, ct: ct);

            Assert.Equal(2, report.RegistryReports.Count);
            Assert.Contains(report.RegistryReports, r => r.RegistryName.Contains("DuplicateRegNsA", StringComparison.Ordinal));
            Assert.Contains(report.RegistryReports, r => r.RegistryName.Contains("DuplicateRegNsB", StringComparison.Ordinal));
            Assert.Contains(report.MigrationCoverageChecks, c =>
                c.Severity == DoctorSeverity.Pass &&
                c.Message.Contains("All entity changes are covered", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void PostgresLiveSchemaReader_SingleExpressionIndexWithComma_DoesNotSplitOnComma()
    {
        var live = new LiveTableObjects();
        var rawExpr = "coalesce(email, ''::character varying)";
        // Verify that a single expression key without \x1f is preserved intact when hasExpr is true.
        var method = typeof(PostgresLiveSchemaReader)
            .GetMethods(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            .FirstOrDefault(m => m.Name.Contains("SplitAggregatedColumnNames", StringComparison.Ordinal));

        Assert.NotNull(method);
        var result = (string[])method!.Invoke(null, [rawExpr, true])!;
        Assert.Single(result);
        Assert.Equal(rawExpr, result[0]);
    }
}
}
