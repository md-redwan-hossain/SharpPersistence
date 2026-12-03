namespace SharpPersistence.Extensions;

public static class EnumerableExtensions
{
    public static IEnumerable<T> EnumerableOffsetPaginate<T>(this IEnumerable<T> enumerable, int page, int limit)
    {
        ArgumentNullException.ThrowIfNull(enumerable);
        var (skip, normalizedLimit) = PaginationHelper.ComputeSkipAndLimit(page, limit);
        return enumerable.Skip(skip).Take(normalizedLimit);
    }
}