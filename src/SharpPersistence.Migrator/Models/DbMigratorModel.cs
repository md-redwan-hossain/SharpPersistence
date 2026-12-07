using System.Text.Json.Serialization;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Configuration;

namespace SharpPersistence.Migrator.Models;

public sealed class DbMigratorModel
{
    internal const int CurrentSnapshotVersion = 1;

    [JsonConstructor]
    internal DbMigratorModel()
    {
    }

    /// <summary>
    /// Builds a compiled <see cref="DbMigratorModel"/> directly without a DI container.
    /// Call once at startup and reuse the returned instance across <c>DbContext</c> instances.
    /// </summary>
    public static DbMigratorModel Build(Action<DbMigratorOptionsBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var builder = new DbMigratorOptionsBuilder();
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
