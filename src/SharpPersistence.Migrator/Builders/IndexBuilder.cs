using System.Linq.Expressions;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Builders;

public abstract class IndexBuilderBase<TBuilder>
    where TBuilder : IndexBuilderBase<TBuilder>
{
    internal IndexDefinition Definition { get; }

    internal IndexBuilderBase(IndexDefinition definition)
    {
        Definition = definition;
    }

    private TBuilder Self => (TBuilder)this;

    public TBuilder HasDatabaseName(string indexName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(indexName);
        Definition.IndexName = indexName.Trim();
        return Self;
    }

    public TBuilder IsUnique(bool unique = true)
    {
        Definition.IsUnique = unique;
        return Self;
    }

    public TBuilder HasFilter(string? filterSql)
    {
        Definition.FilterSql = string.IsNullOrWhiteSpace(filterSql) ? null : filterSql.Trim();
        Definition.FilterRenderer = null;
        return Self;
    }

    public TBuilder IsDescending(params bool[] descending)
    {
        Definition.IsDescending = descending.Length == 0 ? [true] : [.. descending];
        return Self;
    }

    public TBuilder HasMethod(string? method)
    {
        Definition.Method = method;
        return Self;
    }
}

public sealed class IndexBuilder : IndexBuilderBase<IndexBuilder>
{
    internal IndexBuilder(IndexDefinition definition) : base(definition)
    {
    }

    public IndexBuilder IncludeProperties(params string[] propertyNames)
    {
        ArgumentNullException.ThrowIfNull(propertyNames);
        Definition.IncludedPropertyNames = [.. propertyNames];
        return this;
    }
}

public abstract class IndexBuilderBase<TEntity, TBuilder> : IndexBuilderBase<TBuilder>
    where TEntity : class
    where TBuilder : IndexBuilderBase<TEntity, TBuilder>
{
    internal IndexBuilderBase(IndexDefinition definition) : base(definition)
    {
    }

    public TBuilder HasFilter(
        Func<ISqlPredicateBuilder<TEntity>, SqlPredicate> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        Definition.FilterSql = null;
        Definition.FilterRenderer = (dialect, identifierCase, delimitIdentifiers, nestedSeparator, resolveColumnName) =>
        {
            ISqlPredicateBuilder<TEntity> builder = SqlExpressionBuilderFactory.Create<TEntity>(
                dialect,
                identifierCase,
                delimitIdentifiers,
                nestedSeparator,
                resolveColumnName);

            var result = predicate(builder)
                ?? throw new InvalidOperationException(
                    $"Index filter on entity '{typeof(TEntity).Name}' returned null.");
            return result.ToString();
        };
        return (TBuilder)this;
    }

    public TBuilder IncludeProperties(Expression<Func<TEntity, object?>> includeExpression)
    {
        Definition.IncludedPropertyNames = [.. ExpressionHelper.ExtractPropertyNames(includeExpression)];
        return (TBuilder)this;
    }
}

public sealed class IndexBuilder<TEntity, TKey> : IndexBuilderBase<TEntity, IndexBuilder<TEntity, TKey>>
    where TEntity : class
{
    internal IndexBuilder(IndexDefinition definition) : base(definition)
    {
    }
}

public sealed class FunctionalIndexBuilder<TEntity> : IndexBuilderBase<TEntity, FunctionalIndexBuilder<TEntity>>
    where TEntity : class
{
    internal FunctionalIndexBuilder(IndexDefinition definition) : base(definition)
    {
    }
}

public sealed class IndexKeyItemBuilder
{
    private readonly IndexKeyDefinition _key;

    internal IndexKeyItemBuilder(IndexKeyDefinition key) => _key = key;

    public IndexKeyItemBuilder Descending(bool descending = true)
    {
        _key.IsDescending = descending;
        return this;
    }

    public IndexKeyItemBuilder HasOperator(string operatorClass)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorClass);
        _key.OperatorClass = operatorClass.Trim();
        return this;
    }
}

public sealed class IndexKeyBuilder<TEntity> where TEntity : class
{
    internal List<IndexKeyDefinition> Keys { get; } = [];

    public IndexKeyItemBuilder Column<TProp>(Expression<Func<TEntity, TProp>> propertyExpression)
    {
        ArgumentNullException.ThrowIfNull(propertyExpression);
        var propName = ExpressionHelper.ExtractSinglePropertyName(propertyExpression);
        var key = new IndexKeyDefinition { PropertyName = propName };
        Keys.Add(key);
        return new IndexKeyItemBuilder(key);
    }

    public IndexKeyItemBuilder Expression(Func<ISqlExpressionBuilder<TEntity>, SqlBuiltExpression> expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        var key = new IndexKeyDefinition
        {
            ExpressionRenderer = (dialect, identifierCase, delimitIdentifiers, nestedSeparator, resolveColumnName) =>
            {
                ISqlExpressionBuilder<TEntity> builder = SqlExpressionBuilderFactory.Create<TEntity>(
                    dialect,
                    identifierCase,
                    delimitIdentifiers,
                    nestedSeparator,
                    resolveColumnName);

                var result = expression(builder)
                    ?? throw new InvalidOperationException(
                        $"Functional index expression on entity '{typeof(TEntity).Name}' returned null.");
                return result.ToString();
            }
        };
        Keys.Add(key);
        return new IndexKeyItemBuilder(key);
    }
}
