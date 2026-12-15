using SharpPersistence.Migrator.Dialects;

namespace SharpPersistence.Migrator.PostgreSql;

public sealed class PostgresTypeConversionBuilder
{
    private const string CastOperator = "::";

    private readonly List<Func<string, string>> _steps = [];
    private bool _castToTargetType = true;

    public PostgresTypeConversionBuilder Trim()
    {
        _steps.Add(static expr => $"TRIM({expr})");
        return this;
    }

    public PostgresTypeConversionBuilder Lower()
    {
        _steps.Add(static expr => $"LOWER({expr})");
        return this;
    }

    public PostgresTypeConversionBuilder Upper()
    {
        _steps.Add(static expr => $"UPPER({expr})");
        return this;
    }

    public PostgresTypeConversionBuilder NullIfEmpty()
    {
        _steps.Add(static expr => $"NULLIF({expr}, '')");
        return this;
    }

    public PostgresTypeConversionBuilder Coalesce(string fallbackLiteral)
    {
        ArgumentNullException.ThrowIfNull(fallbackLiteral);
        var escaped = SqlFormatHelper.EscapeLiteral(fallbackLiteral);
        _steps.Add(expr => $"COALESCE({expr}, '{escaped}')");
        return this;
    }

    public PostgresTypeConversionBuilder FromUnixEpoch()
    {
        _steps.Add(static expr => $"to_timestamp({expr})");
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