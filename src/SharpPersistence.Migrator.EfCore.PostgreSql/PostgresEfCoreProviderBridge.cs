using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.EfCore.PostgreSql;

internal sealed class PostgresEfCoreProviderBridge : IEfCoreProviderBridge
{
    public static PostgresEfCoreProviderBridge Instance { get; } = new();

    private PostgresEfCoreProviderBridge()
    {
    }

    public void ConfigureIdentity(PropertyBuilder propertyBuilder, ColumnSchema column)
    {
        if (column.IdentityStrategy == IdentityGenerationStrategy.Always)
        {
            propertyBuilder.UseIdentityAlwaysColumn();
        }
        else
        {
            propertyBuilder.UseIdentityByDefaultColumn();
        }

        if (column.IdentityOptions is { } options)
        {
            propertyBuilder.HasIdentityOptions(
                startValue: options.StartValue,
                incrementBy: options.IncrementBy,
                minValue: options.MinValue,
                maxValue: options.MaxValue,
                cyclic: options.Cyclic,
                numbersToCache: options.NumbersToCache);
        }
    }

    public void ConfigureIndex(IndexBuilder indexBuilder, IndexSchema index)
    {
        if (index.IncludedPropertyNames is { Count: > 0 })
        {
            indexBuilder.IncludeProperties([.. index.IncludedPropertyNames]);
        }

        if (index.AreNullsDistinct.HasValue)
        {
            indexBuilder.AreNullsDistinct(index.AreNullsDistinct.Value);
        }
    }
}
