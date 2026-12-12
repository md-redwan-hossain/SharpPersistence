using SharpPersistence.Migrator.Enums;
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
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Tests;

public sealed class OwnsOneTests
{
    private sealed class GeoPoint
    {
        public decimal Latitude { get; set; }
        public decimal Longitude { get; set; }
    }

    private sealed class Address
    {
        public string City { get; set; } = string.Empty;
        public string ZipCode { get; set; } = string.Empty;
        public string? Note { get; set; }
        public GeoPoint? Coordinates { get; set; }
        public string DisplayLine { get; set; } = string.Empty;
    }

    private sealed class Order
    {
        public long Id { get; set; }
        public Address BillingAddress { get; set; } = new();
        public Address? ShippingAddress { get; set; }
    }

    private sealed class OrderRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Entity<Order>(b =>
            {
                b.ToTable("orders");

                b.OwnsOne(x => x.BillingAddress, a =>
                {
                    a.Property(x => x.City).HasMaxLength(100);
                    a.Property(x => x.ZipCode).HasMaxLength(20);
                    a.HasIndex(x => x.ZipCode).HasDatabaseName("ix_orders_billing_zip");
                    a.Ignore(x => x.DisplayLine);
                });

                b.OwnsOne(x => x.ShippingAddress, a =>
                {
                    a.Property(x => x.City).HasColumnName("ship_city").HasMaxLength(100);
                    a.Ignore(x => x.DisplayLine);
                    a.OwnsOne(x => x.Coordinates, g =>
                    {
                        g.Property(x => x.Latitude).HasPrecision(9, 6);
                        g.Property(x => x.Longitude).HasPrecision(9, 6);
                    });
                });
            });
        }
    }

    [Fact]
    public void OwnsOne_MapsDualAndNestedColumns_Nullability_Conventions_AndSql()
    {
        var optionsBuilder = new DbMigratorOptionsBuilder();
        optionsBuilder
            .UsePostgreSql()
            .UseNamingConvention(SqlIdentifierCase.LowerSnakeCase)
            .ConfigureProperties<string>(ModelCreationPhase.BeforeEntityConfigClass, c => c.HasMaxLength(200))
            .AddRegistry<OrderRegistry>();

        var options = optionsBuilder.Build();
        var model = SchemaScanner.ScanRegistries(
            options.Dialect,
            options.IdentifierCase,
            options.PropertyConventions,
            options.PostgreSql.Enums,
            options.SqlExpressionOptions,
            options.PluralizeTableNames,
            options.EntityConventions,
            options.TableNameConventions,
            options.EntityReplacements,
            [.. options.Registries]);

        var order = Assert.Single(model.Tables);
        var cols = order.Columns.ToDictionary(c => c.PropertyName, StringComparer.Ordinal);

        // Required navigation: non-nullable C# props stay NOT NULL, nullable prop stays NULL
        Assert.Equal("billing_address_city", cols["BillingAddress.City"].ColumnName);
        Assert.False(cols["BillingAddress.City"].IsNullable);
        Assert.Equal(100, cols["BillingAddress.City"].MaxLength);

        Assert.Equal("billing_address_zip_code", cols["BillingAddress.ZipCode"].ColumnName);
        Assert.False(cols["BillingAddress.ZipCode"].IsNullable);

        Assert.Equal("billing_address_note", cols["BillingAddress.Note"].ColumnName);
        Assert.True(cols["BillingAddress.Note"].IsNullable);
        Assert.Equal(200, cols["BillingAddress.Note"].MaxLength); // inherited ConfigureProperties<string>

        // Ignored owned property is excluded
        Assert.DoesNotContain("BillingAddress.DisplayLine", cols.Keys);
        Assert.DoesNotContain("ShippingAddress.DisplayLine", cols.Keys);

        // Optional navigation: all columns default NULL, custom column name honored, nested OwnsOne propagated
        Assert.Equal("ship_city", cols["ShippingAddress.City"].ColumnName);
        Assert.True(cols["ShippingAddress.City"].IsNullable);

        Assert.Equal("shipping_address_zip_code", cols["ShippingAddress.ZipCode"].ColumnName);
        Assert.True(cols["ShippingAddress.ZipCode"].IsNullable);

        Assert.Equal("shipping_address_coordinates_latitude", cols["ShippingAddress.Coordinates.Latitude"].ColumnName);
        Assert.True(cols["ShippingAddress.Coordinates.Latitude"].IsNullable);
        Assert.Equal("numeric(9,6)", cols["ShippingAddress.Coordinates.Latitude"].SqlType);

        // Index on owned property
        var zipIx = Assert.Single(order.Indexes);
        Assert.Equal("ix_orders_billing_zip", zipIx.Name);
        Assert.Equal(["billing_address_zip_code"], zipIx.Keys.Select(k => k.ColumnName));

        // SQL generation emits all owned columns and index cleanly
        var diff = StandaloneSchemaDiffer.GenerateDiff(model, null, SqlDialect.PostgreSql, interactiveRenamePrompt: false);
        Assert.Contains("\"billing_address_city\" character varying(100) NOT NULL", diff.SqlScript);
        Assert.Contains("\"ship_city\" character varying(100) NULL", diff.SqlScript);
        Assert.Contains("\"shipping_address_coordinates_latitude\" numeric(9,6) NULL", diff.SqlScript);
        Assert.Contains("\"ix_orders_billing_zip\"", diff.SqlScript);
    }

    private sealed class InvalidOptionalOwnedRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Entity<Order>(b =>
            {
                b.ToTable("orders");
                b.OwnsOne(x => x.ShippingAddress, a =>
                {
                    a.Property(x => x.City).IsRequired();
                });
            });
        }
    }

    private sealed class InvalidOptionalOwnedOrderConfig : IEntityConfiguration<Order>
    {
        public void Configure(EntityBuilder<Order> eb)
        {
            eb.ToTable("orders");
            eb.OwnsOne(x => x.ShippingAddress, a => a.Property(p => p.City).IsRequired());
        }
    }

    [Fact]
    public void OptionalOwnedNavigation_WithExplicitIsRequired_ThrowsInFinalizer_AndErrorsInDoctor()
    {
        var registry = new InvalidOptionalOwnedRegistry();

        var ex = Assert.Throws<InvalidOperationException>(() =>
            SchemaScanner.ScanRegistry(
                registry,
                SqlDialect.PostgreSql,
                SqlIdentifierCase.LowerSnakeCase,
                [registry]));

        Assert.Contains("ShippingAddress.City", ex.Message);
        Assert.Contains("must be nullable", ex.Message);

        var optionsBuilder = new DbMigratorOptionsBuilder();
        optionsBuilder
            .UsePostgreSql()
            .AddRegistry<InvalidOptionalOwnedRegistry>();
        var options = optionsBuilder.Build();
        var dialect = MigrationDialectRegistry.Get(options);
        var validator = new DoctorEntityValidator(options, dialect);

        var tableDef = SchemaScanner.BuildSingleTableDefinition(
            typeof(Order),
            MappedEntityRegistration.Create<Order>(new InvalidOptionalOwnedOrderConfig()),
            null,
            options.Dialect,
            options.IdentifierCase,
            options.PropertyConventions,
            options.SqlExpressionOptions);

        var items = new List<DoctorCheckItem>();
        validator.ValidateTable(
            tableDef,
            new Dictionary<Type, (string, TableDefinition)> { [typeof(Order)] = (nameof(InvalidOptionalOwnedRegistry), tableDef) },
            new Dictionary<string, PostgresEnumSchema>(),
            items);

        Assert.Contains(items, i =>
            i.Severity == DoctorSeverity.Error &&
            i.Message.Contains("ShippingAddress.City") &&
            i.Message.Contains("must be nullable"));
    }

    private sealed class TestOwnsOneDbContext(DbContextOptions<TestOwnsOneDbContext> options, DbMigratorModel model)
        : DbContext(options)
    {
        public DbSet<Order> Orders => Set<Order>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ApplyDatabaseModelForPostgreSql(model);
        }
    }

    [Fact]
    public void EfCoreModelBridge_AppliesOwnsOne_NestedOwned_AndOwnedIndexes()
    {
        var registry = new OrderRegistry();
        var model = SchemaScanner.ScanRegistries(
            SqlDialect.PostgreSql,
            SqlIdentifierCase.LowerSnakeCase,
            null,
            null,
            null,
            registry);

        var dbOptions = new DbContextOptionsBuilder<TestOwnsOneDbContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;

        using var db = new TestOwnsOneDbContext(dbOptions, model);
        var orderEntity = db.Model.FindEntityType(typeof(Order));
        Assert.NotNull(orderEntity);

        var billingNav = orderEntity.FindNavigation(nameof(Order.BillingAddress));
        Assert.NotNull(billingNav);
        Assert.True(billingNav.ForeignKey.IsOwnership);
        Assert.Equal("billing_address_city", billingNav.TargetEntityType.FindProperty(nameof(Address.City))?.GetColumnName());
        Assert.Contains(billingNav.TargetEntityType.GetIndexes(), ix => ix.GetDatabaseName() == "ix_orders_billing_zip");

        var shippingNav = orderEntity.FindNavigation(nameof(Order.ShippingAddress));
        Assert.NotNull(shippingNav);
        Assert.Equal("ship_city", shippingNav.TargetEntityType.FindProperty(nameof(Address.City))?.GetColumnName());

        var geoNav = shippingNav.TargetEntityType.FindNavigation(nameof(Address.Coordinates));
        Assert.NotNull(geoNav);
        Assert.Equal(
            "shipping_address_coordinates_latitude",
            geoNav.TargetEntityType.FindProperty(nameof(GeoPoint.Latitude))?.GetColumnName());
        Assert.False(geoNav.ForeignKey.IsRequiredDependent);
    }

    private sealed class LedgerAccount
    {
        public Guid Id { get; set; }
    }

    private sealed class LedgerTransfer
    {
        public Guid Id { get; set; }
        public Guid FromAccountId { get; set; }
        public Guid ToAccountId { get; set; }
    }

    private sealed class LedgerRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Entity<LedgerAccount>(b => b.ToTable("ledger_accounts"));
            registry.Entity<LedgerTransfer>(b =>
            {
                b.ToTable("ledger_transfers");
                b.HasForeignKey(x => x.FromAccountId)
                    .References<LedgerAccount>(a => a.Id)
                    .HasConstraintName("fk_transfer_from");
                b.HasForeignKey(x => x.ToAccountId)
                    .References<LedgerAccount>(a => a.Id)
                    .HasConstraintName("fk_transfer_to");
            });
        }
    }

    private sealed class LedgerDbContext(DbContextOptions<LedgerDbContext> options, DbMigratorModel model)
        : DbContext(options)
    {
        public DbSet<LedgerAccount> Accounts => Set<LedgerAccount>();
        public DbSet<LedgerTransfer> Transfers => Set<LedgerTransfer>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ApplyDatabaseModelForPostgreSql(model);
        }
    }

    [Fact]
    public void EfCoreModelBridge_MultipleForeignKeysToSamePrincipal_BothPreserved()
    {
        var model = SchemaScanner.ScanRegistries(
            SqlDialect.PostgreSql,
            SqlIdentifierCase.LowerSnakeCase,
            null,
            null,
            null,
            new LedgerRegistry());

        var dbOptions = new DbContextOptionsBuilder<LedgerDbContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;

        using var db = new LedgerDbContext(dbOptions, model);
        var transferEntity = db.Model.FindEntityType(typeof(LedgerTransfer));
        Assert.NotNull(transferEntity);

        var fkNames = transferEntity.GetForeignKeys().Select(fk => fk.GetConstraintName()).OrderBy(x => x).ToList();
        Assert.Equal(["fk_transfer_from", "fk_transfer_to"], fkNames);
    }

    private sealed class ExcludedTarget
    {
        public long Id { get; set; }
    }

    private sealed class OwnerWithIncludedIndexAndExcludedNav
    {
        public long Id { get; set; }
        public string Code { get; set; } = string.Empty;
        public string? Note { get; set; }
        public long ExcludedTargetId { get; set; }
        public ExcludedTarget? ExcludedTarget { get; set; }
    }

    private sealed class BridgeFeatureRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Entity<ExcludedTarget>(b => b.ToTable("excluded_targets").ExcludeFromMigrations());
            registry.Entity<OwnerWithIncludedIndexAndExcludedNav>(b =>
            {
                b.ToTable("owners");
                b.HasIndex(x => x.Code)
                    .HasDatabaseName("ix_owners_code")
                    .IncludeProperties(x => x.Note!);
            });
        }
    }

    private sealed class IncludedSubsetDbContext(DbContextOptions<IncludedSubsetDbContext> options, DbMigratorModel model)
        : DbContext(options)
    {
        public DbSet<OwnerWithIncludedIndexAndExcludedNav> Owners => Set<OwnerWithIncludedIndexAndExcludedNav>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ApplyDatabaseModelForPostgreSql(model, [typeof(OwnerWithIncludedIndexAndExcludedNav)]);
        }
    }

    [Fact]
    public void EfCoreModelBridge_WiresIncludedProperties_AndIgnoresNavigationsToExcludedTypes()
    {
        var model = SchemaScanner.ScanRegistries(
            SqlDialect.PostgreSql,
            SqlIdentifierCase.LowerSnakeCase,
            null,
            null,
            null,
            new BridgeFeatureRegistry());

        var dbOptions = new DbContextOptionsBuilder<IncludedSubsetDbContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;

        using var db = new IncludedSubsetDbContext(dbOptions, model);
        var entity = db.Model.FindEntityType(typeof(OwnerWithIncludedIndexAndExcludedNav));
        Assert.NotNull(entity);
        Assert.Null(db.Model.FindEntityType(typeof(ExcludedTarget)));
        Assert.Null(entity.FindNavigation(nameof(OwnerWithIncludedIndexAndExcludedNav.ExcludedTarget)));

        var ix = entity.GetIndexes().Single(i => i.GetDatabaseName() == "ix_owners_code");
        var includeProps = ix.FindAnnotation("Npgsql:IndexInclude")?.Value as string[];
        Assert.NotNull(includeProps);
        Assert.Contains(nameof(OwnerWithIncludedIndexAndExcludedNav.Note), includeProps);
    }
}
