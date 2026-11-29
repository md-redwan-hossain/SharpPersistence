namespace SharpPersistence.Extensions;

public static class EnumerableExtensions
{
    public static IEnumerable<T> EnumerableOffsetPaginate<T>(this IEnumerable<T> enumerable, int page, int limit)
    {
        ArgumentNullException.ThrowIfNull(enumerable);

        if (page <= 0)
        {
            page = 1;
        }

        if (limit <= 0)
        {
            limit = 1;
        }

        var skip = (int)Math.Min((long)(page - 1) * limit, int.MaxValue);
        return enumerable.Skip(skip).Take(limit);
    }
}