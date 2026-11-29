namespace SharpPersistence.EfCore.Internals;

/// <summary>
/// Fluent query returned after <see cref="EntityQueryBase{T}.Select{TResult}"/>.
/// Exposes only <see cref="SharpPersistence.Abstractions.IProjectedEntityQuery{T}"/> so
/// entity-level operations (<c>EnableTracking</c>, <c>IgnoreQueryFilters</c>) cannot be called after projection.
/// </summary>
internal sealed class EntityProjectedQuery<T>(IQueryable<T> query) : EntityQueryBase<T>(query);
