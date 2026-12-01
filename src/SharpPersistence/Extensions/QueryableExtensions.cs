namespace SharpPersistence.Extensions;

public static class QueryableExtensions
{
    public static IQueryable<T> QueryableOffsetPaginate<T>(this IQueryable<T> queryable, int page, int limit)
    {
        ArgumentNullException.ThrowIfNull(queryable);

        if (page <= 0)
        {
            page = 1;
        }

        if (limit <= 0)
        {
            limit = 1;
        }

        var skip = (int)Math.Min((long)(page - 1) * limit, int.MaxValue);
        return queryable.Skip(skip).Take(limit);
    }
}