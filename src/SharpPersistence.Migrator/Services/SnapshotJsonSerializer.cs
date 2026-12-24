using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Diffing;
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

    public static Task SerializeSnapshotAsync(Stream stream, DbMigratorModel model, CancellationToken ct = default)
    {
        SortModelCollections(model);
        return JsonSerializer.SerializeAsync(stream, model, Options, ct);
    }

    public static async Task<DbMigratorModel?> DeserializeSnapshotAsync(
        Stream stream,
        SqlDialect? expectedDialect = null,
        CancellationToken ct = default)
    {
        if (stream.CanSeek && stream.Length == 0)
        {
            return null;
        }

        var model = await JsonSerializer.DeserializeAsync<DbMigratorModel>(stream, Options, ct).ConfigureAwait(false);
        ValidateSnapshotDialect(model, expectedDialect);
        return model;
    }

    public static async Task<DbMigratorModel?> DeserializeSnapshotFromFileAsync(
        string filePath,
        SqlDialect? expectedDialect = null,
        CancellationToken ct = default)
    {
        if (!File.Exists(filePath))
        {
            return null;
        }

        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 65536,
            useAsync: true);
        if (stream.Length == 0)
        {
            return null;
        }

        return await DeserializeSnapshotAsync(stream, expectedDialect, ct).ConfigureAwait(false);
    }

    internal static void ValidateSnapshotDialect(DbMigratorModel? model, SqlDialect? expectedDialect)
    {
        if (model is not null &&
            expectedDialect.HasValue &&
            model.Dialect.HasValue &&
            model.Dialect.Value != expectedDialect.Value)
        {
            throw new InvalidOperationException(
                $"Snapshot dialect mismatch: snapshot was generated for '{model.Dialect.Value}', " +
                $"but the migrator is configured for '{expectedDialect.Value}'.");
        }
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

    public static string? TryReadLastScriptIdFromFile(string filePath) =>
        TryReadLastScriptIdFromFile(filePath, out _);

    /// <summary>
    /// Reads only the top-level <c>lastScriptId</c> property from a snapshot file without
    /// deserializing the <c>tables</c> array (constant-time on 30k-40k entity snapshots).
    /// </summary>
    public static string? TryReadLastScriptIdFromFile(string filePath, out bool isInvalidJson)
    {
        isInvalidJson = false;
        if (!File.Exists(filePath))
        {
            return null;
        }

        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var buffer = ArrayPool<byte>.Shared.Rent(4096);
        var filled = 0;
        var reachedEof = false;

        try
        {
            while (true)
            {
                if (!reachedEof)
                {
                    if (filled == buffer.Length)
                    {
                        var grown = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                        Buffer.BlockCopy(buffer, 0, grown, 0, filled);
                        ArrayPool<byte>.Shared.Return(buffer);
                        buffer = grown;
                    }

                    var read = stream.Read(buffer, filled, buffer.Length - filled);
                    if (read == 0)
                    {
                        reachedEof = true;
                    }
                    else
                    {
                        filled += read;
                    }
                }

                var span = StripUtf8Bom(buffer.AsSpan(0, filled));
                if (TryScanLastScriptIdUtf8(span, reachedEof, out var value, out isInvalidJson))
                {
                    return value;
                }

                if (reachedEof)
                {
                    return null;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static string? TryReadLastScriptId(string? snapshotJson)
    {
        if (string.IsNullOrWhiteSpace(snapshotJson))
        {
            return null;
        }

        var tablesIdx = snapshotJson.IndexOf("\"tables\"", StringComparison.Ordinal);
        var sliceLen = tablesIdx > 0
            ? Math.Min(snapshotJson.Length, tablesIdx + "\"tables\"".Length + 16)
            : Math.Min(snapshotJson.Length, 65536);
        var headerSpan = snapshotJson.AsSpan(0, sliceLen);
        var isFinal = sliceLen == snapshotJson.Length;
        var maxBytes = Encoding.UTF8.GetMaxByteCount(headerSpan.Length);
        var buffer = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            var written = Encoding.UTF8.GetBytes(headerSpan, buffer);
            if (TryScanLastScriptIdUtf8(StripUtf8Bom(buffer.AsSpan(0, written)), isFinalBlock: isFinal, out var value, out _))
            {
                return value;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return StandaloneSchemaDiffer.DeserializeSnapshot(snapshotJson)?.LastScriptId;
    }

    public static string WithLastScriptId(string snapshotJson, string? lastScriptId)
    {
        if (string.IsNullOrWhiteSpace(snapshotJson))
        {
            return snapshotJson;
        }

        var nl = snapshotJson.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var tablesKey = $"""{nl}  "tables":""";
        var tablesIdx = snapshotJson.IndexOf(tablesKey, StringComparison.Ordinal);
        var tailStart = tablesIdx >= 0 ? Math.Max(tablesIdx, snapshotJson.Length - 256) : 0;
        if (tablesIdx >= 0 &&
            snapshotJson.AsSpan(tailStart).IndexOf("\"lastScriptId\":", StringComparison.Ordinal) < 0)
        {
            var headerSlice = snapshotJson.AsSpan(0, tablesIdx);
            var existingKey = $"""{nl}  "lastScriptId":""";
            var existingIdx = headerSlice.IndexOf(existingKey, StringComparison.Ordinal);

            if (existingIdx >= 0)
            {
                var lineEnd = snapshotJson.IndexOf(nl, existingIdx + nl.Length, StringComparison.Ordinal);
                if (lineEnd > existingIdx)
                {
                    if (lastScriptId is null)
                    {
                        return string.Concat(snapshotJson.AsSpan(0, existingIdx), snapshotJson.AsSpan(lineEnd));
                    }

                    var comma = snapshotJson[lineEnd - 1] == ',' ? "," : string.Empty;
                    var encoded = JsonSerializer.Serialize(lastScriptId, Options);
                    return string.Concat(
                        snapshotJson.AsSpan(0, existingIdx),
                        $"""{nl}  "lastScriptId": {encoded}{comma}""",
                        snapshotJson.AsSpan(lineEnd));
                }
            }
            else if (headerSlice.IndexOf("\"lastScriptId\":", StringComparison.Ordinal) < 0)
            {
                if (lastScriptId is null)
                {
                    return snapshotJson;
                }

                var insertIdx = FindInsertIndexAfterLastScriptId(snapshotJson, tablesIdx, nl);
                var encoded = JsonSerializer.Serialize(lastScriptId, Options);
                return string.Concat(
                    snapshotJson.AsSpan(0, insertIdx),
                    $"""{nl}  "lastScriptId": {encoded},""",
                    snapshotJson.AsSpan(insertIdx));
            }
        }

        var model = StandaloneSchemaDiffer.DeserializeSnapshot(snapshotJson);
        if (model is null)
        {
            return snapshotJson;
        }

        model.LastScriptId = lastScriptId;
        return SerializeSnapshot(model);
    }

    private static int FindInsertIndexAfterLastScriptId(string snapshotJson, int tablesIdx, string nl)
    {
        var header = snapshotJson.AsSpan(0, tablesIdx);
        var seqIdx = header.IndexOf($"""{nl}  "sequences":""", StringComparison.Ordinal);
        if (seqIdx >= 0)
        {
            return seqIdx;
        }

        var verIdx = header.IndexOf($"""{nl}  "snapshotVersion":""", StringComparison.Ordinal);
        if (verIdx >= 0)
        {
            return verIdx;
        }

        return tablesIdx;
    }

    private static ReadOnlySpan<byte> StripUtf8Bom(ReadOnlySpan<byte> span) =>
        span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF
            ? span[3..]
            : span;

    /// <summary>
    /// Returns <see langword="true"/> when scanning has reached a definitive result
    /// (found <c>lastScriptId</c>, reached <c>tables</c>, or hit invalid/end of object).
    /// Returns <see langword="false"/> only when more bytes are needed from the stream.
    /// </summary>
    private static bool TryScanLastScriptIdUtf8(
        ReadOnlySpan<byte> utf8,
        bool isFinalBlock,
        out string? value,
        out bool isInvalidJson)
    {
        value = null;
        isInvalidJson = false;
        try
        {
            var reader = new Utf8JsonReader(utf8, isFinalBlock, state: default);
            if (!reader.Read())
            {
                if (isFinalBlock)
                {
                    isInvalidJson = true;
                }

                return isFinalBlock;
            }

            if (reader.TokenType != JsonTokenType.StartObject)
            {
                isInvalidJson = true;
                return true;
            }

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    return true;
                }

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    isInvalidJson = true;
                    return true;
                }

                var isLastScriptId = reader.ValueTextEquals("lastScriptId"u8);
                var isTables = !isLastScriptId && reader.ValueTextEquals("tables"u8);

                if (isTables)
                {
                    return true;
                }

                if (!reader.Read())
                {
                    return isFinalBlock;
                }

                if (isLastScriptId)
                {
                    value = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                    return true;
                }

                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
                    if (!reader.TrySkip())
                    {
                        return isFinalBlock;
                    }
                }
            }

            return isFinalBlock;
        }
        catch (JsonException)
        {
            isInvalidJson = true;
            return true;
        }
    }
}
