using Npgsql;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Attributes;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Generated;
using Testcontainers.PostgreSql;
using WebApiExample.Entities;

namespace WebApiExample.Persistence;

[EntityConfiguration<Category>]
public sealed class CategoryConfiguration : IEntityConfiguration<Category>
{
    public void Configure(EntityBuilder<Category> b)
    {
        b.ToTable("categories")
            .HasComment("Product catalog categories");

        b.Property(x => x.Id).UseIdentityAlwaysColumn();

        b.Property(x => x.Name)
            .HasMaxLength(120)
            .HasComment("Unique category display name");
        b.Property(x => x.Description)
            .HasMaxLength(500);
        b.HasIndex(x => x.Name)
            .IsUnique()
            .HasDatabaseName("ux_categories_name");
    }
}

[EntityConfiguration<Product>]
public sealed class ProductConfiguration : IEntityConfiguration<Product>
{
    public void Configure(EntityBuilder<Product> b)
    {
        b.Property(x => x.Id).UseIdentityAlwaysColumn();

        b.ToTable("products")
            .HasComment("Catalog products linked to categories");
        b.Property(x => x.Name)
            .HasMaxLength(200);
        b.Property(x => x.Sku)
            .HasMaxLength(64)
            .HasComment("Unique stock keeping unit");
        b.Property(x => x.Price)
            .HasPrecision(18, 2);
        b.HasIndex(x => x.Sku)
            .IsUnique()
            .HasDatabaseName("ux_products_sku");
        b.HasIndex(x => x.CategoryId)
            .HasDatabaseName("ix_products_category_id");
        b.HasForeignKey(x => x.CategoryId)
            .References<Category>(c => c.Id)
            .OnDelete(DbReferentialAction.Restrict);
        b.HasCheckConstraint("ck_products_price_non_negative", expr => expr.Column(x => x.Price).GreaterThanOrEqual(0m));
        b.HasCheckConstraint("ck_products_stock_non_negative", expr => expr.Column(x => x.StockQuantity).GreaterThanOrEqual(0));
    }
}

public sealed class DesignTimeDbMigratorFactory : IDesignTimeDbMigratorFactory, IAsyncDisposable
{
    private PostgreSqlContainer? _pgContainer;

    public async ValueTask ConfigureAsync(
        DbMigratorOptionsBuilder options,
        string[] args,
        CancellationToken cancellationToken = default)
    {
        _pgContainer = new PostgreSqlBuilder("postgres:18")
            .WithDatabase("webapi_example")
            .WithUsername("postgres")
            .WithPassword("postgres")
            .WithVolumeMount("sharp-persistence-pg-db-data", "/var/lib/postgresql")
            .WithPortBinding(5495, 5432)
            .WithReuse(true)
            .Build();

        await _pgContainer.StartAsync(cancellationToken).ConfigureAwait(false);

        var connectionString = _pgContainer.GetConnectionString();

        options.UsePostgreSql(() => new NpgsqlConnection(connectionString))
            .UseNamingConvention(SqlIdentifierCase.LowerSnakeCase)
             .AllowMigrationUndoIf(x => true)
            .AddGeneratedEntityRegistries();
    }

    public async ValueTask DisposeAsync()
    {
        if (_pgContainer is not null)
        {
            await _pgContainer.DisposeAsync().ConfigureAwait(false);
        }
    }
}
