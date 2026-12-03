using SharpPersistence.Enums;

namespace SharpPersistence.Migrator.Configuration;

public sealed class TableNameContext
{
    internal TableNameContext(
        Type entityType,
        string currentTableName,
        string? schemaName,
        SqlIdentifierCase namingConvention)
    {
        EntityType = entityType;
        CurrentTableName = currentTableName;
        SchemaName = schemaName;
        NamingConvention = namingConvention;
    }

    public Type EntityType { get; }
    public string CurrentTableName { get; }
    public string? SchemaName { get; }
    public SqlIdentifierCase NamingConvention { get; }

    public bool SatisfiesType<T>() => typeof(T).IsAssignableFrom(EntityType);

    public bool SatisfiesType(Type type) => SatisfiesTypeCore(EntityType, type);

    internal static bool SatisfiesTypeCore(Type entityType, Type type)
    {
        ArgumentNullException.ThrowIfNull(type);

        if (!type.IsGenericTypeDefinition)
        {
            return type.IsAssignableFrom(entityType);
        }

        if (type.IsInterface)
        {
            return entityType.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == type);
        }

        for (var current = entityType; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == type)
            {
                return true;
            }
        }

        return false;
    }
}
