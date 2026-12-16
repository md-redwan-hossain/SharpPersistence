using System.Globalization;
using System.Text;
using SharpPersistence.Enums;
using SharpPersistence.Models.Internals;

namespace SharpPersistence.Builders;

internal static class SqlCheckRenderer
{
    private readonly record struct SqlExpressionDialectRules(
        string QuoteOpen,
        string QuoteClose,
        string LengthFunction,
        bool UseNumericBooleans);

    private static SqlExpressionDialectRules GetDialectRules(SqlDialect dialect) => dialect switch
    {
        SqlDialect.PostgreSql => new("\"", "\"", "length", UseNumericBooleans: false),
        SqlDialect.Oracle => new("\"", "\"", "LENGTH", UseNumericBooleans: true),
        SqlDialect.Sqlite => new("\"", "\"", "LENGTH", UseNumericBooleans: false),
        SqlDialect.MySql => new("`", "`", "CHAR_LENGTH", UseNumericBooleans: false),
        SqlDialect.SqlServer => new("[", "]", "LEN", UseNumericBooleans: true),
        _ => throw new ArgumentOutOfRangeException(nameof(dialect), dialect, $"Unsupported SQL dialect '{dialect}'.")
    };

    public static string Render(SqlExpression expression, SqlRenderContext ctx) => expression switch
    {
        SqlRawExpression raw => raw.Sql,
        SqlLiteralExpression lit => FormatLiteral(lit.Value, ctx.Dialect),
        SqlColumnExpression col => FormatColumn(col, ctx),
        SqlLengthExpression len => FormatLength(Render(len.Target, ctx), ctx.Dialect),
        SqlAbsExpression abs => $"ABS({Render(abs.Target, ctx)})",
        SqlTrimExpression trim => $"TRIM({Render(trim.Target, ctx)})",
        SqlCaseTransformExpression ct => $"{ct.FunctionName}({Render(ct.Target, ctx)})",
        SqlCoalesceExpression coal => $"COALESCE({Render(coal.Target, ctx)}, {Render(coal.Fallback, ctx)})",
        SqlDateDiffDaysExpression diff => FormatDateDiffDays(diff, ctx),
        SqlNotExpression not => $"{SqlOperators.Not} ({Render(not.Inner, ctx)})",
        SqlNullCheckExpression nc => $"{FormatNullCheckTarget(nc.Target, ctx)} {(nc.Negated ? $"{SqlOperators.IsNot} {SqlOperators.Null}" : $"{SqlOperators.Is} {SqlOperators.Null}")}",
        SqlBetweenExpression b => $"{Render(b.Target, ctx)} {(b.Negated ? SqlOperators.NotBetween : SqlOperators.Between)} {Render(b.Lower, ctx)} {SqlOperators.And} {Render(b.Upper, ctx)}",
        SqlInExpression i => $"{Render(i.Target, ctx)} {(i.Negated ? SqlOperators.NotIn : SqlOperators.In)} ({string.Join(", ", i.Values.Select(v => Render(v, ctx)))})",
        SqlLogicalExpression log => $"({string.Join($" {log.Operator} ", log.Operands.Select(o => FormatLogicalOperand(o, ctx)))})",
        SqlBinaryExpression bin => FormatBinary(bin, ctx),
        SqlCaseExpression c => FormatCase(c, ctx),
        _ => throw new NotSupportedException($"Unsupported expression node: {expression.GetType().Name}")
    };

    private static string FormatBinary(SqlBinaryExpression bin, SqlRenderContext ctx)
    {
        if (bin.Operator == SqlOperators.Modulo && ctx.Dialect == SqlDialect.Oracle)
        {
            return $"MOD({Render(bin.Left, ctx)}, {Render(bin.Right, ctx)})";
        }

        var left = ShouldWrapOperand(bin.Operator, bin.Left, isRightOperand: false, ctx.Dialect)
            ? $"({Render(bin.Left, ctx)})"
            : Render(bin.Left, ctx);

        if (bin.Right is SqlLiteralExpression { Value: null })
        {
            if (bin.Operator == SqlOperators.Equal)
            {
                return $"{left} {SqlOperators.Is} {SqlOperators.Null}";
            }

            if (bin.Operator == SqlOperators.NotEqual)
            {
                return $"{left} {SqlOperators.IsNot} {SqlOperators.Null}";
            }
        }

        var right = ShouldWrapOperand(bin.Operator, bin.Right, isRightOperand: true, ctx.Dialect)
            ? $"({Render(bin.Right, ctx)})"
            : Render(bin.Right, ctx);

        return $"{left} {bin.Operator} {right}";
    }

    private static string FormatLogicalOperand(SqlExpression operand, SqlRenderContext ctx)
    {
        var rendered = Render(operand, ctx);
        if (operand is SqlRawExpression && ContainsTopLevelLogicalKeyword(rendered, ctx.Dialect))
        {
            return $"({rendered})";
        }

        return rendered;
    }

    internal static bool ContainsTopLevelLogicalKeyword(string sql, SqlDialect dialect = SqlDialect.PostgreSql)
    {
        var depth = 0;
        var inSingle = false;
        var allowBackslashEscape = dialect == SqlDialect.MySql;
        for (var i = 0; i < sql.Length; i++)
        {
            var c = sql[i];
            if (inSingle)
            {
                if (allowBackslashEscape && c == '\\' && i + 1 < sql.Length)
                {
                    i++;
                }
                else if (c == '\'' && i + 1 < sql.Length && sql[i + 1] == '\'')
                {
                    i++;
                }
                else if (c == '\'')
                {
                    inSingle = false;
                }

                continue;
            }

            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                i += 2;
                while (i < sql.Length && sql[i] != '\n' && sql[i] != '\r')
                {
                    i++;
                }

                continue;
            }

            if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < sql.Length && !(sql[i] == '*' && sql[i + 1] == '/'))
                {
                    i++;
                }

                i++;
                continue;
            }

            if (c == '\'')
            {
                inSingle = true;
            }
            else if (c == '(')
            {
                depth++;
            }
            else if (c == ')' && depth > 0)
            {
                depth--;
            }
            else if (depth == 0 && (MatchesKeyword(sql, i, "AND") || MatchesKeyword(sql, i, "OR")))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesKeyword(string sql, int index, string keyword)
    {
        if (index > 0 && (char.IsLetterOrDigit(sql[index - 1]) || sql[index - 1] == '_'))
        {
            return false;
        }

        var end = index + keyword.Length;
        if (end > sql.Length)
        {
            return false;
        }

        if (!sql.AsSpan(index, keyword.Length).Equals(keyword, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return end == sql.Length || (!char.IsLetterOrDigit(sql[end]) && sql[end] != '_');
    }

    private static string FormatDateDiffDays(SqlDateDiffDaysExpression diff, SqlRenderContext ctx)
    {
        var end = Render(diff.EndDate, ctx);
        var start = Render(diff.StartDate, ctx);
        return ctx.Dialect switch
        {
            SqlDialect.PostgreSql or SqlDialect.Oracle => $"{end} - {start}",
            SqlDialect.SqlServer => $"DATEDIFF(day, {start}, {end})",
            SqlDialect.MySql => $"DATEDIFF({end}, {start})",
            SqlDialect.Sqlite => $"(julianday({end}) - julianday({start}))",
            _ => throw new ArgumentOutOfRangeException(nameof(ctx), ctx.Dialect, $"Unsupported SQL dialect '{ctx.Dialect}'.")
        };
    }

    private static bool ShouldWrapOperand(string parentOp, SqlExpression operand, bool isRightOperand, SqlDialect dialect)
    {
        if (operand is SqlCaseExpression or SqlNotExpression or SqlNullCheckExpression or SqlBetweenExpression or SqlInExpression or SqlRawExpression)
        {
            return true;
        }

        if (operand is SqlDateDiffDaysExpression)
        {
            return GetArithmeticPrecedence(parentOp) > 0 && dialect is SqlDialect.PostgreSql or SqlDialect.Oracle;
        }

        if (operand is not SqlBinaryExpression child)
        {
            return false;
        }

        var parentPrec = GetArithmeticPrecedence(parentOp);
        var childPrec = GetArithmeticPrecedence(child.Operator);

        if (childPrec == 0)
        {
            return true;
        }

        if (parentPrec == 0)
        {
            return false;
        }

        if (childPrec < parentPrec)
        {
            return true;
        }

        return isRightOperand &&
               childPrec == parentPrec &&
               (parentOp is SqlOperators.Subtract or SqlOperators.Divide or SqlOperators.Modulo ||
                child.Operator is SqlOperators.Divide or SqlOperators.Modulo);
    }

    private static string FormatNullCheckTarget(SqlExpression target, SqlRenderContext ctx)
    {
        var rendered = Render(target, ctx);
        var needsParens = target is SqlRawExpression or SqlLogicalExpression or SqlNotExpression
            or SqlCaseExpression or SqlBetweenExpression or SqlInExpression or SqlNullCheckExpression
            || (target is SqlBinaryExpression bin && GetArithmeticPrecedence(bin.Operator) == 0);
        return needsParens ? $"({rendered})" : rendered;
    }

    private static int GetArithmeticPrecedence(string op) => op switch
    {
        SqlOperators.Add or SqlOperators.Subtract => 1,
        SqlOperators.Multiply or SqlOperators.Divide or SqlOperators.Modulo => 2,
        _ => 0
    };

    private static string FormatCase(SqlCaseExpression c, SqlRenderContext ctx)
    {
        var whens = string.Join(" ", c.Branches.Select(b => $"WHEN {Render(b.Condition, ctx)} THEN {Render(b.Then, ctx)}"));
        var elsePart = c.Else is not null ? $" ELSE {Render(c.Else, ctx)}" : string.Empty;
        return $"CASE {whens}{elsePart} END";
    }

    private static string FormatColumn(SqlColumnExpression col, SqlRenderContext ctx)
    {
        string cased;
        if (col.ApplyCase && ctx.ColumnNameResolver?.Invoke(col.Name) is { Length: > 0 } resolvedName)
        {
            cased = resolvedName;
        }
        else if (col.ApplyCase)
        {
            cased = ctx.IdentifierCase switch
            {
                SqlIdentifierCase.LowerSnakeCase => ToSnakeCaseInvariant(col.Name, upper: false),
                SqlIdentifierCase.UpperSnakeCase => ToSnakeCaseInvariant(col.Name, upper: true),
                SqlIdentifierCase.PascalCase => ToPascalCaseInvariant(col.Name),
                SqlIdentifierCase.CamelCase => ToCamelCaseInvariant(col.Name),
                SqlIdentifierCase.LowerCase => col.Name.ToLowerInvariant(),
                SqlIdentifierCase.UpperCase => col.Name.ToUpperInvariant(),
                _ => col.Name
            };
        }
        else
        {
            cased = col.Name;
        }

        if (cased.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("SQL column identifiers cannot contain null (\\0) characters.", nameof(col));
        }

        var delimit = col.Delimit ?? ctx.DelimitIdentifiers;
        if (!delimit)
        {
            if (!IsValidUnquotedIdentifier(cased))
            {
                throw new ArgumentException(
                    $"Unquoted SQL column identifier '{cased}' contains disallowed characters. Enable identifier delimiting or use a valid SQL identifier.",
                    nameof(col));
            }

            return cased;
        }

        return DelimitIdentifier(cased, ctx.Dialect);
    }

    internal static string DelimitIdentifier(string identifier, SqlDialect dialect)
    {
        var rules = GetDialectRules(dialect);
        var escaped = string.IsNullOrEmpty(rules.QuoteClose)
            ? identifier
            : identifier.Replace(rules.QuoteClose, rules.QuoteClose + rules.QuoteClose, StringComparison.Ordinal);
        return $"{rules.QuoteOpen}{escaped}{rules.QuoteClose}";
    }

    internal static string ToSnakeCaseInvariant(string input, bool upper = false)
    {
        if (string.IsNullOrEmpty(input))
        {
            return input;
        }

        var sb = new StringBuilder(input.Length + 8);
        var prevUnderscore = false;
        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            if (c == '_')
            {
                sb.Append('_');
                prevUnderscore = true;
                continue;
            }

            if (c == '-' || c == ' ')
            {
                if (sb.Length > 0 && !prevUnderscore)
                {
                    sb.Append('_');
                    prevUnderscore = true;
                }

                continue;
            }

            if (char.IsUpper(c) && sb.Length > 0 && !prevUnderscore)
            {
                var prev = input[i - 1];
                var hasNextLower = i + 1 < input.Length && char.IsLower(input[i + 1]);
                if (char.IsLower(prev) || char.IsDigit(prev) || (char.IsUpper(prev) && hasNextLower))
                {
                    sb.Append('_');
                }
            }

            sb.Append(upper ? char.ToUpperInvariant(c) : char.ToLowerInvariant(c));
            prevUnderscore = false;
        }

        return sb.ToString();
    }

    internal static string ToPascalCaseInvariant(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return input;
        }

        var sb = new StringBuilder(input.Length);
        var capitalizeNext = true;
        foreach (var c in input)
        {
            if (c == '_' || c == ' ')
            {
                capitalizeNext = true;
                continue;
            }

            sb.Append(capitalizeNext ? char.ToUpperInvariant(c) : c);
            capitalizeNext = false;
        }

        return sb.ToString();
    }

    internal static string ToCamelCaseInvariant(string input)
    {
        var pascal = ToPascalCaseInvariant(input);
        if (pascal.Length == 0)
        {
            return pascal;
        }

        return string.Concat(char.ToLowerInvariant(pascal[0]).ToString(), pascal.AsSpan(1));
    }

    internal static bool IsValidUnquotedIdentifier(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        var segmentStart = true;

        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (c == '.')
            {
                if (segmentStart || i == name.Length - 1)
                {
                    return false;
                }

                segmentStart = true;
                continue;
            }

            if (segmentStart)
            {
                if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == '_'))
                {
                    return false;
                }

                segmentStart = false;
            }
            else if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '$'))
            {
                return false;
            }
        }

        return !segmentStart;
    }

    private static string FormatLength(string columnSql, SqlDialect dialect)
    {
        var fn = GetDialectRules(dialect).LengthFunction;
        return string.IsNullOrEmpty(fn) ? columnSql : $"{fn}({columnSql})";
    }

    private static string FormatLiteral(object? value, SqlDialect dialect) => value switch
    {
        null => SqlOperators.Null,
        bool b => GetDialectRules(dialect).UseNumericBooleans
            ? b ? "1" : "0"
            : b ? "TRUE" : "FALSE",
        Enum e => FormatEnumNumeric(e),
        char c => FormatStringLiteral(c.ToString(), dialect),
        string s => FormatStringLiteral(s, dialect),
        Guid g => dialect == SqlDialect.Oracle
            ? $"HEXTORAW('{Convert.ToHexString(g.ToByteArray())}')"
            : $"'{g}'",
        DateOnly d => dialect == SqlDialect.Oracle
            ? $"DATE '{d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}'"
            : $"'{d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}'",
        TimeOnly t => FormatTimeOnlyLiteral(t, dialect),
        TimeSpan ts => FormatTimeSpanLiteral(ts, dialect),
        DateTime dt => FormatDateTimeLiteral(dt, dialect),
        DateTimeOffset dto => FormatDateTimeOffsetLiteral(dto, dialect),
        sbyte sb => sb.ToString(CultureInfo.InvariantCulture),
        byte by => by.ToString(CultureInfo.InvariantCulture),
        short sh => sh.ToString(CultureInfo.InvariantCulture),
        ushort ush => ush.ToString(CultureInfo.InvariantCulture),
        int i => i.ToString(CultureInfo.InvariantCulture),
        uint ui => ui.ToString(CultureInfo.InvariantCulture),
        long l => l.ToString(CultureInfo.InvariantCulture),
        ulong ul => ul.ToString(CultureInfo.InvariantCulture),
        Int128 i128 => i128.ToString(CultureInfo.InvariantCulture),
        UInt128 u128 => u128.ToString(CultureInfo.InvariantCulture),
        decimal dec => dec.ToString(CultureInfo.InvariantCulture),
        System.Numerics.BigInteger bi => bi.ToString(CultureInfo.InvariantCulture),
        Half h => Half.IsFinite(h)
            ? h.ToString(CultureInfo.InvariantCulture)
            : throw new ArgumentOutOfRangeException(nameof(value), h, "Non-finite Half values cannot be rendered as SQL literals."),
        double d => double.IsFinite(d)
            ? d.ToString(CultureInfo.InvariantCulture)
            : throw new ArgumentOutOfRangeException(nameof(value), d, "Non-finite double values cannot be rendered as SQL literals."),
        float f => float.IsFinite(f)
            ? f.ToString(CultureInfo.InvariantCulture)
            : throw new ArgumentOutOfRangeException(nameof(value), f, "Non-finite float values cannot be rendered as SQL literals."),
        _ => value.ToString() is { } text ? FormatStringLiteral(text, dialect) : SqlOperators.Null
    };

    private static string FormatTimeSpanLiteral(TimeSpan ts, SqlDialect dialect)
    {
        var isNegative = ts < TimeSpan.Zero;
        var absTicks = isNegative ? (ulong)-(ts.Ticks + 1) + 1UL : (ulong)ts.Ticks;
        var days = absTicks / (ulong)TimeSpan.TicksPerDay;
        var rem = absTicks % (ulong)TimeSpan.TicksPerDay;
        var hours = rem / (ulong)TimeSpan.TicksPerHour;
        rem %= (ulong)TimeSpan.TicksPerHour;
        var minutes = rem / (ulong)TimeSpan.TicksPerMinute;
        rem %= (ulong)TimeSpan.TicksPerMinute;
        var seconds = rem / (ulong)TimeSpan.TicksPerSecond;
        var fracTicks = rem % (ulong)TimeSpan.TicksPerSecond;

        var sign = isNegative ? "-" : string.Empty;
        var timePart = fracTicks == 0
            ? string.Create(CultureInfo.InvariantCulture, $"{hours:00}:{minutes:00}:{seconds:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{hours:00}:{minutes:00}:{seconds:00}.{fracTicks:0000000}");

        return dialect switch
        {
            SqlDialect.Oracle => string.Create(CultureInfo.InvariantCulture, $"INTERVAL '{sign}{days} {timePart}' DAY(9) TO SECOND(7)"),
            SqlDialect.PostgreSql => days > 0
                ? string.Create(CultureInfo.InvariantCulture, $"'{sign}{days} {sign}{timePart}'")
                : $"'{sign}{timePart}'",
            SqlDialect.MySql => FormatMySqlTimeSpan(ts, sign, days, hours, minutes, seconds, fracTicks),
            SqlDialect.SqlServer => isNegative || days > 0
                ? throw new ArgumentOutOfRangeException(nameof(ts), ts, "SQL Server TIME literals must be non-negative and less than 24 hours.")
                : $"'{timePart}'",
            _ => $"'{ts.ToString("c", CultureInfo.InvariantCulture)}'"
        };
    }

    private static string FormatMySqlTimeSpan(
        TimeSpan ts,
        string sign,
        ulong days,
        ulong hours,
        ulong minutes,
        ulong seconds,
        ulong fracTicks)
    {
        var totalHours = days * 24UL + hours;
        if (totalHours > 838UL || (totalHours == 838UL && (minutes > 59UL || seconds > 59UL || fracTicks > 0UL)))
        {
            throw new ArgumentOutOfRangeException(nameof(ts), ts, "MySQL TIME literals must be between -838:59:59 and 838:59:59.");
        }

        var micros = fracTicks / 10UL;
        return micros == 0
            ? string.Create(CultureInfo.InvariantCulture, $"'{sign}{totalHours:00}:{minutes:00}:{seconds:00}'")
            : string.Create(CultureInfo.InvariantCulture, $"'{sign}{totalHours:00}:{minutes:00}:{seconds:00}.{micros:000000}'");
    }

    private static string FormatTimeOnlyLiteral(TimeOnly t, SqlDialect dialect)
    {
        var fracTicks = t.Ticks % TimeSpan.TicksPerSecond;
        if (dialect == SqlDialect.Oracle)
        {
            return fracTicks == 0
                ? $"INTERVAL '0 {t.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}' DAY(1) TO SECOND(7)"
                : $"INTERVAL '0 {t.ToString("HH:mm:ss.fffffff", CultureInfo.InvariantCulture)}' DAY(1) TO SECOND(7)";
        }

        if (dialect == SqlDialect.MySql)
        {
            var micros = fracTicks / 10;
            return micros == 0
                ? $"'{t.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}'"
                : $"'{t.ToString("HH:mm:ss.ffffff", CultureInfo.InvariantCulture)}'";
        }

        return fracTicks == 0
            ? $"'{t.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}'"
            : $"'{t.ToString("HH:mm:ss.fffffff", CultureInfo.InvariantCulture)}'";
    }

    private static string FormatDateTimeLiteral(DateTime dt, SqlDialect dialect)
    {
        var fracTicks = dt.Ticks % TimeSpan.TicksPerSecond;
        string fmt;
        if (dialect == SqlDialect.MySql)
        {
            fmt = fracTicks / 10 == 0 ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd HH:mm:ss.ffffff";
        }
        else
        {
            fmt = fracTicks == 0 ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd HH:mm:ss.fffffff";
        }

        var formatted = dt.ToString(fmt, CultureInfo.InvariantCulture);
        return dialect == SqlDialect.Oracle ? $"TIMESTAMP '{formatted}'" : $"'{formatted}'";
    }

    private static string FormatDateTimeOffsetLiteral(DateTimeOffset dto, SqlDialect dialect)
    {
        var fracTicks = dto.Ticks % TimeSpan.TicksPerSecond;
        if (dialect == SqlDialect.Oracle)
        {
            var fmt = fracTicks != 0 ? "yyyy-MM-dd HH:mm:ss.fffffff zzz" : "yyyy-MM-dd HH:mm:ss zzz";
            return $"TIMESTAMP '{dto.ToString(fmt, CultureInfo.InvariantCulture)}'";
        }

        if (dialect == SqlDialect.MySql)
        {
            var mysqlFmt = fracTicks / 10 != 0 ? "yyyy-MM-dd HH:mm:ss.ffffffzzz" : "yyyy-MM-dd HH:mm:sszzz";
            return $"'{dto.ToString(mysqlFmt, CultureInfo.InvariantCulture)}'";
        }

        var stdFmt = fracTicks != 0 ? "yyyy-MM-dd HH:mm:ss.fffffffzzz" : "yyyy-MM-dd HH:mm:sszzz";
        return $"'{dto.ToString(stdFmt, CultureInfo.InvariantCulture)}'";
    }

    internal static string FormatStringLiteral(string value, SqlDialect dialect)
    {
        if (value.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("SQL string literals cannot contain null (\\0) characters.", nameof(value));
        }

        var escaped = dialect == SqlDialect.MySql
            ? value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "''", StringComparison.Ordinal)
            : value.Replace("'", "''", StringComparison.Ordinal);
        return $"'{escaped}'";
    }

    internal static string FormatEnumNumeric(Enum value) =>
        Enum.GetUnderlyingType(value.GetType()) == typeof(ulong)
            ? Convert.ToUInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)
            : Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
}
