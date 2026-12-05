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

        MigrationUndoService.EnsureNoActiveUndoLock(_scriptStore);

        await using var conn = await _connectionOpener.OpenAsync(cancellationToken).ConfigureAwait(false);
        IAsyncDisposable? migrationLock = null;
        var unwindError = false;

        try
        {
            migrationLock = await _dialect.AcquireLockAsync(conn, _options, cancellationToken).ConfigureAwait(false);
            var historyExists = await _historyStore.HistoryTableExistsAsync(conn, cancellationToken).ConfigureAwait(false);
            var applied = historyExists
                ? await _historyStore.ReadAppliedAsync(conn, cancellationToken).ConfigureAwait(false)
                : [];
            var appliedMap = applied.ToDictionary(a => a.ScriptId);

            var scripts = _scriptStore.DiscoverScripts();
            var checksumMismatches = new List<string>();
            var pendingScripts = new List<(Guid ScriptId, string RelativeScriptName, string Sql, string Checksum)>();

            foreach (var (scriptId, registryName, scriptName, fullPath) in scripts)
            {
                if (appliedMap.TryGetValue(scriptId, out var record))
                {
                    var currentChecksum = await MigrationScriptStore.ComputeFileSha256Async(fullPath, cancellationToken).ConfigureAwait(false);
                    if (!string.Equals(record.ChecksumSha256, currentChecksum, StringComparison.OrdinalIgnoreCase))
                    {
                        checksumMismatches.Add($"{registryName}/{scriptName}");
                    }
                }
                else
                {
                    var sql = await File.ReadAllTextAsync(fullPath, cancellationToken).ConfigureAwait(false);
                    var currentChecksum = MigrationScriptStore.ComputeSha256(sql);
                    pendingScripts.Add((scriptId, $"{registryName}/{scriptName}", sql, currentChecksum));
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

            foreach (var (scriptId, relativeScriptName, sql, checksum) in pendingScripts)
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
                            await ExecuteWithLockRetryAsync(
                                ct => ExecuteStatementBatchInTransactionAsync(conn, batch, ct),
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

                var retryAttempt = 0;
                await ExecuteWithLockRetryAsync(async ct =>
                {
                    if (retryAttempt++ > 0 && isConcurrent && _options.Dialect == SharpPersistence.Enums.SqlDialect.PostgreSql)
                    {
                        await TryDropInvalidPostgresConcurrentIndexAsync(conn, stmt, ct).ConfigureAwait(false);
                    }

                    await using var execCmd = conn.CreateCommand();
                    execCmd.CommandTimeout = ResolveCommandTimeoutSeconds(isConcurrent);
                    execCmd.CommandText = stmt;
                    await execCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }, cancellationToken).ConfigureAwait(false);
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
        var match = System.Text.RegularExpressions.Regex.Match(
            sanitized,
            @"^\s*CREATE\s+(?:UNIQUE\s+)?INDEX\s+CONCURRENTLY\s+(?:IF\s+NOT\s+EXISTS\s+)?(?:""([^""]+)""|([A-Za-z_][A-Za-z0-9_$]*))\s+ON\s+(?:ONLY\s+)?(?:(?:""([^""]+)""|([A-Za-z_][A-Za-z0-9_$]*))\s*\.\s*)?(?:""[^""]+""|[A-Za-z_][A-Za-z0-9_$]*)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            schema = null;
            indexName = string.Empty;
            return false;
        }

        indexName = match.Groups[1].Success
            ? match.Groups[1].Value
            : match.Groups[2].Value.ToLowerInvariant();
        schema = match.Groups[3].Success
            ? match.Groups[3].Value
            : match.Groups[4].Success ? match.Groups[4].Value.ToLowerInvariant() : null;
        return true;
    }

    private async Task TryDropInvalidPostgresConcurrentIndexAsync(
        DbConnection conn,
        string stmt,
        CancellationToken ct)
    {
        if (!TryParseConcurrentIndexTarget(stmt, out var schema, out var indexName))
        {
            return;
        }

        await using var checkCmd = conn.CreateCommand();
        checkCmd.CommandTimeout = _options.CommandTimeoutSeconds;
        checkCmd.CommandText = schema is null
            ? """
              SELECT n.nspname, c.relname
              FROM pg_catalog.pg_index i
              JOIN pg_catalog.pg_class c ON c.oid = i.indexrelid
              JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
              WHERE n.nspname = current_schema() AND c.relname = @idx AND NOT i.indisvalid
              LIMIT 1;
              """
            : """
              SELECT n.nspname, c.relname
              FROM pg_catalog.pg_index i
              JOIN pg_catalog.pg_class c ON c.oid = i.indexrelid
              JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
              WHERE n.nspname = @sch AND c.relname = @idx AND NOT i.indisvalid
              LIMIT 1;
              """;
        var pIdx = checkCmd.CreateParameter();
        pIdx.ParameterName = "@idx";
        pIdx.Value = indexName;
        checkCmd.Parameters.Add(pIdx);
        if (schema is not null)
        {
            var pSch = checkCmd.CreateParameter();
            pSch.ParameterName = "@sch";
            pSch.Value = schema;
            checkCmd.Parameters.Add(pSch);
        }

        string? invalidSchema = null;
        string? invalidIndex = null;
        await using (var reader = await checkCmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                invalidSchema = reader.GetString(0);
                invalidIndex = reader.GetString(1);
            }
        }

        if (invalidSchema is not null && invalidIndex is not null)
        {
            var qSchema = invalidSchema.Replace("\"", "\"\"", StringComparison.Ordinal);
            var qIndex = invalidIndex.Replace("\"", "\"\"", StringComparison.Ordinal);
            await using var dropCmd = conn.CreateCommand();
            dropCmd.CommandTimeout = ResolveCommandTimeoutSeconds(isConcurrentStatement: true);
            dropCmd.CommandText = $"DROP INDEX CONCURRENTLY IF EXISTS \"{qSchema}\".\"{qIndex}\";";
            await dropCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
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
