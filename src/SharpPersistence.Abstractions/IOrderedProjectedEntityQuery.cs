using System.Linq.Expressions;

namespace SharpPersistence.Abstractions;

/// <summary>
/// Composable sorted query over a projected result.
/// Supports secondary sorting via <see cref="ThenBy{TKey}"/> and <see cref="ThenByDesc{TKey}"/>.
/// </summary>
public interface IOrderedProjectedEntityQuery<T> : IProjectedEntityQuery<T>
{
    IOrderedProjectedEntityQuery<T> ThenBy<TKey>(Expression<Func<T, TKey>> keySelector);

    IOrderedProjectedEntityQuery<T> ThenByDesc<TKey>(Expression<Func<T, TKey>> keySelector);

    IPaginatedEntityQuery<T> OffsetPaginate(int page, int limit);
}
