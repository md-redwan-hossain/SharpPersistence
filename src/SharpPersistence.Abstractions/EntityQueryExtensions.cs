namespace SharpPersistence.Abstractions;

/// <summary>
/// Convenience extensions for <see cref="IPaginatedEntityQuery{T}"/>, <see cref="IProjectedEntityQuery{T}"/>,
/// and <see cref="IEntityQuery{T}"/>.
/// </summary>
public static class EntityQueryExtensions
{
    public static async Task<T?> GetFirstOrNullAsync<T>(
        this IPaginatedEntityQuery<T> query,
        CancellationToken cancellationToken = default)
        where T : struct
    {
        ArgumentNullException.ThrowIfNull(query);
        var (found, value) = await query.TryGetFirstAsync(cancellationToken).ConfigureAwait(false);
        return found ? value : null;
    }
}
