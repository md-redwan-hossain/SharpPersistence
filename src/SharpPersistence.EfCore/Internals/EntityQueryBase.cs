using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using SharpPersistence.Abstractions;

namespace SharpPersistence.EfCore.Internals;

/// <summary>
/// Terminal query base implementing <see cref="IPaginatedEntityQuery{T}"/>.
/// </summary>
internal abstract class EntityTerminalQueryBase<T> : IPaginatedEntityQuery<T>
{
    protected readonly IQueryable<T> Query;

    protected EntityTerminalQueryBase(IQueryable<T> query)
    {
        Query = query;
    }

    IPaginatedEntityQuery<TResult> IPaginatedEntityQuery<T>.Select<TResult>(Expression<Func<T, TResult>> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return new PaginatedEntityQuery<TResult>(Query.Select(selector));
    }

    public Task<T?> GetFirstOrDefaultAsync(CancellationToken cancellationToken = default)
    {
        return Query.FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<(bool Found, T Value)> TryGetFirstAsync(CancellationToken cancellationToken = default)
    {
        var items = await Query.Take(1).ToListAsync(cancellationToken).ConfigureAwait(false);
        return items.Count > 0 ? (true, items[0]) : (false, default!);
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
        ArgumentNullException.ThrowIfNull(condition);
        return Query.AnyAsync(condition, cancellationToken);
    }

    public Task<bool> EveryAsync(Expression<Func<T, bool>> condition, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(condition);
        return Query.AllAsync(condition, cancellationToken);
    }

    public Task<int> SumAsync(
        Expression<Func<T, int>> selector,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return Query.SumAsync(selector, cancellationToken);
    }

    public Task<long> SumAsync(
        Expression<Func<T, long>> selector,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return Query.SumAsync(selector, cancellationToken);
    }

    public Task<decimal> SumAsync(
        Expression<Func<T, decimal>> selector,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return Query.SumAsync(selector, cancellationToken);
    }

    public Task<float> SumAsync(
        Expression<Func<T, float>> selector,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return Query.SumAsync(selector, cancellationToken);
    }

    public Task<double> SumAsync(
        Expression<Func<T, double>> selector,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return Query.SumAsync(selector, cancellationToken);
    }

    public async Task<int> SumAsync(
        Expression<Func<T, int?>> selector,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return await Query.SumAsync(selector, cancellationToken).ConfigureAwait(false) ?? 0;
    }

    public async Task<long> SumAsync(
        Expression<Func<T, long?>> selector,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return await Query.SumAsync(selector, cancellationToken).ConfigureAwait(false) ?? 0L;
    }

    public async Task<decimal> SumAsync(
        Expression<Func<T, decimal?>> selector,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return await Query.SumAsync(selector, cancellationToken).ConfigureAwait(false) ?? 0m;
    }

    public async Task<float> SumAsync(
        Expression<Func<T, float?>> selector,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return await Query.SumAsync(selector, cancellationToken).ConfigureAwait(false) ?? 0f;
    }

    public async Task<double> SumAsync(
        Expression<Func<T, double?>> selector,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return await Query.SumAsync(selector, cancellationToken).ConfigureAwait(false) ?? 0d;
    }

    public Task<TResult> MinAsync<TResult>(
        Expression<Func<T, TResult>> selector,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return Query.MinAsync(selector, cancellationToken);
    }

    public Task<TResult> MaxAsync<TResult>(
        Expression<Func<T, TResult>> selector,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selector);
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

/// <summary>
/// Paginated terminal query that only exposes projection and execution methods.
/// </summary>
internal sealed class PaginatedEntityQuery<T>(IQueryable<T> query) : EntityTerminalQueryBase<T>(query);

/// <summary>
/// Shared base class for <see cref="EntityQuery{T}"/> and <see cref="EntityProjectedQuery{T}"/>.
/// </summary>
internal abstract class EntityQueryBase<T> : EntityTerminalQueryBase<T>, IProjectedEntityQuery<T>
{
    protected EntityQueryBase(IQueryable<T> query) : base(query)
    {
    }

    protected abstract IProjectedEntityQuery<T> WithQuery(IQueryable<T> query);

    protected abstract IOrderedProjectedEntityQuery<T> WithOrderedQuery(IOrderedQueryable<T> query);

    public IProjectedEntityQuery<T> Where(Expression<Func<T, bool>> condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        return WithQuery(Query.Where(condition));
    }

    public virtual IOrderedProjectedEntityQuery<T> OrderBy<TKey>(Expression<Func<T, TKey>> keySelector)
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        return WithOrderedQuery(Query.OrderBy(keySelector));
    }

    public virtual IOrderedProjectedEntityQuery<T> OrderByDesc<TKey>(Expression<Func<T, TKey>> keySelector)
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        return WithOrderedQuery(Query.OrderByDescending(keySelector));
    }

    public IProjectedEntityQuery<TResult> Select<TResult>(Expression<Func<T, TResult>> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return new EntityProjectedQuery<TResult>(Query.Select(selector));
    }
}
