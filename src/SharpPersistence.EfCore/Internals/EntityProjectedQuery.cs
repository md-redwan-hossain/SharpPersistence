using System.Linq.Expressions;
using SharpPersistence.Abstractions;

namespace SharpPersistence.EfCore.Internals;

internal class EntityProjectedQuery<T>(IQueryable<T> query) : EntityQueryBase<T>(query)
{
    protected override IProjectedEntityQuery<T> WithQuery(IQueryable<T> query) =>
        new EntityProjectedQuery<T>(query);

    protected override IOrderedProjectedEntityQuery<T> WithOrderedQuery(IOrderedQueryable<T> query) =>
        new OrderedEntityProjectedQuery<T>(query);
}

internal sealed class OrderedEntityProjectedQuery<T>(IOrderedQueryable<T> query)
    : EntityProjectedQuery<T>(query), IOrderedProjectedEntityQuery<T>
{
    private readonly IOrderedQueryable<T> _orderedQuery = query;

    public IOrderedProjectedEntityQuery<T> ThenBy<TKey>(Expression<Func<T, TKey>> keySelector) =>
        new OrderedEntityProjectedQuery<T>(_orderedQuery.ThenBy(keySelector));

    public IOrderedProjectedEntityQuery<T> ThenByDesc<TKey>(Expression<Func<T, TKey>> keySelector) =>
        new OrderedEntityProjectedQuery<T>(_orderedQuery.ThenByDescending(keySelector));
}
