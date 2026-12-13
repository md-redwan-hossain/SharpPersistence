using System.Linq.Expressions;
using SharpPersistence;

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

    public override IOrderedProjectedEntityQuery<T> OrderBy<TKey>(Expression<Func<T, TKey>> keySelector) =>
        ThenBy(keySelector);

    public override IOrderedProjectedEntityQuery<T> OrderByDesc<TKey>(Expression<Func<T, TKey>> keySelector) =>
        ThenByDesc(keySelector);

    public IOrderedProjectedEntityQuery<T> ThenBy<TKey>(Expression<Func<T, TKey>> keySelector)
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        return new OrderedEntityProjectedQuery<T>(_orderedQuery.ThenBy(keySelector));
    }

    public IOrderedProjectedEntityQuery<T> ThenByDesc<TKey>(Expression<Func<T, TKey>> keySelector)
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        return new OrderedEntityProjectedQuery<T>(_orderedQuery.ThenByDescending(keySelector));
    }

    public IPaginatedEntityQuery<T> OffsetPaginate(int page, int limit)
    {
        var (skip, normalizedLimit) = SharpPersistence.Extensions.PaginationHelper.ComputeSkipAndLimit(page, limit);
        return new PaginatedEntityQuery<T>(_orderedQuery.Skip(skip).Take(normalizedLimit));
    }
}
