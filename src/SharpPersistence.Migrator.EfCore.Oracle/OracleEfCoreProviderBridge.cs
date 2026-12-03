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
        if (column.IdentityOptions is { } opts &&
            (opts.StartValue != 1 || opts.IncrementBy != 1))
        {
            var seed = checked((int)opts.StartValue);
            var increment = checked((int)opts.IncrementBy);
            propertyBuilder.UseIdentityColumn(seed, increment);
            return;
        }

        propertyBuilder.UseIdentityColumn();
    }
}
