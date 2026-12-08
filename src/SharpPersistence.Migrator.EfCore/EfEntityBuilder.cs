using System.Linq.Expressions;
using SharpPersistence.Migrator.Builders;

namespace SharpPersistence.Migrator.EfCore;

/// <summary>
/// Configures EF Core runtime-only entity options that do not affect SQL DDL or migration snapshots.
/// </summary>
public readonly struct EfEntityBuilder<TEntity> where TEntity : class
{
    private readonly TableDefinition? _definition;

    internal EfEntityBuilder(TableDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        _definition = definition;
    }

    /// <summary>
    /// Configures the default EF Core LINQ query filter for <typeparamref name="TEntity"/>.
    /// Pass <see langword="null"/> to clear a previously configured filter.
    /// </summary>
    public EfEntityBuilder<TEntity> HasQueryFilter(Expression<Func<TEntity, bool>>? filter)
    {
        GetDefinition().QueryFilter = filter;
        return this;
    }

    /// <summary>
    /// Configures a named EF Core LINQ query filter for <typeparamref name="TEntity"/>.
    /// Pass <see langword="null"/> to clear a previously configured filter with the same key.
    /// </summary>
    public EfEntityBuilder<TEntity> HasQueryFilter(string filterKey, Expression<Func<TEntity, bool>>? filter)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filterKey);
        GetDefinition().NamedQueryFilters[filterKey] = filter;
        return this;
    }

    private TableDefinition GetDefinition() =>
        _definition ?? throw new InvalidOperationException(
            $"Cannot configure an uninitialized {nameof(EfEntityBuilder<TEntity>)}. Access it through EntityBuilder<TEntity>.Ef.");
}
