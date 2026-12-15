using System.Text.Json.Serialization;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Enums;

namespace SharpPersistence.Migrator.Models;

internal sealed class ColumnSchema
{
    public string PropertyName { get; set; } = string.Empty;
    public string ColumnName { get; set; } = string.Empty;

    [JsonIgnore]
    public string? PreviousColumnName { get; set; }

    [JsonIgnore]
    public string ClrTypeName { get; set; } = string.Empty;

    [JsonIgnore]
    public Type? ClrType { get; set; }

    [JsonIgnore]
    public bool IsEnum { get; set; }
    public string SqlType { get; set; } = string.Empty;

    [JsonIgnore]
    internal Func<string, string, string>? TypeConversionUsingResolver { get; set; }
    public bool IsNullable { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsNotValid { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxLength { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Precision { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Scale { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? IsUnicode { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DefaultValueSql { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsIdentity
    {
        get => IdentityStrategy is not null;
        set
        {
            if (value)
            {
                IdentityStrategy ??= IdentityGenerationStrategy.ByDefault;
            }
            else
            {
                IdentityStrategy = null;
                IdentityOptions = null;
            }
        }
    }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IdentityGenerationStrategy? IdentityStrategy { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IdentityColumnOptions? IdentityOptions { get; set; }

    [JsonIgnore]
    public ValueGenerationMode ValueGenerated { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ComputedColumnSql { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsComputedStored { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Comment { get; set; }

    [JsonIgnore]
    public bool IsConcurrencyToken { get; set; }

    [JsonIgnore]
    public bool IsRowVersion { get; set; }

    [JsonIgnore]
    public bool HasSentinel { get; set; }

    [JsonIgnore]
    public object? SentinelValue { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsSystemColumn { get; set; }

    [JsonIgnore]
    public Type? ProviderClrType { get; set; }

    [JsonIgnore]
    public object? ValueConverter { get; set; }

    [JsonIgnore]
    public bool IsOwnedColumn { get; set; }

    [JsonIgnore]
    public Dictionary<string, object?> Annotations { get; set; } = new(StringComparer.Ordinal);
}
