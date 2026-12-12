using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using SharpPersistence.Abstractions;

namespace SharpPersistence.EfCore.Internals;

internal class EntityQuery<T> : EntityQueryBase<T>, IEntityQuery<T>
    where T : class
{
    public EntityQuery(IQueryable<T> query, bool applyNoTracking = true)
        : base(applyNoTracking ? query.AsNoTracking() : query)
    {
    }

    protected override IProjectedEntityQuery<T> WithQuery(IQueryable<T> query) =>
        new EntityQuery<T>(query, applyNoTracking: false);

    protected override IOrderedProjectedEntityQuery<T> WithOrderedQuery(IOrderedQueryable<T> query) =>
        new OrderedEntityQuery<T>(query);

    public new IEntityQuery<T> Where(Expression<Func<T, bool>> condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        return new EntityQuery<T>(Query.Where(condition), applyNoTracking: false);
    }

    public new virtual IOrderedEntityQuery<T> OrderBy<TKey>(Expression<Func<T, TKey>> keySelector)
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        return new OrderedEntityQuery<T>(Query.OrderBy(keySelector));
    }

    public new virtual IOrderedEntityQuery<T> OrderByDesc<TKey>(Expression<Func<T, TKey>> keySelector)
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        return new OrderedEntityQuery<T>(Query.OrderByDescending(keySelector));
    }

    public IEntityQuery<T> EnableTracking() =>
        new EntityQuery<T>(Query.AsTracking(), applyNoTracking: false);

    public IEntityQuery<T> IgnoreQueryFilters() =>
        new EntityQuery<T>(Query.IgnoreQueryFilters(), applyNoTracking: false);

    public IEntityQuery<T> IgnoreQueryFilters(IReadOnlyCollection<string> filterKeys)
    {
        ArgumentNullException.ThrowIfNull(filterKeys);
        return new EntityQuery<T>(Query.IgnoreQueryFilters(filterKeys), applyNoTracking: false);
    }
}

internal sealed class OrderedEntityQuery<T> : EntityQuery<T>, IOrderedEntityQuery<T>
    where T : class
{
    private readonly IOrderedQueryable<T> _orderedQuery;

    public OrderedEntityQuery(IOrderedQueryable<T> query) : base(query, applyNoTracking: false)
    {
        _orderedQuery = query;
    }

    public override IOrderedEntityQuery<T> OrderBy<TKey>(Expression<Func<T, TKey>> keySelector) =>
        ThenBy(keySelector);

    public override IOrderedEntityQuery<T> OrderByDesc<TKey>(Expression<Func<T, TKey>> keySelector) =>
        ThenByDesc(keySelector);

    IOrderedProjectedEntityQuery<T> IProjectedEntityQuery<T>.OrderBy<TKey>(Expression<Func<T, TKey>> keySelector) =>
        ThenBy(keySelector);

    IOrderedProjectedEntityQuery<T> IProjectedEntityQuery<T>.OrderByDesc<TKey>(Expression<Func<T, TKey>> keySelector) =>
        ThenByDesc(keySelector);

    public IOrderedEntityQuery<T> ThenBy<TKey>(Expression<Func<T, TKey>> keySelector)
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        return new OrderedEntityQuery<T>(_orderedQuery.ThenBy(keySelector));
    }

    public IOrderedEntityQuery<T> ThenByDesc<TKey>(Expression<Func<T, TKey>> keySelector)
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        return new OrderedEntityQuery<T>(_orderedQuery.ThenByDescending(keySelector));
    }

    IOrderedProjectedEntityQuery<T> IOrderedProjectedEntityQuery<T>.ThenBy<TKey>(Expression<Func<T, TKey>> keySelector) =>
        ThenBy(keySelector);

    IOrderedProjectedEntityQuery<T> IOrderedProjectedEntityQuery<T>.ThenByDesc<TKey>(Expression<Func<T, TKey>> keySelector) =>
        ThenByDesc(keySelector);

    public IPaginatedEntityQuery<T> OffsetPaginate(int page, int limit)
    {
        var (skip, normalizedLimit) = SharpPersistence.Extensions.PaginationHelper.ComputeSkipAndLimit(page, limit);
        return new PaginatedEntityQuery<T>(_orderedQuery.Skip(skip).Take(normalizedLimit));
    }
}
