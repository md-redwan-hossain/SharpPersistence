using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using EntityWarden;

namespace EntityWarden.EfCore;

internal interface IEfCoreProviderBridge
{
    void ConfigureModel(ModelBuilder modelBuilder, EntityWardenModel schema) { }

    void ConfigureTable(EntityTypeBuilder entityBuilder, TableBuilder tableBuilder, TableSchema table) { }

    void ConfigureIdentity(PropertyBuilder propertyBuilder, ColumnSchema column);

    void ConfigureIndex(Microsoft.EntityFrameworkCore.Metadata.Builders.IndexBuilder indexBuilder, IndexSchema index) { }
}
