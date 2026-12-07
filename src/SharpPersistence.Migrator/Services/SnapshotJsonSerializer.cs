using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Services;

internal static class SnapshotJsonSerializer
{
    public static readonly JsonSerializerOptions Options = CreateOptions(ignoreNulls: false);
    public static readonly JsonSerializerOptions UndoPatchOptions = CreateOptions(ignoreNulls: true);

    private static JsonSerializerOptions CreateOptions(bool ignoreNulls)
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(SortPropertiesAlphabetically);

        return new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            DefaultIgnoreCondition = ignoreNulls ? JsonIgnoreCondition.WhenWritingNull : JsonIgnoreCondition.Never,
            TypeInfoResolver = resolver,
            Converters = { new JsonStringEnumConverter() }
        };
    }

    private static void SortPropertiesAlphabetically(JsonTypeInfo typeInfo)
    {
        if (typeInfo.Kind != JsonTypeInfoKind.Object || typeInfo.Properties.Count <= 1)
        {
            return;
        }

        var ordered = typeInfo.Properties
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToList();

        typeInfo.Properties.Clear();
        for (var i = 0; i < ordered.Count; i++)
        {
            ordered[i].Order = i;
            typeInfo.Properties.Add(ordered[i]);
        }
    }

    public static string SerializeSnapshot(DbMigratorModel model)
    {
        SortModelCollections(model);
        return JsonSerializer.Serialize(model, Options);
    }

    public static void SortModelCollections(DbMigratorModel model)
    {
        model.Tables.Sort(static (a, b) =>
        {
            var sc = StringComparer.Ordinal.Compare(a.Schema ?? string.Empty, b.Schema ?? string.Empty);
            return sc != 0 ? sc : StringComparer.Ordinal.Compare(a.TableName, b.TableName);
        });

        model.Sequences?.Sort(static (a, b) =>
        {
            var sc = StringComparer.Ordinal.Compare(a.Schema ?? string.Empty, b.Schema ?? string.Empty);
            return sc != 0 ? sc : StringComparer.Ordinal.Compare(a.Name, b.Name);
        });

        model.Enums?.Sort(static (a, b) =>
        {
            var sc = StringComparer.Ordinal.Compare(a.Schema ?? string.Empty, b.Schema ?? string.Empty);
            return sc != 0 ? sc : StringComparer.Ordinal.Compare(a.Name, b.Name);
        });

        model.Extensions?.Sort(static (a, b) =>
        {
            var sc = StringComparer.Ordinal.Compare(a.Schema ?? string.Empty, b.Schema ?? string.Empty);
            return sc != 0 ? sc : StringComparer.Ordinal.Compare(a.Name, b.Name);
        });
    }

    public static string ComputeSha256(string content) =>
        MigrationScriptStore.ComputeSha256(content);
}
