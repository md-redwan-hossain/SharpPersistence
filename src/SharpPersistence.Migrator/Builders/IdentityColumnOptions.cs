using System.Text.Json.Serialization;

namespace SharpPersistence.Migrator.Builders;

public sealed record IdentityColumnOptions
{
    public required long StartValue { get; init; }
    public required long IncrementBy { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? MinValue { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? MaxValue { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Cyclic { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? NumbersToCache { get; init; }
}
