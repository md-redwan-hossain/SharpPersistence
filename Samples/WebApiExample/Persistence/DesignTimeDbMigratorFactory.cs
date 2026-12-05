using Npgsql;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Attributes;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Generated;
using WebApiExample.Entities;

[assembly: EntityRegistryRoot]

namespace WebApiExample.Persistence;

[EntityConfiguration<Category>]
public sealed class CategoryConfiguration : IEntityConfiguration<Category>
{
    public void Configure(EntityBuilder<Category> b)
    {
        b.ToTable("categories")
            .HasComment("Product catalog categories");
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

[EntityRegistry]
public sealed partial class WebApiExampleRegistry : IEntityRegistry
{
    public void Configure(IEntityRegistryBuilder registry)
    {
        registry.HasDefaultSchema("public");
    }
}

public sealed class DesignTimeDbMigratorFactory : IDesignTimeDbMigratorFactory
{
    public void Configure(DbMigratorOptionsBuilder options, string[] args)
    {
        options.UsePostgreSql(() => new NpgsqlConnection("Host=localhost;Database=webapi_example;Username=postgres;Password=postgres"))
            .UseNamingConvention(SqlIdentifierCase.LowerSnakeCase)
            .AddGeneratedEntityRegistries();
    }
}
