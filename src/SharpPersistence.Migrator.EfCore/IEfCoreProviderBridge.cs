using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.EfCore;

internal interface IEfCoreProviderBridge
{
    void ConfigureModel(ModelBuilder modelBuilder, DbMigratorModel schema) { }

    void ConfigureTable(EntityTypeBuilder entityBuilder, TableBuilder tableBuilder, TableSchema table) { }

    void ConfigureIdentity(PropertyBuilder propertyBuilder, ColumnSchema column);

    void ConfigureIndex(IndexBuilder indexBuilder, IndexSchema index) { }
}
