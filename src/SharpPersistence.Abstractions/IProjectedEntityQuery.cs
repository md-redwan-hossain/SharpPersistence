using System.Linq.Expressions;

namespace SharpPersistence.Abstractions;

/// <summary>
/// Composable read query over a projected result.
/// Entity-level operations such as <see cref="IEntityQuery{T}.EnableTracking"/> and
/// <see cref="IEntityQuery{T}.IgnoreQueryFilters()"/> must be called before <see cref="Select{TResult}"/>.
/// </summary>
public interface IProjectedEntityQuery<T> : IPaginatedEntityQuery<T>
{
    IProjectedEntityQuery<T> Where(Expression<Func<T, bool>> condition);

    IOrderedProjectedEntityQuery<T> OrderBy<TKey>(Expression<Func<T, TKey>> keySelector);

    IOrderedProjectedEntityQuery<T> OrderByDesc<TKey>(Expression<Func<T, TKey>> keySelector);

    new IProjectedEntityQuery<TResult> Select<TResult>(Expression<Func<T, TResult>> selector);
}
