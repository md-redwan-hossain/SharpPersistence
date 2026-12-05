namespace SharpPersistence.EfCore.Internals;

internal static class EfPaginationHelper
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

        var rawSkip = (long)(page - 1) * limit;
        if (rawSkip > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(page),
                page,
                $"Page offset ({rawSkip}) exceeds maximum supported Int32 skip offset.");
        }

        return ((int)rawSkip, limit);
    }
}
