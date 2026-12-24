using System.Globalization;
using System.Reflection;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Cli.Translators;

internal static class EfCoreMigrationManagerExtensions
{
    public static async Task<IReadOnlyList<GeneratedMigrationItem>> TranslateEfCoreMigrationsAsync(
        this IDbMigrator manager,
        string efCoreMigrationsDirectory,
        bool dryRun = false,
        bool idempotent = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(manager);

        if (manager is not DbMigrator concrete)
        {
            throw new InvalidOperationException(
                $"TranslateEfCoreMigrationsAsync requires the default '{nameof(DbMigrator)}' implementation.");
        }

        var searchAssemblies = ResolveRegistryAssembliesForPath(concrete, efCoreMigrationsDirectory);

        var translated = EfCoreMigrationTranslator.TranslateFromDirectory(
            efCoreMigrationsDirectory,
            concrete.Options.Dialect,
            concrete.Options.Oracle.Compatibility,
            searchAssemblies);

        if (translated.Count == 0)
        {
            return [];
        }

        var translatedRootDir = Path.Combine(concrete.ResolveMigrationsDirectory(), "_translated");
        var fallbackGroupName = searchAssemblies.Count == 1
            ? (searchAssemblies[0].GetName().Name ?? "Default")
            : "Default";
        if (!dryRun)
        {
            await FileOperationJournal.RecoverIfNeededAsync(concrete.ScriptStore, ct).ConfigureAwait(false);
            MigrationUndoService.EnsureNoActiveUndoLock(concrete.ScriptStore);
            concrete.CreateRunlistManager().EnsureReadyForAppend();
        }

        var items = new List<GeneratedMigrationItem>(translated.Count);
        var scriptIds = CreateTranslatedScriptIds(translated);
        var pendingWrites = new List<(string Path, string Content)>(translated.Count);
        for (var i = 0; i < translated.Count; i++)
        {
            var item = translated[i];
            var groupFolder = !string.IsNullOrWhiteSpace(item.DbContextName)
                ? item.DbContextName
                : fallbackGroupName;
            var targetDir = Path.Combine(translatedRootDir, groupFolder);
            var scriptId = scriptIds[i];
            var normalizedName = MigrationScriptHeader.NormalizeScriptName(item.MigrationId);
            var scriptPath = Path.Combine(targetDir, $"{scriptId:N}_{normalizedName}.sql");
            var finalSql = idempotent
                ? SqlIdempotencyConverter.Convert(item.SqlScript, concrete.Options.Dialect).OutputSql
                : item.SqlScript;
            if (!dryRun)
            {
                pendingWrites.Add((scriptPath, finalSql));
            }

            items.Add(new GeneratedMigrationItem(
                $"_translated/{groupFolder}",
                scriptPath,
                null,
                finalSql,
                string.Empty,
                false));
        }

        if (!dryRun && scriptIds.Count > 0)
        {
            await using var trx = await FileOperationJournal.BeginAsync(concrete.ScriptStore, "translate-ef-migrations", checkUndoLock: true, ct)
                .ConfigureAwait(false);
            foreach (var (path, content) in pendingWrites)
            {
                await trx.WriteFileAsync(path, content, ct).ConfigureAwait(false);
            }

            await concrete.CreateRunlistManager().AppendNewScriptsAsync(scriptIds, ct, trx).ConfigureAwait(false);
            trx.Commit();
        }

        return items;
    }

    internal static IReadOnlyList<Guid> CreateTranslatedScriptIds(
        IReadOnlyList<TranslatedEfCoreMigration> translated,
        DateTimeOffset? nowUtc = null)
    {
        if (translated.Count == 0)
        {
            return [];
        }

        var nowMs = Math.Max(0L, (nowUtc ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds());
        var count = translated.Count;
        var parsedMs = new long?[count];
        int? firstTimestampIndex = null;

        for (var i = 0; i < count; i++)
        {
            if (TryParseEfMigrationTimestampMs(translated[i].MigrationId, out var tsMs))
            {
                parsedMs[i] = tsMs;
                firstTimestampIndex ??= i;
            }
        }

        var ids = new Guid[count];
        long? lastMs = null;

        for (var i = 0; i < count; i++)
        {
            var remainingAfter = count - 1 - i;
            var ceilingMs = Math.Max(0L, nowMs - remainingAfter);

            long candidateMs;
            if (parsedMs[i] is { } itemMs)
            {
                candidateMs = Math.Min(itemMs, ceilingMs);
            }
            else if (lastMs is { } prevMs)
            {
                candidateMs = prevMs + 1;
            }
            else if (firstTimestampIndex is { } firstIdx && parsedMs[firstIdx] is { } firstTsMs)
            {
                var firstEffectiveMs = Math.Min(firstTsMs, Math.Max(0L, nowMs - (count - 1 - firstIdx)));
                candidateMs = Math.Max(0L, firstEffectiveMs - (firstIdx - i));
            }
            else
            {
                candidateMs = ceilingMs;
            }

            if (lastMs is { } previous && candidateMs <= previous)
            {
                candidateMs = previous + 1;
            }

            ids[i] = Guid.CreateVersion7(DateTimeOffset.FromUnixTimeMilliseconds(candidateMs));
            lastMs = candidateMs;
        }

        return ids;
    }

    private static bool TryParseEfMigrationTimestampMs(string? migrationId, out long unixMs)
    {
        unixMs = 0;
        if (string.IsNullOrWhiteSpace(migrationId) || migrationId.Length < 14)
        {
            return false;
        }

        if (migrationId.Length > 14 && migrationId[14] != '_')
        {
            return false;
        }

        if (!DateTimeOffset.TryParseExact(
                migrationId.AsSpan(0, 14),
                "yyyyMMddHHmmss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            return false;
        }

        if (parsed < DateTimeOffset.UnixEpoch)
        {
            return false;
        }

        unixMs = parsed.ToUnixTimeMilliseconds();
        return true;
    }

    internal static IReadOnlyList<Assembly> ResolveRegistryAssembliesForPath(
        DbMigrator concrete,
        string efCoreMigrationsDirectory)
    {
        var registryAssemblies = concrete.Options.Registries
            .Select(static r => r.GetType().Assembly)
            .Distinct()
            .ToList();

        if (registryAssemblies.Count == 0)
        {
            throw new InvalidOperationException(
                "No registered IEntityRegistry found. Register an IEntityRegistry before translating EF Core migrations.");
        }

        var csprojPath = FindOwningCsproj(efCoreMigrationsDirectory);
        if (csprojPath is null)
        {
            return registryAssemblies;
        }

        var expectedAssemblyName = TargetAssemblyLoader.ReadAssemblyName(csprojPath);
        var match = registryAssemblies.FirstOrDefault(a =>
            string.Equals(a.GetName().Name, expectedAssemblyName, StringComparison.OrdinalIgnoreCase));

        if (match is null)
        {
            var loadedMatch = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a =>
                string.Equals(a.GetName().Name, expectedAssemblyName, StringComparison.OrdinalIgnoreCase));
            return loadedMatch is not null ? [loadedMatch] : registryAssemblies;
        }

        return [match];
    }

    private static string? FindOwningCsproj(string startDirectory)
    {
        var dir = new DirectoryInfo(Path.GetFullPath(startDirectory));
        while (dir is not null)
        {
            var csproj = dir.EnumerateFiles("*.csproj", SearchOption.TopDirectoryOnly).FirstOrDefault();
            if (csproj is not null)
            {
                return csproj.FullName;
            }

            dir = dir.Parent;
        }

        return null;
    }
}
