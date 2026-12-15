namespace SharpPersistence.Extensions;

public static class QueryableExtensions
{
    public static IQueryable<T> QueryableOffsetPaginate<T>(this IOrderedQueryable<T> queryable, int page, int limit)
    {
        ArgumentNullException.ThrowIfNull(queryable);
        var (skip, normalizedLimit) = PaginationHelper.ComputeSkipAndLimit(page, limit);
        return queryable.Skip(skip).Take(normalizedLimit);
    }
}