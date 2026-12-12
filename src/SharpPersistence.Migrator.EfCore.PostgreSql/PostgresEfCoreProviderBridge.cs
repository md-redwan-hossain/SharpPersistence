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

    public void ConfigureModel(ModelBuilder modelBuilder, DbMigratorModel schema)
    {
        if (schema.Extensions is { Count: > 0 })
        {
            foreach (var ext in schema.Extensions)
            {
                if (string.IsNullOrWhiteSpace(ext.Schema))
                {
                    modelBuilder.HasPostgresExtension(ext.Name);
                }
                else
                {
                    modelBuilder.HasPostgresExtension(ext.Schema, ext.Name, null);
                }
            }
        }

        if (schema.Enums is { Count: > 0 })
        {
            foreach (var pgEnum in schema.Enums)
            {
                modelBuilder.HasPostgresEnum(pgEnum.Schema, pgEnum.Name, [.. pgEnum.Labels]);
            }
        }
    }

    public void ConfigureTable(EntityTypeBuilder entityBuilder, TableBuilder tableBuilder, TableSchema table)
    {
        if (table.IsUnlogged)
        {
            entityBuilder.IsUnlogged();
        }

        if (table.StorageParameters is { Count: > 0 })
        {
            foreach (var (paramName, rawVal) in table.StorageParameters)
            {
                ApplyStorageParameter(
                    rawVal,
                    val => entityBuilder.HasStorageParameter(paramName, val),
                    val => entityBuilder.HasStorageParameter(paramName, val),
                    val => entityBuilder.HasStorageParameter(paramName, val),
                    val => entityBuilder.HasStorageParameter(paramName, val),
                    val => entityBuilder.HasStorageParameter(paramName, val));
            }
        }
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
                ApplyStorageParameter(
                    rawVal,
                    val => indexBuilder.HasStorageParameter(paramName, val),
                    val => indexBuilder.HasStorageParameter(paramName, val),
                    val => indexBuilder.HasStorageParameter(paramName, val),
                    val => indexBuilder.HasStorageParameter(paramName, val),
                    val => indexBuilder.HasStorageParameter(paramName, val));
            }
        }
    }

    private static void ApplyStorageParameter(
        string rawVal,
        Action<bool> setBool,
        Action<int> setInt,
        Action<long> setLong,
        Action<double> setDouble,
        Action<string> setString)
    {
        if (bool.TryParse(rawVal, out var boolVal))
        {
            setBool(boolVal);
        }
        else if (int.TryParse(rawVal, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var intVal))
        {
            setInt(intVal);
        }
        else if (long.TryParse(rawVal, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var longVal))
        {
            setLong(longVal);
        }
        else if (double.TryParse(rawVal, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var doubleVal))
        {
            setDouble(doubleVal);
        }
        else
        {
            setString(rawVal);
        }
    }
}
