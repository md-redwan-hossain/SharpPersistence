using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.EfCore.Oracle;

internal sealed class OracleEfCoreProviderBridge : IEfCoreProviderBridge
{
    public static OracleEfCoreProviderBridge Instance { get; } = new();

    private OracleEfCoreProviderBridge()
    {
    }

    public void ConfigureIdentity(PropertyBuilder propertyBuilder, ColumnSchema column)
    {
        propertyBuilder.UseIdentityColumn();
    }
}
