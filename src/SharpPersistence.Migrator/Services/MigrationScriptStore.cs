using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Services;

internal sealed class MigrationScriptStore
{
    private readonly DbMigratorOptions _options;

    public MigrationScriptStore(DbMigratorOptions options)
    {
        _options = options;
    }

    public string ResolveMigrationsDirectory() => ResolvePath(DbMigratorConsts.ScriptsDirectory);

    public string ResolveSnapshotDirectory() => ResolvePath(DbMigratorConsts.SnapshotsDirectory);

    public List<(Guid ScriptId, string RegistryName, string ScriptName, string FullPath)> DiscoverScripts()
    {
        var runlist = new MigrationRunlistManager(_options, this);
        return runlist.ResolveEffectiveOrder()
            .Select(e => (e.Id, e.RegistryName, e.ScriptName, e.FullPath))
            .ToList();
    }

    public async Task<IReadOnlyList<MigrationStatusItem>> BuildStatusItemsAsync(
        IReadOnlyList<AppliedMigrationRecord> applied,
        CancellationToken ct,
        IReadOnlyList<(Guid ScriptId, string RegistryName, string ScriptName, string FullPath)>? preDiscoveredScripts = null)
    {
        var appliedMap = applied.ToDictionary(a => a.ScriptId, a => a);

        var discovered = preDiscoveredScripts ?? DiscoverScripts();
        if (discovered.Count == 0)
        {
            return [];
        }

        var items = new MigrationStatusItem[discovered.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, discovered.Count),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8),
                CancellationToken = ct
            },
            async (idx, token) =>
            {
                var (scriptId, registryName, scriptName, fullPath) = discovered[idx];
                var checksum = await ComputeFileSha256Async(fullPath, token).ConfigureAwait(false);
                if (appliedMap.TryGetValue(scriptId, out var record))
                {
                    var mismatch = !string.Equals(record.ChecksumSha256, checksum, StringComparison.OrdinalIgnoreCase);
                    items[idx] = new MigrationStatusItem(
                        scriptId,
                        registryName,
                        scriptName,
                        fullPath,
                        true,
                        mismatch,
                        record.AppliedAt,
                        record.ChecksumSha256,
                        checksum);
                }
                else
                {
                    items[idx] = new MigrationStatusItem(
                        scriptId,
                        registryName,
                        scriptName,
                        fullPath,
                        false,
                        false,
                        null,
                        null,
                        checksum);
                }
            }).ConfigureAwait(false);

        return items;
    }

    public static async Task<string> ComputeFileSha256Async(string fullPath, CancellationToken ct = default)
    {
        await using var stream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 65_536,
            useAsync: true);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var readBuf = ArrayPool<byte>.Shared.Rent(65_536);
        var outBuf = ArrayPool<byte>.Shared.Rent(65_536);
        try
        {
            var isFirstChunk = true;
            var pendingCr = false;
            int bytesRead;
            while ((bytesRead = await stream.ReadAsync(readBuf.AsMemory(0, 65_536), ct).ConfigureAwait(false)) > 0)
            {
                var start = 0;
                if (isFirstChunk)
                {
                    isFirstChunk = false;
                    if (bytesRead >= 3 && readBuf[0] == 0xEF && readBuf[1] == 0xBB && readBuf[2] == 0xBF)
                    {
                        start = 3;
                    }
                }

                var outLen = 0;
                for (var i = start; i < bytesRead; i++)
                {
                    var b = readBuf[i];
                    if (pendingCr)
                    {
                        pendingCr = false;
                        if (b == (byte)'\n')
                        {
                            continue;
                        }
                    }

                    if (b == (byte)'\r')
                    {
                        outBuf[outLen++] = (byte)'\n';
                        pendingCr = true;
                    }
                    else
                    {
                        outBuf[outLen++] = b;
                    }
                }

                if (outLen > 0)
                {
                    hasher.AppendData(outBuf, 0, outLen);
                }
            }

            Span<byte> hash = stackalloc byte[32];
            hasher.GetHashAndReset(hash);
            return Convert.ToHexStringLower(hash);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(readBuf);
            ArrayPool<byte>.Shared.Return(outBuf);
        }
    }

    public static string ComputeSha256(string content)
    {
        var startIdx = content.Length > 0 && content[0] == '\uFEFF' ? 1 : 0;
        var span = content.AsSpan(startIdx);

        // Stream normalized UTF-8 chunks through IncrementalHash to avoid LOH allocations on large snapshots.
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        const int chunkChars = 16_384;
        var rented = ArrayPool<byte>.Shared.Rent(chunkChars * 3 + 16);
        try
        {
            var i = 0;
            var pos = 0;
            while (i < span.Length)
            {
                var crIdx = span[i..].IndexOf('\r');
                if (crIdx < 0)
                {
                    AppendUtf8NormalizedChunk(hasher, span[i..], rented);
                    break;
                }

                if (crIdx > 0)
                {
                    AppendUtf8NormalizedChunk(hasher, span.Slice(i, crIdx), rented);
                }

                rented[0] = (byte)'\n';
                hasher.AppendData(rented, 0, 1);

                pos = i + crIdx + 1;
                i = pos < span.Length && span[pos] == '\n' ? pos + 1 : pos;
            }

            Span<byte> hash = stackalloc byte[32];
            hasher.GetHashAndReset(hash);
            return Convert.ToHexStringLower(hash);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static void AppendUtf8NormalizedChunk(IncrementalHash hasher, ReadOnlySpan<char> slice, byte[] buffer)
    {
        const int maxCharsPerPass = 16_384;
        var offset = 0;
        while (offset < slice.Length)
        {
            var take = Math.Min(maxCharsPerPass, slice.Length - offset);
            var chunk = slice.Slice(offset, take);
            // Avoid splitting a surrogate pair across chunks.
            if (offset + take < slice.Length && char.IsHighSurrogate(chunk[^1]))
            {
                take--;
                chunk = slice.Slice(offset, take);
            }

            var written = Encoding.UTF8.GetBytes(chunk, buffer);
            hasher.AppendData(buffer, 0, written);
            offset += take;
        }
    }

    private string ResolvePath(string path)
    {
        if (Path.IsPathRooted(path))
        {
            return path;
        }

        if (!string.IsNullOrWhiteSpace(_options.RootPath))
        {
            return Path.Combine(_options.RootPath, path);
        }

        var baseRoot = ResolveDefaultRootDir();
        return string.IsNullOrEmpty(baseRoot) ? path : Path.Combine(baseRoot, path);
    }

    private static string ResolveDefaultRootDir()
    {
        var scriptsRel = !Path.IsPathRooted(DbMigratorConsts.ScriptsDirectory) ? DbMigratorConsts.ScriptsDirectory : null;
        var snapshotsRel = !Path.IsPathRooted(DbMigratorConsts.SnapshotsDirectory) ? DbMigratorConsts.SnapshotsDirectory : null;

        if ((scriptsRel is not null && Directory.Exists(scriptsRel)) ||
            (snapshotsRel is not null && Directory.Exists(snapshotsRel)))
        {
            return string.Empty;
        }

        if ((scriptsRel is not null && Directory.Exists(Path.Combine(AppContext.BaseDirectory, scriptsRel))) ||
            (snapshotsRel is not null && Directory.Exists(Path.Combine(AppContext.BaseDirectory, snapshotsRel))))
        {
            return AppContext.BaseDirectory;
        }

        return string.Empty;
    }
}
