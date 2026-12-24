
namespace EntityWarden;

public interface IEntityConfiguration<TEntity> where TEntity : class
{
    void Configure(EntityBuilder<TEntity> builder);
}
