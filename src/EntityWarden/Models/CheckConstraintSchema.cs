using System.Text.Json.Serialization;

namespace EntityWarden.Models;

internal sealed class CheckConstraintSchema
{
    public string Name { get; set; } = string.Empty;
    public string Sql { get; set; } = string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsNotValid { get; set; }
}