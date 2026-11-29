using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using SharpPersistence.Abstractions;

namespace SharpPersistence.EfCore.Internals;

internal class EntityQuery<T> : EntityQueryBase<T>, IEntityQuery<T>
    where T : class
{
    public EntityQuery(IQueryable<T> query) : base(query.AsNoTracking())
    {
    }

    protected EntityQuery(IQueryable<T> query, bool _) : base(query)
    {
    }

    protected override IProjectedEntityQuery<T> WithQuery(IQueryable<T> query) =>
        new EntityQuery<T>(query, false);

    protected override IOrderedProjectedEntityQuery<T> WithOrderedQuery(IOrderedQueryable<T> query) =>
        new OrderedEntityQuery<T>(query);

    public new IEntityQuery<T> Where(Expression<Func<T, bool>> condition) =>
        new EntityQuery<T>(Query.Where(condition), false);

    public new IOrderedEntityQuery<T> OrderBy<TKey>(Expression<Func<T, TKey>> keySelector) =>
        new OrderedEntityQuery<T>(Query.OrderBy(keySelector));

    public new IOrderedEntityQuery<T> OrderByDesc<TKey>(Expression<Func<T, TKey>> keySelector) =>
        new OrderedEntityQuery<T>(Query.OrderByDescending(keySelector));

    public new IEntityQuery<T> OffsetPaginate(int page, int limit) =>
        (IEntityQuery<T>)base.OffsetPaginate(page, limit);

    public IEntityQuery<T> EnableTracking() =>
        new EntityQuery<T>(Query.AsTracking(), false);

    public IEntityQuery<T> IgnoreQueryFilters() =>
        new EntityQuery<T>(Query.IgnoreQueryFilters(), false);

    public IEntityQuery<T> IgnoreQueryFilters(IReadOnlyCollection<string> filterKeys) =>
        new EntityQuery<T>(Query.IgnoreQueryFilters(filterKeys), false);
}

internal sealed class OrderedEntityQuery<T> : EntityQuery<T>, IOrderedEntityQuery<T>
    where T : class
{
    private readonly IOrderedQueryable<T> _orderedQuery;

    public OrderedEntityQuery(IOrderedQueryable<T> query) : base(query, false)
    {
        _orderedQuery = query;
    }

    public IOrderedEntityQuery<T> ThenBy<TKey>(Expression<Func<T, TKey>> keySelector) =>
        new OrderedEntityQuery<T>(_orderedQuery.ThenBy(keySelector));

    public IOrderedEntityQuery<T> ThenByDesc<TKey>(Expression<Func<T, TKey>> keySelector) =>
        new OrderedEntityQuery<T>(_orderedQuery.ThenByDescending(keySelector));

    IOrderedProjectedEntityQuery<T> IOrderedProjectedEntityQuery<T>.ThenBy<TKey>(Expression<Func<T, TKey>> keySelector) =>
        ThenBy(keySelector);

    IOrderedProjectedEntityQuery<T> IOrderedProjectedEntityQuery<T>.ThenByDesc<TKey>(Expression<Func<T, TKey>> keySelector) =>
        ThenByDesc(keySelector);
}
