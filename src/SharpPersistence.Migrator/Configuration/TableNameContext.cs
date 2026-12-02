using SharpPersistence.Enums;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Configuration;

public sealed class TableNameContext
{
    internal TableNameContext(
        Type entityType,
        string currentTableName,
        string? schemaName,
        SqlIdentifierCase identifierCase)
    {
        EntityType = entityType;
        CurrentTableName = currentTableName;
        SchemaName = schemaName;
        IdentifierCase = identifierCase;
    }

    public Type EntityType { get; }
    public string CurrentTableName { get; }
    public string? SchemaName { get; }
    public SqlIdentifierCase IdentifierCase { get; }

    public bool SatisfiesType<T>() => typeof(T).IsAssignableFrom(EntityType);

    public bool SatisfiesType(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);

        if (!type.IsGenericTypeDefinition)
        {
            return type.IsAssignableFrom(EntityType);
        }

        if (type.IsInterface)
        {
            return EntityType.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == type);
        }

        for (var current = EntityType; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == type)
            {
                return true;
            }
        }

        return false;
    }

    public string TransformCase(string identifier) =>
        NamingFormatter.Format(identifier, IdentifierCase);
}
