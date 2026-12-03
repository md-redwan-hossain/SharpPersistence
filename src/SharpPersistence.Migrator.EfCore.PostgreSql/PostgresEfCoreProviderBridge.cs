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

        if (!string.IsNullOrWhiteSpace(index.Method))
        {
            indexBuilder.HasMethod(index.Method);
        }

        if (index.Keys.Any(static k => !string.IsNullOrWhiteSpace(k.OperatorClass)))
        {
            var ops = index.Keys.Select(static k => k.OperatorClass ?? string.Empty).ToArray();
            indexBuilder.HasOperators(ops);
        }

        if (index.StorageParameters is { Count: > 0 })
        {
            foreach (var (paramName, rawVal) in index.StorageParameters)
            {
                if (bool.TryParse(rawVal, out var boolVal))
                {
                    indexBuilder.HasStorageParameter(paramName, boolVal);
                }
                else if (int.TryParse(rawVal, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var intVal))
                {
                    indexBuilder.HasStorageParameter(paramName, intVal);
                }
                else if (double.TryParse(rawVal, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var doubleVal))
                {
                    indexBuilder.HasStorageParameter(paramName, doubleVal);
                }
                else
                {
                    indexBuilder.HasStorageParameter(paramName, rawVal);
                }
            }
        }
    }
}
