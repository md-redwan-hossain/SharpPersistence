using SharpPersistence.Migrator.Builders;

namespace SharpPersistence.Migrator.PostgreSql;

public static class PostgreSqlColumnBuilderExtensions
{
    private const string CastOperator = "::";

    public static TBuilder OnAlterCastDirectly<TBuilder>(
        this ColumnBuilderBase<TBuilder> builder)
        where TBuilder : ColumnBuilderBase<TBuilder>
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Definition.TypeConversionUsingResolver = static (quotedColumn, targetSqlType) =>
            $"{quotedColumn}{CastOperator}{targetSqlType}";
        return (TBuilder)builder;
    }

    public static TBuilder OnAlterCastUsing<TBuilder>(
        this ColumnBuilderBase<TBuilder> builder,
        Action<PostgresTypeConversionBuilder> configure)
        where TBuilder : ColumnBuilderBase<TBuilder>
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        var conversionBuilder = new PostgresTypeConversionBuilder();
        configure(conversionBuilder);
        builder.Definition.TypeConversionUsingResolver = conversionBuilder.Build();
        return (TBuilder)builder;
    }
}