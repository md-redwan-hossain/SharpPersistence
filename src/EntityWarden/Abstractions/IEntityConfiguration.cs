using EntityWarden.Builders;

namespace EntityWarden.Abstractions;

public interface IEntityConfiguration<TEntity> where TEntity : class
{
    void Configure(EntityBuilder<TEntity> builder);
}
