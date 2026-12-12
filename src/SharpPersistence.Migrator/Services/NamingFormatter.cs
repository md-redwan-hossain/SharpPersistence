using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Humanizer;
using SharpPersistence.Enums;

namespace SharpPersistence.Migrator.Services;

internal static class NamingFormatter
{
    private const int MaxFormatCacheEntries = 524_288;
    private static readonly ConcurrentDictionary<(string Identifier, SqlIdentifierCase Convention), string> FormatCache = new();
    private static int _formatCacheCount;

    public static string Format(string identifier, SqlIdentifierCase convention)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            return identifier;
        }

        if (FormatCache.TryGetValue((identifier, convention), out var cached))
        {
            return cached;
        }

        var formatted = convention switch
        {
            SqlIdentifierCase.PascalCase => ToPascalCaseInvariant(identifier),
            SqlIdentifierCase.CamelCase => ToCamelCaseInvariant(identifier),
            SqlIdentifierCase.LowerCase => identifier.ToLowerInvariant(),
            SqlIdentifierCase.UpperCase => identifier.ToUpperInvariant(),
            SqlIdentifierCase.UpperSnakeCase => identifier.Underscore().ToUpperInvariant(),
            _ => identifier.Underscore().ToLowerInvariant()
        };

        if (Volatile.Read(ref _formatCacheCount) < MaxFormatCacheEntries &&
            FormatCache.TryAdd((identifier, convention), formatted))
        {
            Interlocked.Increment(ref _formatCacheCount);
        }

        return formatted;
    }

    private static string ToPascalCaseInvariant(string input)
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

    private static string ToCamelCaseInvariant(string input)
    {
        var pascal = ToPascalCaseInvariant(input);
        if (pascal.Length == 0)
        {
            return pascal;
        }

        return string.Concat(char.ToLowerInvariant(pascal[0]).ToString(), pascal.AsSpan(1));
    }

    public static string FormatPrefix(string prefix, SqlIdentifierCase convention)
    {
        return convention is SqlIdentifierCase.LowerSnakeCase or SqlIdentifierCase.CamelCase or SqlIdentifierCase.LowerCase
            ? prefix.ToLowerInvariant()
            : prefix.ToUpperInvariant();
    }

    public static int GetMaxIdentifierBytes(SqlDialect dialect) => dialect switch
    {
        SqlDialect.PostgreSql => 63,
        SqlDialect.MySql => 64,
        SqlDialect.SqlServer => 128,
        SqlDialect.Oracle => 128,
        _ => 63
    };

    public static string TruncateIdentifier(string identifier, SqlDialect dialect)
    {
        if (string.IsNullOrEmpty(identifier))
        {
            return identifier;
        }

        var maxBytes = GetMaxIdentifierBytes(dialect);
        if (Encoding.UTF8.GetByteCount(identifier) <= maxBytes)
        {
            return identifier;
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identifier)))[..8];
        var suffix = $"_{hash}";
        var prefixBudget = maxBytes - Encoding.UTF8.GetByteCount(suffix);

        var sb = new StringBuilder();
        var usedBytes = 0;
        foreach (var rune in identifier.EnumerateRunes())
        {
            var runeBytes = rune.Utf8SequenceLength;
            if (usedBytes + runeBytes > prefixBudget)
            {
                break;
            }

            sb.Append(rune);
            usedBytes += runeBytes;
        }

        return sb.ToString().TrimEnd('_') + suffix;
    }

    private const string PostgresNotNullPrefix = "nn";
    private const string OracleNotNullPrefix = "NN";

    public static string FormatNotNullConstraintName(string tableName, string columnName, SqlDialect dialect)
    {
        var prefix = dialect == SqlDialect.Oracle ? OracleNotNullPrefix : PostgresNotNullPrefix;
        return TruncateIdentifier($"{prefix}_{tableName}_{columnName}", dialect);
    }
}