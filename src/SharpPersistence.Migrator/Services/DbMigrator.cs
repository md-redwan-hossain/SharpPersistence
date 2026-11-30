using System.Data.Common;
using System.Reflection;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Services;

internal sealed class DbMigrator : IDbMigrator
{
    private readonly DbMigratorOptions _options;
    private readonly IServiceProvider _serviceProvider;
    private readonly IMigrationDialect _dialect;
    private readonly MigrationConnectionOpener _connectionOpener;
    private readonly MigrationScriptStore _scriptStore;
    private readonly MigrationHistoryStore _historyStore;
    private readonly SchemaDriftVerifier _driftVerifier;

    public DbMigrator(DbMigratorOptions options, IServiceProvider serviceProvider)
    {
        _options = options;
        _serviceProvider = serviceProvider;
        _dialect = MigrationDialectRegistry.Get(options);
        _connectionOpener = new MigrationConnectionOpener(options, serviceProvider);
        _scriptStore = new MigrationScriptStore(options);
        _historyStore = new MigrationHistoryStore(options);
        _driftVerifier = new SchemaDriftVerifier(options);
    }

    internal DbMigratorOptions Options => _options;
    internal MigrationConnectionOpener ConnectionOpener => _connectionOpener;

    public Task<IReadOnlyList<GeneratedMigrationItem>> GenerateAsync(
        string migrationName,
        string? registryFilter = null,
        bool allowEmpty = false,
        bool interactiveRenamePrompt = true,
        bool dryRun = false,
        Func<string, bool>? confirmRename = null,
        CancellationToken ct = default)
    {
        var generator = new MigrationScriptGenerator(_options, _dialect, _scriptStore);
        return generator.GenerateAsync(migrationName, registryFilter, allowEmpty, interactiveRenamePrompt, dryRun, confirmRename, ct);
    }

    public async Task EnsureHistoryTableAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionOpener.OpenAsync(cancellationToken).ConfigureAwait(false);
        await _historyStore.EnsureHistoryTableAsync(conn, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AppliedMigrationRecord>> GetAppliedMigrationsAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionOpener.OpenAsync(cancellationToken).ConfigureAwait(false);
        if (!await _historyStore.HistoryTableExistsAsync(conn, cancellationToken).ConfigureAwait(false))
        {
            return [];
        }

        return await _historyStore.ReadAppliedAsync(conn, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> CanConnectToDatabaseAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            await using var conn = await _connectionOpener.OpenAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> HasPendingMigrationAsync(CancellationToken cancellationToken = default) =>
        (await GetPendingMigrationsAsync(cancellationToken).ConfigureAwait(false)).Count > 0;

    public async Task<IReadOnlyList<string>> GetPendingMigrationsAsync(CancellationToken cancellationToken = default)
    {
        var discovered = _scriptStore.DiscoverScripts();
        if (discovered.Count == 0)
        {
            return [];
        }

        await using var conn = await _connectionOpener.OpenAsync(cancellationToken).ConfigureAwait(false);
        if (!await _historyStore.HistoryTableExistsAsync(conn, cancellationToken).ConfigureAwait(false))
        {
            return discovered.Select(s => $"{s.RegistryName}/{s.ScriptName}").ToList();
        }

        var applied = await _historyStore.ReadAppliedAsync(conn, cancellationToken).ConfigureAwait(false);
        var appliedIds = applied.Select(static a => a.ScriptId).ToHashSet();
        return discovered
            .Where(s => !appliedIds.Contains(s.ScriptId))
            .Select(s => $"{s.RegistryName}/{s.ScriptName}")
            .ToList();
    }

    public async Task<IReadOnlyList<MigrationStatusItem>> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var applied = await GetAppliedMigrationsAsync(cancellationToken).ConfigureAwait(false);
        return await _scriptStore.BuildStatusItemsAsync(applied, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> MigrateAsync(
        bool dryRun = false,
        bool skipPermissionCheck = false,
        CancellationToken cancellationToken = default)
    {
        if (dryRun)
        {
            return await GetPendingMigrationsAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var conn = await _connectionOpener.OpenAsync(cancellationToken).ConfigureAwait(false);
        IAsyncDisposable? migrationLock = null;

        try
        {
            migrationLock = await _dialect.AcquireLockAsync(conn, _options, cancellationToken).ConfigureAwait(false);
            var historyExists = await _historyStore.HistoryTableExistsAsync(conn, cancellationToken).ConfigureAwait(false);
            var applied = historyExists
                ? await _historyStore.ReadAppliedAsync(conn, cancellationToken).ConfigureAwait(false)
                : [];
            var appliedMap = applied.ToDictionary(a => a.ScriptId);

            if (!dryRun)
            {
                MigrationUndoService.EnsureNoActiveUndoLock(_scriptStore);
            }

            var scripts = _scriptStore.DiscoverScripts();
            var checksumMismatches = new List<string>();
            var pendingScripts = new List<(Guid ScriptId, string RelativeScriptName, string Sql)>();

            foreach (var (scriptId, registryName, scriptName, fullPath) in scripts)
            {
                var sql = await File.ReadAllTextAsync(fullPath, cancellationToken).ConfigureAwait(false);
                if (appliedMap.TryGetValue(scriptId, out var record))
                {
                    var currentChecksum = MigrationScriptStore.ComputeSha256(sql);
                    if (!string.Equals(record.ChecksumSha256, currentChecksum, StringComparison.OrdinalIgnoreCase))
                    {
                        checksumMismatches.Add($"{registryName}/{scriptName}");
                    }
                }
                else
                {
                    pendingScripts.Add((scriptId, $"{registryName}/{scriptName}", sql));
                }
            }

            if (checksumMismatches.Count > 0)
            {
                throw new InvalidOperationException(
                    $"Refusing to apply migrations because {checksumMismatches.Count} already-applied migration script(s) were modified on disk: " +
                    $"{string.Join(", ", checksumMismatches)}. Create a new migration script instead of editing applied ones.");
            }

            if (!skipPermissionCheck && (pendingScripts.Count > 0 || !historyExists))
            {
                var requirements = SqlPermissionRequirementExtractor.Extract(
                    pendingScripts.Select(static p => p.Sql),
                    _options,
                    _dialect,
                    historyExists);
                var permissionChecks = await _dialect.CheckPermissionsAsync(conn, requirements, cancellationToken).ConfigureAwait(false);
                var permissionErrors = permissionChecks.Where(static c => c.Severity == DoctorSeverity.Error).ToList();
                if (permissionErrors.Count > 0)
                {
                    var details = string.Join(
                        Environment.NewLine,
                        permissionErrors.Select(static e =>
                            string.IsNullOrWhiteSpace(e.Hint)
                                ? $"  - {e.Message}"
                                : $"  - {e.Message}{Environment.NewLine}    Hint: {e.Hint}"));
                    throw new InvalidOperationException(
                        $"Migration aborted: database user is missing required permissions:{Environment.NewLine}{details}");
                }
            }

            if (!historyExists)
            {
                await _historyStore.EnsureHistoryTableAsync(conn, cancellationToken).ConfigureAwait(false);
            }

            var executed = new List<string>(pendingScripts.Count);

            foreach (var (scriptId, relativeScriptName, sql) in pendingScripts)
            {
                var checksum = MigrationScriptStore.ComputeSha256(sql);

                if (_dialect.TryStripOuterTransaction(sql, out var innerSql) &&
                    !ContainsNonOuterTransactionalControl(innerSql))
                {
                    await ExecuteInTransactionAsync(conn, innerSql, scriptId, relativeScriptName, checksum, cancellationToken).ConfigureAwait(false);
                }
                else if (_dialect.SupportsTransactionalDdl && !ContainsNonOuterTransactionalControl(sql))
                {
                    await ExecuteInTransactionAsync(conn, sql, scriptId, relativeScriptName, checksum, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await ExecuteMixedOrNonTransactionalScriptAsync(conn, sql, cancellationToken).ConfigureAwait(false);

                    try
                    {
                        await _historyStore.RecordAppliedAsync(conn, scriptId, relativeScriptName, checksum, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        throw new InvalidOperationException(
                            $"Migration '{relativeScriptName}' executed on the database, but recording it in the migration history table failed: {ex.Message}",
                            ex);
                    }
                }

                executed.Add(relativeScriptName);
            }

            return executed;
        }
        finally
        {
            if (migrationLock is not null)
            {
                await migrationLock.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    internal async Task ExecuteScriptWithHistoryActionAsync(
        DbConnection conn,
        string sql,
        Func<DbTransaction?, CancellationToken, Task> historyAction,
        CancellationToken cancellationToken)
    {
        if (_dialect.TryStripOuterTransaction(sql, out var innerSql) &&
            !ContainsNonOuterTransactionalControl(innerSql))
        {
            await ExecuteWithLockRetryAsync(
                ct => ExecuteStatementsWithHistoryInTransactionOnceAsync(conn, innerSql, historyAction, ct),
                cancellationToken).ConfigureAwait(false);
        }
        else if (_dialect.SupportsTransactionalDdl && !ContainsNonOuterTransactionalControl(sql))
        {
            await ExecuteWithLockRetryAsync(
                ct => ExecuteStatementsWithHistoryInTransactionOnceAsync(conn, sql, historyAction, ct),
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await ExecuteMixedOrNonTransactionalScriptAsync(conn, sql, cancellationToken).ConfigureAwait(false);
            await historyAction(null, cancellationToken).ConfigureAwait(false);
        }
    }

    private Task ExecuteInTransactionAsync(
        DbConnection conn,
        string sqlToExecute,
        Guid scriptId,
        string relativeScriptName,
        string checksum,
        CancellationToken cancellationToken) =>
        ExecuteWithLockRetryAsync(
            ct => ExecuteStatementsWithHistoryInTransactionOnceAsync(
                conn,
                sqlToExecute,
                (tx, token) => _historyStore.RecordAppliedAsync(conn, scriptId, relativeScriptName, checksum, token, tx),
                ct),
            cancellationToken);

    private async Task ExecuteStatementsWithHistoryInTransactionOnceAsync(
        DbConnection conn,
        string sqlToExecute,
        Func<DbTransaction?, CancellationToken, Task> historyAction,
        CancellationToken cancellationToken)
    {
        await using var tx = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _dialect.ApplyTransactionTimeoutsAsync(conn, tx, _options.Execution, cancellationToken).ConfigureAwait(false);

            foreach (var stmt in _dialect.SplitScriptStatements(sqlToExecute))
            {
                if (string.IsNullOrWhiteSpace(stmt))
                {
                    continue;
                }

                await using var execCmd = conn.CreateCommand();
                execCmd.Transaction = tx;
                execCmd.CommandTimeout = ResolveCommandTimeoutSeconds(isConcurrentStatement: false);
                execCmd.CommandText = stmt;
                await execCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await historyAction(tx, cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            try
            {
                await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Preserve the original migration exception if rollback fails (e.g. dropped connection).
            }

            throw;
        }
    }

    private async Task ExecuteWithLockRetryAsync(
        Func<CancellationToken, Task> action,
        CancellationToken cancellationToken)
    {
        var maxRetries = _options.Execution.MaxLockRetries;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await action(cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (
                ex is not OperationCanceledException &&
                attempt < maxRetries &&
                _dialect.IsLockTimeoutException(ex))
            {
                var delay = ComputeRetryDelay(attempt, _options.Execution.InitialRetryDelay);
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task ExecuteMixedOrNonTransactionalScriptAsync(
        DbConnection conn,
        string sql,
        CancellationToken cancellationToken)
    {
        var statements = _dialect.SplitScriptStatements(sql)
            .Where(static s => !string.IsNullOrWhiteSpace(s))
            .ToList();

        var i = 0;
        while (i < statements.Count)
        {
            if (_dialect.SupportsTransactionalDdl && IsTransactionBeginStatement(statements[i]))
            {
                var commitIdx = -1;
                for (var j = i + 1; j < statements.Count; j++)
                {
                    if (IsTransactionCommitStatement(statements[j]))
                    {
                        commitIdx = j;
                        break;
                    }
                }

                if (commitIdx > i)
                {
                    var batch = statements.GetRange(i + 1, commitIdx - i - 1);
                    if (batch.Count > 0)
                    {
                        await ExecuteWithLockRetryAsync(
                            ct => ExecuteStatementBatchInTransactionAsync(conn, batch, ct),
                            cancellationToken).ConfigureAwait(false);
                    }

                    i = commitIdx + 1;
                    continue;
                }
            }

            var stmt = statements[i];
            var isConcurrent = ContainsConcurrentlyToken(SqlDdlPatterns.StripCommentsAndLiterals(stmt));
            await ExecuteWithLockRetryAsync(async ct =>
            {
                await using var sessionTimeoutScope = await _dialect
                    .ApplySessionTimeoutsAsync(conn, _options.Execution, isConcurrent, ct)
                    .ConfigureAwait(false);

                await using var execCmd = conn.CreateCommand();
                execCmd.CommandTimeout = ResolveCommandTimeoutSeconds(isConcurrent);
                execCmd.CommandText = stmt;
                await execCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
            i++;
        }
    }

    private async Task ExecuteStatementBatchInTransactionAsync(
        DbConnection conn,
        IReadOnlyList<string> statements,
        CancellationToken cancellationToken)
    {
        await using var tx = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _dialect.ApplyTransactionTimeoutsAsync(conn, tx, _options.Execution, cancellationToken).ConfigureAwait(false);

            foreach (var stmt in statements)
            {
                await using var execCmd = conn.CreateCommand();
                execCmd.Transaction = tx;
                execCmd.CommandTimeout = ResolveCommandTimeoutSeconds(isConcurrentStatement: false);
                execCmd.CommandText = stmt;
                await execCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            try
            {
                await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Preserve the original migration exception if rollback fails (e.g. dropped connection).
            }

            throw;
        }
    }

    internal static bool IsTransactionBeginStatement(string stmt)
    {
        var sanitized = SqlDdlPatterns.StripCommentsAndLiterals(stmt).Trim().TrimEnd(';').Trim();
        var span = sanitized.AsSpan();
        var pos = 0;
        var first = ReadSqlKeywordToken(span, ref pos);
        if (first.IsEmpty)
        {
            return false;
        }

        var second = ReadSqlKeywordToken(span, ref pos);
        if (first.Equals("BEGIN", StringComparison.OrdinalIgnoreCase))
        {
            return second.IsEmpty ||
                   second.Equals("WORK", StringComparison.OrdinalIgnoreCase) ||
                   second.Equals("TRANSACTION", StringComparison.OrdinalIgnoreCase) ||
                   second.Equals("ISOLATION", StringComparison.OrdinalIgnoreCase) ||
                   second.Equals("READ", StringComparison.OrdinalIgnoreCase) ||
                   second.Equals("DEFERRABLE", StringComparison.OrdinalIgnoreCase) ||
                   second.Equals("NOT", StringComparison.OrdinalIgnoreCase);
        }

        return first.Equals("START", StringComparison.OrdinalIgnoreCase) &&
               second.Equals("TRANSACTION", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsTransactionCommitStatement(string stmt)
    {
        var sanitized = SqlDdlPatterns.StripCommentsAndLiterals(stmt).Trim().TrimEnd(';').Trim();
        var span = sanitized.AsSpan();
        var pos = 0;
        var first = ReadSqlKeywordToken(span, ref pos);
        if (first.IsEmpty)
        {
            return false;
        }

        var second = ReadSqlKeywordToken(span, ref pos);
        return (first.Equals("COMMIT", StringComparison.OrdinalIgnoreCase) ||
                first.Equals("END", StringComparison.OrdinalIgnoreCase)) &&
               (second.IsEmpty ||
                second.Equals("WORK", StringComparison.OrdinalIgnoreCase) ||
                second.Equals("TRANSACTION", StringComparison.OrdinalIgnoreCase));
    }

    private int ResolveCommandTimeoutSeconds(bool isConcurrentStatement)
    {
        if (!isConcurrentStatement && _options.Execution.StatementTimeout is { } stmtTimeout)
        {
            // Keep a small client-side buffer above server-side statement_timeout so PostgreSQL
            // surfaces 55P03 / 57014 cleanly instead of racing with a client socket timeout.
            return Math.Max(1, (int)Math.Ceiling(stmtTimeout.TotalSeconds)) + 5;
        }

        return _options.CommandTimeoutSeconds;
    }

    private static TimeSpan ComputeRetryDelay(int attempt, TimeSpan initialDelay)
    {
        var multiplier = Math.Pow(2, Math.Min(attempt, 10));
        var baseMs = initialDelay.TotalMilliseconds * multiplier;
        var jitterMs = baseMs * (Random.Shared.NextDouble() * 0.25);
        return TimeSpan.FromMilliseconds(Math.Min(baseMs + jitterMs, 60_000));
    }

    internal static bool ContainsNonOuterTransactionalControl(string sql)
    {
        var sanitized = SqlDdlPatterns.StripCommentsAndLiterals(sql);
        if (ContainsConcurrentlyToken(sanitized))
        {
            return true;
        }

        return ContainsTransactionControlTokens(sanitized);
    }

    internal static bool ContainsTransactionControlTokens(string sanitizedSql)
    {
        var span = sanitizedSql.AsSpan();
        var i = 0;
        while (i < span.Length)
        {
            while (i < span.Length && (char.IsWhiteSpace(span[i]) || span[i] == ';'))
            {
                i++;
            }

            if (i >= span.Length)
            {
                break;
            }

            var stmtStart = i;
            while (i < span.Length && span[i] != ';')
            {
                i++;
            }

            var stmt = span[stmtStart..i].Trim();
            if (IsTransactionControlOrNonTransactionalStatement(stmt))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsTransactionControlOrNonTransactionalStatement(ReadOnlySpan<char> stmt)
    {
        var pos = 0;
        var first = ReadSqlKeywordToken(stmt, ref pos);
        if (first.IsEmpty)
        {
            return false;
        }

        if (first.Equals("VACUUM", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var second = ReadSqlKeywordToken(stmt, ref pos);
        if (first.Equals("BEGIN", StringComparison.OrdinalIgnoreCase))
        {
            return second.IsEmpty ||
                   second.Equals("WORK", StringComparison.OrdinalIgnoreCase) ||
                   second.Equals("TRANSACTION", StringComparison.OrdinalIgnoreCase) ||
                   second.Equals("ISOLATION", StringComparison.OrdinalIgnoreCase) ||
                   second.Equals("READ", StringComparison.OrdinalIgnoreCase) ||
                   second.Equals("DEFERRABLE", StringComparison.OrdinalIgnoreCase) ||
                   second.Equals("NOT", StringComparison.OrdinalIgnoreCase);
        }

        if (first.Equals("COMMIT", StringComparison.OrdinalIgnoreCase) ||
            first.Equals("ROLLBACK", StringComparison.OrdinalIgnoreCase) ||
            first.Equals("END", StringComparison.OrdinalIgnoreCase))
        {
            return second.IsEmpty ||
                   second.Equals("WORK", StringComparison.OrdinalIgnoreCase) ||
                   second.Equals("TRANSACTION", StringComparison.OrdinalIgnoreCase) ||
                   second.Equals("AND", StringComparison.OrdinalIgnoreCase);
        }

        if (first.Equals("START", StringComparison.OrdinalIgnoreCase) &&
            second.Equals("TRANSACTION", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static ReadOnlySpan<char> ReadSqlKeywordToken(ReadOnlySpan<char> span, ref int pos)
    {
        while (pos < span.Length && char.IsWhiteSpace(span[pos]))
        {
            pos++;
        }

        var start = pos;
        while (pos < span.Length && (char.IsLetterOrDigit(span[pos]) || span[pos] == '_'))
        {
            pos++;
        }

        return span[start..pos];
    }

    internal static bool ContainsConcurrentlyToken(string sanitizedSql)
    {
        var idx = 0;
        while ((idx = sanitizedSql.IndexOf("CONCURRENTLY", idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var beforeOk = idx == 0 || (!char.IsLetterOrDigit(sanitizedSql[idx - 1]) && sanitizedSql[idx - 1] != '_' && sanitizedSql[idx - 1] != '"');
            var afterIdx = idx + "CONCURRENTLY".Length;
            var afterOk = afterIdx >= sanitizedSql.Length || (!char.IsLetterOrDigit(sanitizedSql[afterIdx]) && sanitizedSql[afterIdx] != '_' && sanitizedSql[afterIdx] != '"');
            if (beforeOk && afterOk)
            {
                return true;
            }

            idx = afterIdx;
        }

        return false;
    }

    public async Task<IReadOnlyList<string>> SyncEfCoreHistoryAsync(
        bool dryRun = false,
        string? schema = null,
        string? efHistoryTable = null,
        CancellationToken ct = default)
    {
        var result = await SyncEfCoreHistoryDetailedAsync(dryRun, schema, efHistoryTable, ct).ConfigureAwait(false);
        return result.SyncedScripts;
    }

    internal async Task<EfCoreHistorySyncResult> SyncEfCoreHistoryDetailedAsync(
        bool dryRun = false,
        string? schema = null,
        string? efHistoryTable = null,
        CancellationToken ct = default)
    {
        var translatedDir = Path.Combine(_scriptStore.ResolveMigrationsDirectory(), "_translated");
        if (!Directory.Exists(translatedDir))
        {
            return new EfCoreHistorySyncResult([], 0, [], 0, 0);
        }

        var legacyScripts = new Dictionary<string, List<(Guid ScriptId, string RelativeName, string FullPath)>>(StringComparer.OrdinalIgnoreCase);
        var translatedCount = 0;
        foreach (var path in Directory.GetFiles(translatedDir, "*.sql", SearchOption.AllDirectories)
                     .Where(p => !p.EndsWith(DbMigratorConsts.UndoScriptSuffix, StringComparison.OrdinalIgnoreCase))
                     .OrderBy(p => Path.GetRelativePath(translatedDir, p).Replace('\\', '/'), StringComparer.Ordinal))
        {
            var stem = Path.GetFileNameWithoutExtension(path);
            var hasId = MigrationScriptHeader.TryParseIdFromFileName(path, out var scriptId);
            if (!hasId)
            {
                continue;
            }

            var key = MigrationScriptHeader.StripIdPrefix(stem);
            var relFromTranslated = Path.GetRelativePath(translatedDir, path).Replace('\\', '/');
            var relativeName = $"_translated/{relFromTranslated}";
            if (!legacyScripts.TryGetValue(key, out var list))
            {
                list = [];
                legacyScripts[key] = list;
            }

            list.Add((scriptId, relativeName, path));
            translatedCount++;
        }

        if (translatedCount == 0)
        {
            return new EfCoreHistorySyncResult([], 0, [], 0, 0);
        }

        await using var conn = await _connectionOpener.OpenAsync(ct).ConfigureAwait(false);
        IAsyncDisposable? migrationLock = null;
        try
        {
            if (!dryRun)
            {
                migrationLock = await _dialect.AcquireLockAsync(conn, _options, ct).ConfigureAwait(false);
                await _historyStore.EnsureHistoryTableAsync(conn, ct).ConfigureAwait(false);
            }

            var efHistory = await _historyStore.ReadEfCoreMigrationIdsAsync(conn, schema, efHistoryTable, ct).ConfigureAwait(false);
            if (efHistory.MigrationIds.Count == 0)
            {
                return new EfCoreHistorySyncResult([], translatedCount, efHistory.DiscoveredTables, 0, 0);
            }

            HashSet<Guid> existingApplied;
            if (dryRun && !await _historyStore.HistoryTableExistsAsync(conn, ct).ConfigureAwait(false))
            {
                existingApplied = [];
            }
            else
            {
                existingApplied = (await _historyStore.ReadAppliedAsync(conn, ct).ConfigureAwait(false))
                    .Select(a => a.ScriptId)
                    .ToHashSet();
            }

            var synced = new List<string>();
            var syncedIds = new HashSet<Guid>();
            var alreadySyncedCount = 0;
            foreach (var migrationId in efHistory.MigrationIds)
            {
                var normalizedId = MigrationScriptHeader.NormalizeScriptName(migrationId);
                if (!legacyScripts.TryGetValue(migrationId, out var matches) &&
                    !legacyScripts.TryGetValue(normalizedId, out matches))
                {
                    continue;
                }

                var effectiveMatches = matches;
                if (effectiveMatches.Count > 1 && !string.IsNullOrWhiteSpace(schema))
                {
                    var schemaTrimmed = schema.Trim();
                    var schemaToken1 = $"{schemaTrimmed}.";
                    var schemaToken2 = $"\"{schemaTrimmed}\".";
                    var narrowed = new List<(Guid ScriptId, string RelativeName, string FullPath)>();
                    foreach (var candidate in effectiveMatches)
                    {
                        var candidateSql = await File.ReadAllTextAsync(candidate.FullPath, ct).ConfigureAwait(false);
                        if (candidateSql.Contains(schemaToken1, StringComparison.OrdinalIgnoreCase) ||
                            candidateSql.Contains(schemaToken2, StringComparison.OrdinalIgnoreCase))
                        {
                            narrowed.Add(candidate);
                        }
                    }

                    if (narrowed.Count == 1)
                    {
                        effectiveMatches = narrowed;
                    }
                }

                if (effectiveMatches.Count > 1)
                {
                    var candidates = string.Join(", ", effectiveMatches.Select(static m => m.RelativeName));
                    throw new InvalidOperationException(
                        $"Ambiguous EF Core migration ID '{migrationId}' matches multiple translated scripts ({candidates}). " +
                        "Refusing to mark all of them applied to avoid skipping an unapplied DbContext. " +
                        "Pass --schema or --ef-history-table to sync one schema/DbContext at a time.");
                }

                foreach (var match in effectiveMatches)
                {
                    if (!syncedIds.Add(match.ScriptId))
                    {
                        continue;
                    }

                    if (existingApplied.Contains(match.ScriptId))
                    {
                        alreadySyncedCount++;
                        continue;
                    }

                    if (!dryRun)
                    {
                        var sql = await File.ReadAllTextAsync(match.FullPath, ct).ConfigureAwait(false);
                        var checksum = MigrationScriptStore.ComputeSha256(sql);
                        await _historyStore.RecordAppliedAsync(conn, match.ScriptId, match.RelativeName, checksum, ct).ConfigureAwait(false);
                    }

                    synced.Add(match.RelativeName);
                }
            }

            return new EfCoreHistorySyncResult(
                synced,
                translatedCount,
                efHistory.DiscoveredTables,
                efHistory.MigrationIds.Count,
                alreadySyncedCount);
        }
        finally
        {
            if (migrationLock is not null)
            {
                await migrationLock.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
    public Task<DoctorReport> DiagnoseAsync(
        string? registryFilter = null,
        bool checkDatabase = false,
        CancellationToken ct = default)
    {
        var doctor = new MigrationDoctor(
            _options,
            _dialect,
            _connectionOpener,
            _scriptStore,
            _historyStore,
            _driftVerifier);
        return doctor.DiagnoseAsync(registryFilter, checkDatabase, ct);
    }

    internal string ResolveMigrationsDirectory() => _scriptStore.ResolveMigrationsDirectory();

    internal MigrationRunlistManager CreateRunlistManager() => new(_options, _scriptStore);

    internal Task<UndoMigrationPlan> PlanUndoAsync(
        string? registryName,
        int? steps = null,
        Guid? toScriptId = null,
        bool resume = false,
        CancellationToken cancellationToken = default) =>
        CreateUndoService().PlanUndoAsync(registryName, steps, toScriptId, resume, cancellationToken);

    internal Task<UndoMigrationResult> ExecuteUndoAsync(
        UndoMigrationPlan plan,
        CancellationToken cancellationToken = default) =>
        CreateUndoService().ExecuteUndoAsync(plan, cancellationToken);

    public async Task<UndoMigrationResult> UndoAsync(
        string? registryName,
        int? steps = null,
        Guid? toScriptId = null,
        bool dryRun = false,
        bool resume = false,
        CancellationToken cancellationToken = default)
    {
        var service = CreateUndoService();
        var plan = await service.PlanUndoAsync(registryName, steps, toScriptId, resume, cancellationToken).ConfigureAwait(false);
        if (dryRun)
        {
            return new UndoMigrationResult(
                plan.RegistryName,
                plan.Items.Select(i => $"{i.RegistryName}/{i.ScriptName}").ToList(),
                plan.Items.SelectMany(i => i.Warnings).ToList());
        }

        return await service.ExecuteUndoAsync(plan, cancellationToken).ConfigureAwait(false);
    }

    private MigrationUndoService CreateUndoService() =>
        new(_options, _serviceProvider, _dialect, _scriptStore, _historyStore, ExecuteScriptWithHistoryActionAsync);

    internal static IEnumerable<string> SplitOracleStatements(string sql) =>
        MigrationDialectRegistry.Get(SharpPersistence.Enums.SqlDialect.Oracle).SplitScriptStatements(sql);
}

internal sealed record EfCoreHistorySyncResult(IReadOnlyList<string> SyncedScripts, int TranslatedScriptCount, IReadOnlyList<string> DiscoveredTables, int TotalEfCoreMigrationIds, int AlreadySyncedCount);
