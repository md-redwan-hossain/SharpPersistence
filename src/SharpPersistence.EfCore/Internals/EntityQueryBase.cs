using System.Linq.Expressions;
using System.Numerics;
using Microsoft.EntityFrameworkCore;
using SharpPersistence.Abstractions;

namespace SharpPersistence.EfCore.Internals;

/// <summary>
/// Shared base class for <see cref="EntityQuery{T}"/> and <see cref="EntityProjectedQuery{T}"/>
/// </summary>
internal abstract class EntityQueryBase<T> : IProjectedEntityQuery<T>
{
    protected readonly IQueryable<T> Query;

    protected EntityQueryBase(IQueryable<T> query)
    {
        Query = query;
    }

    protected abstract IProjectedEntityQuery<T> WithQuery(IQueryable<T> query);

    protected abstract IOrderedProjectedEntityQuery<T> WithOrderedQuery(IOrderedQueryable<T> query);

    public IProjectedEntityQuery<T> Where(Expression<Func<T, bool>> condition) =>
        WithQuery(Query.Where(condition));

    public IOrderedProjectedEntityQuery<T> OrderBy<TKey>(Expression<Func<T, TKey>> keySelector) =>
        WithOrderedQuery(Query.OrderBy(keySelector));

    public IOrderedProjectedEntityQuery<T> OrderByDesc<TKey>(Expression<Func<T, TKey>> keySelector) =>
        WithOrderedQuery(Query.OrderByDescending(keySelector));

    public IProjectedEntityQuery<T> OffsetPaginate(int page, int limit)
    {
        var (skip, normalizedLimit) = SharpPersistence.Extensions.PaginationHelper.ComputeSkipAndLimit(page, limit);
        return WithQuery(Query.Skip(skip).Take(normalizedLimit));
    }

    public IProjectedEntityQuery<TResult> Select<TResult>(Expression<Func<T, TResult>> selector)
    {
        return new EntityProjectedQuery<TResult>(Query.Select(selector));
    }

    public Task<T?> GetFirstOrDefaultAsync(CancellationToken cancellationToken = default)
    {
        return Query.FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<IList<T>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        return await Query.ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<long> GetCountAsync(CancellationToken cancellationToken = default)
    {
        return Query.LongCountAsync(cancellationToken);
    }

    public Task<bool> ExistsAsync(CancellationToken cancellationToken = default)
    {
        return Query.AnyAsync(cancellationToken);
    }

    public Task<bool> ExistsAsync(Expression<Func<T, bool>> condition, CancellationToken cancellationToken = default)
    {
        return Query.AnyAsync(condition, cancellationToken);
    }

    public Task<bool> EveryAsync(Expression<Func<T, bool>> condition, CancellationToken cancellationToken = default)
    {
        return Query.AllAsync(condition, cancellationToken);
    }

    public async Task<TNumber> SumAsync<TNumber>(
        Expression<Func<T, TNumber>> selector,
        CancellationToken cancellationToken = default)
        where TNumber : INumber<TNumber>
    {
        ArgumentNullException.ThrowIfNull(selector);

        if (typeof(TNumber) == typeof(decimal))
        {
            var res = await Query.SumAsync((Expression<Func<T, decimal>>)(object)selector, cancellationToken).ConfigureAwait(false);
            return (TNumber)(object)res;
        }

        if (typeof(TNumber) == typeof(int))
        {
            var res = await Query.SumAsync((Expression<Func<T, int>>)(object)selector, cancellationToken).ConfigureAwait(false);
            return (TNumber)(object)res;
        }

        if (typeof(TNumber) == typeof(long))
        {
            var res = await Query.SumAsync((Expression<Func<T, long>>)(object)selector, cancellationToken).ConfigureAwait(false);
            return (TNumber)(object)res;
        }

        if (typeof(TNumber) == typeof(double))
        {
            var res = await Query.SumAsync((Expression<Func<T, double>>)(object)selector, cancellationToken).ConfigureAwait(false);
            return (TNumber)(object)res;
        }

        if (typeof(TNumber) == typeof(float))
        {
            var res = await Query.SumAsync((Expression<Func<T, float>>)(object)selector, cancellationToken).ConfigureAwait(false);
            return (TNumber)(object)res;
        }

        if (typeof(TNumber) == typeof(byte) || typeof(TNumber) == typeof(sbyte) ||
            typeof(TNumber) == typeof(short) || typeof(TNumber) == typeof(ushort) ||
            typeof(TNumber) == typeof(uint))
        {
            var converted = Expression.Lambda<Func<T, long>>(
                Expression.Convert(selector.Body, typeof(long)),
                selector.Parameters);
            var longSum = await Query.SumAsync(converted, cancellationToken).ConfigureAwait(false);
            return TNumber.CreateChecked(longSum);
        }

        if (typeof(TNumber) == typeof(ulong))
        {
            var converted = Expression.Lambda<Func<T, decimal>>(
                Expression.Convert(selector.Body, typeof(decimal)),
                selector.Parameters);
            var decimalSum = await Query.SumAsync(converted, cancellationToken).ConfigureAwait(false);
            return TNumber.CreateChecked(decimalSum);
        }

        throw new NotSupportedException($"SumAsync is not supported for {typeof(TNumber).Name}.");
    }

    public Task<TResult> MinAsync<TResult>(
        Expression<Func<T, TResult>> selector,
        CancellationToken cancellationToken = default)
    {
        return Query.MinAsync(selector, cancellationToken);
    }

    public Task<TResult> MaxAsync<TResult>(
        Expression<Func<T, TResult>> selector,
        CancellationToken cancellationToken = default)
    {
        return Query.MaxAsync(selector, cancellationToken);
    }

    public Task<TResult?> MinOrNullAsync<TResult>(
        Expression<Func<T, TResult>> selector,
        CancellationToken cancellationToken = default)
        where TResult : struct
    {
        ArgumentNullException.ThrowIfNull(selector);

        var expr = Expression.Lambda<Func<T, TResult?>>(
            Expression.Convert(selector.Body, typeof(TResult?)),
            selector.Parameters);

        return Query.MinAsync(expr, cancellationToken);
    }

    public Task<TResult?> MinOrNullAsync<TResult>(
        Expression<Func<T, TResult?>> selector,
        CancellationToken cancellationToken = default)
        where TResult : struct
    {
        ArgumentNullException.ThrowIfNull(selector);
        return Query.MinAsync(selector, cancellationToken);
    }

    public Task<TResult?> MaxOrNullAsync<TResult>(
        Expression<Func<T, TResult>> selector,
        CancellationToken cancellationToken = default)
        where TResult : struct
    {
        ArgumentNullException.ThrowIfNull(selector);

        var expr = Expression.Lambda<Func<T, TResult?>>(
            Expression.Convert(selector.Body, typeof(TResult?)),
            selector.Parameters);

        return Query.MaxAsync(expr, cancellationToken);
    }

    public Task<TResult?> MaxOrNullAsync<TResult>(
        Expression<Func<T, TResult?>> selector,
        CancellationToken cancellationToken = default)
        where TResult : struct
    {
        ArgumentNullException.ThrowIfNull(selector);
        return Query.MaxAsync(selector, cancellationToken);
    }
}