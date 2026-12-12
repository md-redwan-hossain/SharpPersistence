using System.Reflection;
using Microsoft.EntityFrameworkCore;
using SharpPersistence.Abstractions.Attributes;

namespace SharpPersistence.EfCore;

/// <summary>
/// <see cref="ModelBuilder"/> extensions for applying EF Core entity type configurations while honoring
/// <see cref="HideFromDbContextAssemblyScanAttribute"/>.
/// </summary>
public static class ModelBuilderExtensions
{
    public static ModelBuilder ApplyScannedConfigurationsFromAssembly(
        this ModelBuilder modelBuilder,
        Assembly assembly,
        Func<Type, bool>? predicate = null)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        ArgumentNullException.ThrowIfNull(assembly);

        return modelBuilder.ApplyConfigurationsFromAssembly(
            assembly,
            type => !type.IsDefined(typeof(HideFromDbContextAssemblyScanAttribute), inherit: false)
                    && (predicate is null || predicate(type)));
    }

    public static ModelBuilder ApplyScannedConfigurationsFromAssemblies(
        this ModelBuilder modelBuilder,
        IEnumerable<Assembly> assemblies,
        Func<Type, bool>? predicate = null)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        ArgumentNullException.ThrowIfNull(assemblies);

        foreach (var assembly in assemblies)
        {
            ArgumentNullException.ThrowIfNull(assembly);
            modelBuilder.ApplyScannedConfigurationsFromAssembly(assembly, predicate);
        }

        return modelBuilder;
    }

    public static ModelBuilder ApplyScannedConfigurationsFromAssemblies(
        this ModelBuilder modelBuilder,
        params Assembly[] assemblies) =>
        modelBuilder.ApplyScannedConfigurationsFromAssemblies((IEnumerable<Assembly>)assemblies);
}
