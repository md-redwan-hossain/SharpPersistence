using System.ComponentModel;
using System.Globalization;
using System.Numerics;
using System.Text;
using Humanizer;
using SharpPersistence.Builders;
using SharpPersistence.Enums;
using SharpPersistence.Models.Internals;

namespace SharpPersistence.Generators;

/// <summary>
/// <c>SqlCheckConstraintGenerator</c> is a utility class for generating raw sql code for check-constraints in a type-safe manner.
/// It can be useful with Entity Framework Core since it doesn't have strongly-typed check-constraint support and requires raw SQL code.
/// </summary>
[Obsolete("Use SharpPersistence.SqlCheckConstraintBuilder instead.")]
public class SqlCheckConstraintGenerator
{
    private readonly bool _delimitString;
    private readonly SqlNamingConvention _sqlNamingConvention;
    private readonly Rdbms _rdbms;

    /// <param name="rdbms">determines the delimitString symbols based on database.</param>
    /// <param name="sqlNamingConvention">denotes the case of the generated SQL</param>
    public SqlCheckConstraintGenerator(Rdbms rdbms,
        SqlNamingConvention sqlNamingConvention)
    {
        _rdbms = rdbms;
        _sqlNamingConvention = sqlNamingConvention;
        _delimitString = true;
    }

    /// <param name="rdbms">determines the delimitString symbols based on database.</param>
    /// <param name="sqlNamingConvention">denotes the case of the generated SQL.</param>
    /// <param name="delimitString">any method parameter of this class which is related to string delimitation will override class level <c>delimitString</c> set by constructor. </param>
    public SqlCheckConstraintGenerator(Rdbms rdbms,
        SqlNamingConvention sqlNamingConvention,
        bool delimitString)
    {
        _rdbms = rdbms;
        _sqlNamingConvention = sqlNamingConvention;
        _delimitString = delimitString;
    }

    /// <summary>
    /// Starts building a SQL <c>CASE</c> expression for use in a check constraint.
    /// </summary>
    public IInitializedSqlCase Case() => new SqlCaseBuilder();

    public string And(string firstOperand, string secondOperand, params string[] otherOperands)
    {
        var sb = new StringBuilder($"{firstOperand} {SqlOperators.And} {secondOperand}");
        foreach (var value in otherOperands)
        {
            sb.Append($" {SqlOperators.And} ").Append(value);
        }

        return WrapWithParentheses(NormalizeAndTrim(sb));
    }

    public string Or(string firstOperand, string secondOperand, params string[] otherOperands)
    {
        var sb = new StringBuilder($"{firstOperand} {SqlOperators.Or} {secondOperand}");
        foreach (var value in otherOperands)
        {
            sb.Append($" {SqlOperators.Or} ").Append(value);
        }

        return WrapWithParentheses(NormalizeAndTrim(sb));
    }

    private (string left, string right) TransformCase(string left, string right)
    {
        switch (_sqlNamingConvention)
        {
            case SqlNamingConvention.LowerSnakeCase:
                return (left.Underscore().ToLowerInvariant(), right.Underscore().ToLowerInvariant());
            case SqlNamingConvention.UpperSnakeCase:
                return (left.Underscore().ToUpperInvariant(), right.Underscore().ToUpperInvariant());
            case SqlNamingConvention.PascalCase:
                return (SqlCheckRenderer.ToPascalCaseInvariant(left), SqlCheckRenderer.ToPascalCaseInvariant(right));
            default:
                return (left, right);
        }
    }

    private static string GetComparisonOperatorString(SqlComparisonOperator comparisonOperator)
    {
        return comparisonOperator switch
        {
            SqlComparisonOperator.Equal => SqlOperators.Equal,
            SqlComparisonOperator.GreaterThan => SqlOperators.GreaterThan,
            SqlComparisonOperator.LessThan => SqlOperators.LessThan,
            SqlComparisonOperator.GreaterThanOrEqual => SqlOperators.GreaterThanOrEqual,
            SqlComparisonOperator.LessThanOrEqual => SqlOperators.LessThanOrEqual,
            SqlComparisonOperator.NotEqual => SqlOperators.NotEqual,
            _ => throw new ArgumentOutOfRangeException(nameof(comparisonOperator))
        };
    }

    private string TransformCase(string columnOrOperand)
    {
        switch (_sqlNamingConvention)
        {
            case SqlNamingConvention.LowerSnakeCase:
                return columnOrOperand.Underscore().ToLowerInvariant();
            case SqlNamingConvention.UpperSnakeCase:
                return columnOrOperand.Underscore().ToUpperInvariant();
            case SqlNamingConvention.PascalCase:
                return SqlCheckRenderer.ToPascalCaseInvariant(columnOrOperand);
            default:
                return columnOrOperand;
        }
    }

    public string In(string leftOperand, ICollection<int> rightOperands, bool? delimitLeftOperand = null)
    {
        ThrowIfEmptyCollection(rightOperands, nameof(rightOperands));
        var transformed = TransformCase(leftOperand);

        return $"{OperandHandler(transformed, delimitLeftOperand ?? _delimitString)} {SqlOperators.In} {WrapWithParentheses(CommaSeparatedCollectionData(rightOperands))}";
    }

    public string In(string leftOperand, ICollection<string> rightOperands, bool? delimitLeftOperand = null)
    {
        ThrowIfEmptyCollection(rightOperands, nameof(rightOperands));
        var transformed = TransformCase(leftOperand);
        return $"{OperandHandler(transformed, delimitLeftOperand ?? _delimitString)} {SqlOperators.In} {WrapWithParentheses(CommaSeparatedCollectionData(rightOperands))}";
    }

    public string In(string leftOperand, ICollection<Enum> rightOperands, bool? delimitLeftOperand = null)
    {
        ThrowIfEmptyCollection(rightOperands, nameof(rightOperands));
        var transformed = TransformCase(leftOperand);
        return $"{OperandHandler(transformed, delimitLeftOperand ?? _delimitString)} {SqlOperators.In} {WrapWithParentheses(CommaSeparatedCollectionData(rightOperands))}";
    }

    public string NotIn(string leftOperand, ICollection<int> rightOperands, bool? delimitLeftOperand = null)
    {
        ThrowIfEmptyCollection(rightOperands, nameof(rightOperands));
        var transformed = TransformCase(leftOperand);
        return $"{OperandHandler(transformed, delimitLeftOperand ?? _delimitString)} {SqlOperators.NotIn} {WrapWithParentheses(CommaSeparatedCollectionData(rightOperands))}";
    }

    public string NotIn(string leftOperand, ICollection<string> rightOperands, bool? delimitLeftOperand = null)
    {
        ThrowIfEmptyCollection(rightOperands, nameof(rightOperands));
        var transformed = TransformCase(leftOperand);
        return $"{OperandHandler(transformed, delimitLeftOperand ?? _delimitString)} {SqlOperators.NotIn} {WrapWithParentheses(CommaSeparatedCollectionData(rightOperands))}";
    }

    public string NotIn(string leftOperand, ICollection<Enum> rightOperands, bool? delimitLeftOperand = null)
    {
        ThrowIfEmptyCollection(rightOperands, nameof(rightOperands));
        var transformed = TransformCase(leftOperand);
        return $"{OperandHandler(transformed, delimitLeftOperand ?? _delimitString)} {SqlOperators.NotIn} {WrapWithParentheses(CommaSeparatedCollectionData(rightOperands))}";
    }

    public string NotEqualTo(string leftOperand, string rightOperand, SqlOperandType rightOperandType,
        bool? delimitLeftOperand = null, bool? delimitRightOperand = null)
    {
        var left = TransformCase(leftOperand);
        var right = rightOperandType == SqlOperandType.Column
            ? OperandHandler(TransformCase(rightOperand), delimitRightOperand ?? _delimitString)
            : SqlString(rightOperand);

        return $"{OperandHandler(left, delimitLeftOperand ?? _delimitString)} {SqlOperators.NotEqual} {right}";
    }

    public string NotEqualTo(string leftOperand, Enum rightOperand, bool? delimitLeftOperand = null)
    {
        var transformed = TransformCase(leftOperand, EnumValueToString(rightOperand));

        return $"{OperandHandler(transformed.left, delimitLeftOperand ?? _delimitString)} {SqlOperators.NotEqual} {transformed.right}";
    }

    public string NotEqualTo(string leftOperand, int rightOperand, SqlDataType leftOperandSqlDataType,
        bool? delimitLeftOperand = null)
    {
        var transformed = TransformCase(leftOperand);

        var leftOperandWithLogic = OperandHandler(transformed, delimitLeftOperand ?? _delimitString);
        if (leftOperandSqlDataType is SqlDataType.VarChar or SqlDataType.Text)
        {
            leftOperandWithLogic = LengthOperatorHandler(leftOperandWithLogic);
        }

        return $"{leftOperandWithLogic} {SqlOperators.NotEqual} {rightOperand}";
    }

    public string NotEqualTo(string leftOperand, bool rightOperand, bool useIsNotOperator = false,
        bool? delimitLeftOperand = null)
    {
        var transformed = TransformCase(leftOperand);
        var op = useIsNotOperator ? SqlOperators.IsNot : SqlOperators.NotEqual;
        var val = FormatBooleanLiteral(rightOperand);
        return $"{OperandHandler(transformed, delimitLeftOperand ?? _delimitString)} {op} {val}";
    }

    public string EqualTo(string leftOperand, bool rightOperand, bool useIsOperator = false,
        bool? delimitLeftOperand = null)
    {
        var transformed = TransformCase(leftOperand);
        var op = useIsOperator ? SqlOperators.Is : SqlOperators.Equal;
        var val = FormatBooleanLiteral(rightOperand);
        return $"{OperandHandler(transformed, delimitLeftOperand ?? _delimitString)} {op} {val}";
    }

    public string EqualTo(string leftOperand, string rightOperand, SqlOperandType rightOperandType,
        bool? delimitLeftOperand = null, bool? delimitRightOperand = null)
    {
        var left = TransformCase(leftOperand);
        var right = rightOperandType == SqlOperandType.Column
            ? OperandHandler(TransformCase(rightOperand), delimitRightOperand ?? _delimitString)
            : SqlString(rightOperand);
        return $"{OperandHandler(left, delimitLeftOperand ?? _delimitString)} {SqlOperators.Equal} {right}";
    }

    public string EqualTo(string leftOperand, int rightOperand, SqlDataType leftOperandSqlDataType,
        bool? delimitLeftOperand = null)
    {
        var transformed = TransformCase(leftOperand);
        var leftOperandWithLogic = OperandHandler(transformed, delimitLeftOperand ?? _delimitString);
        if (leftOperandSqlDataType is SqlDataType.VarChar or SqlDataType.Text)
        {
            leftOperandWithLogic = LengthOperatorHandler(leftOperandWithLogic);
        }

        return $"{leftOperandWithLogic} {SqlOperators.Equal} {rightOperand}";
    }

    public string EqualTo(string leftOperand, Enum rightOperand, bool? delimitLeftOperand = null)
    {
        var transformed = TransformCase(leftOperand, EnumValueToString(rightOperand));

        return $"{OperandHandler(transformed.left, delimitLeftOperand ?? _delimitString)} {SqlOperators.Equal} {transformed.right}";
    }

    public string GreaterThan(string leftOperand, string rightOperand, SqlOperandType rightOperandType,
        bool? delimitLeftOperand = null, bool? delimitRightOperand = null)
    {
        var left = TransformCase(leftOperand);
        var right = rightOperandType == SqlOperandType.Column
            ? OperandHandler(TransformCase(rightOperand), delimitRightOperand ?? _delimitString)
            : SqlString(rightOperand);

        return $"{OperandHandler(left, delimitLeftOperand ?? _delimitString)} {SqlOperators.GreaterThan} {right}";
    }

    public string GreaterThan(string leftOperand, Enum rightOperand, bool? delimitLeftOperand = null)
    {
        var transformed = TransformCase(leftOperand, EnumValueToString(rightOperand));
        return $"{OperandHandler(transformed.left, delimitLeftOperand ?? _delimitString)} {SqlOperators.GreaterThan} {transformed.right}";
    }

    public string GreaterThan(string leftOperand, int rightOperand, SqlDataType leftOperandSqlDataType,
        bool? delimitLeftOperand = null)
    {
        var transformed = TransformCase(leftOperand);
        var leftOperandWithLogic = OperandHandler(transformed, delimitLeftOperand ?? _delimitString);
        if (leftOperandSqlDataType is SqlDataType.VarChar or SqlDataType.Text)
        {
            leftOperandWithLogic = LengthOperatorHandler(leftOperandWithLogic);
        }

        return $"{leftOperandWithLogic} {SqlOperators.GreaterThan} {rightOperand}";
    }

    public string GreaterThanOrEqual(string leftOperand, string rightOperand, SqlOperandType rightOperandType,
        bool? delimitLeftOperand = null, bool? delimitRightOperand = null)
    {
        var left = TransformCase(leftOperand);
        var right = rightOperandType == SqlOperandType.Column
            ? OperandHandler(TransformCase(rightOperand), delimitRightOperand ?? _delimitString)
            : SqlString(rightOperand);
        return $"{OperandHandler(left, delimitLeftOperand ?? _delimitString)} {SqlOperators.GreaterThanOrEqual} {right}";
    }

    public string GreaterThanOrEqual(string leftOperand, Enum rightOperand, bool? delimitLeftOperand = null)
    {
        var transformed = TransformCase(leftOperand, EnumValueToString(rightOperand));
        return $"{OperandHandler(transformed.left, delimitLeftOperand ?? _delimitString)} {SqlOperators.GreaterThanOrEqual} {transformed.right}";
    }

    public string GreaterThanOrEqual(string leftOperand, int rightOperand, SqlDataType leftOperandSqlDataType,
        bool? delimitLeftOperand = null)
    {
        var transformed = TransformCase(leftOperand);
        var leftOperandWithLogic = OperandHandler(transformed, delimitLeftOperand ?? _delimitString);
        if (leftOperandSqlDataType is SqlDataType.VarChar or SqlDataType.Text)
        {
            leftOperandWithLogic = LengthOperatorHandler(leftOperandWithLogic);
        }

        return $"{leftOperandWithLogic} {SqlOperators.GreaterThanOrEqual} {rightOperand}";
    }

    public string LessThan(string leftOperand, string rightOperand, SqlOperandType rightOperandType,
        bool? delimitLeftOperand = null, bool? delimitRightOperand = null)
    {
        var left = TransformCase(leftOperand);
        var right = rightOperandType == SqlOperandType.Column
            ? OperandHandler(TransformCase(rightOperand), delimitRightOperand ?? _delimitString)
            : SqlString(rightOperand);
        return $"{OperandHandler(left, delimitLeftOperand ?? _delimitString)} {SqlOperators.LessThan} {right}";
    }

    public string LessThan(string leftOperand, Enum rightOperand, bool? delimitLeftOperand = null)
    {
        var transformed = TransformCase(leftOperand, EnumValueToString(rightOperand));
        return $"{OperandHandler(transformed.left, delimitLeftOperand ?? _delimitString)} {SqlOperators.LessThan} {transformed.right}";
    }

    public string LessThan(string leftOperand, int rightOperand, SqlDataType leftOperandSqlDataType,
        bool? delimitLeftOperand = null)
    {
        var transformed = TransformCase(leftOperand);
        var leftOperandWithLogic = OperandHandler(transformed, delimitLeftOperand ?? _delimitString);
        if (leftOperandSqlDataType is SqlDataType.VarChar or SqlDataType.Text)
        {
            leftOperandWithLogic = LengthOperatorHandler(leftOperandWithLogic);
        }

        return $"{leftOperandWithLogic} {SqlOperators.LessThan} {rightOperand}";
    }

    public string LessThanOrEqual(string leftOperand, string rightOperand, SqlOperandType rightOperandType,
        bool? delimitLeftOperand = null, bool? delimitRightOperand = null)
    {
        var left = TransformCase(leftOperand);
        var right = rightOperandType == SqlOperandType.Column
            ? OperandHandler(TransformCase(rightOperand), delimitRightOperand ?? _delimitString)
            : SqlString(rightOperand);
        return $"{OperandHandler(left, delimitLeftOperand ?? _delimitString)} {SqlOperators.LessThanOrEqual} {right}";
    }

    public string LessThanOrEqual(string leftOperand, Enum rightOperand, bool? delimitLeftOperand = null)
    {
        var transformed = TransformCase(leftOperand, EnumValueToString(rightOperand));
        return $"{OperandHandler(transformed.left, delimitLeftOperand ?? _delimitString)} {SqlOperators.LessThanOrEqual} {transformed.right}";
    }

    public string LessThanOrEqual(string leftOperand, int rightOperand, SqlDataType leftOperandSqlDataType,
        bool? delimitLeftOperand = null)
    {
        var transformed = TransformCase(leftOperand);
        var leftOperandWithLogic = OperandHandler(transformed, delimitLeftOperand ?? _delimitString);
        if (leftOperandSqlDataType is SqlDataType.VarChar or SqlDataType.Text)
        {
            leftOperandWithLogic = LengthOperatorHandler(leftOperandWithLogic);
        }

        return $"{leftOperandWithLogic} {SqlOperators.LessThanOrEqual} {rightOperand}";
    }

    public string Between(string columnName, string leftOperand,
        string rightOperand, bool? delimitColumnName = null)
    {
        var transformed = TransformCase(columnName);
        return $"{OperandHandler(transformed, delimitColumnName ?? _delimitString)} {SqlOperators.Between} {SqlString(leftOperand)} {SqlOperators.And} {SqlString(rightOperand)}";
    }

    public string Between(string columnName, int leftOperand,
        int rightOperand, bool? delimitColumnName = null)
    {
        var transformed = TransformCase(columnName);
        return $"{OperandHandler(transformed, delimitColumnName ?? _delimitString)} {SqlOperators.Between} {leftOperand} {SqlOperators.And} {rightOperand}";
    }

    public string Between(string columnName, double leftOperand,
        double rightOperand, bool? delimitColumnName = null)
    {
        var transformed = TransformCase(columnName);
        return $"{OperandHandler(transformed, delimitColumnName ?? _delimitString)} {SqlOperators.Between} {leftOperand.ToString(CultureInfo.InvariantCulture)} {SqlOperators.And} {rightOperand.ToString(CultureInfo.InvariantCulture)}";
    }

    public string NotBetween(string columnName, string leftOperand,
        string rightOperand, bool? delimitColumnName = null)
    {
        var transformed = TransformCase(columnName);
        return $"{OperandHandler(transformed, delimitColumnName ?? _delimitString)} {SqlOperators.NotBetween} {SqlString(leftOperand)} {SqlOperators.And} {SqlString(rightOperand)}";
    }

    public string NotBetween(string columnName, int leftOperand,
        int rightOperand, bool? delimitColumnName = null)
    {
        var transformed = TransformCase(columnName);
        return $"{OperandHandler(transformed, delimitColumnName ?? _delimitString)} {SqlOperators.NotBetween} {leftOperand} {SqlOperators.And} {rightOperand}";
    }

    public string NotBetween(string columnName, double leftOperand,
        double rightOperand, bool? delimitColumnName = null)
    {
        var transformed = TransformCase(columnName);
        return $"{OperandHandler(transformed, delimitColumnName ?? _delimitString)} {SqlOperators.NotBetween} {leftOperand.ToString(CultureInfo.InvariantCulture)} {SqlOperators.And} {rightOperand.ToString(CultureInfo.InvariantCulture)}";
    }

    public string IsNull(string leftOperand, bool? delimitLeftOperand = null)
    {
        var transformed = TransformCase(leftOperand);
        var leftOperandWithLogic = OperandHandler(transformed, delimitLeftOperand ?? _delimitString);
        return NormalizeAndTrim($"{leftOperandWithLogic} {SqlOperators.Is} {SqlOperators.Null}");
    }

    public string IsNotNull(string leftOperand, bool? delimitLeftOperand = null)
    {
        var transformed = TransformCase(leftOperand);
        var leftOperandWithLogic = OperandHandler(transformed, delimitLeftOperand ?? _delimitString);
        return NormalizeAndTrim($"{leftOperandWithLogic} {SqlOperators.IsNot} {SqlOperators.Null}");
    }

    public string Math<T>(ICollection<(string column, SqlMathOperator? mathOperator)> columnWithOperators,
        SqlComparisonOperator comparisonOperator, T value, bool? delimitColumns = null)
        where T : struct, INumber<T>
    {
        var delimit = delimitColumns ?? _delimitString;
        if (_rdbms == Rdbms.Oracle && columnWithOperators.Any(static x => x.mathOperator == SqlMathOperator.Modulo))
        {
            var oracleExpr = BuildOracleMathExpression(columnWithOperators, delimit);
            return NormalizeAndTrim(
                $"{oracleExpr} {GetComparisonOperatorString(comparisonOperator)} {value.ToString(null, CultureInfo.InvariantCulture)}");
        }

        var sb = new StringBuilder();

        foreach (var item in columnWithOperators)
        {
            sb.Append(OperandHandler(TransformCase(item.column), delimit));

            switch (item.mathOperator)
            {
                case null:
                    continue;
                case SqlMathOperator.Add:
                    sb.Append($" {SqlOperators.Add} ");
                    break;
                case SqlMathOperator.Subtract:
                    sb.Append($" {SqlOperators.Subtract} ");
                    break;
                case SqlMathOperator.Multiply:
                    sb.Append($" {SqlOperators.Multiply} ");
                    break;
                case SqlMathOperator.Divide:
                    sb.Append($" {SqlOperators.Divide} ");
                    break;
                case SqlMathOperator.Modulo:
                    sb.Append($" {SqlOperators.Modulo} ");
                    break;
                default:
                    throw new InvalidEnumArgumentException();
            }
        }

        var str = sb.ToString();

        return NormalizeAndTrim($"{str} {GetComparisonOperatorString(comparisonOperator)} {value.ToString(null, CultureInfo.InvariantCulture)}");
    }

    private string BuildOracleMathExpression(
        ICollection<(string column, SqlMathOperator? mathOperator)> columnWithOperators,
        bool delimit)
    {
        var additive = new StringBuilder();
        string? currentTerm = null;
        SqlMathOperator? pendingMulOp = null;

        foreach (var item in columnWithOperators)
        {
            var col = OperandHandler(TransformCase(item.column), delimit);
            if (currentTerm is null)
            {
                currentTerm = col;
            }
            else if (pendingMulOp == SqlMathOperator.Modulo)
            {
                currentTerm = $"MOD({currentTerm}, {col})";
            }
            else if (pendingMulOp == SqlMathOperator.Multiply)
            {
                currentTerm = $"{currentTerm} {SqlOperators.Multiply} {col}";
            }
            else if (pendingMulOp == SqlMathOperator.Divide)
            {
                currentTerm = $"{currentTerm} {SqlOperators.Divide} {col}";
            }

            pendingMulOp = null;
            switch (item.mathOperator)
            {
                case null:
                    additive.Append(currentTerm);
                    currentTerm = null;
                    break;
                case SqlMathOperator.Add:
                    additive.Append(currentTerm).Append($" {SqlOperators.Add} ");
                    currentTerm = null;
                    break;
                case SqlMathOperator.Subtract:
                    additive.Append(currentTerm).Append($" {SqlOperators.Subtract} ");
                    currentTerm = null;
                    break;
                case SqlMathOperator.Multiply:
                case SqlMathOperator.Divide:
                case SqlMathOperator.Modulo:
                    pendingMulOp = item.mathOperator;
                    break;
                default:
                    throw new InvalidEnumArgumentException();
            }
        }

        if (currentTerm is not null)
        {
            additive.Append(currentTerm);
        }

        return additive.ToString();
    }

    private string LengthOperatorHandler(string data)
    {
        return _rdbms switch
        {
            Rdbms.SqlServer => $"LEN({data})",
            Rdbms.PostgreSql => $"length({data})",
            Rdbms.MySql => $"CHAR_LENGTH({data})",
            Rdbms.Oracle => $"LENGTH({data})",
            _ => throw new ArgumentOutOfRangeException(nameof(_rdbms), _rdbms, $"Unsupported RDBMS '{_rdbms}'.")
        };
    }

    private string FormatBooleanLiteral(bool value) =>
        _rdbms is Rdbms.Oracle or Rdbms.SqlServer
            ? value ? "1" : "0"
            : value ? "TRUE" : "FALSE";

    private string OperandHandler(string value, bool delimit)
    {
        if (value.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("SQL identifiers cannot contain null (\\0) characters.", nameof(value));
        }

        if (delimit)
        {
            return DelimitString(value);
        }

        if (!SqlCheckRenderer.IsValidUnquotedIdentifier(value))
        {
            throw new ArgumentException(
                $"Unquoted SQL identifier '{value}' contains disallowed characters. Enable identifier delimiting or use a valid SQL identifier.",
                nameof(value));
        }

        return value;
    }

    private static string EnumValueToString(Enum value) =>
        Enum.GetUnderlyingType(value.GetType()) == typeof(ulong)
            ? Convert.ToUInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)
            : Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);

    private static string CommaSeparatedCollectionData(ICollection<Enum> collection) =>
        CommaSeparatedCollectionDataMaker(collection, EnumValueToString);

    private static string CommaSeparatedCollectionData(ICollection<int> collection) =>
        CommaSeparatedCollectionDataMaker<int, int>(collection);

    private string CommaSeparatedCollectionData(ICollection<string> collection) =>
        CommaSeparatedCollectionDataMaker(collection, SqlString);

    private static string CommaSeparatedCollectionDataMaker<TCollection, TValue>(
        ICollection<TCollection> collection, Func<TCollection, TValue>? logic = null)
    {
        var sb = new StringBuilder();
        var size = collection.Count;
        var counter = 0;

        foreach (var item in collection)
        {
            if (counter >= 1 && counter != size)
            {
                sb.Append(", ");
            }

            if (logic is not null)
            {
                sb.Append(logic(item));
            }
            else
            {
                sb.Append(item);
            }

            counter += 1;
        }

        return sb.ToString();
    }

    private static void ThrowIfEmptyCollection<T>(ICollection<T> collection, string paramName)
    {
        if (collection.Count == 0)
        {
            throw new ArgumentException("Collection cannot be empty.", paramName);
        }
    }

    private static string WrapWithParentheses(string text) => $"({text})";

    private string SqlString(string text)
    {
        var escaped = _rdbms == Rdbms.MySql
            ? text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "''", StringComparison.Ordinal)
            : text.Replace("'", "''", StringComparison.Ordinal);
        return $"'{escaped}'";
    }

    private string DelimitString(string text)
    {
        return _rdbms switch
        {
            Rdbms.PostgreSql => $"\"{text.Replace("\"", "\"\"")}\"",
            Rdbms.MySql => $"`{text.Replace("`", "``")}`",
            Rdbms.SqlServer => $"[{text.Replace("]", "]]")}]",
            Rdbms.Oracle => $"\"{text.Replace("\"", "\"\"")}\"",
            _ => throw new ArgumentOutOfRangeException(nameof(_rdbms), _rdbms, $"Unsupported RDBMS '{_rdbms}'.")
        };
    }

    private static string NormalizeAndTrim(StringBuilder input)
    {
        if (input.Length == 0)
        {
            return input.ToString();
        }

        var writeIndex = 0;
        var skipped = false;

        for (var readIndex = 0; readIndex < input.Length; readIndex++)
        {
            var c = input[readIndex];
            if (char.IsWhiteSpace(c))
            {
                if (skipped) continue;
                input[writeIndex++] = ' ';
                skipped = true;
            }
            else
            {
                skipped = false;
                input[writeIndex++] = c;
            }
        }

        input.Length = writeIndex;
        return input.ToString().Trim();
    }

    private static string NormalizeAndTrim(string input)
    {
        return NormalizeAndTrim(new StringBuilder(input));
    }
}
