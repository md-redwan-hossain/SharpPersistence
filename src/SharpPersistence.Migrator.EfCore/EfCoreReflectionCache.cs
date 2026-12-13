using System.Collections.ObjectModel;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace SharpPersistence.Migrator.EfCore;

internal static class EfCoreReflectionCache
{
    private sealed class NavigationTargetCacheEntry(Type? targetType)
    {
        public Type? TargetType { get; } = targetType;
    }

    private static readonly ConditionalWeakTable<Type, Dictionary<string, PropertyInfo>> InstancePropertyCache = new();
    private static readonly ConditionalWeakTable<Type, string[]> OwnedClrPropertyCache = new();
    private static readonly ConditionalWeakTable<Type, NavigationTargetCacheEntry> NavigationTargetTypeCache = new();

    internal static Dictionary<string, PropertyInfo> GetInstanceProperties(Type clrType) =>
        InstancePropertyCache.GetValue(clrType, static t => BuildInstancePropertyMap(t));

    internal static string[] GetOwnedClrPropertyNames(Type ownedClrType) =>
        OwnedClrPropertyCache.GetValue(ownedClrType, static t =>
            t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(static p => p.GetIndexParameters().Length == 0 && p.CanRead)
                .Select(static p => p.Name)
                .ToArray());

    internal static Type? UnwrapNavigationTargetType(Type propertyType)
    {
        if (propertyType == typeof(string) || propertyType.IsValueType)
        {
            return null;
        }

        return NavigationTargetTypeCache.GetValue(
            propertyType,
            static type => new NavigationTargetCacheEntry(UnwrapNavigationTargetTypeUncached(type))).TargetType;
    }

    private static Dictionary<string, PropertyInfo> BuildInstancePropertyMap(Type clrType)
    {
        var map = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);
        for (var current = clrType; current is not null && current != typeof(object); current = current.BaseType)
        {
            var declared = current.GetProperties(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            foreach (var prop in declared)
            {
                if (prop.GetIndexParameters().Length == 0)
                {
                    map.TryAdd(prop.Name, prop);
                }
            }
        }

        return map;
    }

    private static Type? UnwrapNavigationTargetTypeUncached(Type propertyType)
    {
        if (propertyType.IsArray)
        {
            return propertyType.GetElementType();
        }

        if (propertyType.IsGenericType)
        {
            var genDef = propertyType.GetGenericTypeDefinition();
            if (genDef == typeof(ICollection<>) ||
                genDef == typeof(IEnumerable<>) ||
                genDef == typeof(IList<>) ||
                genDef == typeof(List<>) ||
                genDef == typeof(IReadOnlyCollection<>) ||
                genDef == typeof(IReadOnlyList<>) ||
                genDef == typeof(HashSet<>) ||
                genDef == typeof(ISet<>) ||
                genDef == typeof(IReadOnlySet<>) ||
                genDef == typeof(SortedSet<>) ||
                genDef == typeof(Collection<>) ||
                genDef == typeof(ReadOnlyCollection<>))
            {
                return propertyType.GetGenericArguments()[0];
            }
        }

        foreach (var iface in propertyType.GetInterfaces())
        {
            if (iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            {
                return iface.GetGenericArguments()[0];
            }
        }

        return propertyType;
    }
}
