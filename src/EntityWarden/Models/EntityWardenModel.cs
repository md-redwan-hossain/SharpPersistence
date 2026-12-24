using System.Text.Json.Serialization;

namespace EntityWarden;

public sealed class EntityWardenModel
{
    internal const int CurrentSnapshotVersion = 1;

    [JsonConstructor]
    internal EntityWardenModel()
    {
    }

    /// <summary>
    /// Builds a compiled <see cref="EntityWardenModel"/> directly without a DI container.
    /// Call once at startup and reuse the returned instance across <c>DbContext</c> instances.
    /// </summary>
    public static EntityWardenModel Build(Action<EntityWardenOptionsBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var builder = new EntityWardenOptionsBuilder();
        configure(builder);
        return builder.Build().BuildModel();
    }

    [JsonInclude]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    internal int SnapshotVersion { get; set; }

    [JsonInclude]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal SqlDialect? Dialect { get; set; }

    [JsonInclude]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal string? LastScriptId { get; set; }

    [JsonInclude]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal List<PostgresExtensionSchema>? Extensions { get; set; }

    [JsonInclude]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal List<PostgresEnumSchema>? Enums { get; set; }

    [JsonInclude]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal List<SequenceSchema>? Sequences { get; set; }

    [JsonInclude]
    internal List<TableSchema> Tables { get; set; } = [];

    [JsonIgnore]
    internal Dictionary<Type, TableSchema> ByClrType { get; } = [];

    [JsonIgnore]
    internal Dictionary<string, Type> ClrTypeByEntityName { get; } = new(StringComparer.Ordinal);

    [JsonIgnore]
    internal Dictionary<Type, Type> EntityReplacements { get; } = [];
}
