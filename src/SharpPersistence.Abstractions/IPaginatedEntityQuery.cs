using System.Linq.Expressions;

namespace SharpPersistence.Abstractions;

/// <summary>
/// Terminal stage of a composable read query after pagination.
/// Supports projection via <see cref="Select{TResult}"/> and terminal execution methods,
/// without further filtering, re-ordering, or re-pagination.
/// </summary>
public interface IPaginatedEntityQuery<T>
{
    IPaginatedEntityQuery<TResult> Select<TResult>(Expression<Func<T, TResult>> selector);

    Task<T?> GetFirstOrDefaultAsync(CancellationToken cancellationToken = default);

    Task<(bool Found, T Value)> TryGetFirstAsync(CancellationToken cancellationToken = default);

    Task<IList<T>> GetAllAsync(CancellationToken cancellationToken = default);

    Task<long> GetCountAsync(CancellationToken cancellationToken = default);

    Task<bool> ExistsAsync(CancellationToken cancellationToken = default);

    Task<bool> ExistsAsync(Expression<Func<T, bool>> condition, CancellationToken cancellationToken = default);

    Task<bool> EveryAsync(Expression<Func<T, bool>> condition, CancellationToken cancellationToken = default);

    Task<int> SumAsync(
        Expression<Func<T, int>> selector,
        CancellationToken cancellationToken = default);

    Task<long> SumAsync(
        Expression<Func<T, long>> selector,
        CancellationToken cancellationToken = default);

    Task<float> SumAsync(
        Expression<Func<T, float>> selector,
        CancellationToken cancellationToken = default);

    Task<decimal> SumAsync(
        Expression<Func<T, decimal>> selector,
        CancellationToken cancellationToken = default);

    Task<double> SumAsync(
        Expression<Func<T, double>> selector,
        CancellationToken cancellationToken = default);

    Task<int> SumAsync(
        Expression<Func<T, int?>> selector,
        CancellationToken cancellationToken = default);

    Task<long> SumAsync(
        Expression<Func<T, long?>> selector,
        CancellationToken cancellationToken = default);

    Task<float> SumAsync(
        Expression<Func<T, float?>> selector,
        CancellationToken cancellationToken = default);

    Task<decimal> SumAsync(
        Expression<Func<T, decimal?>> selector,
        CancellationToken cancellationToken = default);

    Task<double> SumAsync(
        Expression<Func<T, double?>> selector,
        CancellationToken cancellationToken = default);

    Task<TResult> MinAsync<TResult>(
        Expression<Func<T, TResult>> selector,
        CancellationToken cancellationToken = default);

    Task<TResult> MaxAsync<TResult>(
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
