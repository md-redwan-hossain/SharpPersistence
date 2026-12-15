using System.Linq.Expressions;
using System.Numerics;
using SharpPersistence.Builders;
using SharpPersistence.Models.Internals;

#pragma warning disable IDE0130
// ReSharper disable once CheckNamespace
namespace SharpPersistence;
#pragma warning restore IDE0130

/// <summary>
/// Fluent builder for column-level SQL check-constraint predicates and transformations.
/// </summary>
internal interface ISqlExpressionNode
{
    SqlExpression Node { get; }
}

public sealed class SqlColumnBuilder<TEntity, TProp> : ISqlExpressionNode
{
    internal SqlExpression Node { get; }
    SqlExpression ISqlExpressionNode.Node => Node;
    internal SqlRenderContext Context { get; }
    internal bool EnumAsString { get; }

    internal SqlColumnBuilder(
        SqlExpression node,
        SqlRenderContext context,
        bool enumAsString = false)
    {
        Node = node;
        Context = context;
        EnumAsString = enumAsString;
    }

    public SqlColumnBuilder<TEntity, TProp> WithDelimiter()
    {
        if (Node is not SqlColumnExpression col)
        {
            throw new InvalidOperationException("Delimiter modifiers can only be applied directly to a column.");
        }

        return new SqlColumnBuilder<TEntity, TProp>(col with { Delimit = true }, Context, EnumAsString);
    }

    public SqlColumnBuilder<TEntity, TProp> WithoutDelimiter()
    {
        if (Node is not SqlColumnExpression col)
        {
            throw new InvalidOperationException("Delimiter modifiers can only be applied directly to a column.");
        }

        return new SqlColumnBuilder<TEntity, TProp>(col with { Delimit = false }, Context, EnumAsString);
    }

    /// <summary>
    /// Wraps the column in <c>COALESCE(column, fallback)</c> using a literal fallback value.
    /// </summary>
    public SqlColumnBuilder<TEntity, TProp> Coalesce(TProp fallback)
    {
        ArgumentNullException.ThrowIfNull(fallback);
        return new SqlColumnBuilder<TEntity, TProp>(new SqlCoalesceExpression(Node, ToLiteral(fallback)),
            Context, EnumAsString);
    }

    /// <summary>
    /// Wraps the column in <c>COALESCE(column, fallbackColumn)</c> using another column on <typeparamref name="TEntity"/>.
    /// </summary>
    public SqlColumnBuilder<TEntity, TProp> Coalesce<TFallback>(Expression<Func<TEntity, TFallback>> fallbackColumn)
        => new(new SqlCoalesceExpression(Node, ColExpression(fallbackColumn)), Context, EnumAsString);

    /// <summary>
    /// Wraps the column in <c>COALESCE(column, fallbackColumn)</c> using another column builder.
    /// </summary>
    public SqlColumnBuilder<TEntity, TProp> Coalesce<TFallback>(SqlColumnBuilder<TEntity, TFallback> fallbackColumn)
        => new(new SqlCoalesceExpression(Node, RequireOther(fallbackColumn).Node), Context, EnumAsString);

    public SqlPredicate EqualTo(TProp value) => Compare(SqlOperators.Equal, ToLiteral(value));
    public SqlPredicate NotEqualTo(TProp value) => Compare(SqlOperators.NotEqual, ToLiteral(value));

    public SqlPredicate GreaterThan(TProp value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return Compare(SqlOperators.GreaterThan, ToLiteral(value));
    }

    public SqlPredicate GreaterThanOrEqual(TProp value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return Compare(SqlOperators.GreaterThanOrEqual, ToLiteral(value));
    }

    public SqlPredicate LessThan(TProp value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return Compare(SqlOperators.LessThan, ToLiteral(value));
    }

    public SqlPredicate LessThanOrEqual(TProp value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return Compare(SqlOperators.LessThanOrEqual, ToLiteral(value));
    }

    public SqlPredicate EqualTo<TOther>(Expression<Func<TEntity, TOther>> other)
        => Compare(SqlOperators.Equal, ColExpression(other));

    public SqlPredicate NotEqualTo<TOther>(Expression<Func<TEntity, TOther>> other)
        => Compare(SqlOperators.NotEqual, ColExpression(other));

    public SqlPredicate GreaterThan<TOther>(Expression<Func<TEntity, TOther>> other)
        => Compare(SqlOperators.GreaterThan, ColExpression(other));

    public SqlPredicate GreaterThanOrEqual<TOther>(Expression<Func<TEntity, TOther>> other)
        => Compare(SqlOperators.GreaterThanOrEqual, ColExpression(other));

    public SqlPredicate LessThan<TOther>(Expression<Func<TEntity, TOther>> other)
        => Compare(SqlOperators.LessThan, ColExpression(other));

    public SqlPredicate LessThanOrEqual<TOther>(Expression<Func<TEntity, TOther>> other)
        => Compare(SqlOperators.LessThanOrEqual, ColExpression(other));

    public SqlPredicate EqualTo<TOther>(SqlColumnBuilder<TEntity, TOther> other)
        => Compare(SqlOperators.Equal, RequireOther(other).Node);

    public SqlPredicate NotEqualTo<TOther>(SqlColumnBuilder<TEntity, TOther> other)
        => Compare(SqlOperators.NotEqual, RequireOther(other).Node);

    public SqlPredicate GreaterThan<TOther>(SqlColumnBuilder<TEntity, TOther> other)
        => Compare(SqlOperators.GreaterThan, RequireOther(other).Node);

    public SqlPredicate GreaterThanOrEqual<TOther>(SqlColumnBuilder<TEntity, TOther> other)
        => Compare(SqlOperators.GreaterThanOrEqual, RequireOther(other).Node);

    public SqlPredicate LessThan<TOther>(SqlColumnBuilder<TEntity, TOther> other)
        => Compare(SqlOperators.LessThan, RequireOther(other).Node);

    public SqlPredicate LessThanOrEqual<TOther>(SqlColumnBuilder<TEntity, TOther> other)
        => Compare(SqlOperators.LessThanOrEqual, RequireOther(other).Node);

    public SqlPredicate EqualTo<TExpr>(TExpr other) where TExpr : SqlBuiltExpression
        => Compare(SqlOperators.Equal, RequireBuilt(other).Node);

    public SqlPredicate NotEqualTo<TExpr>(TExpr other) where TExpr : SqlBuiltExpression
        => Compare(SqlOperators.NotEqual, RequireBuilt(other).Node);

    public SqlPredicate GreaterThan<TExpr>(TExpr other) where TExpr : SqlBuiltExpression
        => Compare(SqlOperators.GreaterThan, RequireBuilt(other).Node);

    public SqlPredicate GreaterThanOrEqual<TExpr>(TExpr other) where TExpr : SqlBuiltExpression
        => Compare(SqlOperators.GreaterThanOrEqual, RequireBuilt(other).Node);

    public SqlPredicate LessThan<TExpr>(TExpr other) where TExpr : SqlBuiltExpression
        => Compare(SqlOperators.LessThan, RequireBuilt(other).Node);

    public SqlPredicate LessThanOrEqual<TExpr>(TExpr other) where TExpr : SqlBuiltExpression
        => Compare(SqlOperators.LessThanOrEqual, RequireBuilt(other).Node);

    public SqlPredicate EqualTo<TOtherEntity>(SqlNumericComparison<TOtherEntity> other)
        => Compare(SqlOperators.Equal, RequireNumeric(other).Node);

    public SqlPredicate NotEqualTo<TOtherEntity>(SqlNumericComparison<TOtherEntity> other)
        => Compare(SqlOperators.NotEqual, RequireNumeric(other).Node);

    public SqlPredicate GreaterThan<TOtherEntity>(SqlNumericComparison<TOtherEntity> other)
        => Compare(SqlOperators.GreaterThan, RequireNumeric(other).Node);

    public SqlPredicate GreaterThanOrEqual<TOtherEntity>(SqlNumericComparison<TOtherEntity> other)
        => Compare(SqlOperators.GreaterThanOrEqual, RequireNumeric(other).Node);

    public SqlPredicate LessThan<TOtherEntity>(SqlNumericComparison<TOtherEntity> other)
        => Compare(SqlOperators.LessThan, RequireNumeric(other).Node);

    public SqlPredicate LessThanOrEqual<TOtherEntity>(SqlNumericComparison<TOtherEntity> other)
        => Compare(SqlOperators.LessThanOrEqual, RequireNumeric(other).Node);

    public SqlPredicate EqualToRawColumn(string columnName)
        => Compare(SqlOperators.Equal, RawColExpression(columnName));

    public SqlPredicate NotEqualToRawColumn(string columnName)
        => Compare(SqlOperators.NotEqual, RawColExpression(columnName));

    public SqlPredicate GreaterThanRawColumn(string columnName)
        => Compare(SqlOperators.GreaterThan, RawColExpression(columnName));

    public SqlPredicate GreaterThanOrEqualRawColumn(string columnName)
        => Compare(SqlOperators.GreaterThanOrEqual, RawColExpression(columnName));

    public SqlPredicate LessThanRawColumn(string columnName)
        => Compare(SqlOperators.LessThan, RawColExpression(columnName));

    public SqlPredicate LessThanOrEqualRawColumn(string columnName)
        => Compare(SqlOperators.LessThanOrEqual, RawColExpression(columnName));

    public SqlPredicate In(TProp first, params TProp[] rest)
    {
        ArgumentNullException.ThrowIfNull(rest);
        return BuildIn([first, .. rest], negated: false);
    }

    public SqlPredicate In(IEnumerable<TProp> values) => BuildIn(values, negated: false);

    public SqlPredicate NotIn(TProp first, params TProp[] rest)
    {
        ArgumentNullException.ThrowIfNull(rest);
        return BuildIn([first, .. rest], negated: true);
    }

    public SqlPredicate NotIn(IEnumerable<TProp> values) => BuildIn(values, negated: true);

    public SqlPredicate Between(TProp lower, TProp upper)
    {
        ArgumentNullException.ThrowIfNull(lower);
        ArgumentNullException.ThrowIfNull(upper);
        return new SqlPredicate(
            new SqlBetweenExpression(Node, ToLiteral(lower), ToLiteral(upper),
                Negated: false), Context);
    }

    public SqlPredicate NotBetween(TProp lower, TProp upper)
    {
        ArgumentNullException.ThrowIfNull(lower);
        ArgumentNullException.ThrowIfNull(upper);
        return new SqlPredicate(
            new SqlBetweenExpression(Node, ToLiteral(lower), ToLiteral(upper),
                Negated: true), Context);
    }

    public SqlPredicate Between<TMin, TMax>(
        Expression<Func<TEntity, TMin>> minColumn,
        Expression<Func<TEntity, TMax>> maxColumn)
        => new(new SqlBetweenExpression(Node, ColExpression(minColumn), ColExpression(maxColumn), Negated: false),
            Context);

    public SqlPredicate NotBetween<TMin, TMax>(
        Expression<Func<TEntity, TMin>> minColumn,
        Expression<Func<TEntity, TMax>> maxColumn)
        => new(new SqlBetweenExpression(Node, ColExpression(minColumn), ColExpression(maxColumn), Negated: true),
            Context);

    public SqlPredicate Between<TMin, TMax>(
        SqlColumnBuilder<TEntity, TMin> minColumn,
        SqlColumnBuilder<TEntity, TMax> maxColumn)
        => new(new SqlBetweenExpression(Node, RequireOther(minColumn).Node, RequireOther(maxColumn).Node, Negated: false), Context);

    public SqlPredicate NotBetween<TMin, TMax>(
        SqlColumnBuilder<TEntity, TMin> minColumn,
        SqlColumnBuilder<TEntity, TMax> maxColumn)
        => new(new SqlBetweenExpression(Node, RequireOther(minColumn).Node, RequireOther(maxColumn).Node, Negated: true), Context);

    public SqlPredicate BetweenRawColumns(string minColumnName, string maxColumnName)
        => new(
            new SqlBetweenExpression(Node, RawColExpression(minColumnName), RawColExpression(maxColumnName),
                Negated: false), Context);

    public SqlPredicate NotBetweenRawColumns(string minColumnName, string maxColumnName)
        => new(
            new SqlBetweenExpression(Node, RawColExpression(minColumnName), RawColExpression(maxColumnName),
                Negated: true), Context);

    public SqlPredicate IsNull() => new(new SqlNullCheckExpression(Node, Negated: false), Context);

    public SqlPredicate IsNotNull() => new(new SqlNullCheckExpression(Node, Negated: true), Context);

    public static implicit operator SqlBuiltExpression(SqlColumnBuilder<TEntity, TProp> column)
        => new(column.Node, column.Context);

    /// <summary>
    /// Appends a raw SQL condition after the rendered column expression (e.g. <c>"~ '^ORD-[0-9]+$'"</c>).
    /// </summary>
    public SqlPredicate RawPredicate(string rawCondition)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawCondition);
        var renderedColumn = SqlCheckRenderer.Render(Node, Context);
        return new SqlPredicate(new SqlRawExpression($"{renderedColumn} {rawCondition.Trim()}"), Context);
    }

    /// <summary>
    /// Formats a raw SQL boolean predicate using the rendered column expression (e.g. <c>col =&gt; $"REGEXP_LIKE({col}, '^ORD-[0-9]+$')"</c>).
    /// </summary>
    public SqlPredicate RawPredicate(Func<string, string> format)
    {
        ArgumentNullException.ThrowIfNull(format);
        var renderedColumn = SqlCheckRenderer.Render(Node, Context);
        var sql = format(renderedColumn);
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        return new SqlPredicate(new SqlRawExpression(sql), Context);
    }

    private SqlPredicate Compare(string op, SqlExpression right)
        => new(new SqlBinaryExpression(Node, op, right), Context);

    private static SqlBuiltExpression RequireBuilt(SqlBuiltExpression other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return other;
    }

    private static SqlColumnBuilder<TEntity, TOther> RequireOther<TOther>(SqlColumnBuilder<TEntity, TOther> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return other;
    }

    private static SqlNumericComparison<TOtherEntity> RequireNumeric<TOtherEntity>(SqlNumericComparison<TOtherEntity> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return other;
    }

    private SqlColumnExpression ColExpression<TOther>(Expression<Func<TEntity, TOther>> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return new SqlColumnExpression(SqlEntityScope<TEntity>.ExtractSingleMemberName(other));
    }

    private static SqlColumnExpression RawColExpression(string columnName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);
        return new SqlColumnExpression(columnName, ApplyCase: false);
    }

    private SqlLiteralExpression ToLiteral(TProp? value)
    {
        if (EnumAsString && value is Enum enumValue)
        {
            return new SqlLiteralExpression(enumValue.ToString());
        }

        return new SqlLiteralExpression(value);
    }

    private SqlPredicate BuildIn(IEnumerable<TProp> values, bool negated)
    {
        ArgumentNullException.ThrowIfNull(values);
        var items = new List<SqlExpression>();
        foreach (var value in values)
        {
            if (value is null)
            {
                throw new ArgumentException("Collection cannot contain null values.", nameof(values));
            }

            items.Add(ToLiteral(value));
        }

        if (items.Count == 0)
        {
            throw new ArgumentException("Collection cannot be empty.", nameof(values));
        }

        return new SqlPredicate(new SqlInExpression(Node, items, negated), Context);
    }
}

/// <summary>
/// Fluent builder for numeric SQL comparisons.
/// </summary>
public class SqlNumericComparison<TEntity> : ISqlExpressionNode
{
    internal SqlExpression Node { get; }
    SqlExpression ISqlExpressionNode.Node => Node;
    internal SqlRenderContext Context { get; }

    internal SqlNumericComparison(SqlExpression node, SqlRenderContext context)
    {
        Node = node;
        Context = context;
    }

    public SqlPredicate EqualTo(SqlNumericValue value) => Cmp(SqlOperators.Equal, RequireNumericNode(value));
    public SqlPredicate EqualTo(SqlNumericComparison<TEntity> expression) => Cmp(SqlOperators.Equal, RequireExpression(expression));

    public SqlPredicate EqualTo<TProp>(Expression<Func<TEntity, TProp>> col)
        where TProp : INumber<TProp>
        => Cmp(SqlOperators.Equal, ColExpression(col));

    public SqlPredicate NotEqualTo(SqlNumericValue value) => Cmp(SqlOperators.NotEqual, RequireNumericNode(value));

    public SqlPredicate NotEqualTo(SqlNumericComparison<TEntity> expression) =>
        Cmp(SqlOperators.NotEqual, RequireExpression(expression));

    public SqlPredicate NotEqualTo<TProp>(Expression<Func<TEntity, TProp>> col)
        where TProp : INumber<TProp>
        => Cmp(SqlOperators.NotEqual, ColExpression(col));

    public SqlPredicate GreaterThan(SqlNumericValue value) => Cmp(SqlOperators.GreaterThan, RequireNumericNode(value));

    public SqlPredicate GreaterThan(SqlNumericComparison<TEntity> expression) =>
        Cmp(SqlOperators.GreaterThan, RequireExpression(expression));

    public SqlPredicate GreaterThan<TProp>(Expression<Func<TEntity, TProp>> col)
        where TProp : INumber<TProp>
        => Cmp(SqlOperators.GreaterThan, ColExpression(col));

    public SqlPredicate GreaterThanOrEqual(SqlNumericValue value) =>
        Cmp(SqlOperators.GreaterThanOrEqual, RequireNumericNode(value));

    public SqlPredicate GreaterThanOrEqual(SqlNumericComparison<TEntity> expression) =>
        Cmp(SqlOperators.GreaterThanOrEqual, RequireExpression(expression));

    public SqlPredicate GreaterThanOrEqual<TProp>(Expression<Func<TEntity, TProp>> col)
        where TProp : INumber<TProp>
        => Cmp(SqlOperators.GreaterThanOrEqual, ColExpression(col));

    public SqlPredicate LessThan(SqlNumericValue value) => Cmp(SqlOperators.LessThan, RequireNumericNode(value));

    public SqlPredicate LessThan(SqlNumericComparison<TEntity> expression) =>
        Cmp(SqlOperators.LessThan, RequireExpression(expression));

    public SqlPredicate LessThan<TProp>(Expression<Func<TEntity, TProp>> col)
        where TProp : INumber<TProp>
        => Cmp(SqlOperators.LessThan, ColExpression(col));

    public SqlPredicate LessThanOrEqual(SqlNumericValue value) => Cmp(SqlOperators.LessThanOrEqual, RequireNumericNode(value));

    public SqlPredicate LessThanOrEqual(SqlNumericComparison<TEntity> expression) =>
        Cmp(SqlOperators.LessThanOrEqual, RequireExpression(expression));

    public SqlPredicate LessThanOrEqual<TProp>(Expression<Func<TEntity, TProp>> col)
        where TProp : INumber<TProp>
        => Cmp(SqlOperators.LessThanOrEqual, ColExpression(col));

    public SqlPredicate Between(SqlNumericValue lower, SqlNumericValue upper)
        => new(new SqlBetweenExpression(Node, RequireNumericNode(lower, nameof(lower)), RequireNumericNode(upper, nameof(upper)), Negated: false), Context);

    public SqlPredicate NotBetween(SqlNumericValue lower, SqlNumericValue upper)
        => new(new SqlBetweenExpression(Node, RequireNumericNode(lower, nameof(lower)), RequireNumericNode(upper, nameof(upper)), Negated: true), Context);

    public SqlPredicate In(params SqlNumericValue[] values)
        => BuildIn(values, negated: false);

    public SqlPredicate NotIn(params SqlNumericValue[] values)
        => BuildIn(values, negated: true);

    private SqlPredicate BuildIn(SqlNumericValue[] values, bool negated)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Length == 0)
        {
            throw new ArgumentException("Collection cannot be empty.", nameof(values));
        }

        return new SqlPredicate(
            new SqlInExpression(Node, values.Select(v => (SqlExpression)RequireNumericNode(v, nameof(values))).ToList(), negated), Context);
    }

    private protected static SqlLiteralExpression RequireNumericNode(SqlNumericValue value, string paramName = "value") =>
        value.Expression ?? throw new ArgumentException("Numeric value cannot be uninitialized.", paramName);

    private protected static SqlExpression RequireExpression(SqlNumericComparison<TEntity> expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        return expression.Node;
    }

    private SqlPredicate Cmp(string op, SqlExpression right)
        => new(new SqlBinaryExpression(Node, op, right), Context);

    private protected SqlColumnExpression ColExpression<TProp>(Expression<Func<TEntity, TProp>> col)
    {
        ArgumentNullException.ThrowIfNull(col);
        return new SqlColumnExpression(SqlEntityScope<TEntity>.ExtractSingleMemberName(col));
    }

    public static implicit operator SqlBuiltExpression(SqlNumericComparison<TEntity> numeric)
        => new(numeric.Node, numeric.Context);
}

/// <summary>
/// Fluent builder for arithmetic SQL expressions.
/// </summary>
public sealed class SqlNumericExpression<TEntity> : SqlNumericComparison<TEntity>
{
    internal SqlNumericExpression(SqlExpression node, SqlRenderContext context)
        : base(node, context)
    {
    }

    public SqlNumericExpression<TEntity> Abs()
        => new(new SqlAbsExpression(Node), Context);

    public SqlNumericExpression<TEntity> Plus(SqlNumericValue value) => Op(SqlOperators.Add, RequireNumericNode(value));

    public SqlNumericExpression<TEntity> Plus(SqlNumericComparison<TEntity> expression) =>
        Op(SqlOperators.Add, RequireExpression(expression));

    public SqlNumericExpression<TEntity> Plus<TProp>(Expression<Func<TEntity, TProp>> col)
        where TProp : INumber<TProp>
        => Op(SqlOperators.Add, ColExpression(col));

    public SqlNumericExpression<TEntity> Minus(SqlNumericValue value) => Op(SqlOperators.Subtract, RequireNumericNode(value));

    public SqlNumericExpression<TEntity> Minus(SqlNumericComparison<TEntity> expression) =>
        Op(SqlOperators.Subtract, RequireExpression(expression));

    public SqlNumericExpression<TEntity> Minus<TProp>(Expression<Func<TEntity, TProp>> col)
        where TProp : INumber<TProp>
        => Op(SqlOperators.Subtract, ColExpression(col));

    public SqlNumericExpression<TEntity> MultiplyBy(SqlNumericValue value) =>
        Op(SqlOperators.Multiply, RequireNumericNode(value));

    public SqlNumericExpression<TEntity> MultiplyBy(SqlNumericComparison<TEntity> expression) =>
        Op(SqlOperators.Multiply, RequireExpression(expression));

    public SqlNumericExpression<TEntity> MultiplyBy<TProp>(Expression<Func<TEntity, TProp>> col)
        where TProp : INumber<TProp>
        => Op(SqlOperators.Multiply, ColExpression(col));

    public SqlNumericExpression<TEntity> DivideBy(SqlNumericValue value) => Op(SqlOperators.Divide, RequireNumericNode(value));

    public SqlNumericExpression<TEntity> DivideBy(SqlNumericComparison<TEntity> expression) =>
        Op(SqlOperators.Divide, RequireExpression(expression));

    public SqlNumericExpression<TEntity> DivideBy<TProp>(Expression<Func<TEntity, TProp>> col)
        where TProp : INumber<TProp>
        => Op(SqlOperators.Divide, ColExpression(col));

    public SqlNumericExpression<TEntity> Modulo(SqlNumericValue value) => Op(SqlOperators.Modulo, RequireNumericNode(value));

    public SqlNumericExpression<TEntity> Modulo(SqlNumericComparison<TEntity> expression) =>
        Op(SqlOperators.Modulo, RequireExpression(expression));

    public SqlNumericExpression<TEntity> Modulo<TProp>(Expression<Func<TEntity, TProp>> col)
        where TProp : INumber<TProp>
        => Op(SqlOperators.Modulo, ColExpression(col));

    private SqlNumericExpression<TEntity> Op(string op, SqlExpression right)
        => new(new SqlBinaryExpression(Node, op, right), Context);
}

/// <summary>
/// Represents a rendered SQL expression that implicitly converts to <see cref="string"/>.
/// </summary>
public class SqlBuiltExpression : ISqlExpressionNode
{
    internal SqlExpression Node { get; }
    SqlExpression ISqlExpressionNode.Node => Node;
    internal SqlRenderContext Context { get; }

    internal SqlBuiltExpression(SqlExpression node, SqlRenderContext context)
    {
        Node = node;
        Context = context;
    }

    public override string ToString() => SqlCheckRenderer.Render(Node, Context);

    private static SqlExpression ResolveOperand(object? value) => value switch
    {
        SqlExpression expr => expr,
        ISqlExpressionNode node => node.Node,
        SqlNumericValue num => num.Expression ?? throw new ArgumentException("Numeric value cannot be uninitialized.", nameof(value)),
        _ => new SqlLiteralExpression(value)
    };

    public SqlPredicate EqualTo(object? value)
        => Compare(SqlOperators.Equal, ResolveOperand(value));

    public SqlPredicate NotEqualTo(object? value)
        => Compare(SqlOperators.NotEqual, ResolveOperand(value));

    public SqlPredicate GreaterThan(object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return Compare(SqlOperators.GreaterThan, ResolveOperand(value));
    }

    public SqlPredicate GreaterThanOrEqual(object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return Compare(SqlOperators.GreaterThanOrEqual, ResolveOperand(value));
    }

    public SqlPredicate LessThan(object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return Compare(SqlOperators.LessThan, ResolveOperand(value));
    }

    public SqlPredicate LessThanOrEqual(object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return Compare(SqlOperators.LessThanOrEqual, ResolveOperand(value));
    }

    public SqlPredicate EqualTo<TExpr>(TExpr other) where TExpr : SqlBuiltExpression
    {
        ArgumentNullException.ThrowIfNull(other);
        return Compare(SqlOperators.Equal, other.Node);
    }

    public SqlPredicate NotEqualTo<TExpr>(TExpr other) where TExpr : SqlBuiltExpression
    {
        ArgumentNullException.ThrowIfNull(other);
        return Compare(SqlOperators.NotEqual, other.Node);
    }

    public SqlPredicate GreaterThan<TExpr>(TExpr other) where TExpr : SqlBuiltExpression
    {
        ArgumentNullException.ThrowIfNull(other);
        return Compare(SqlOperators.GreaterThan, other.Node);
    }

    public SqlPredicate GreaterThanOrEqual<TExpr>(TExpr other) where TExpr : SqlBuiltExpression
    {
        ArgumentNullException.ThrowIfNull(other);
        return Compare(SqlOperators.GreaterThanOrEqual, other.Node);
    }

    public SqlPredicate LessThan<TExpr>(TExpr other) where TExpr : SqlBuiltExpression
    {
        ArgumentNullException.ThrowIfNull(other);
        return Compare(SqlOperators.LessThan, other.Node);
    }

    public SqlPredicate LessThanOrEqual<TExpr>(TExpr other) where TExpr : SqlBuiltExpression
    {
        ArgumentNullException.ThrowIfNull(other);
        return Compare(SqlOperators.LessThanOrEqual, other.Node);
    }

    public SqlPredicate EqualTo<TEntity, TProp>(SqlColumnBuilder<TEntity, TProp> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Compare(SqlOperators.Equal, other.Node);
    }

    public SqlPredicate NotEqualTo<TEntity, TProp>(SqlColumnBuilder<TEntity, TProp> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Compare(SqlOperators.NotEqual, other.Node);
    }

    public SqlPredicate GreaterThan<TEntity, TProp>(SqlColumnBuilder<TEntity, TProp> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Compare(SqlOperators.GreaterThan, other.Node);
    }

    public SqlPredicate GreaterThanOrEqual<TEntity, TProp>(SqlColumnBuilder<TEntity, TProp> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Compare(SqlOperators.GreaterThanOrEqual, other.Node);
    }

    public SqlPredicate LessThan<TEntity, TProp>(SqlColumnBuilder<TEntity, TProp> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Compare(SqlOperators.LessThan, other.Node);
    }

    public SqlPredicate LessThanOrEqual<TEntity, TProp>(SqlColumnBuilder<TEntity, TProp> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Compare(SqlOperators.LessThanOrEqual, other.Node);
    }

    public SqlPredicate EqualTo<TEntity>(SqlNumericComparison<TEntity> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Compare(SqlOperators.Equal, other.Node);
    }

    public SqlPredicate NotEqualTo<TEntity>(SqlNumericComparison<TEntity> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Compare(SqlOperators.NotEqual, other.Node);
    }

    public SqlPredicate GreaterThan<TEntity>(SqlNumericComparison<TEntity> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Compare(SqlOperators.GreaterThan, other.Node);
    }

    public SqlPredicate GreaterThanOrEqual<TEntity>(SqlNumericComparison<TEntity> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Compare(SqlOperators.GreaterThanOrEqual, other.Node);
    }

    public SqlPredicate LessThan<TEntity>(SqlNumericComparison<TEntity> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Compare(SqlOperators.LessThan, other.Node);
    }

    public SqlPredicate LessThanOrEqual<TEntity>(SqlNumericComparison<TEntity> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Compare(SqlOperators.LessThanOrEqual, other.Node);
    }

    public SqlPredicate IsNull() => new(new SqlNullCheckExpression(Node, Negated: false), Context);

    public SqlPredicate IsNotNull() => new(new SqlNullCheckExpression(Node, Negated: true), Context);

    private SqlPredicate Compare(string op, SqlExpression right)
        => new(new SqlBinaryExpression(Node, op, right), Context);

    public static implicit operator string(SqlBuiltExpression expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        return expression.ToString();
    }

    public static implicit operator SqlExpression(SqlBuiltExpression expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        return expression.Node;
    }
}

/// <summary>
/// Represents a boolean SQL predicate that can be combined with <see cref="And"/>, <see cref="Or"/>, and <see cref="Not"/>.
/// </summary>
public sealed class SqlPredicate : SqlBuiltExpression
{
    internal SqlPredicate(SqlExpression node, SqlRenderContext context) : base(node, context)
    {
    }

    public SqlPredicate And(SqlPredicate other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return new SqlPredicate(new SqlLogicalExpression(SqlOperators.And, [Node, other.Node]), Context);
    }

    public SqlPredicate Or(SqlPredicate other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return new SqlPredicate(new SqlLogicalExpression(SqlOperators.Or, [Node, other.Node]), Context);
    }

    public SqlPredicate Not() => new(new SqlNotExpression(Node), Context);
}

/// <summary>
/// Initialized SQL <c>CASE</c> expression requiring a <c>WHEN</c> condition.
/// </summary>
public interface IInitializedSqlCase<in TCondition, in TValue, out TResult>
{
    ISqlCaseThen<TCondition, TValue, TResult> When(TCondition condition);
}

/// <summary>
/// SQL <c>CASE</c> branch awaiting a <c>THEN</c> expression.
/// </summary>
public interface ISqlCaseThen<in TCondition, in TValue, out TResult>
{
    IBuildableSqlCase<TCondition, TValue, TResult> Then(TValue then);
}

/// <summary>
/// SQL <c>CASE</c> expression with at least one branch that can add more branches or terminate.
/// </summary>
public interface IBuildableSqlCase<in TCondition, in TValue, out TResult>
{
    ISqlCaseThen<TCondition, TValue, TResult> When(TCondition condition);
    TResult EndWithElse(TValue elseValue);
    TResult End();
}

internal sealed class SqlCheckCaseBuilder :
    IInitializedSqlCase<SqlPredicate, SqlExpression, SqlBuiltExpression>,
    ISqlCaseThen<SqlPredicate, SqlExpression, SqlBuiltExpression>,
    IBuildableSqlCase<SqlPredicate, SqlExpression, SqlBuiltExpression>
{
    private readonly SqlRenderContext _context;
    private readonly (SqlExpression Condition, SqlExpression Then)[] _branches;
    private readonly SqlExpression? _pendingCondition;

    internal SqlCheckCaseBuilder(SqlRenderContext context)
        : this(context, [], null)
    {
    }

    private SqlCheckCaseBuilder(
        SqlRenderContext context,
        (SqlExpression Condition, SqlExpression Then)[] branches,
        SqlExpression? pendingCondition)
    {
        _context = context;
        _branches = branches;
        _pendingCondition = pendingCondition;
    }

    public ISqlCaseThen<SqlPredicate, SqlExpression, SqlBuiltExpression> When(SqlPredicate condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        return new SqlCheckCaseBuilder(_context, _branches, condition.Node);
    }

    public IBuildableSqlCase<SqlPredicate, SqlExpression, SqlBuiltExpression> Then(SqlExpression then)
    {
        ArgumentNullException.ThrowIfNull(then);
        EnsureScalarCaseValue(then);
        var next = new (SqlExpression Condition, SqlExpression Then)[_branches.Length + 1];
        Array.Copy(_branches, next, _branches.Length);
        next[^1] = (_pendingCondition!, then);
        return new SqlCheckCaseBuilder(_context, next, null);
    }

    public SqlBuiltExpression EndWithElse(SqlExpression elseValue)
    {
        ArgumentNullException.ThrowIfNull(elseValue);
        EnsureScalarCaseValue(elseValue);
        return new SqlBuiltExpression(new SqlCaseExpression(_branches, elseValue), _context);
    }

    private void EnsureScalarCaseValue(SqlExpression value)
    {
        if (_context.Dialect is SharpPersistence.Enums.SqlDialect.Oracle or SharpPersistence.Enums.SqlDialect.SqlServer && IsPredicateExpression(value))
        {
            throw new InvalidOperationException(
                "Boolean predicates cannot be used directly as CASE THEN or ELSE scalar values in Oracle or SQL Server. Use scalar expressions (such as 1 or 0) instead.");
        }
    }

    private static bool IsPredicateExpression(SqlExpression expression) => expression switch
    {
        SqlLogicalExpression or SqlNotExpression or SqlNullCheckExpression
            or SqlBetweenExpression or SqlInExpression => true,
        SqlBinaryExpression binary => binary.Operator is SqlOperators.Equal or SqlOperators.NotEqual
            or SqlOperators.GreaterThan or SqlOperators.GreaterThanOrEqual
            or SqlOperators.LessThan or SqlOperators.LessThanOrEqual
            or SqlOperators.Like or SqlOperators.NotLike,
        _ => false
    };

    public SqlBuiltExpression End()
        => new(new SqlCaseExpression(_branches, Else: null), _context);
}

/// <summary>
/// Conditional implication builder awaiting a <c>Then</c> requirement predicate.
/// </summary>
public interface ISqlIfThen
{
    SqlPredicate Then(SqlPredicate requirement);
}

internal sealed class SqlIfBuilder(SqlPredicate condition) : ISqlIfThen
{
    public SqlPredicate Then(SqlPredicate requirement)
    {
        ArgumentNullException.ThrowIfNull(requirement);
        return condition.Not().Or(requirement);
    }
}

/// <summary>
/// Convenience overloads enabling single-step implicit conversion from <see cref="SqlColumnBuilder{TEntity, TProp}"/>
/// and numeric expressions into <c>CASE</c> branch results.
/// </summary>
public static class SqlCaseBuilderExtensions
{
    public static IBuildableSqlCase<SqlPredicate, SqlExpression, SqlBuiltExpression> Then(
        this ISqlCaseThen<SqlPredicate, SqlExpression, SqlBuiltExpression> caseBuilder,
        SqlBuiltExpression value)
    {
        ArgumentNullException.ThrowIfNull(caseBuilder);
        ArgumentNullException.ThrowIfNull(value);
        return caseBuilder.Then(value.Node);
    }

    public static SqlBuiltExpression EndWithElse(
        this IBuildableSqlCase<SqlPredicate, SqlExpression, SqlBuiltExpression> caseBuilder,
        SqlBuiltExpression elseValue)
    {
        ArgumentNullException.ThrowIfNull(caseBuilder);
        ArgumentNullException.ThrowIfNull(elseValue);
        return caseBuilder.EndWithElse(elseValue.Node);
    }
}