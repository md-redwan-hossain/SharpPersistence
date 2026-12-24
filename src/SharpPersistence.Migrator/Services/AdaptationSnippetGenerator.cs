using System.Globalization;
using System.Text;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Dialects;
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

        var parts = new List<string>();
        var start = -1;
        for (var i = 0; i < columnName.Length; i++)
        {
            if (char.IsLetterOrDigit(columnName[i]))
            {
                if (start < 0)
                {
                    start = i;
                }
            }
            else if (start >= 0)
            {
                parts.Add(columnName[start..i]);
                start = -1;
            }
        }

        if (start >= 0)
        {
            parts.Add(columnName[start..]);
        }

        if (parts.Count == 0)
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
        string? explicitColumnName = null,
        SqlDialect? dialect = null,
        string? csharpClrTypeName = null,
        Type? currentProviderClrType = null,
        bool isEnum = false,
        OracleDbCompatibility oracleCompatibility = OracleDbCompatibility.Oracle19,
        bool? csharpIsUnicode = null)
    {
        var calls = new List<string>();
        if (!string.IsNullOrWhiteSpace(explicitColumnName))
        {
            calls.Add($""".HasColumnName("{EscapeCSharp(explicitColumnName)}")""");
        }

        string? conv = null;
        if (includeType && !string.IsNullOrWhiteSpace(liveSqlType))
        {
            var upper = liveSqlType.Trim().ToUpperInvariant();
            var isOracle = dialect == SqlDialect.Oracle;
            conv = dialect.HasValue && !string.IsNullOrWhiteSpace(csharpClrTypeName)
                ? TryResolvePredefinedConversionProviderType(dialect.Value, csharpClrTypeName, liveSqlType, currentProviderClrType, isEnum)
                : null;
            if (conv is not null)
            {
                calls.Add($".HasConversion<{conv}>()");
            }

            if (TryParseBaseAndArgs(upper, out var baseType, out var arg1, out var arg2))
            {
                if (baseType is "VARCHAR" or "VARCHAR2" or "NVARCHAR" or "NVARCHAR2" or "CHARACTER VARYING")
                {
                    calls.Add($".HasMaxLength({arg1})");
                    if (isOracle)
                    {
                        if (baseType is "VARCHAR2" or "VARCHAR")
                        {
                            calls.Add(".IsUnicode(false)");
                        }
                        else if (csharpIsUnicode == false)
                        {
                            calls.Add(".IsUnicode()");
                        }
                    }
                }
                else if (baseType is "NUMBER" or "NUMERIC" or "DECIMAL" && arg2 is > 0)
                {
                    calls.Add($".HasPrecision({arg1}, {arg2.Value})");
                }
                else if (conv is null || dialect is not { } d1 || !IsConversionDefaultCompatible(d1, conv, liveSqlType, oracleCompatibility))
                {
                    calls.Add($""".HasColumnType("{EscapeCSharp(liveSqlType.Trim())}")""");
                    if (isOracle && baseType is "CHAR" or "CHARACTER")
                    {
                        calls.Add(".IsUnicode(false)");
                    }
                }
            }
            else if (isOracle && upper == "CLOB")
            {
                calls.Add(".IsUnicode(false)");
            }
            else if (isOracle && upper == "NCLOB" && csharpIsUnicode == false)
            {
                calls.Add(".IsUnicode()");
            }
            else if (conv is null || dialect is not { } d2 || !IsConversionDefaultCompatible(d2, conv, liveSqlType, oracleCompatibility))
            {
                calls.Add($""".HasColumnType("{EscapeCSharp(liveSqlType.Trim())}")""");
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

        var primary = FormatPropertyChain(propertyName, calls, linePrefix: string.Empty);
        if (conv is not null && !string.IsNullOrWhiteSpace(csharpClrTypeName))
        {
            var efCtor = TryResolveEfCoreConverterCtor(NormalizeClrTypeName(csharpClrTypeName), conv, isEnum);
            if (efCtor is not null)
            {
                var altCalls = calls.Select(c => c == $".HasConversion<{conv}>()" ? $".HasConversion({efCtor})" : c).ToList();
                var altChain = FormatPropertyChain(propertyName, altCalls, linePrefix: "// ");
                return $"{primary}{Environment.NewLine}{Environment.NewLine}// If using the EF Core Bridge:{Environment.NewLine}{altChain}";
            }
        }

        return primary;
    }

    private static string FormatPropertyChain(string propertyName, IReadOnlyList<string> calls, string linePrefix)
    {
        if (calls.Count == 1)
        {
            return $"{linePrefix}builder.Property(x => x.{propertyName}){calls[0]};";
        }

        var sb = new StringBuilder();
        sb.Append(linePrefix).Append("builder.Property(x => x.").Append(propertyName).Append(')');
        for (var i = 0; i < calls.Count; i++)
        {
            sb.Append(Environment.NewLine)
              .Append(linePrefix)
              .Append("    ")
              .Append(calls[i]);
        }

        sb.Append(';');
        return sb.ToString();
    }

    internal static string? TryResolvePredefinedConversionProviderType(
        SqlDialect dialect,
        string csharpClrTypeName,
        string liveSqlType,
        Type? currentProviderClrType = null,
        bool isEnum = false)
    {
        var source = NormalizeClrTypeName(csharpClrTypeName);
        if (string.IsNullOrWhiteSpace(source) || source == "object") return null;

        var target = MapLiveSqlTypeToConversionProviderClr(dialect, source, liveSqlType);
        if (string.IsNullOrWhiteSpace(target) || target == "object" ||
            string.Equals(source, target, StringComparison.Ordinal))
        {
            return null;
        }

        if (currentProviderClrType is not null)
        {
            var currentUnderlying = Nullable.GetUnderlyingType(currentProviderClrType) ?? currentProviderClrType;
            if (string.Equals(NormalizeClrTypeName(currentUnderlying.Name), target, StringComparison.Ordinal))
            {
                return null;
            }
        }

        return IsEfCorePredefinedConversion(source, target, isEnum) ? target : null;
    }

    private static string MapLiveSqlTypeToConversionProviderClr(SqlDialect dialect, string sourceClr, string liveSqlType)
    {
        var upper = (liveSqlType ?? string.Empty).Trim().ToUpperInvariant();
        if (TryParseBaseAndArgs(upper, out var baseType, out var arg1, out var arg2))
        {
            if (sourceClr == "string" && baseType is "CHAR" or "NCHAR" or "CHARACTER" && arg1 == 1)
                return "char";
            if (baseType is "NUMBER" && arg2 is null or 0)
                return arg1 switch { 1 => "bool", <= 3 => "byte", <= 5 => "short", <= 10 => "int", <= 19 => "long", _ => "decimal" };
        }

        return MapLiveSqlTypeToClr(dialect, liveSqlType ?? string.Empty);
    }

    private static bool IsEfCorePredefinedConversion(string source, string target, bool isEnum)
    {
        if (target == "string")
            return source is "DateOnly" or "TimeOnly" or "DateTime" or "DateTimeOffset" or "TimeSpan"
                or "Guid" or "bool" or "char" or "byte[]" or "Uri" or "IPAddress" or "PhysicalAddress"
                || IsNumericClrType(source) || isEnum;

        if (source == "string")
            return target is "bool" or "char" or "DateOnly" or "TimeOnly" or "DateTime"
                or "DateTimeOffset" or "TimeSpan" or "Guid" or "byte[]" || IsNumericClrType(target);

        if (target == "long" && source is "DateTime" or "DateTimeOffset" or "TimeOnly" or "TimeSpan")
            return true;

        if (target == "byte[]")
            return source is "Guid" or "DateTimeOffset" or "IPAddress" or "PhysicalAddress" || IsNumericClrType(source);

        return IsNumericClrType(target) && (source == "bool" || IsNumericClrType(source) || isEnum);
    }

    private static bool IsNumericClrType(string clrType) => clrType is
        "byte" or "sbyte" or "short" or "ushort" or "int" or "uint"
        or "long" or "ulong" or "float" or "double" or "decimal";

    private static string NormalizeClrTypeName(string clrTypeName)
    {
        var trimmed = clrTypeName.Trim().TrimEnd('?');
        var lastDot = trimmed.LastIndexOf('.');
        if (lastDot >= 0 && lastDot < trimmed.Length - 1) trimmed = trimmed[(lastDot + 1)..];
        return trimmed switch
        {
            "String" => "string", "Boolean" => "bool", "Char" => "char",
            "Byte" => "byte", "SByte" => "sbyte", "Int16" => "short", "UInt16" => "ushort",
            "Int32" => "int", "UInt32" => "uint", "Int64" => "long", "UInt64" => "ulong",
            "Single" => "float", "Double" => "double", "Decimal" => "decimal",
            "Byte[]" => "byte[]", "Object" => "object",
            _ => trimmed
        };
    }

    private static bool IsConversionDefaultCompatible(
        SqlDialect dialect,
        string providerClrName,
        string liveSqlType,
        OracleDbCompatibility oracleCompatibility = OracleDbCompatibility.Oracle19)
    {
        var providerType = providerClrName switch
        {
            "string" => typeof(string), "bool" => typeof(bool), "char" => typeof(char),
            "byte" => typeof(byte), "sbyte" => typeof(sbyte), "short" => typeof(short), "ushort" => typeof(ushort),
            "int" => typeof(int), "uint" => typeof(uint), "long" => typeof(long), "ulong" => typeof(ulong),
            "float" => typeof(float), "double" => typeof(double), "decimal" => typeof(decimal),
            "byte[]" => typeof(byte[]), "DateOnly" => typeof(DateOnly), "TimeOnly" => typeof(TimeOnly),
            "DateTime" => typeof(DateTime), "DateTimeOffset" => typeof(DateTimeOffset),
            "TimeSpan" => typeof(TimeSpan), "Guid" => typeof(Guid),
            _ => null
        };
        if (providerType is null) return false;
        var defaultSql = dialect == SqlDialect.Oracle && providerType == typeof(bool) && oracleCompatibility >= OracleDbCompatibility.Oracle23
            ? "BOOLEAN"
            : SqlTypeResolver.Resolve(dialect, providerType, null, null, null, null, null);
        return MigrationDialectRegistry.Get(dialect, oracleCompatibility).AreSqlTypesCompatible(defaultSql, liveSqlType);
    }

    private static string? TryResolveEfCoreConverterCtor(string source, string target, bool isEnum)
    {
        if (target == "string")
        {
            return source switch
            {
                "DateOnly" => "new DateOnlyToStringConverter()",
                "TimeOnly" => "new TimeOnlyToStringConverter()",
                "DateTime" => "new DateTimeToStringConverter()",
                "DateTimeOffset" => "new DateTimeOffsetToStringConverter()",
                "TimeSpan" => "new TimeSpanToStringConverter()",
                "Guid" => "new GuidToStringConverter()",
                "bool" => """new BoolToStringConverter("False", "True")""",
                "char" => "new CharToStringConverter()",
                "byte[]" => "new BytesToStringConverter()",
                "Uri" => "new UriToStringConverter()",
                "IPAddress" => "new IPAddressToStringConverter()",
                "PhysicalAddress" => "new PhysicalAddressToStringConverter()",
                _ when IsNumericClrType(source) => $"new NumberToStringConverter<{source}>()",
                _ when isEnum => $"new EnumToStringConverter<{source}>()",
                _ => null
            };
        }

        if (source == "string")
        {
            return target switch
            {
                "bool" => "new StringToBoolConverter()",
                "char" => "new StringToCharConverter()",
                "DateOnly" => "new StringToDateOnlyConverter()",
                "TimeOnly" => "new StringToTimeOnlyConverter()",
                "DateTime" => "new StringToDateTimeConverter()",
                "DateTimeOffset" => "new StringToDateTimeOffsetConverter()",
                "TimeSpan" => "new StringToTimeSpanConverter()",
                "Guid" => "new StringToGuidConverter()",
                "byte[]" => "new StringToBytesConverter()",
                _ when IsNumericClrType(target) => $"new StringToNumberConverter<{target}>()",
                _ => null
            };
        }

        if (target == "long")
        {
            return source switch
            {
                "DateTime" => "new DateTimeToTicksConverter()",
                "DateTimeOffset" => "new DateTimeOffsetToBinaryConverter()",
                "TimeOnly" => "new TimeOnlyToTicksConverter()",
                "TimeSpan" => "new TimeSpanToTicksConverter()",
                _ when IsNumericClrType(source) => $"new CastingConverter<{source}, long>()",
                _ when isEnum => $"new EnumToNumberConverter<{source}, long>()",
                _ => null
            };
        }

        if (target == "byte[]")
        {
            return source switch
            {
                "Guid" => "new GuidToBytesConverter()",
                "DateTimeOffset" => "new DateTimeOffsetToBytesConverter()",
                "IPAddress" => "new IPAddressToBytesConverter()",
                "PhysicalAddress" => "new PhysicalAddressToBytesConverter()",
                _ when IsNumericClrType(source) => $"new NumberToBytesConverter<{source}>()",
                _ => null
            };
        }

        if (IsNumericClrType(target))
        {
            if (source == "bool") return $"new BoolToZeroOneConverter<{target}>()";
            if (IsNumericClrType(source)) return $"new CastingConverter<{source}, {target}>()";
            if (isEnum) return $"new EnumToNumberConverter<{source}, {target}>()";
        }

        return null;
    }

    internal static bool? InferOracleIsUnicode(string? sqlType)
    {
        if (string.IsNullOrWhiteSpace(sqlType))
        {
            return null;
        }

        var upper = sqlType.Trim().ToUpperInvariant();
        var baseType = TryParseBaseAndArgs(upper, out var parsedBase, out _, out _)
            ? parsedBase
            : upper;

        return baseType switch
        {
            "VARCHAR2" or "VARCHAR" or "CHAR" or "CHARACTER" or "CLOB" => false,
            "NVARCHAR2" or "NVARCHAR" or "NCHAR" or "NCLOB" => true,
            _ => null
        };
    }

    public static string? BuildUnmappedColumnConfigSnippet(
        string propertyName,
        string liveColumnName,
        string expectedDefaultColumnName,
        string liveSqlType,
        SqlDialect? dialect = null)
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
            explicitColumnName: needsColumnName ? liveColumnName : null,
            dialect: dialect);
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

    internal static string BuildTableNameConfigSnippet(string liveTableName, string? schema)
    {
        var escapedLive = EscapeCSharp(liveTableName);
        return string.IsNullOrWhiteSpace(schema)
            ? $"""builder.ToTable("{escapedLive}");"""
            : $"""builder.ToTable("{escapedLive}", "{EscapeCSharp(schema)}");""";
    }

    internal static string EscapeCSharp(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);
}
