using SharpPersistence.Migrator.Builders;

namespace SharpPersistence.Migrator.EfCore;

public static class EfCoreEntityBuilderExtensions
{
    extension<TEntity>(EntityBuilder<TEntity> builder) where TEntity : class
    {
        /// <summary>
        /// Accesses EF Core runtime-only entity configuration (<c>HasQueryFilter</c>).
        /// </summary>
        public EfEntityBuilder<TEntity> Ef
        {
            get
            {
                ArgumentNullException.ThrowIfNull(builder);
                return new EfEntityBuilder<TEntity>(builder.Definition);
            }
        }
    }
}
