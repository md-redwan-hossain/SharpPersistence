using System.Collections.Concurrent;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text;

namespace SharpPersistence.Migrator.Cli.Ui;

internal sealed record UiSqlMetaDto(
    long TotalBytes,
    int TotalLines,
    string FileName,
    string? ChecksumSha256 = null);

internal sealed record UiSqlChunkDto(
    int LineOffset,
    int LineCount,
    int TotalLines,
    long TotalBytes,
    string FileName,
    IReadOnlyList<string> Lines,
    string FileVersion = "");

internal sealed record UiSqlSearchHitDto(
    int LineNumber,
    string Preview);

internal sealed record UiSqlSearchDoneDto(
    int ScannedLines,
    int MatchCount,
    bool HasMore = false,
    int? NextFromLine = null);

internal sealed record UiSqlSearchErrorDto(
    string Error);

internal sealed class UiSqlChunkReader
{
    internal const int LineIndexStride = 256;
    internal const int DefaultMaxSearchMatches = 100;
    private const int MaxSearchMatchesLimit = 10_000;
    private const int MaxPreviewLength = 240;
    private const int MaxIndexCacheEntries = 64;
    private const int ReadBufferSize = 64 * 1024;
    private const int DefaultChunkLines = 500;
    private const int MaxChunkLines = 10_000;

    internal sealed record SparseLineIndex(
        DateTime LastWriteTimeUtc,
        long TotalBytes,
        int TotalLines,
        long[] Checkpoints,
        long LastAccessTicks,
        Encoding Encoding,
        int BomLength,
        string FileVersion);

    private readonly ConcurrentDictionary<string, SparseLineIndex> _indexCache = new(StringComparer.OrdinalIgnoreCase);

    public async Task<UiSqlMetaDto> GetMetaAsync(string filePath, CancellationToken ct)
    {
        var index = await GetOrBuildIndexAsync(filePath, ct).ConfigureAwait(false);
        return new UiSqlMetaDto(index.TotalBytes, index.TotalLines, Path.GetFileName(filePath));
    }

    public async Task<UiSqlChunkDto> ReadChunkAsync(
        string filePath,
        int lineOffset,
        int lineCount,
        CancellationToken ct)
    {
        var index = await GetOrBuildIndexAsync(filePath, ct).ConfigureAwait(false);
        var fileName = Path.GetFileName(filePath);
        if (index.TotalLines == 0)
        {
            return new UiSqlChunkDto(0, 0, 0, index.TotalBytes, fileName, [], index.FileVersion);
        }

        var clampedOffset = Math.Clamp(lineOffset, 0, Math.Max(0, index.TotalLines - 1));
        var clampedCount = lineCount <= 0 ? DefaultChunkLines : Math.Clamp(lineCount, 1, MaxChunkLines);

        var checkpointIdx = Math.Min(clampedOffset / LineIndexStride, index.Checkpoints.Length - 1);
        var currentLine = checkpointIdx * LineIndexStride;

        await using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: ReadBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        fs.Seek(index.Checkpoints[checkpointIdx], SeekOrigin.Begin);

        using var reader = new StreamReader(fs, index.Encoding, detectEncodingFromByteOrderMarks: false, bufferSize: ReadBufferSize);

        while (currentLine < clampedOffset)
        {
            if (await reader.ReadLineAsync(ct).ConfigureAwait(false) is null)
            {
                break;
            }

            currentLine++;
        }

        var lines = new List<string>(Math.Min(clampedCount, index.TotalLines - clampedOffset));
        for (var i = 0; i < clampedCount; i++)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            lines.Add(line);
        }

        return new UiSqlChunkDto(
            LineOffset: clampedOffset,
            LineCount: lines.Count,
            TotalLines: index.TotalLines,
            TotalBytes: index.TotalBytes,
            FileName: fileName,
            Lines: lines,
            FileVersion: index.FileVersion);
    }

    public static UiSqlChunkDto ReadStringChunk(
        string content,
        string fileName,
        int lineOffset,
        int lineCount,
        string? fileVersion = null)
    {
        var totalBytes = Encoding.UTF8.GetByteCount(content);
        var version = fileVersion ?? $"{totalBytes}:{content.Length}";
        if (content.Length == 0)
        {
            return new UiSqlChunkDto(0, 0, 0, 0, fileName, [], version);
        }

        var allLines = new List<string>();
        using (var sr = new StringReader(content))
        {
            while (sr.ReadLine() is { } line)
            {
                allLines.Add(line);
            }
        }

        if (allLines.Count == 0)
        {
            return new UiSqlChunkDto(0, 0, 0, totalBytes, fileName, [], version);
        }

        var clampedOffset = Math.Clamp(lineOffset, 0, Math.Max(0, allLines.Count - 1));
        var clampedCount = lineCount <= 0 ? DefaultChunkLines : Math.Clamp(lineCount, 1, MaxChunkLines);
        var sliceCount = Math.Min(clampedCount, allLines.Count - clampedOffset);
        var slice = allLines.GetRange(clampedOffset, sliceCount);

        return new UiSqlChunkDto(
            LineOffset: clampedOffset,
            LineCount: slice.Count,
            TotalLines: allLines.Count,
            TotalBytes: totalBytes,
            FileName: fileName,
            Lines: slice,
            FileVersion: version);
    }

    public static async IAsyncEnumerable<SseItem<object>> StreamSearchMatchesAsync(
        string filePath,
        string query,
        [EnumeratorCancellation] CancellationToken ct,
        int fromLine = 1,
        int maxMatches = DefaultMaxSearchMatches)
    {
        var startLine = Math.Max(1, fromLine);
        var matchLimit = Math.Clamp(maxMatches <= 0 ? DefaultMaxSearchMatches : maxMatches, 1, MaxSearchMatchesLimit);

        string? errorMessage = null;
        FileStream? fs = null;
        StreamReader? reader = null;
        try
        {
            fs = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: ReadBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var (encoding, bomLength, _, _) = await DetectEncodingAsync(fs, ct).ConfigureAwait(false);
            fs.Seek(bomLength, SeekOrigin.Begin);
            reader = new StreamReader(fs, encoding, detectEncodingFromByteOrderMarks: false, bufferSize: ReadBufferSize);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            errorMessage = ex.Message;
        }

        if (errorMessage is not null || reader is null)
        {
            reader?.Dispose();
            if (fs is not null)
            {
                await fs.DisposeAsync().ConfigureAwait(false);
            }

            yield return new SseItem<object>(
                new UiSqlSearchErrorDto(errorMessage ?? "Failed to open SQL file."),
                eventType: "error");
            yield break;
        }

        var lineNumber = 0;
        var matchCount = 0;
        var hasMore = false;
        int? nextFromLine = null;

        try
        {
            while (true)
            {
                string? line;
                try
                {
                    line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    errorMessage = ex.Message;
                    break;
                }

                if (line is null)
                {
                    break;
                }

                lineNumber++;
                if (lineNumber < startLine)
                {
                    continue;
                }

                var matchIdx = line.IndexOf(query, StringComparison.OrdinalIgnoreCase);
                if (matchIdx >= 0)
                {
                    matchCount++;
                    yield return new SseItem<object>(
                        new UiSqlSearchHitDto(lineNumber, BuildFocusedPreview(line, matchIdx, query.Length)),
                        eventType: "match");

                    if (matchCount >= matchLimit)
                    {
                        var hasMoreData = false;
                        try
                        {
                            hasMoreData = reader.Peek() != -1;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            errorMessage = ex.Message;
                            break;
                        }

                        if (hasMoreData)
                        {
                            hasMore = true;
                            nextFromLine = lineNumber + 1;
                        }

                        break;
                    }
                }
            }
        }
        finally
        {
            reader?.Dispose();
            if (fs is not null)
            {
                await fs.DisposeAsync().ConfigureAwait(false);
            }
        }

        if (errorMessage is not null)
        {
            yield return new SseItem<object>(new UiSqlSearchErrorDto(errorMessage), eventType: "error");
            yield break;
        }

        yield return new SseItem<object>(
            new UiSqlSearchDoneDto(lineNumber, matchCount, hasMore, nextFromLine),
            eventType: "done");
    }

    public static async IAsyncEnumerable<SseItem<object>> StreamStringSearchMatchesAsync(
        string content,
        string query,
        [EnumeratorCancellation] CancellationToken ct,
        int fromLine = 1,
        int maxMatches = DefaultMaxSearchMatches)
    {
        var startLine = Math.Max(1, fromLine);
        var matchLimit = Math.Clamp(maxMatches <= 0 ? DefaultMaxSearchMatches : maxMatches, 1, MaxSearchMatchesLimit);

        using var reader = new StringReader(content);
        var lineNumber = 0;
        var matchCount = 0;
        var hasMore = false;
        int? nextFromLine = null;

        while (reader.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            lineNumber++;
            if (lineNumber < startLine)
            {
                continue;
            }

            var matchIdx = line.IndexOf(query, StringComparison.OrdinalIgnoreCase);
            if (matchIdx >= 0)
            {
                matchCount++;
                yield return new SseItem<object>(
                    new UiSqlSearchHitDto(lineNumber, BuildFocusedPreview(line, matchIdx, query.Length)),
                    eventType: "match");

                if (matchCount >= matchLimit)
                {
                    if (reader.Peek() != -1)
                    {
                        hasMore = true;
                        nextFromLine = lineNumber + 1;
                    }

                    break;
                }
            }
        }

        await Task.CompletedTask.ConfigureAwait(false);
        yield return new SseItem<object>(
            new UiSqlSearchDoneDto(lineNumber, matchCount, hasMore, nextFromLine),
            eventType: "done");
    }

    internal static string BuildFocusedPreview(string line, int matchIndex, int queryLength)
    {
        if (line.Length <= MaxPreviewLength)
        {
            return line;
        }

        var halfWindow = Math.Max(0, (MaxPreviewLength - queryLength) / 2);
        var start = Math.Max(0, matchIndex - halfWindow);
        if (start + MaxPreviewLength > line.Length)
        {
            start = Math.Max(0, line.Length - MaxPreviewLength);
        }

        var sliceLength = Math.Min(MaxPreviewLength, line.Length - start);
        var snippet = line.Substring(start, sliceLength);
        var prefix = start > 0 ? "..." : string.Empty;
        var suffix = start + sliceLength < line.Length ? "..." : string.Empty;
        return string.Concat(prefix, snippet, suffix);
    }

    internal async Task<SparseLineIndex> GetOrBuildIndexAsync(string filePath, CancellationToken ct)
    {
        var fi = new FileInfo(filePath);
        var lastWriteUtc = fi.LastWriteTimeUtc;
        var length = fi.Length;
        var nowTicks = DateTime.UtcNow.Ticks;

        if (_indexCache.TryGetValue(filePath, out var cached) &&
            cached.LastWriteTimeUtc == lastWriteUtc &&
            cached.TotalBytes == length)
        {
            var touched = cached with { LastAccessTicks = nowTicks };
            _indexCache[filePath] = touched;
            return touched;
        }

        var built = await BuildIndexAsync(filePath, nowTicks, ct).ConfigureAwait(false);
        _indexCache[filePath] = built;
        EvictExcessEntries(filePath);
        return built;
    }

    private static async Task<(Encoding Encoding, int BomLength, int UnitSize, bool BigEndian)> DetectEncodingAsync(
        FileStream fs,
        CancellationToken ct)
    {
        var bom = new byte[4];
        var read = 0;
        while (read < 4)
        {
            var n = await fs.ReadAsync(bom.AsMemory(read, 4 - read), ct).ConfigureAwait(false);
            if (n == 0)
            {
                break;
            }

            read += n;
        }

        if (read >= 4 && bom[0] == 0xFF && bom[1] == 0xFE && bom[2] == 0x00 && bom[3] == 0x00)
        {
            return (new UTF32Encoding(bigEndian: false, byteOrderMark: false), 4, 4, false);
        }

        if (read >= 4 && bom[0] == 0x00 && bom[1] == 0x00 && bom[2] == 0xFE && bom[3] == 0xFF)
        {
            return (new UTF32Encoding(bigEndian: true, byteOrderMark: false), 4, 4, true);
        }

        if (read >= 3 && bom[0] == 0xEF && bom[1] == 0xBB && bom[2] == 0xBF)
        {
            return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 3, 1, false);
        }

        if (read >= 2 && bom[0] == 0xFF && bom[1] == 0xFE)
        {
            return (new UnicodeEncoding(bigEndian: false, byteOrderMark: false), 2, 2, false);
        }

        if (read >= 2 && bom[0] == 0xFE && bom[1] == 0xFF)
        {
            return (new UnicodeEncoding(bigEndian: true, byteOrderMark: false), 2, 2, true);
        }

        return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 0, 1, false);
    }

    private static async Task<SparseLineIndex> BuildIndexAsync(
        string filePath,
        long nowTicks,
        CancellationToken ct)
    {
        await using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: ReadBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        var length = fs.Length;
        var lastWriteUtc = File.GetLastWriteTimeUtc(fs.SafeFileHandle);
        var fileVersion = $"{length}:{lastWriteUtc.Ticks}";

        if (length == 0)
        {
            return new SparseLineIndex(
                lastWriteUtc,
                0,
                0,
                [0L],
                nowTicks,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                0,
                fileVersion);
        }

        var (encoding, bomLength, unitSize, bigEndian) = await DetectEncodingAsync(fs, ct).ConfigureAwait(false);
        if (length <= bomLength)
        {
            return new SparseLineIndex(
                lastWriteUtc,
                length,
                0,
                [bomLength],
                nowTicks,
                encoding,
                bomLength,
                fileVersion);
        }

        fs.Seek(bomLength, SeekOrigin.Begin);

        var buffer = new byte[ReadBufferSize];
        var carry = new byte[4];
        var carryLen = 0;
        var checkpoints = new List<long>(capacity: 16) { bomLength };

        long filePos = bomLength;
        var lineIndex = 0;
        var pendingCr = false;
        var lastEndedWithNewline = false;

        while (true)
        {
            var read = await fs.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            var offset = 0;
            if (unitSize == 1)
            {
                for (var i = 0; i < read; i++)
                {
                    var unitStart = filePos;
                    filePos++;
                    var b = buffer[i];
                    ProcessCodeUnit(b, unitStart, filePos, ref pendingCr, ref lineIndex, ref lastEndedWithNewline, checkpoints);
                }
            }
            else
            {
                if (carryLen > 0)
                {
                    var needed = unitSize - carryLen;
                    var take = Math.Min(needed, read);
                    Buffer.BlockCopy(buffer, 0, carry, carryLen, take);
                    carryLen += take;
                    offset += take;
                    if (carryLen == unitSize)
                    {
                        var unitStart = filePos;
                        filePos += unitSize;
                        var code = DecodeAsciiCodeUnit(carry, 0, unitSize, bigEndian);
                        ProcessCodeUnit(code, unitStart, filePos, ref pendingCr, ref lineIndex, ref lastEndedWithNewline, checkpoints);
                        carryLen = 0;
                    }
                }

                while (offset + unitSize <= read)
                {
                    var unitStart = filePos;
                    filePos += unitSize;
                    var code = DecodeAsciiCodeUnit(buffer, offset, unitSize, bigEndian);
                    ProcessCodeUnit(code, unitStart, filePos, ref pendingCr, ref lineIndex, ref lastEndedWithNewline, checkpoints);
                    offset += unitSize;
                }

                var remaining = read - offset;
                if (remaining > 0)
                {
                    Buffer.BlockCopy(buffer, offset, carry, 0, remaining);
                    carryLen = remaining;
                }
            }
        }

        if (pendingCr)
        {
            lineIndex++;
            lastEndedWithNewline = true;
        }

        var totalLines = filePos == bomLength ? 0 : (lastEndedWithNewline ? lineIndex : lineIndex + 1);
        return new SparseLineIndex(
            lastWriteUtc,
            length,
            totalLines,
            [.. checkpoints],
            nowTicks,
            encoding,
            bomLength,
            fileVersion);
    }

    private static int DecodeAsciiCodeUnit(byte[] buf, int offset, int unitSize, bool bigEndian)
    {
        if (unitSize == 2)
        {
            return bigEndian
                ? (buf[offset] << 8) | buf[offset + 1]
                : buf[offset] | (buf[offset + 1] << 8);
        }

        // unitSize == 4 (UTF-32)
        return bigEndian
            ? (buf[offset] << 24) | (buf[offset + 1] << 16) | (buf[offset + 2] << 8) | buf[offset + 3]
            : buf[offset] | (buf[offset + 1] << 8) | (buf[offset + 2] << 16) | (buf[offset + 3] << 24);
    }

    private static void ProcessCodeUnit(
        int code,
        long unitStart,
        long unitEnd,
        ref bool pendingCr,
        ref int lineIndex,
        ref bool lastEndedWithNewline,
        List<long> checkpoints)
    {
        if (pendingCr)
        {
            pendingCr = false;
            if (code == '\n')
            {
                lineIndex++;
                lastEndedWithNewline = true;
                if (lineIndex % LineIndexStride == 0)
                {
                    checkpoints.Add(unitEnd);
                }

                return;
            }

            lineIndex++;
            lastEndedWithNewline = true;
            if (lineIndex % LineIndexStride == 0)
            {
                checkpoints.Add(unitStart);
            }
        }

        if (code == '\r')
        {
            pendingCr = true;
        }
        else if (code == '\n')
        {
            lineIndex++;
            lastEndedWithNewline = true;
            if (lineIndex % LineIndexStride == 0)
            {
                checkpoints.Add(unitEnd);
            }
        }
        else
        {
            lastEndedWithNewline = false;
        }
    }

    private void EvictExcessEntries(string keepPath)
    {
        if (_indexCache.Count <= MaxIndexCacheEntries)
        {
            return;
        }

        var oldest = _indexCache
            .Where(kv => !string.Equals(kv.Key, keepPath, StringComparison.OrdinalIgnoreCase))
            .OrderBy(static kv => kv.Value.LastAccessTicks)
            .ToList();

        var toRemove = _indexCache.Count - MaxIndexCacheEntries;
        for (var i = 0; i < oldest.Count && toRemove > 0; i++, toRemove--)
        {
            _indexCache.TryRemove(oldest[i].Key, out _);
        }
    }
}
