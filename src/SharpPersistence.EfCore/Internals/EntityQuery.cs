using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using SharpPersistence.Abstractions;

namespace SharpPersistence.EfCore.Internals;

internal sealed class EntityQuery<T> : EntityQueryBase<T>, IEntityQuery<T>
    where T : class
{
    public EntityQuery(IQueryable<T> query) : base(query.AsNoTracking())
    {
    }

    public new IEntityQuery<T> Where(Expression<Func<T, bool>> condition)
    {
        base.Where(condition);
        return this;
    }

    public new IEntityQuery<T> OrderBy<TKey>(Expression<Func<T, TKey>> keySelector)
    {
        base.OrderBy(keySelector);
        return this;
    }

    public new IEntityQuery<T> OrderByDesc<TKey>(Expression<Func<T, TKey>> keySelector)
    {
        base.OrderByDesc(keySelector);
        return this;
    }

    public new IEntityQuery<T> OffsetPaginate(int page, int limit)
    {
        base.OffsetPaginate(page, limit);
        return this;
    }

    public IEntityQuery<T> EnableTracking()
    {
        Query = Query.AsTracking();
        return this;
    }

    public IEntityQuery<T> IgnoreQueryFilters()
    {
        Query = Query.IgnoreQueryFilters();
        return this;
    }

    public IEntityQuery<T> IgnoreQueryFilters(IReadOnlyCollection<string> filterKeys)
    {
        Query = Query.IgnoreQueryFilters(filterKeys);
        return this;
    }
}
