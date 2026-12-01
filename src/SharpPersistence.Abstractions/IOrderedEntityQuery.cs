using System.Linq.Expressions;

namespace SharpPersistence.Abstractions;

/// <summary>
/// Composable sorted query over an entity type.
/// Supports secondary sorting via <see cref="ThenBy{TKey}"/> and <see cref="ThenByDesc{TKey}"/>.
/// </summary>
public interface IOrderedEntityQuery<T> : IEntityQuery<T>, IOrderedProjectedEntityQuery<T>
{
    new IOrderedEntityQuery<T> ThenBy<TKey>(Expression<Func<T, TKey>> keySelector);

    new IOrderedEntityQuery<T> ThenByDesc<TKey>(Expression<Func<T, TKey>> keySelector);
}
