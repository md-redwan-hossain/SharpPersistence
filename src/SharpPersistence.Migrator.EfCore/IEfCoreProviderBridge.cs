using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.EfCore;

internal interface IEfCoreProviderBridge
{
    void ConfigureIdentity(PropertyBuilder propertyBuilder, ColumnSchema column);
}
