namespace SharpPersistence.Extensions;

internal static class PaginationHelper
{
    internal static (int Skip, int Limit) ComputeSkipAndLimit(int page, int limit)
    {
        if (page <= 0)
        {
            page = 1;
        }

        if (limit <= 0)
        {
            limit = 1;
        }

        var skip = (int)Math.Min((long)(page - 1) * limit, int.MaxValue);
        return (skip, limit);
    }
}
