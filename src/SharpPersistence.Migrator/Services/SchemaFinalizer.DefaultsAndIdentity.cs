using System.Globalization;
using System.Reflection;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Services;

internal static partial class SchemaFinalizer
{
    private sealed class ConverterReflectionInfo(PropertyInfo? providerClrTypeProp, PropertyInfo? convertToProviderProp)
    {
        public PropertyInfo? ProviderClrTypeProp { get; } = providerClrTypeProp;
        public PropertyInfo? ConvertToProviderProp { get; } = convertToProviderProp;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Type, ConverterReflectionInfo> ConverterInfoCache = new();

    private static ConverterReflectionInfo GetConverterInfo(Type converterType) =>
        ConverterInfoCache.GetValue(
            converterType,
            static t => new ConverterReflectionInfo(
                t.GetProperty("ProviderClrType"),
                t.GetProperty("ConvertToProvider")));

    internal static string FormatDefaultLiteral(
        object? value,
        SqlDialect dialect,
        IReadOnlyDictionary<string, PostgresEnumSchema> enumLookup,
        object? valueConverter = null,
        Type? providerClrType = null)
    {
        if (value is not null && valueConverter is not null)
        {
            var info = GetConverterInfo(valueConverter.GetType());
            if (info.ConvertToProviderProp?.GetValue(valueConverter) is Func<object?, object?> convertToProvider)
            {
                var converted = convertToProvider(value);
                var effectiveProviderType = providerClrType ?? info.ProviderClrTypeProp?.GetValue(valueConverter) as Type;
                return FormatDefaultLiteral(converted, dialect, enumLookup, valueConverter: null, providerClrType: effectiveProviderType);
            }
        }

        return value switch
        {
            null => "NULL",
            bool b => IsStringConverter(valueConverter, providerClrType)
                ? $"'{b.ToString().Replace("'", "''", StringComparison.Ordinal)}'"
                : IsNumericProviderType(providerClrType) || dialect == SqlDialect.Oracle
                    ? (b ? "1" : "0")
                    : (b ? "TRUE" : "FALSE"),
            Enum e => FormatEnumDefaultLiteral(e, dialect, enumLookup, valueConverter, providerClrType),
            _ when value is not string and not char && IsStringConverter(valueConverter, providerClrType) =>
                FormatConvertedStringLiteral(value),
            string s => $"'{s.Replace("'", "''", StringComparison.Ordinal)}'",
            char c => $"'{c.ToString().Replace("'", "''", StringComparison.Ordinal)}'",
            byte[] bytes => dialect == SqlDialect.Oracle
                ? $"HEXTORAW('{Convert.ToHexString(bytes)}')"
                : $"'\\x{Convert.ToHexStringLower(bytes)}'",
            Guid g => dialect == SqlDialect.Oracle
                ? $"HEXTORAW('{Convert.ToHexString(g.ToByteArray())}')"
                : $"'{g}'",
            DateTime dt => dialect == SqlDialect.Oracle
                ? $"TIMESTAMP '{dt.ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture)}'"
                : dt.Kind == DateTimeKind.Utc
                    ? $"'{dt.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture)}Z'"
                    : $"'{dt.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture)}'",
            DateTimeOffset dto => dialect == SqlDialect.Oracle
                ? $"TIMESTAMP '{dto.ToString("yyyy-MM-dd HH:mm:ss.fffffffzzz", CultureInfo.InvariantCulture)}'"
                : $"'{dto.ToString("yyyy-MM-dd HH:mm:ss.ffffffzzz", CultureInfo.InvariantCulture)}'",
            DateOnly d => dialect == SqlDialect.Oracle
                ? $"DATE '{d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}'"
                : $"'{d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}'",
            TimeOnly t => dialect == SqlDialect.Oracle
                ? $"INTERVAL '0 {t.ToString("HH:mm:ss.fffffff", CultureInfo.InvariantCulture)}' DAY(0) TO SECOND(7)"
                : $"'{t.ToString("HH:mm:ss.ffffff", CultureInfo.InvariantCulture)}'",
            TimeSpan ts => dialect == SqlDialect.Oracle
                ? FormatOracleIntervalLiteral(ts)
                : $"'{ts.ToString("c", CultureInfo.InvariantCulture)}'",
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => $"'{value.ToString()?.Replace("'", "''", StringComparison.Ordinal)}'"
        };
    }

    private static bool IsNumericProviderType(Type? providerClrType)
    {
        var t = providerClrType is null ? null : Nullable.GetUnderlyingType(providerClrType) ?? providerClrType;
        return t == typeof(byte) || t == typeof(sbyte) || t == typeof(short) || t == typeof(ushort) ||
               t == typeof(int) || t == typeof(uint) || t == typeof(long) || t == typeof(ulong) ||
               t == typeof(decimal);
    }

    private static bool IsStringConverter(object? valueConverter, Type? providerClrType) =>
        providerClrType == typeof(string) ||
        (valueConverter is not null &&
         GetConverterInfo(valueConverter.GetType()).ProviderClrTypeProp?.GetValue(valueConverter) as Type == typeof(string));

    private static string FormatConvertedStringLiteral(object value)
    {
        var str = value is IFormattable fmt
            ? fmt.ToString(null, CultureInfo.InvariantCulture)
            : value.ToString() ?? string.Empty;
        return $"'{str.Replace("'", "''", StringComparison.Ordinal)}'";
    }

    private static string FormatOracleIntervalLiteral(TimeSpan ts)
    {
        var sign = ts < TimeSpan.Zero ? "-" : string.Empty;
        var abs = ts.Duration();
        return $"INTERVAL '{sign}{abs.Days.ToString(CultureInfo.InvariantCulture)} {abs.ToString(@"hh\:mm\:ss\.fffffff", CultureInfo.InvariantCulture)}' DAY(8) TO SECOND(7)";
    }

    private static string FormatEnumDefaultLiteral(
        Enum value,
        SqlDialect dialect,
        IReadOnlyDictionary<string, PostgresEnumSchema> enumLookup,
        object? valueConverter,
        Type? providerClrType)
    {
        var enumType = value.GetType();
        if (dialect == SqlDialect.PostgreSql && valueConverter is null && providerClrType is null)
        {
            var key = enumType.FullName ?? enumType.Name;
            if (enumLookup.TryGetValue(key, out var pgEnum))
            {
                var rawName = value.ToString();
                var snakeName = NamingFormatter.Format(rawName, SqlIdentifierCase.LowerSnakeCase);
                var label = pgEnum.Labels.FirstOrDefault(l =>
                    string.Equals(l, rawName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(l, snakeName, StringComparison.OrdinalIgnoreCase)) ?? rawName;
                return $"'{label.Replace("'", "''", StringComparison.Ordinal)}'";
            }
        }

        if (IsStringConverter(valueConverter, providerClrType))
        {
            return $"'{value.ToString().Replace("'", "''", StringComparison.Ordinal)}'";
        }

        return Enum.GetUnderlyingType(enumType) == typeof(ulong)
            ? Convert.ToUInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)
            : Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
    }

    internal static (IdentityGenerationStrategy? Strategy, ValueGenerationMode ValueGenerated) ResolveAndValidateIdentity(
        ColumnDefinition cb,
        string entityName)
    {
        var strategy = cb.IdentityStrategy;
        var valueGenerated = cb.ValueGenerated;

        if (cb.IdentityOptions is not null)
        {
            if (valueGenerated == ValueGenerationMode.Never)
            {
                throw new InvalidOperationException(
                    $"Column '{cb.PropertyName}' on entity '{entityName}' cannot configure HasIdentityOptions together with ValueGeneratedNever().");
            }

            ValidateIdentityOptions(cb.IdentityOptions, cb.PropertyName, entityName);
            strategy ??= IdentityGenerationStrategy.ByDefault;
            if (valueGenerated == ValueGenerationMode.Default)
            {
                valueGenerated = ValueGenerationMode.OnAdd;
            }
        }

        return (strategy, valueGenerated);
    }

    private static void ValidateIdentityOptions(
        IdentityColumnOptions options,
        string propertyName,
        string entityName)
    {
        if (options.IncrementBy == 0)
        {
            throw new InvalidOperationException(
                $"Identity option IncrementBy for '{propertyName}' on entity '{entityName}' cannot be 0.");
        }

        if (options.NumbersToCache is < 1)
        {
            throw new InvalidOperationException(
                $"Identity option NumbersToCache for '{propertyName}' on entity '{entityName}' must be at least 1.");
        }

        if (options.MinValue.HasValue && options.MaxValue.HasValue && options.MinValue.Value > options.MaxValue.Value)
        {
            throw new InvalidOperationException(
                $"Identity option MinValue ({options.MinValue.Value}) cannot be greater than MaxValue ({options.MaxValue.Value}) for '{propertyName}' on entity '{entityName}'.");
        }

        if (options.MinValue.HasValue && options.StartValue < options.MinValue.Value)
        {
            throw new InvalidOperationException(
                $"Identity option StartValue ({options.StartValue}) cannot be less than MinValue ({options.MinValue.Value}) for '{propertyName}' on entity '{entityName}'.");
        }

        if (options.MaxValue.HasValue && options.StartValue > options.MaxValue.Value)
        {
            throw new InvalidOperationException(
                $"Identity option StartValue ({options.StartValue}) cannot be greater than MaxValue ({options.MaxValue.Value}) for '{propertyName}' on entity '{entityName}'.");
        }
    }

}
