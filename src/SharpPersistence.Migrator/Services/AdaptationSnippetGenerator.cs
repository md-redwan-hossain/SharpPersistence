using System.Globalization;
using System.Text;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Enums;

namespace SharpPersistence.Migrator.Services;

internal static class AdaptationSnippetGenerator
{
    public static string ToPascalCase(string columnName)
    {
        if (string.IsNullOrWhiteSpace(columnName))
        {
            return "Column";
        }

        var parts = columnName.Split(['_', '-', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return "Column";
        }

        var sb = new StringBuilder();
        foreach (var part in parts)
        {
            var isAllUpperOrLower = part.All(c => !char.IsLetter(c) || char.IsUpper(c)) ||
                                    part.All(c => !char.IsLetter(c) || char.IsLower(c));
            if (isAllUpperOrLower)
            {
                sb.Append(char.ToUpperInvariant(part[0]));
                if (part.Length > 1)
                {
                    sb.Append(part[1..].ToLowerInvariant());
                }
            }
            else
            {
                sb.Append(char.ToUpperInvariant(part[0]));
                if (part.Length > 1)
                {
                    sb.Append(part[1..]);
                }
            }
        }

        var result = sb.ToString();
        return char.IsDigit(result[0]) ? "_" + result : result;
    }

    public static string BuildUnmappedPropertySnippet(
        SqlDialect dialect,
        string columnName,
        string liveSqlType,
        bool isNullable,
        out string propertyName)
    {
        propertyName = ToPascalCase(columnName);
        var clrType = MapLiveSqlTypeToClr(dialect, liveSqlType);
        var nullableSuffix = isNullable ? "?" : string.Empty;
        return $"public required {clrType}{nullableSuffix} {propertyName} {{ get; set; }}";
    }

    public static string MapLiveSqlTypeToClr(SqlDialect dialect, string liveSqlType)
    {
        var raw = (liveSqlType ?? string.Empty).Trim();
        var upper = raw.ToUpperInvariant();

        if (upper.StartsWith("TIMESTAMP", StringComparison.Ordinal))
        {
            return upper.Contains("TIME ZONE", StringComparison.Ordinal) || upper.Contains("WITH LOCAL TIME ZONE", StringComparison.Ordinal)
                ? "DateTimeOffset"
                : "DateTime";
        }

        if (upper is "TIMESTAMPTZ")
        {
            return "DateTimeOffset";
        }

        if (upper == "DATE")
        {
            return dialect == SqlDialect.PostgreSql ? "DateOnly" : "DateTime";
        }

        if (upper.StartsWith("TIME", StringComparison.Ordinal))
        {
            return "TimeOnly";
        }

        if (upper is "BOOLEAN" or "BOOL")
        {
            return "bool";
        }

        if (upper is "UUID")
        {
            return "Guid";
        }

        if (upper is "SMALLINT" or "INT2")
        {
            return "short";
        }

        if (upper is "INTEGER" or "INT" or "INT4")
        {
            return "int";
        }

        if (upper is "BIGINT" or "INT8")
        {
            return "long";
        }

        if (upper is "REAL" or "FLOAT4" or "BINARY_FLOAT")
        {
            return "float";
        }

        if (upper is "DOUBLE PRECISION" or "FLOAT8" or "BINARY_DOUBLE" or "FLOAT")
        {
            return "double";
        }

        if (upper is "BYTEA" or "BLOB")
        {
            return "byte[]";
        }

        if (TryParseBaseAndArgs(upper, out var baseType, out var arg1, out var arg2))
        {
            if (baseType is "RAW")
            {
                return arg1 == 16 ? "Guid" : "byte[]";
            }

            if (baseType is "NUMBER")
            {
                if (arg2 is > 0)
                {
                    return "decimal";
                }

                return arg1 switch
                {
                    1 => "bool",
                    <= 4 => "short",
                    <= 9 => "int",
                    <= 18 => "long",
                    _ => "decimal"
                };
            }

            if (baseType is "NUMERIC" or "DECIMAL")
            {
                return "decimal";
            }

            if (baseType is "VARCHAR" or "VARCHAR2" or "NVARCHAR" or "NVARCHAR2" or "CHARACTER VARYING" or "CHAR" or "NCHAR" or "CHARACTER")
            {
                return "string";
            }
        }

        if (upper is "TEXT" or "CLOB" or "NCLOB" or "JSON" or "JSONB" or "XML" or "CITEXT" or "VARCHAR" or "VARCHAR2" or "NVARCHAR2" or "CHARACTER VARYING")
        {
            return "string";
        }

        if (upper is "NUMBER" or "NUMERIC" or "DECIMAL" or "MONEY")
        {
            return "decimal";
        }

        return "object";
    }

    public static string? BuildColumnConfigSnippet(
        string propertyName,
        string liveSqlType,
        bool liveIsNullable,
        bool includeType,
        bool includeNullability,
        string? explicitColumnName = null)
    {
        var calls = new List<string>();
        if (!string.IsNullOrWhiteSpace(explicitColumnName))
        {
            calls.Add($".HasColumnName(\"{EscapeCSharp(explicitColumnName)}\")");
        }

        if (includeType && !string.IsNullOrWhiteSpace(liveSqlType))
        {
            var upper = liveSqlType.Trim().ToUpperInvariant();
            if (TryParseBaseAndArgs(upper, out var baseType, out var arg1, out var arg2))
            {
                if (baseType is "VARCHAR" or "VARCHAR2" or "NVARCHAR" or "NVARCHAR2" or "CHARACTER VARYING")
                {
                    calls.Add($".HasMaxLength({arg1})");
                }
                else if (baseType is "NUMBER" or "NUMERIC" or "DECIMAL" && arg2 is > 0)
                {
                    calls.Add($".HasPrecision({arg1}, {arg2.Value})");
                }
                else
                {
                    calls.Add($".HasColumnType(\"{EscapeCSharp(liveSqlType.Trim())}\")");
                }
            }
            else
            {
                calls.Add($".HasColumnType(\"{EscapeCSharp(liveSqlType.Trim())}\")");
            }
        }

        if (includeNullability)
        {
            calls.Add(liveIsNullable ? ".IsRequired(false)" : ".IsRequired()");
        }

        if (calls.Count == 0)
        {
            return null;
        }

        return $"builder.Property(x => x.{propertyName}){string.Concat(calls)};";
    }

    public static string? BuildUnmappedColumnConfigSnippet(
        string propertyName,
        string liveColumnName,
        string expectedDefaultColumnName,
        string liveSqlType)
    {
        var needsColumnName = !string.Equals(liveColumnName, expectedDefaultColumnName, StringComparison.Ordinal);
        var upper = (liveSqlType ?? string.Empty).Trim().ToUpperInvariant();
        var needsTypeConfig = false;

        if (TryParseBaseAndArgs(upper, out var baseType, out var arg1, out var arg2))
        {
            if (baseType is "VARCHAR" or "VARCHAR2" or "NVARCHAR" or "NVARCHAR2" or "CHARACTER VARYING" && arg1 > 0)
            {
                needsTypeConfig = true;
            }
            else if (baseType is "NUMBER" or "NUMERIC" or "DECIMAL" && arg2 is > 0)
            {
                needsTypeConfig = true;
            }
            else if (baseType is "CHAR" or "NCHAR" or "CHARACTER" or "RAW")
            {
                needsTypeConfig = true;
            }
        }
        else if (upper is "JSON" or "JSONB" or "CLOB" or "NCLOB" or "XML" or "CITEXT")
        {
            needsTypeConfig = true;
        }

        if (!needsColumnName && !needsTypeConfig)
        {
            return null;
        }

        return BuildColumnConfigSnippet(
            propertyName,
            liveSqlType ?? string.Empty,
            liveIsNullable: false,
            includeType: needsTypeConfig,
            includeNullability: false,
            explicitColumnName: needsColumnName ? liveColumnName : null);
    }

    public static string BuildIndexConfigSnippet(
        IReadOnlyList<string> propertyNames,
        string indexName,
        bool isUnique)
    {
        var selector = FormatSelector(propertyNames);
        var sb = new StringBuilder();
        sb.Append($"builder.HasIndex({selector})");
        sb.Append($"\n    .HasDatabaseName(\"{EscapeCSharp(indexName)}\")");
        if (isUnique)
        {
            sb.Append("\n    .IsUnique()");
        }

        sb.Append(';');
        return sb.ToString();
    }

    public static string BuildForeignKeyConfigSnippet(
        IReadOnlyList<string> dependentProps,
        string principalEntityName,
        IReadOnlyList<string> principalProps,
        string constraintName,
        DbReferentialAction onDelete,
        bool isValidated)
    {
        var depSelector = FormatSelector(dependentProps);
        var prinSelector = FormatSelector(principalProps);
        var sb = new StringBuilder();
        sb.Append($"builder.HasForeignKey({depSelector})");
        sb.Append($"\n    .References<{principalEntityName}>({prinSelector})");
        sb.Append($"\n    .HasConstraintName(\"{EscapeCSharp(constraintName)}\")");
        if (onDelete != DbReferentialAction.NoAction)
        {
            sb.Append($"\n    .OnDelete(DbReferentialAction.{onDelete})");
        }

        if (!isValidated)
        {
            sb.Append("\n    .ValidateExistingRows(false)");
        }

        sb.Append(';');
        return sb.ToString();
    }

    public static string BuildPrimaryKeyConfigSnippet(
        IReadOnlyList<string> propertyNames,
        string? constraintName)
    {
        var selector = FormatSelector(propertyNames);
        return string.IsNullOrWhiteSpace(constraintName)
            ? $"builder.HasKey({selector});"
            : $"builder.HasKey({selector})\n    .HasName(\"{EscapeCSharp(constraintName)}\");";
    }

    private static string FormatSelector(IReadOnlyList<string> props) =>
        props.Count == 1
            ? $"x => x.{props[0]}"
            : $"x => new {{ {string.Join(", ", props.Select(p => $"x.{p}"))} }}";

    private static bool TryParseBaseAndArgs(string upperType, out string baseType, out int arg1, out int? arg2)
    {
        baseType = string.Empty;
        arg1 = 0;
        arg2 = null;

        var open = upperType.IndexOf('(');
        var close = upperType.IndexOf(')', open + 1);
        if (open <= 0 || close <= open + 1)
        {
            return false;
        }

        baseType = upperType[..open].Trim();
        var inner = upperType[(open + 1)..close].Trim();
        var parts = inner.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return false;
        }

        var firstToken = parts[0].Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
        if (!int.TryParse(firstToken, NumberStyles.None, CultureInfo.InvariantCulture, out arg1))
        {
            return false;
        }

        if (parts.Length >= 2)
        {
            var secondToken = parts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
            if (int.TryParse(secondToken, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed2))
            {
                arg2 = parsed2;
            }
        }

        return true;
    }

    private static string EscapeCSharp(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);
}
