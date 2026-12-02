using System.Reflection;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Services;

internal sealed class DoctorWiringValidator(DbMigratorOptions options)
{
    public List<DoctorCheckItem> Validate(string? registryFilter)
    {
        var checks = new List<DoctorCheckItem>
        {
            new(
                DoctorSeverity.Pass,
                $"Migrator configured (Database: {options.Dialect}, Naming: {NamingFormatter.Format(options.IdentifierCase.ToString(), options.IdentifierCase)})")
        };

        if (options.ConnectionFactory is not null)
        {
            checks.Add(new DoctorCheckItem(
                DoctorSeverity.Pass,
                "Database connection configured via connection factory"));
        }
        else
        {
            checks.Add(new DoctorCheckItem(
                DoctorSeverity.Error,
                "No database connection configured in AddDbMigrator.",
                Hint: "Call UsePostgreSql(() => new NpgsqlConnection(...)) or UseOracle(() => new OracleConnection(...))."));
        }

        if (options.Registries.Count == 0)
        {
            checks.Add(new DoctorCheckItem(
                DoctorSeverity.Error,
                "No IEntityRegistry instances are registered in DI.",
                Hint: "Call AddRegistry<T>() or AddGeneratedEntityRegistries() inside AddDbMigrator."));
        }
        else
        {
            var names = string.Join(", ", options.Registries.Select(r => r.GetType().Name));
            var label = options.Registries.Count == 1 ? "registry" : "registries";
            checks.Add(new DoctorCheckItem(
                DoctorSeverity.Pass,
                $"{options.Registries.Count} {label} wired: {names}"));
        }

        if (!string.IsNullOrWhiteSpace(registryFilter) &&
            !options.Registries.Any(r => string.Equals(r.GetType().Name, registryFilter, StringComparison.OrdinalIgnoreCase)))
        {
            checks.Add(new DoctorCheckItem(
                DoctorSeverity.Error,
                $"Registry '{registryFilter}' is not registered in DI.",
                Hint: "Check the --registry name or register it inside AddDbMigrator."));
        }

        return checks;
    }

    internal static IEnumerable<Type> GetLoadableTypes(Assembly asm)
    {
        try
        {
            return asm.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(t => t is not null).Cast<Type>();
        }
    }
}
