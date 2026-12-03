using System.Globalization;
using System.Linq.Expressions;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.PostgreSql;

public static class PostgreSqlIndexBuilderExtensions
{
    public static TBuilder HasMethod<TBuilder>(
        this IndexBuilderBase<TBuilder> builder,
        PostgresIndexMethod method)
        where TBuilder : IndexBuilderBase<TBuilder> =>
        builder.HasMethod(method.ToSqlName());

    public static TBuilder HasOperator<TBuilder>(
        this IndexBuilderBase<TBuilder> builder,
        string operatorClass)
        where TBuilder : IndexBuilderBase<TBuilder>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorClass);
        if (builder.Definition.FunctionalKeys is { Count: > 0 } functionalKeys)
        {
            if (functionalKeys.Count != 1)
            {
                throw new InvalidOperationException(
                    "Configure per-key operators via ix.Column(...).HasOperator(...) or ix.Expression(...).HasOperator(...) on composite functional indexes.");
            }

            functionalKeys[0].OperatorClass = operatorClass.Trim();
            return (TBuilder)builder;
        }

        if (builder.Definition.PropertyNames.Count != 1)
        {
            throw new InvalidOperationException(
                "Use HasOperator(k => k.Property, operatorClass) or HasOperator(propertyName, operatorClass) when configuring operators on a composite index.");
        }

        builder.Definition.OperatorsByProperty ??= new Dictionary<string, string>(StringComparer.Ordinal);
        builder.Definition.OperatorsByProperty[builder.Definition.PropertyNames[0]] = operatorClass.Trim();
        return (TBuilder)builder;
    }

    public static IndexBuilder HasOperator(
        this IndexBuilder builder,
        string propertyName,
        string operatorClass)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(propertyName);
        if (!builder.Definition.PropertyNames.Contains(propertyName, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                $"Property '{propertyName}' is not part of the index columns ({string.Join(", ", builder.Definition.PropertyNames)}).");
        }

        builder.Definition.OperatorsByProperty ??= new Dictionary<string, string>(StringComparer.Ordinal);
        builder.Definition.OperatorsByProperty[propertyName] = operatorClass;
        return builder;
    }

    public static IndexBuilder<TEntity, TKey> HasOperator<TEntity, TKey>(
        this IndexBuilder<TEntity, TKey> builder,
        Expression<Func<TKey, object?>> keyPropertyExpression,
        string operatorClass)
        where TEntity : class
    {
        var propName = ExpressionHelper.ExtractSinglePropertyName(keyPropertyExpression);
        if (!builder.Definition.PropertyNames.Contains(propName, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                $"Property '{propName}' is not part of the index columns ({string.Join(", ", builder.Definition.PropertyNames)}).");
        }

        builder.Definition.OperatorsByProperty ??= new Dictionary<string, string>(StringComparer.Ordinal);
        builder.Definition.OperatorsByProperty[propName] = operatorClass;
        return builder;
    }

    public static TBuilder UseTablespace<TBuilder>(
        this IndexBuilderBase<TBuilder> builder,
        string? tablespace)
        where TBuilder : IndexBuilderBase<TBuilder>
    {
        builder.Definition.Tablespace = string.IsNullOrWhiteSpace(tablespace) ? null : tablespace.Trim();
        return (TBuilder)builder;
    }

    public static TBuilder HasStorageParameter<TBuilder>(
        this IndexBuilderBase<TBuilder> builder,
        PostgresIndexStorageParameter parameter,
        object value)
        where TBuilder : IndexBuilderBase<TBuilder> =>
        builder.HasStorageParameter(parameter.ToSqlName(), value);

    public static TBuilder HasStorageParameter<TBuilder>(
        this IndexBuilderBase<TBuilder> builder,
        string name,
        object value)
        where TBuilder : IndexBuilderBase<TBuilder>
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Index storage parameter name cannot be empty.", nameof(name));
        }

        ArgumentNullException.ThrowIfNull(value);

        var formatted = value switch
        {
            bool b => b ? "true" : "false",
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty
        };

        builder.Definition.StorageParameters ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        builder.Definition.StorageParameters[name.Trim()] = formatted;
        return (TBuilder)builder;
    }

    public static TBuilder IsCreatedConcurrently<TBuilder>(
        this IndexBuilderBase<TBuilder> builder,
        bool concurrent = true)
        where TBuilder : IndexBuilderBase<TBuilder>
    {
        builder.Definition.IsCreatedConcurrently = concurrent;
        return (TBuilder)builder;
    }

    public static TBuilder IsDroppedConcurrently<TBuilder>(
        this IndexBuilderBase<TBuilder> builder,
        bool concurrent = true)
        where TBuilder : IndexBuilderBase<TBuilder>
    {
        builder.Definition.IsDroppedConcurrently = concurrent;
        return (TBuilder)builder;
    }

    public static TBuilder AreNullsDistinct<TBuilder>(
        this IndexBuilderBase<TBuilder> builder,
        bool nullsDistinct = true)
        where TBuilder : IndexBuilderBase<TBuilder>
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Definition.AreNullsDistinct = nullsDistinct ? null : false;
        return (TBuilder)builder;
    }

    public static TBuilder HasFilter<TBuilder>(
        this IndexBuilderBase<TBuilder> builder,
        string? filterSql)
        where TBuilder : IndexBuilderBase<TBuilder>
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Definition.FilterSql = string.IsNullOrWhiteSpace(filterSql) ? null : filterSql.Trim();
        builder.Definition.FilterRenderer = null;
        return (TBuilder)builder;
    }

    public static IndexBuilder<TEntity, TKey> HasFilter<TEntity, TKey>(
        this IndexBuilder<TEntity, TKey> builder,
        Func<ISqlPredicateBuilder<TEntity>, SqlPredicate> predicate)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        ApplyFilterPredicate(builder.Definition, predicate);
        return builder;
    }

    public static FunctionalIndexBuilder<TEntity> HasFilter<TEntity>(
        this FunctionalIndexBuilder<TEntity> builder,
        Func<ISqlPredicateBuilder<TEntity>, SqlPredicate> predicate)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        ApplyFilterPredicate(builder.Definition, predicate);
        return builder;
    }

    private static void ApplyFilterPredicate<TEntity>(
        IndexDefinition definition,
        Func<ISqlPredicateBuilder<TEntity>, SqlPredicate> predicate)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(predicate);
        definition.FilterSql = null;
        definition.FilterRenderer = (dialect, identifierCase, delimitIdentifiers, nestedSeparator, resolveColumnName) =>
        {
            ISqlPredicateBuilder<TEntity> exprBuilder = SqlExpressionBuilderFactory.Create<TEntity>(
                dialect,
                identifierCase,
                delimitIdentifiers,
                nestedSeparator,
                resolveColumnName);

            var result = predicate(exprBuilder)
                ?? throw new InvalidOperationException(
                    $"Index filter on entity '{typeof(TEntity).Name}' returned null.");
            return result.ToString();
        };
    }
}