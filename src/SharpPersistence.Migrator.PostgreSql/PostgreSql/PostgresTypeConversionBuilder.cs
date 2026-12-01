using SharpPersistence.Migrator.Dialects;

namespace SharpPersistence.Migrator.PostgreSql;

public sealed class PostgresTypeConversionBuilder
{
    private const string TrimTemplate = "TRIM({0})";
    private const string LowerTemplate = "LOWER({0})";
    private const string UpperTemplate = "UPPER({0})";
    private const string NullIfEmptyTemplate = "NULLIF({0}, '')";
    private const string CoalesceTemplate = "COALESCE({0}, '{1}')";
    private const string ToTimestampTemplate = "to_timestamp({0})";
    private const string CastOperator = "::";

    private readonly List<Func<string, string>> _steps = [];
    private bool _castToTargetType = true;

    public PostgresTypeConversionBuilder Trim()
    {
        _steps.Add(static expr => string.Format(TrimTemplate, expr));
        return this;
    }

    public PostgresTypeConversionBuilder Lower()
    {
        _steps.Add(static expr => string.Format(LowerTemplate, expr));
        return this;
    }

    public PostgresTypeConversionBuilder Upper()
    {
        _steps.Add(static expr => string.Format(UpperTemplate, expr));
        return this;
    }

    public PostgresTypeConversionBuilder NullIfEmpty()
    {
        _steps.Add(static expr => string.Format(NullIfEmptyTemplate, expr));
        return this;
    }

    public PostgresTypeConversionBuilder Coalesce(string fallbackLiteral)
    {
        ArgumentNullException.ThrowIfNull(fallbackLiteral);
        var escaped = SqlFormatHelper.EscapeLiteral(fallbackLiteral);
        _steps.Add(expr => string.Format(CoalesceTemplate, expr, escaped));
        return this;
    }

    public PostgresTypeConversionBuilder FromUnixEpoch()
    {
        _steps.Add(static expr => string.Format(ToTimestampTemplate, expr));
        _castToTargetType = false;
        return this;
    }

    public PostgresTypeConversionBuilder Expression(Func<string, string> sqlFactory)
    {
        ArgumentNullException.ThrowIfNull(sqlFactory);
        _steps.Clear();
        _steps.Add(sqlFactory);
        _castToTargetType = false;
        return this;
    }

    public PostgresTypeConversionBuilder CastToTargetType()
    {
        _castToTargetType = true;
        return this;
    }

    internal Func<string, string, string> Build()
    {
        var steps = _steps.ToArray();
        var castToTarget = _castToTargetType;

        return (quotedColumn, targetSqlType) =>
        {
            var expr = quotedColumn;
            foreach (var step in steps)
            {
                expr = step(expr);
            }

            return castToTarget ? $"{expr}{CastOperator}{targetSqlType}" : expr;
        };
    }
}