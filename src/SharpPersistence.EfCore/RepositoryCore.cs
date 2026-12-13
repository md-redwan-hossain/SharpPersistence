using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using SharpPersistence;
using SharpPersistence.EfCore.Internals;

namespace SharpPersistence.EfCore;

public abstract class RepositoryCore<TEntity, TDbContext> : IRepositoryCore<TEntity>
    where TEntity : class
    where TDbContext : DbContext
{
    protected readonly TDbContext DatabaseContext;
    protected readonly DbSet<TEntity> EntityDbSet;

    protected RepositoryCore(TDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        DatabaseContext = context;
        EntityDbSet = DatabaseContext.Set<TEntity>();
    }

    public IEntityQuery<TEntity> Query()
    {
        var applyNoTracking = DatabaseContext.ChangeTracker.QueryTrackingBehavior !=
                              QueryTrackingBehavior.NoTrackingWithIdentityResolution;
        return new EntityQuery<TEntity>(EntityDbSet, applyNoTracking);
    }

    public async Task CreateAsync(TEntity entity, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entity);
        await EntityDbSet.AddAsync(entity, cancellationToken).ConfigureAwait(false);
    }

    public async Task CreateManyAsync(IEnumerable<TEntity> entities, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entities);
        await EntityDbSet.AddRangeAsync(entities, cancellationToken).ConfigureAwait(false);
    }

    public void Create(TEntity entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        EntityDbSet.Add(entity);
    }

    public void CreateMany(IEnumerable<TEntity> entities)
    {
        ArgumentNullException.ThrowIfNull(entities);
        EntityDbSet.AddRange(entities);
    }

    public virtual void Update(TEntity entityToUpdate)
    {
        ArgumentNullException.ThrowIfNull(entityToUpdate);
        EntityDbSet.Update(entityToUpdate);
    }

    public virtual void UpdateMany(IEnumerable<TEntity> entitiesToUpdate)
    {
        ArgumentNullException.ThrowIfNull(entitiesToUpdate);
        EntityDbSet.UpdateRange(entitiesToUpdate);
    }

    public virtual void Remove(TEntity entityToDelete)
    {
        ArgumentNullException.ThrowIfNull(entityToDelete);
        EntityDbSet.Remove(entityToDelete);
    }

    public virtual void RemoveMany(IEnumerable<TEntity> entitiesToDelete)
    {
        ArgumentNullException.ThrowIfNull(entitiesToDelete);
        EntityDbSet.RemoveRange(entitiesToDelete);
    }

    public virtual Task<int> RemoveManyDirectAsync(
        Expression<Func<TEntity, bool>> condition,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(condition);
        return EntityDbSet
            .Where(condition)
            .ExecuteDeleteAsync(cancellationToken);
    }

    public virtual Task<int> RemoveManyDirectIgnoringFiltersAsync(
        Expression<Func<TEntity, bool>> condition,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(condition);
        return EntityDbSet
            .IgnoreQueryFilters()
            .Where(condition)
            .ExecuteDeleteAsync(cancellationToken);
    }

    public virtual Task<int> RemoveManyDirectIgnoringFiltersAsync(
        Expression<Func<TEntity, bool>> condition,
        IReadOnlyCollection<string> filterKeys,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(condition);
        ArgumentNullException.ThrowIfNull(filterKeys);
        return EntityDbSet
            .IgnoreQueryFilters(filterKeys)
            .Where(condition)
            .ExecuteDeleteAsync(cancellationToken);
    }

    public void TrackEntity(TEntity entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        EntityDbSet.Attach(entity);
    }

    public void TrackEntities(IEnumerable<TEntity> entities)
    {
        ArgumentNullException.ThrowIfNull(entities);
        EntityDbSet.AttachRange(entities);
    }
}