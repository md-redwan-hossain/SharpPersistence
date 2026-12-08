using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using SharpPersistence.Migrator.Builders;

namespace SharpPersistence.Migrator.EfCore;

public static class EfCoreColumnBuilderExtensions
{
    extension<TBuilder>(TBuilder builder) where TBuilder : ColumnBuilderBase<TBuilder>
    {
        /// <summary>
        /// Accesses EF Core runtime-only column configuration (<c>HasSentinel</c>, <c>IsConcurrencyToken</c>).
        /// </summary>
        public EfColumnBuilder Ef
        {
            get
            {
                ArgumentNullException.ThrowIfNull(builder);
                return new EfColumnBuilder(builder.Definition);
            }
        }
    }

    public static TBuilder HasConversion<TBuilder>(this TBuilder builder, ValueConverter converter)
        where TBuilder : ColumnBuilderBase<TBuilder>
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(converter);

        builder.Definition.ValueConverter = converter;
        builder.Definition.ProviderClrType = converter.ProviderClrType;
        return builder;
    }
}
