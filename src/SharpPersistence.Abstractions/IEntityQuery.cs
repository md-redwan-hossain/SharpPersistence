using System.Linq.Expressions;

namespace SharpPersistence.Abstractions;

/// <summary>
/// Composable read query over an entity type.
/// </summary>
public interface IEntityQuery<T> : IProjectedEntityQuery<T>
{
    new IEntityQuery<T> Where(Expression<Func<T, bool>> condition);

    new IOrderedEntityQuery<T> OrderBy<TKey>(Expression<Func<T, TKey>> keySelector);

    new IOrderedEntityQuery<T> OrderByDesc<TKey>(Expression<Func<T, TKey>> keySelector);

    IEntityQuery<T> EnableTracking();

    IEntityQuery<T> IgnoreQueryFilters();

    IEntityQuery<T> IgnoreQueryFilters(IReadOnlyCollection<string> filterKeys);

    new IEntityQuery<T> OffsetPaginate(int page, int limit);
}
