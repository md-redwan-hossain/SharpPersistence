using System.Text;
using System.Text.Json;

namespace SharpPersistence.Migrator.Services;

/// <summary>
/// Crash-proof, all-or-nothing file transaction journal backed by an OS-level temp mutex
/// and an append-only NDJSON recovery journal (<c>DbMigrator/.db-migrator-runtime-state/.io-trx.lock</c> + <c>DbMigrator/.db-migrator-runtime-state/.io-trx.bak/</c>).
/// </summary>
internal sealed class FileOperationJournal : IAsyncDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JournalJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    private readonly FileStream _mutexStream;
    private readonly string _journalPath;
    private readonly string _backupDir;
    private readonly string _operation;
    private readonly List<IoTrxEntry> _entries = [];
    private FileStream? _journalStream;
    private int _backupCounter;
    private bool _committed;
    private bool _rolledBack;
    private bool _disposed;

    private FileOperationJournal(
        FileStream mutexStream,
        string journalPath,
        string backupDir,
        string operation)
    {
        _mutexStream = mutexStream;
        _journalPath = journalPath;
        _backupDir = backupDir;
        _operation = operation;
    }

    public static async Task<FileOperationJournal> BeginAsync(
        MigrationScriptStore scriptStore,
        string operation,
        bool checkUndoLock = true,
        CancellationToken ct = default)
    {
        var baseDir = ResolveBaseDir(scriptStore);
        var stateDir = ResolveRuntimeStateDir(baseDir);
        var journalPath = Path.Combine(stateDir, DbMigratorConsts.IoTrxLockFileName);
        var backupDir = Path.Combine(stateDir, DbMigratorConsts.IoTrxBackupDirectoryName);
        var mutexStream = await AcquireMutexAsync(baseDir, ct).ConfigureAwait(false);

        try
        {
            if (File.Exists(journalPath) || Directory.Exists(backupDir))
            {
                RollbackFromDisk(journalPath, backupDir);
            }

            if (checkUndoLock)
            {
                MigrationUndoService.EnsureNoActiveUndoLock(scriptStore);
            }

            return new FileOperationJournal(mutexStream, journalPath, backupDir, operation);
        }
        catch
        {
            mutexStream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Fast-path recovery check: if an abandoned <c>.io-trx.lock</c> exists from a hard crash,
    /// acquires the OS mutex and automatically rolls back the incomplete file transaction.
    /// </summary>
    public static async Task<bool> RecoverIfNeededAsync(
        MigrationScriptStore scriptStore,
        CancellationToken ct = default)
    {
        var baseDir = ResolveBaseDir(scriptStore);
        var stateDir = ResolveRuntimeStateDir(baseDir);
        var journalPath = Path.Combine(stateDir, DbMigratorConsts.IoTrxLockFileName);
        var backupDir = Path.Combine(stateDir, DbMigratorConsts.IoTrxBackupDirectoryName);

        if (!File.Exists(journalPath) && !Directory.Exists(backupDir))
        {
            return false;
        }

        using var mutexStream = await AcquireMutexAsync(baseDir, ct).ConfigureAwait(false);
        if (!File.Exists(journalPath) && !Directory.Exists(backupDir))
        {
            return false;
        }

        RollbackFromDisk(journalPath, backupDir);
        return true;
    }

    public async Task WriteFileAsync(string path, string content, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var fullPath = Path.GetFullPath(path);

        IoTrxEntry entry;
        if (File.Exists(fullPath))
        {
            var backupPath = CreateBackupCopy(fullPath);
            entry = new IoTrxEntry("Overwrite", fullPath, BackupPath: backupPath);
        }
        else
        {
            entry = new IoTrxEntry("Create", fullPath);
        }

        AppendJournalEntry(entry);
        await WriteAtomicAsync(fullPath, content, ct).ConfigureAwait(false);
    }

    public void MoveFile(string fromPath, string toPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var fullFrom = Path.GetFullPath(fromPath);
        var fullTo = Path.GetFullPath(toPath);

        if (string.Equals(fullFrom, fullTo, StringComparison.Ordinal))
        {
            return;
        }

        var isCaseOnlyRename = PathComparison == StringComparison.OrdinalIgnoreCase &&
                               string.Equals(fullFrom, fullTo, StringComparison.OrdinalIgnoreCase);

        if (!isCaseOnlyRename && File.Exists(fullTo))
        {
            var backupPath = CreateBackupCopy(fullTo);
            AppendJournalEntry(new IoTrxEntry("Overwrite", fullTo, BackupPath: backupPath));
        }

        var tempPath = isCaseOnlyRename
            ? $"{fullFrom}.{Environment.ProcessId}.{Guid.NewGuid():N}.caserename.tmp"
            : null;
        AppendJournalEntry(new IoTrxEntry("Move", fullFrom, DestinationPath: fullTo, TempPath: tempPath));

        var destDir = Path.GetDirectoryName(fullTo);
        if (!string.IsNullOrWhiteSpace(destDir))
        {
            Directory.CreateDirectory(destDir);
        }

        if (isCaseOnlyRename && tempPath is not null)
        {
            File.Move(fullFrom, tempPath, overwrite: false);
            File.Move(tempPath, fullTo, overwrite: false);
        }
        else
        {
            File.Move(fullFrom, fullTo, overwrite: true);
        }
    }

    public void DeleteFile(string path)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            return;
        }

        var backupPath = CreateBackupCopy(fullPath);
        AppendJournalEntry(new IoTrxEntry("Delete", fullPath, BackupPath: backupPath));

        File.Delete(fullPath);
    }

    public void Commit()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        CloseJournalStream();

        // Deleting the journal file is the atomic commit point; only mark committed after it succeeds.
        DeleteWithRetry(_journalPath);
        _committed = true;

        TryDeleteDirectory(_backupDir);
    }

    public void Rollback()
    {
        if (_committed || _rolledBack)
        {
            return;
        }

        _rolledBack = true;
        CloseJournalStream();
        RollbackEntries(_entries);

        // Only remove recovery artifacts once all entries have been restored cleanly.
        CleanupJournalArtifacts(_journalPath, _backupDir);
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        try
        {
            if (!_committed && !_rolledBack)
            {
                Rollback();
            }
        }
        finally
        {
            CloseJournalStream();
            _mutexStream.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    internal static void WriteAtomic(string fullPath, string content)
    {
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmpPath = $"{fullPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 16384, FileOptions.None))
            {
                using (var writer = new StreamWriter(fs, Utf8NoBom, bufferSize: 16384, leaveOpen: true))
                {
                    writer.Write(content);
                    writer.Flush();
                }

                fs.Flush(flushToDisk: true);
            }

            MoveWithRetry(tmpPath, fullPath);
        }
        catch
        {
            if (File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { /* best effort */ }
            }

            throw;
        }
    }

    internal static async Task WriteAtomicAsync(string fullPath, string content, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmpPath = $"{fullPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 16384, useAsync: true))
            {
                await using (var writer = new StreamWriter(fs, Utf8NoBom, bufferSize: 16384, leaveOpen: true))
                {
                    await writer.WriteAsync(content.AsMemory(), ct).ConfigureAwait(false);
                    await writer.FlushAsync(ct).ConfigureAwait(false);
                }

                fs.Flush(flushToDisk: true);
            }

            await MoveWithRetryAsync(tmpPath, fullPath, ct).ConfigureAwait(false);
        }
        catch
        {
            if (File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { /* best effort */ }
            }

            throw;
        }
    }

    private static void MoveWithRetry(string sourcePath, string destPath)
    {
        const int maxAttempts = 4;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(sourcePath, destPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(25 * attempt);
            }
        }
    }

    private static async Task MoveWithRetryAsync(string sourcePath, string destPath, CancellationToken ct)
    {
        const int maxAttempts = 4;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(sourcePath, destPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts && ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(25 * attempt, ct).ConfigureAwait(false);
            }
        }
    }

    private string CreateBackupCopy(string sourcePath)
    {
        Directory.CreateDirectory(_backupDir);
        var backupPath = Path.Combine(_backupDir, $"{_backupCounter++}.bak");
        File.Copy(sourcePath, backupPath, overwrite: true);
        return backupPath;
    }

    private void AppendJournalEntry(IoTrxEntry entry)
    {
        _entries.Add(entry);
        EnsureJournalStreamOpen();
        var line = JsonSerializer.Serialize(entry, JournalJsonOptions) + "\n";
        var bytes = Utf8NoBom.GetBytes(line);
        _journalStream!.Write(bytes, 0, bytes.Length);
        _journalStream.Flush(flushToDisk: true);
    }

    private void EnsureJournalStreamOpen()
    {
        if (_journalStream is not null)
        {
            return;
        }

        var dir = Path.GetDirectoryName(_journalPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _journalStream = new FileStream(_journalPath, FileMode.Create, FileAccess.Write, FileShare.Read, bufferSize: 4096, FileOptions.None);
        var header = JsonSerializer.Serialize(new IoTrxHeader(_operation, Environment.ProcessId, DateTimeOffset.UtcNow), JournalJsonOptions) + "\n";
        var bytes = Utf8NoBom.GetBytes(header);
        _journalStream.Write(bytes, 0, bytes.Length);
        _journalStream.Flush(flushToDisk: true);
    }

    private void CloseJournalStream()
    {
        if (_journalStream is not null)
        {
            _journalStream.Dispose();
            _journalStream = null;
        }
    }

    private static void DeleteWithRetry(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        const int maxAttempts = 10;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                File.Delete(path);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < maxAttempts - 1)
            {
                Thread.Sleep(50);
            }
        }
    }

    private static void RollbackFromDisk(string journalPath, string backupDir)
    {
        if (File.Exists(journalPath))
        {
            var entries = ReadEntriesFromDisk(journalPath);
            if (entries.Count > 0)
            {
                RollbackEntries(entries);
            }
        }

        // Only remove recovery artifacts once all entries have been restored cleanly.
        CleanupJournalArtifacts(journalPath, backupDir);
    }

    private static List<IoTrxEntry> ReadEntriesFromDisk(string journalPath)
    {
        var raw = File.ReadAllText(journalPath).Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return [];
        }

        // Support legacy single-JSON-object format as well as NDJSON lines.
        if (raw.StartsWith('{') && raw.Contains("\"entries\"", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var legacy = JsonSerializer.Deserialize<LegacyIoTrxJournalState>(raw, JournalJsonOptions);
                if (legacy?.Entries is { Count: > 0 })
                {
                    return legacy.Entries;
                }
            }
            catch (JsonException)
            {
                // Fall through to line-by-line NDJSON parsing.
            }
        }

        var entries = new List<IoTrxEntry>();
        using var reader = new StringReader(raw);
        while (reader.ReadLine() is { } line)
        {
            var trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                continue;
            }

            try
            {
                var entry = JsonSerializer.Deserialize<IoTrxEntry>(trimmed, JournalJsonOptions);
                if (entry is not null && !string.IsNullOrWhiteSpace(entry.Kind) && !string.IsNullOrWhiteSpace(entry.Path))
                {
                    entries.Add(entry);
                }
            }
            catch (JsonException)
            {
                // Ignore a partially flushed trailing line from a hard power cut.
            }
        }

        return entries;
    }

    private static void RollbackEntries(IReadOnlyList<IoTrxEntry> entries)
    {
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            var entry = entries[i];
            switch (entry.Kind)
            {
                case "Create":
                    if (File.Exists(entry.Path))
                    {
                        File.Delete(entry.Path);
                    }
                    break;

                case "Overwrite":
                case "Delete":
                    if (!string.IsNullOrWhiteSpace(entry.BackupPath) && File.Exists(entry.BackupPath))
                    {
                        var dir = Path.GetDirectoryName(entry.Path);
                        if (!string.IsNullOrWhiteSpace(dir))
                        {
                            Directory.CreateDirectory(dir);
                        }

                        File.Copy(entry.BackupPath, entry.Path, overwrite: true);
                    }
                    break;

                case "Move":
                    if (!string.IsNullOrWhiteSpace(entry.TempPath) && File.Exists(entry.TempPath))
                    {
                        var dir = Path.GetDirectoryName(entry.Path);
                        if (!string.IsNullOrWhiteSpace(dir))
                        {
                            Directory.CreateDirectory(dir);
                        }

                        File.Move(entry.TempPath, entry.Path, overwrite: true);
                    }
                    else if (!string.IsNullOrWhiteSpace(entry.DestinationPath) && File.Exists(entry.DestinationPath))
                    {
                        var isCaseOnly = PathComparison == StringComparison.OrdinalIgnoreCase &&
                                         string.Equals(entry.DestinationPath, entry.Path, StringComparison.OrdinalIgnoreCase) &&
                                         !string.Equals(entry.DestinationPath, entry.Path, StringComparison.Ordinal);
                        if (isCaseOnly)
                        {
                            var rollbackTemp = $"{entry.Path}.{Environment.ProcessId}.{Guid.NewGuid():N}.caserollback.tmp";
                            File.Move(entry.DestinationPath, rollbackTemp, overwrite: false);
                            File.Move(rollbackTemp, entry.Path, overwrite: false);
                        }
                        else if (!File.Exists(entry.Path))
                        {
                            var dir = Path.GetDirectoryName(entry.Path);
                            if (!string.IsNullOrWhiteSpace(dir))
                            {
                                Directory.CreateDirectory(dir);
                            }

                            File.Move(entry.DestinationPath, entry.Path, overwrite: true);
                        }
                    }
                    break;
            }
        }
    }

    private static void CleanupJournalArtifacts(string journalPath, string backupDir)
    {
        if (File.Exists(journalPath))
        {
            try { File.Delete(journalPath); } catch { /* best effort */ }
        }

        TryDeleteDirectory(backupDir);
    }

    private static void TryDeleteDirectory(string dir)
    {
        if (!Directory.Exists(dir))
        {
            return;
        }

        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Best effort cleanup
        }
    }

    internal static string ResolveBaseDir(MigrationScriptStore scriptStore)
    {
        var scriptsDir = Path.GetFullPath(scriptStore.ResolveMigrationsDirectory())
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return Path.GetDirectoryName(scriptsDir) ?? scriptsDir;
    }

    private const string RuntimeStateGitIgnoreContent =
        "# Auto-generated by SharpPersistence.Migrator. Do not delete during an active or interrupted migration/undo.\n*\n";

    internal static string ResolveRuntimeStateDir(string baseDir) =>
        Path.Combine(baseDir, DbMigratorConsts.RuntimeStateDirectoryName);

    internal static string EnsureRuntimeStateDir(string baseDir)
    {
        var stateDir = ResolveRuntimeStateDir(baseDir);
        Directory.CreateDirectory(stateDir);
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(
                    stateDir,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute);
            }
            catch
            {
                // Best-effort: non-owners cannot chmod existing directories.
            }
        }

        try
        {
            var gitIgnorePath = Path.Combine(stateDir, ".gitignore");
            if (!File.Exists(gitIgnorePath))
            {
                File.WriteAllText(gitIgnorePath, RuntimeStateGitIgnoreContent, Utf8NoBom);
            }
        }
        catch
        {
            // Best-effort: never fail migration I/O if .gitignore cannot be written.
        }

        return stateDir;
    }

    internal static void TryMakeLockSharedOnUnix(string lockPath)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(
                lockPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite |
                UnixFileMode.GroupRead | UnixFileMode.GroupWrite);
        }
        catch
        {
            // Best-effort: non-owners cannot chmod existing lock files.
        }
    }

    private static async Task<FileStream> AcquireMutexAsync(string baseDir, CancellationToken ct)
    {
        var stateDir = EnsureRuntimeStateDir(baseDir);
        var lockPath = Path.Combine(stateDir, $"{DbMigratorConsts.IoTrxLockFileName}.mutex");

        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        var delayMs = 25;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var stream = new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.None);
                TryMakeLockSharedOnUnix(lockPath);
                return stream;
            }
            catch (IOException) when (DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
                delayMs = Math.Min(delayMs * 2, 250);
            }
        }
    }

    private sealed record IoTrxHeader(string Operation, int ProcessId, DateTimeOffset StartedAtUtc);

    private sealed class LegacyIoTrxJournalState
    {
        public List<IoTrxEntry> Entries { get; set; } = [];
    }

    private sealed record IoTrxEntry(
        string Kind,
        string Path,
        string? DestinationPath = null,
        string? BackupPath = null,
        string? TempPath = null);
}
