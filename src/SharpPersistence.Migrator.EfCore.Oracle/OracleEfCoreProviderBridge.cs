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
            if (opts.StartValue < int.MinValue || opts.StartValue > int.MaxValue ||
                opts.IncrementBy < int.MinValue || opts.IncrementBy > int.MaxValue)
            {
                throw new NotSupportedException(
                    $"Oracle EF Core UseIdentityColumn supports Int32 seed/increment values only (column '{column.ColumnName}' requested StartValue={opts.StartValue}, IncrementBy={opts.IncrementBy}).");
            }

            propertyBuilder.UseIdentityColumn((int)opts.StartValue, (int)opts.IncrementBy);
            return;
        }

        propertyBuilder.UseIdentityColumn();
    }
}
