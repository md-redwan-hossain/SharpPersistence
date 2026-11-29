using System.Linq.Expressions;
using System.Numerics;

namespace SharpPersistence.Abstractions;

/// <summary>
/// Composable read query over a projected result.
/// Entity-level operations such as <see cref="IEntityQuery{T}.EnableTracking"/> and
/// <see cref="IEntityQuery{T}.IgnoreQueryFilters()"/> must be called before <see cref="Select{TResult}"/>.
/// </summary>
public interface IProjectedEntityQuery<T>
{
    IProjectedEntityQuery<T> Where(Expression<Func<T, bool>> condition);

    IOrderedProjectedEntityQuery<T> OrderBy<TKey>(Expression<Func<T, TKey>> keySelector);

    IOrderedProjectedEntityQuery<T> OrderByDesc<TKey>(Expression<Func<T, TKey>> keySelector);

    IProjectedEntityQuery<T> OffsetPaginate(int page, int limit);

    IProjectedEntityQuery<TResult> Select<TResult>(Expression<Func<T, TResult>> selector);

    Task<T?> GetFirstOrDefaultAsync(CancellationToken cancellationToken = default);

    Task<IList<T>> GetAllAsync(CancellationToken cancellationToken = default);

    Task<long> GetCountAsync(CancellationToken cancellationToken = default);

    Task<bool> ExistsAsync(CancellationToken cancellationToken = default);

    Task<bool> ExistsAsync(Expression<Func<T, bool>> condition, CancellationToken cancellationToken = default);

    Task<bool> EveryAsync(Expression<Func<T, bool>> condition, CancellationToken cancellationToken = default);

    Task<TNumber> SumAsync<TNumber>(
        Expression<Func<T, TNumber>> selector,
        CancellationToken cancellationToken = default)
        where TNumber : INumber<TNumber>;

    Task<TResult?> MinAsync<TResult>(
        Expression<Func<T, TResult>> selector,
        CancellationToken cancellationToken = default);

    Task<TResult?> MaxAsync<TResult>(
        Expression<Func<T, TResult>> selector,
        CancellationToken cancellationToken = default);

    Task<TResult?> MinOrNullAsync<TResult>(
        Expression<Func<T, TResult>> selector,
        CancellationToken cancellationToken = default)
        where TResult : struct;

    Task<TResult?> MinOrNullAsync<TResult>(
        Expression<Func<T, TResult?>> selector,
        CancellationToken cancellationToken = default)
        where TResult : struct;

    Task<TResult?> MaxOrNullAsync<TResult>(
        Expression<Func<T, TResult>> selector,
        CancellationToken cancellationToken = default)
        where TResult : struct;

    Task<TResult?> MaxOrNullAsync<TResult>(
        Expression<Func<T, TResult?>> selector,
        CancellationToken cancellationToken = default)
        where TResult : struct;
}
