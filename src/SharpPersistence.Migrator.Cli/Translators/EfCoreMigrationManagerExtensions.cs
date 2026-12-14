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
        var scriptIds = new List<Guid>(translated.Count);
        var pendingWrites = new List<(string Path, string Content)>(translated.Count);
        foreach (var item in translated)
        {
            var groupFolder = !string.IsNullOrWhiteSpace(item.DbContextName)
                ? item.DbContextName
                : fallbackGroupName;
            var targetDir = Path.Combine(translatedRootDir, groupFolder);
            var scriptId = Guid.CreateVersion7();
            var normalizedName = MigrationScriptHeader.NormalizeScriptName(item.MigrationId);
            var scriptPath = Path.Combine(targetDir, $"{scriptId:N}_{normalizedName}.sql");
            if (!dryRun)
            {
                pendingWrites.Add((scriptPath, item.SqlScript));
            }

            scriptIds.Add(scriptId);
            items.Add(new GeneratedMigrationItem(
                $"_translated/{groupFolder}",
                scriptPath,
                null,
                item.SqlScript,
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

    private static IReadOnlyList<Assembly> ResolveRegistryAssembliesForPath(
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
