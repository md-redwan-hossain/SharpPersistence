using System.Data.Common;
using System.Text.RegularExpressions;
using EntityWarden.Abstractions;
using EntityWarden.Configuration;
using EntityWarden.Dialects;
using EntityWarden.Models;

namespace EntityWarden.Services;

internal sealed partial class DbMigrator : IDbMigrator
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
    internal MigrationScriptStore ScriptStore => _scriptStore;
    internal MigrationConnectionOpener ConnectionOpener => _connectionOpener;
    internal string BuildUpdateChecksumSql(Guid scriptId, string checksumSha256) =>
        _dialect.BuildUpdateChecksumSql(_options, scriptId, checksumSha256);

    public Task<IReadOnlyList<GeneratedMigrationItem>> GenerateAsync(
        string migrationName,
        string? registryFilter = null,
        bool allowEmpty = false,
        bool interactiveRenamePrompt = true,
        bool dryRun = false,
        Func<string, bool>? confirmRename = null,
        bool forceInitial = false,
        CancellationToken ct = default)
    {
        IReadOnlyCollection<string>? filters = string.IsNullOrWhiteSpace(registryFilter)
            ? null
            : [registryFilter];
        return GenerateAsync(migrationName, filters, allowEmpty, interactiveRenamePrompt, dryRun, confirmRename, forceInitial, ct);
    }

    internal Task<IReadOnlyList<GeneratedMigrationItem>> GenerateAsync(
        string migrationName,
        IReadOnlyCollection<string>? registryFilters,
        bool allowEmpty = false,
        bool interactiveRenamePrompt = true,
        bool dryRun = false,
        Func<string, bool>? confirmRename = null,
        bool forceInitial = false,
        CancellationToken ct = default)
    {
        var generator = new MigrationScriptGenerator(_options, _dialect, _scriptStore);
        return generator.GenerateAsync(migrationName, registryFilters, allowEmpty, interactiveRenamePrompt, dryRun, confirmRename, forceInitial, ct);
    }

    public Task<IReadOnlyList<BaselineSnapshotItem>> CreateBaselineAsync(
        string? registryFilter = null,
        bool force = false,
        bool dryRun = false,
        CancellationToken ct = default)
    {
        IReadOnlyCollection<string>? filters = string.IsNullOrWhiteSpace(registryFilter) ? null : [registryFilter];
        return CreateBaselineAsync(filters, force, dryRun, ct);
    }

    internal Task<IReadOnlyList<BaselineSnapshotItem>> CreateBaselineAsync(
        IReadOnlyCollection<string>? registryFilters,
        bool force = false,
        bool dryRun = false,
        CancellationToken ct = default)
    {
        var generator = new MigrationScriptGenerator(_options, _dialect, _scriptStore);
        return generator.CreateBaselineAsync(registryFilters, force, dryRun, ct);
    }

    public async Task EnsureHistoryTableAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionOpener.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var migrationLock = await _dialect.AcquireLockAsync(conn, _options, cancellationToken).ConfigureAwait(false);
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

    public Task<IReadOnlyList<string>> GetPendingMigrationsAsync(CancellationToken cancellationToken = default) =>
        GetPendingMigrationsAsync(steps: null, toScriptId: null, cancellationToken);

    private async Task<IReadOnlyList<string>> GetPendingMigrationsAsync(
        int? steps,
        Guid? toScriptId,
        CancellationToken cancellationToken)
    {
        ValidateMigrationTarget(steps, toScriptId);

        var discovered = _scriptStore.DiscoverScripts();
        var targetIndex = ResolveTargetScriptIndex(discovered, toScriptId);
        if (discovered.Count == 0)
        {
            return [];
        }

        HashSet<Guid> appliedIds;
        await using (var conn = await _connectionOpener.OpenAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await _historyStore.HistoryTableExistsAsync(conn, cancellationToken).ConfigureAwait(false))
            {
                appliedIds = [];
            }
            else
            {
                var applied = await _historyStore.ReadAppliedAsync(conn, cancellationToken).ConfigureAwait(false);
                appliedIds = applied.Select(static a => a.ScriptId).ToHashSet();
            }
        }

        var pending = discovered.Where(s => !appliedIds.Contains(s.ScriptId)).ToList();
        var selected = SelectTargetPendingScripts(discovered, pending, static s => s.ScriptId, steps, targetIndex);
        return selected.Select(static s => $"{s.RegistryName}/{s.ScriptName}").ToList();
    }

    public async Task<IReadOnlyList<MigrationStatusItem>> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var applied = await GetAppliedMigrationsAsync(cancellationToken).ConfigureAwait(false);
        return await _scriptStore.BuildStatusItemsAsync(applied, cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<string>> MigrateAsync(
        MigrateOptions? options = null,
        CancellationToken cancellationToken = default) =>
        MigrateAsync(options, progress: null, cancellationToken);

    internal async Task<IReadOnlyList<string>> MigrateAsync(
        MigrateOptions? options,
        IProgress<string>? progress,
        CancellationToken cancellationToken = default)
    {
        var opts = options ?? new MigrateOptions();
        var dryRun = opts.DryRun;
        var skipPermissionCheck = opts.SkipPermissionCheck;
        var skipDataCheck = opts.SkipDataCheck;
        var steps = opts.Steps;
        var toScriptId = opts.ToScriptId;
        ValidateMigrationTarget(steps, toScriptId);

        if (dryRun)
        {
            await FileOperationJournal.RecoverIfNeededAsync(_scriptStore, cancellationToken).ConfigureAwait(false);
            MigrationUndoService.EnsureNoActiveUndoLock(_scriptStore);
            progress?.Report("Checking pending migrations...");
            if (skipDataCheck)
            {
                return await GetPendingMigrationsAsync(steps, toScriptId, cancellationToken).ConfigureAwait(false);
            }

            var dryScripts = _scriptStore.DiscoverScripts();
            var dryTargetIndex = ResolveTargetScriptIndex(dryScripts, toScriptId);
            if (dryScripts.Count == 0)
            {
                return [];
            }

            await using var dryConn = await _connectionOpener.OpenAsync(cancellationToken).ConfigureAwait(false);
            var dryHistoryExists = await _historyStore.HistoryTableExistsAsync(dryConn, cancellationToken).ConfigureAwait(false);
            var dryApplied = dryHistoryExists
                ? await _historyStore.ReadAppliedAsync(dryConn, cancellationToken).ConfigureAwait(false)
                : [];
            var dryAppliedIds = dryApplied.Select(static a => a.ScriptId).ToHashSet();
            var dryPending = dryScripts
                .Where(s => !dryAppliedIds.Contains(s.ScriptId))
                .Select(static s => (s.ScriptId, $"{s.RegistryName}/{s.ScriptName}", s.FullPath, string.Empty))
                .ToList();
            dryPending = SelectTargetPendingScripts(dryScripts, dryPending, static p => p.ScriptId, steps, dryTargetIndex);

            if (dryPending.Count > 0)
            {
                await RunDataPreflightAsync(dryConn, dryPending, cachedPendingSql: null, progress, cancellationToken).ConfigureAwait(false);
            }

            return dryPending.Select(static p => p.Item2).ToList();
        }

        // Fast fail-fast before opening a DB connection; re-checked under the DB lock below.
        MigrationUndoService.EnsureNoActiveUndoLock(_scriptStore);

        progress?.Report("Connecting to database and acquiring migration lock...");
        await using var conn = await _connectionOpener.OpenAsync(cancellationToken).ConfigureAwait(false);
        IAsyncDisposable? migrationLock = null;
        var unwindError = false;

        try
        {
            migrationLock = await _dialect.AcquireLockAsync(conn, _options, cancellationToken).ConfigureAwait(false);

            await FileOperationJournal.RecoverIfNeededAsync(_scriptStore, cancellationToken).ConfigureAwait(false);
            MigrationUndoService.EnsureNoActiveUndoLock(_scriptStore);

            var scripts = _scriptStore.DiscoverScripts();
            var targetIndex = ResolveTargetScriptIndex(scripts, toScriptId);
            string[]? precomputedChecksums = null;
            if (scripts.Count > 0)
            {
                progress?.Report($"Verifying checksums for {scripts.Count} migration script(s)...");
                precomputedChecksums = new string[scripts.Count];
                await Parallel.ForEachAsync(
                    Enumerable.Range(0, scripts.Count),
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8),
                        CancellationToken = cancellationToken
                    },
                    async (idx, ct) =>
                    {
                        precomputedChecksums[idx] = await MigrationScriptStore
                            .ComputeFileSha256Async(scripts[idx].FullPath, ct)
                            .ConfigureAwait(false);
                    }).ConfigureAwait(false);
            }

            var resolvedHistoryTable = await _historyStore.ResolveHistoryTableNameAsync(conn, cancellationToken).ConfigureAwait(false);
            var historyExists = resolvedHistoryTable is not null;
            var needsHistoryEnsure = !string.Equals(resolvedHistoryTable, DbMigratorConsts.HistoryTableName, StringComparison.Ordinal);
            var applied = historyExists
                ? await _historyStore.ReadAppliedAsync(conn, cancellationToken, resolvedHistoryTable).ConfigureAwait(false)
                : [];
            var appliedMap = applied.ToDictionary(a => a.ScriptId);

            var checksumMismatches = new List<string>();
            var pendingScripts = new List<(Guid ScriptId, string RelativeScriptName, string FullPath, string Checksum)>();

            for (var idx = 0; idx < scripts.Count; idx++)
            {
                var (scriptId, registryName, scriptName, fullPath) = scripts[idx];
                var currentChecksum = precomputedChecksums![idx];
                if (appliedMap.TryGetValue(scriptId, out var record))
                {
                    if (!string.Equals(record.ChecksumSha256, currentChecksum, StringComparison.OrdinalIgnoreCase))
                    {
                        checksumMismatches.Add($"{registryName}/{scriptName}");
                    }
                }
                else
                {
                    pendingScripts.Add((scriptId, $"{registryName}/{scriptName}", fullPath, currentChecksum));
                }
            }

            if (checksumMismatches.Count > 0)
            {
                throw new InvalidOperationException(
                    $"Refusing to apply migrations because {checksumMismatches.Count} already-applied migration script(s) were modified on disk: " +
                    $"{string.Join(", ", checksumMismatches)}. Create a new migration script instead of editing applied ones.");
            }

            pendingScripts = SelectTargetPendingScripts(scripts, pendingScripts, static p => p.ScriptId, steps, targetIndex);

            Dictionary<Guid, string>? cachedPendingSql = null;
            if (!skipPermissionCheck && (pendingScripts.Count > 0 || needsHistoryEnsure))
            {
                progress?.Report(pendingScripts.Count > 0
                    ? $"Checking database permissions for {pendingScripts.Count} pending script(s)..."
                    : "Checking database permissions for migration history table...");
                var requirements = SqlPermissionRequirementExtractor.Create(_options, _dialect, historyExists);
                var cachedChars = 0;
                const int maxCachedChars = 2_000_000;
                foreach (var (scriptId, _, fullPath, _) in pendingScripts)
                {
                    var sql = await File.ReadAllTextAsync(fullPath, cancellationToken).ConfigureAwait(false);
                    SqlPermissionRequirementExtractor.AddScript(requirements, sql, _dialect);
                    if (cachedChars + sql.Length <= maxCachedChars)
                    {
                        cachedPendingSql ??= new Dictionary<Guid, string>();
                        cachedPendingSql[scriptId] = sql;
                        cachedChars += sql.Length;
                    }
                }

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

            if (!skipDataCheck && pendingScripts.Count > 0)
            {
                await RunDataPreflightAsync(conn, pendingScripts, cachedPendingSql, progress, cancellationToken).ConfigureAwait(false);
            }

            if (needsHistoryEnsure)
            {
                progress?.Report(historyExists
                    ? $"Renaming legacy history table '{DbMigratorConsts.LegacyHistoryTableName}' to '{DbMigratorConsts.HistoryTableName}'..."
                    : "Creating migration history table...");
                await _historyStore.EnsureHistoryTableAsync(conn, cancellationToken).ConfigureAwait(false);
            }

            var executed = new List<string>(pendingScripts.Count);

            for (var i = 0; i < pendingScripts.Count; i++)
            {
                var (scriptId, relativeScriptName, fullPath, checksum) = pendingScripts[i];
                progress?.Report($"Applying migration {i + 1}/{pendingScripts.Count}: {relativeScriptName}...");
                var sql = cachedPendingSql is not null && cachedPendingSql.Remove(scriptId, out var cached)
                    ? cached
                    : await File.ReadAllTextAsync(fullPath, cancellationToken).ConfigureAwait(false);
                try
                {
                    await ExecuteScriptWithHistoryActionAsync(
                        conn,
                        sql,
                        async (tx, token) =>
                        {
                            if (tx is not null)
                            {
                                await _historyStore.RecordAppliedAsync(conn, scriptId, relativeScriptName, checksum, token, tx).ConfigureAwait(false);
                                return;
                            }

                            try
                            {
                                await _historyStore.RecordAppliedAsync(conn, scriptId, relativeScriptName, checksum, token).ConfigureAwait(false);
                            }
                            catch (Exception ex)
                            {
                                throw new InvalidOperationException(
                                    $"Migration '{relativeScriptName}' executed on the database, but recording it in the migration history table failed: {ex.Message}",
                                    ex);
                            }
                        },
                        cancellationToken).ConfigureAwait(false);
                }
                catch (StatementExecutionException ex)
                {
                    throw new InvalidOperationException(
                        $"Migration '{relativeScriptName}' failed at statement #{ex.StatementNumber}: {ex.InnerException!.Message}{Environment.NewLine}SQL:{Environment.NewLine}{ex.SqlSnippet}",
                        ex.InnerException);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && !ex.Message.Contains(relativeScriptName, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Migration '{relativeScriptName}' failed: {ex.Message}",
                        ex);
                }

                executed.Add(relativeScriptName);
            }

            return executed;
        }
        catch
        {
            unwindError = true;
            throw;
        }
        finally
        {
            await SafeDisposeAsync(migrationLock, unwindError).ConfigureAwait(false);
        }
    }

    private static void ValidateMigrationTarget(int? steps, Guid? toScriptId)
    {
        if (steps.HasValue && toScriptId.HasValue)
        {
            throw new ArgumentException("Cannot specify both 'steps' and 'toScriptId'. Choose one.");
        }

        if (steps is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(steps), steps, "'steps' must be greater than zero.");
        }
    }

    private static int? ResolveTargetScriptIndex(
        IReadOnlyList<(Guid ScriptId, string RegistryName, string ScriptName, string FullPath)> discoveredScripts,
        Guid? toScriptId)
    {
        if (!toScriptId.HasValue)
        {
            return null;
        }

        for (var i = 0; i < discoveredScripts.Count; i++)
        {
            if (discoveredScripts[i].ScriptId == toScriptId.Value)
            {
                return i;
            }
        }

        throw new InvalidOperationException(
            $"Target script ID '{toScriptId.Value:N}' was not found in the runlist.");
    }

    private static List<T> SelectTargetPendingScripts<T>(
        IReadOnlyList<(Guid ScriptId, string RegistryName, string ScriptName, string FullPath)> discoveredScripts,
        List<T> pendingScripts,
        Func<T, Guid> getId,
        int? steps,
        int? targetIndex)
    {
        if (targetIndex.HasValue)
        {
            var allowedIds = new HashSet<Guid>(targetIndex.Value + 1);
            for (var i = 0; i <= targetIndex.Value; i++)
            {
                allowedIds.Add(discoveredScripts[i].ScriptId);
            }

            return pendingScripts.Where(p => allowedIds.Contains(getId(p))).ToList();
        }

        if (steps.HasValue && steps.Value < pendingScripts.Count)
        {
            return pendingScripts.GetRange(0, steps.Value);
        }

        return pendingScripts;
    }

    private static async ValueTask SafeDisposeAsync(IAsyncDisposable? disposable, bool suppressExceptions)
    {
        if (disposable is null)
        {
            return;
        }

        try
        {
            await disposable.DisposeAsync().ConfigureAwait(false);
        }
        catch when (suppressExceptions)
        {
            // Keep the original in-flight failure visible instead of masking it with broken-connection cleanup errors.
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

            var statementNumber = 0;
            foreach (var stmt in _dialect.SplitScriptStatements(sqlToExecute))
            {
                if (string.IsNullOrWhiteSpace(stmt))
                {
                    continue;
                }

                statementNumber++;
                try
                {
                    await using var execCmd = conn.CreateCommand();
                    execCmd.Transaction = tx;
                    execCmd.CommandTimeout = ResolveCommandTimeoutSeconds(isConcurrentStatement: false);
                    execCmd.CommandText = stmt;
                    await execCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw new StatementExecutionException(statementNumber, FormatSqlSnippet(stmt), ex);
                }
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

        IAsyncDisposable? activeSessionTimeoutScope = null;
        bool? activeSessionScopeIsConcurrent = null;
        var unwindError = false;
        try
        {
            var i = 0;
            while (i < statements.Count)
            {
                if (_dialect.SupportsTransactionalDdl && IsTransactionBeginStatement(statements[i]))
                {
                    var commitIdx = -1;
                    for (var j = i + 1; j < statements.Count; j++)
                    {
                        if (IsTransactionBeginStatement(statements[j]))
                        {
                            throw new InvalidOperationException(
                                "Migration script contains a nested BEGIN transaction statement before the previous BEGIN was closed.");
                        }

                        if (SqlTransactionScanner.IsTransactionRollbackStatement(statements[j]))
                        {
                            throw new InvalidOperationException(
                                "Migration script contains an explicit ROLLBACK/ABORT inside a BEGIN block, which is not supported in migration scripts.");
                        }

                        if (IsTransactionCommitStatement(statements[j]))
                        {
                            commitIdx = j;
                            break;
                        }
                    }

                    if (commitIdx > i)
                    {
                        if (activeSessionTimeoutScope is not null)
                        {
                            await activeSessionTimeoutScope.DisposeAsync().ConfigureAwait(false);
                            activeSessionTimeoutScope = null;
                            activeSessionScopeIsConcurrent = null;
                        }

                        var batch = statements.GetRange(i + 1, commitIdx - i - 1);
                        if (batch.Count > 0)
                        {
                            var batchOffset = i + 1;
                            await ExecuteWithLockRetryAsync(
                                ct => ExecuteStatementBatchInTransactionAsync(conn, batch, batchOffset, ct),
                                cancellationToken).ConfigureAwait(false);
                        }

                        i = commitIdx + 1;
                        continue;
                    }

                    throw new InvalidOperationException(
                        "Migration script contains a BEGIN transaction statement without a matching COMMIT statement.");
                }

                var stmt = statements[i];
                var isConcurrent = ContainsConcurrentlyToken(SqlDdlPatterns.StripCommentsAndLiterals(stmt));
                if (activeSessionScopeIsConcurrent != isConcurrent)
                {
                    if (activeSessionTimeoutScope is not null)
                    {
                        await activeSessionTimeoutScope.DisposeAsync().ConfigureAwait(false);
                        activeSessionTimeoutScope = null;
                    }

                    activeSessionTimeoutScope = await _dialect
                        .ApplySessionTimeoutsAsync(conn, _options.Execution, isConcurrent, cancellationToken)
                        .ConfigureAwait(false);
                    activeSessionScopeIsConcurrent = isConcurrent;
                }

                try
                {
                    await ExecuteWithLockRetryAsync(async ct =>
                    {
                        if (isConcurrent)
                        {
                            await _dialect.CleanupInvalidConcurrentIndexAsync(
                                conn,
                                stmt,
                                _options.CommandTimeoutSeconds,
                                ResolveCommandTimeoutSeconds(isConcurrentStatement: true),
                                ct).ConfigureAwait(false);
                        }

                        await using var execCmd = conn.CreateCommand();
                        execCmd.CommandTimeout = ResolveCommandTimeoutSeconds(isConcurrent);
                        execCmd.CommandText = stmt;
                        await execCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw new StatementExecutionException(i + 1, FormatSqlSnippet(stmt), ex);
                }
                i++;
            }
        }
        catch
        {
            unwindError = true;
            throw;
        }
        finally
        {
            await SafeDisposeAsync(activeSessionTimeoutScope, unwindError).ConfigureAwait(false);
        }
    }

    internal static bool TryParseConcurrentIndexTarget(string stmt, out string? schema, out string indexName)
    {
        var sanitized = SqlDdlPatterns.StripCommentsAndLiterals(stmt);
        var match = ConcurrentIndexTargetRegex().Match(sanitized);
        if (!match.Success)
        {
            schema = null;
            indexName = string.Empty;
            return false;
        }

        indexName = match.Groups[1].Success
            ? match.Groups[1].Value.Replace("\"\"", "\"", StringComparison.Ordinal)
            : match.Groups[2].Value.ToLowerInvariant();
        schema = match.Groups[3].Success
            ? match.Groups[3].Value.Replace("\"\"", "\"", StringComparison.Ordinal)
            : match.Groups[4].Success ? match.Groups[4].Value.ToLowerInvariant() : null;
        return true;
    }

    private async Task ExecuteStatementBatchInTransactionAsync(
        DbConnection conn,
        IReadOnlyList<string> statements,
        int statementOffset,
        CancellationToken cancellationToken)
    {
        await using var tx = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _dialect.ApplyTransactionTimeoutsAsync(conn, tx, _options.Execution, cancellationToken).ConfigureAwait(false);

            var batchIndex = 0;
            foreach (var stmt in statements)
            {
                batchIndex++;
                try
                {
                    await using var execCmd = conn.CreateCommand();
                    execCmd.Transaction = tx;
                    execCmd.CommandTimeout = ResolveCommandTimeoutSeconds(isConcurrentStatement: false);
                    execCmd.CommandText = stmt;
                    await execCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw new StatementExecutionException(statementOffset + batchIndex, FormatSqlSnippet(stmt), ex);
                }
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

    internal static bool IsTransactionBeginStatement(string stmt) =>
        SqlTransactionScanner.IsTransactionBeginStatement(stmt);

    internal static bool IsTransactionCommitStatement(string stmt) =>
        SqlTransactionScanner.IsTransactionCommitStatement(stmt);

    private int ResolveCommandTimeoutSeconds(bool isConcurrentStatement)
    {
        if (_options.CommandTimeoutSeconds == 0)
        {
            return 0;
        }

        if (!isConcurrentStatement && _options.Execution.StatementTimeout is { } stmtTimeout)
        {
            // Keep client socket timeout above both CommandTimeoutSeconds and server-side statement_timeout
            // so single slow statements surface 55P03/57014 and large multi-statement batches don't get cut off early.
            var minBuffer = Math.Max(1, (int)Math.Ceiling(stmtTimeout.TotalSeconds)) + 5;
            return Math.Max(_options.CommandTimeoutSeconds, minBuffer);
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

    internal static bool ContainsNonOuterTransactionalControl(string sql) =>
        SqlTransactionScanner.ContainsNonOuterTransactionalControl(sql);

    internal static bool ContainsTransactionControlTokens(string sanitizedSql) =>
        SqlTransactionScanner.ContainsTransactionControlTokens(sanitizedSql);

    internal static bool ContainsConcurrentlyToken(string sanitizedSql) =>
        SqlTransactionScanner.ContainsConcurrentlyToken(sanitizedSql);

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
        var unwindError = false;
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
        catch
        {
            unwindError = true;
            throw;
        }
        finally
        {
            await SafeDisposeAsync(migrationLock, unwindError).ConfigureAwait(false);
        }
    }

    public Task<DoctorReport> DiagnoseAsync(
        string? registryFilter = null,
        bool checkDatabase = false,
        CancellationToken ct = default,
        bool includeInvalidRoutineDetails = true) =>
        DiagnoseAsync(registryFilter, checkDatabase, progress: null, ct, includeInvalidRoutineDetails);

    public Task<DoctorReport> DiagnoseAsync(
        string? registryFilter,
        bool checkDatabase,
        IProgress<string>? progress,
        CancellationToken ct = default,
        bool includeInvalidRoutineDetails = true)
    {
        var doctor = new MigrationDoctor(
            _options,
            _dialect,
            _connectionOpener,
            _scriptStore,
            _historyStore,
            _driftVerifier);
        return doctor.DiagnoseAsync(registryFilter, checkDatabase, ct, progress, includeInvalidRoutineDetails);
    }

    internal async Task<InvalidRoutinePage> ReadInvalidRoutinesPageAsync(
        string? registryFilter,
        InvalidRoutineQuery query,
        CancellationToken ct = default)
    {
        if (!_dialect.SupportsInvalidRoutineCheck)
        {
            return InvalidRoutinePage.Empty;
        }

        var schemas = DoctorDatabaseValidator.ExtractSchemasForRoutineCheck(_options, registryFilter, preScannedModels: null);
        await using var conn = await _connectionOpener.OpenAsync(ct).ConfigureAwait(false);
        return await _dialect.ReadInvalidRoutinesPageAsync(conn, schemas, query, ct).ConfigureAwait(false);
    }

    internal string ResolveMigrationsDirectory() => _scriptStore.ResolveMigrationsDirectory();

    internal MigrationRunlistManager CreateRunlistManager() => new(_options, _scriptStore);

    internal Task<UndoMigrationPlan> PlanUndoAsync(
        string? registryName,
        int? steps = null,
        Guid? toScriptId = null,
        bool resume = false,
        CancellationToken cancellationToken = default,
        IProgress<string>? progress = null,
        bool offline = false) =>
        CreateUndoService().PlanUndoAsync(registryName, steps, toScriptId, resume, cancellationToken, progress, allowOffline: offline);

    internal Task<UndoMigrationResult> ExecuteUndoAsync(
        UndoMigrationPlan plan,
        CancellationToken cancellationToken = default,
        IProgress<string>? progress = null,
        bool offline = false) =>
        CreateUndoService().ExecuteUndoAsync(plan, cancellationToken, progress, allowOffline: offline);

    public async Task<UndoMigrationResult> UndoAsync(
        UndoOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var service = CreateUndoService();
        var plan = await service.PlanUndoAsync(
            options.RegistryName,
            options.Steps,
            options.ToScriptId,
            options.Resume,
            cancellationToken,
            allowOffline: options.Offline).ConfigureAwait(false);
        if (options.DryRun)
        {
            return new UndoMigrationResult(
                plan.RegistryName,
                plan.Items.Select(i => $"{i.RegistryName}/{i.ScriptName}").ToList(),
                plan.Items.SelectMany(i => i.Warnings).ToList());
        }

        return await service.ExecuteUndoAsync(plan, cancellationToken, allowOffline: options.Offline).ConfigureAwait(false);
    }

    private MigrationUndoService CreateUndoService() =>
        new(_options, _serviceProvider, _dialect, _scriptStore, _historyStore, ExecuteScriptWithHistoryActionAsync);

    internal static IEnumerable<string> SplitOracleStatements(string sql) =>
        MigrationDialectRegistry.Get(EntityWarden.Enums.SqlDialect.Oracle).SplitScriptStatements(sql);

    internal static string FormatSqlSnippet(string sql, int maxLength = 4000)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return string.Empty;
        }

        var normalized = sql.Trim().Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = normalized.Split('\n');
        var width = lines.Length >= 100 ? 4 : 3;
        var sb = new System.Text.StringBuilder(Math.Min(normalized.Length + lines.Length * 6, maxLength + 16));

        for (var i = 0; i < lines.Length; i++)
        {
            var linePrefix = $"{(i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(width)}: ";
            var line = lines[i];

            if (i > 0)
            {
                if (sb.Length + Environment.NewLine.Length >= maxLength)
                {
                    sb.Append("...");
                    break;
                }

                sb.Append(Environment.NewLine);
            }

            if (sb.Length + linePrefix.Length + line.Length > maxLength)
            {
                var remaining = Math.Max(0, maxLength - sb.Length);
                if (remaining > linePrefix.Length)
                {
                    sb.Append(linePrefix);
                    sb.Append(line.AsSpan(0, remaining - linePrefix.Length));
                }

                sb.Append("...");
                break;
            }

            sb.Append(linePrefix);
            sb.Append(line);
        }

        return sb.ToString();
    }

    private async Task RunDataPreflightAsync(
        DbConnection conn,
        IReadOnlyList<(Guid ScriptId, string RelativeScriptName, string FullPath, string Checksum)> pendingScripts,
        Dictionary<Guid, string>? cachedPendingSql,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        progress?.Report($"Scanning data safety for {pendingScripts.Count} pending script(s)...");
        var scriptBodies = new List<(string ScriptName, string Sql)>(pendingScripts.Count);
        foreach (var (scriptId, relativeScriptName, fullPath, _) in pendingScripts)
        {
            var sql = cachedPendingSql is not null && cachedPendingSql.TryGetValue(scriptId, out var cached)
                ? cached
                : await File.ReadAllTextAsync(fullPath, ct).ConfigureAwait(false);
            scriptBodies.Add((relativeScriptName, sql));
        }

        var checks = MigrationDataPreflightAnalyzer.AnalyzeScripts(scriptBodies, _dialect);
        if (checks.Count == 0)
        {
            return;
        }

        var findings = await _dialect.CheckDataPreflightAsync(conn, checks, ct).ConfigureAwait(false);
        foreach (var warning in findings.Where(static f => f.Severity == DoctorSeverity.Warning))
        {
            var msg = string.IsNullOrWhiteSpace(warning.Hint)
                ? $"Warning: {warning.Message}"
                : $"Warning: {warning.Message} ({warning.Hint})";
            progress?.Report(msg);
        }

        var errors = findings.Where(static f => f.Severity == DoctorSeverity.Error).ToList();
        if (errors.Count > 0)
        {
            var details = string.Join(
                Environment.NewLine,
                errors.Select(static (e, idx) =>
                    string.IsNullOrWhiteSpace(e.Hint)
                        ? $"  {idx + 1}. {e.Message}"
                        : $"  {idx + 1}. {e.Message}{Environment.NewLine}     Fix: {e.Hint}"));
            throw new InvalidOperationException(
                $"Data preflight failed ({errors.Count} issue(s) found, no changes applied):{Environment.NewLine}{details}{Environment.NewLine}Pass --skip-data-check to bypass this check.");
        }
    }

    internal sealed class StatementExecutionException(
        int statementNumber,
        string sqlSnippet,
        Exception innerException)
        : Exception(innerException.Message, innerException)
    {
        public int StatementNumber { get; } = statementNumber;
        public string SqlSnippet { get; } = sqlSnippet;
    }

    [GeneratedRegex("""^\s*CREATE\s+(?:UNIQUE\s+)?INDEX\s+CONCURRENTLY\s+(?:IF\s+NOT\s+EXISTS\s+)?(?:"((?:""|[^"])+)"|([A-Za-z_][A-Za-z0-9_$]*))\s+ON\s+(?:ONLY\s+)?(?:(?:"((?:""|[^"])+)"|([A-Za-z_][A-Za-z0-9_$]*))\s*\.\s*)?(?:"(?:""|[^"])+"|[A-Za-z_][A-Za-z0-9_$]*)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConcurrentIndexTargetRegex();
}

internal sealed record EfCoreHistorySyncResult(IReadOnlyList<string> SyncedScripts, int TranslatedScriptCount, IReadOnlyList<string> DiscoveredTables, int TotalEfCoreMigrationIds, int AlreadySyncedCount);
