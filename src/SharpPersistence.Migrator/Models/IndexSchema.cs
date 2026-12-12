using System.Text.Json.Serialization;

namespace SharpPersistence.Migrator.Models;

internal sealed class IndexKeySchema
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ColumnName { get; set; }

    [JsonIgnore]
    public string? PropertyName { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpressionSql { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OperatorClass { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsDescending { get; set; }

    [JsonIgnore]
    public bool IsExpression => !string.IsNullOrWhiteSpace(ExpressionSql);

    [JsonIgnore]
    public string DisplayText => IsExpression ? ExpressionSql! : (ColumnName ?? string.Empty);
}

internal sealed class IndexSchema
{
    public string Name { get; set; } = string.Empty;
    public List<IndexKeySchema> Keys { get; set; } = [];

    [JsonIgnore]
    public bool HasExpressionKeys => Keys.Any(static k => k.IsExpression);

    [JsonIgnore]
    public List<string> PropertyNames { get; set; } = [];

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsUnique { get; set; }

    [JsonIgnore]
    public bool IsCreatedConcurrently { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsDroppedConcurrently { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AreNullsDistinct { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FilterSql { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? IncludedColumnNames { get; set; }

    [JsonIgnore]
    public List<string>? IncludedPropertyNames { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Method { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Tablespace { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? StorageParameters { get; set; }

    [JsonIgnore]
    public Dictionary<string, string>? OperatorsByProperty { get; set; }
}
