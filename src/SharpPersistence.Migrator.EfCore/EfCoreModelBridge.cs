using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.EfCore;

internal static class EfCoreModelBridge
{
    private static readonly ConditionalWeakTable<Type, string[]> OwnedClrPropertyCache = new();
    private static readonly ConditionalWeakTable<Type, PropertyInfo[]> PublicInstancePropertyCache = new();

    internal static void ApplyDatabaseModel(
        this ModelBuilder modelBuilder,
        DbMigratorModel schema,
        IEfCoreProviderBridge providerBridge,
        IEnumerable<Type>? includedEntityTypes = null)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(providerBridge);

        HashSet<Type>? includedSet = includedEntityTypes is null ? null : [.. includedEntityTypes];
        ApplySequences(modelBuilder, schema.Sequences);
        providerBridge.ConfigureModel(modelBuilder, schema);

        var clrTypeByEntityName = schema.ClrTypeByEntityName.Count > 0
            ? schema.ClrTypeByEntityName
            : schema.ByClrType.ToDictionary(
                kvp => kvp.Value.EntityName,
                kvp => kvp.Key,
                StringComparer.Ordinal);

        var targetList = new List<(Type ClrType, TableSchema Table, bool IsReplacedProjection)>();
        Dictionary<Type, Type>? replacedPrincipalMap = null;
        if (includedSet is not null)
        {
            foreach (var t in includedSet)
            {
                if (TryResolveReplacementTarget(schema, t, out var owningClrType, out var owningTable))
                {
                    targetList.Add((t, owningTable, IsReplacedProjection: true));
                    if (HasPrimaryKeyProperties(t, owningTable))
                    {
                        replacedPrincipalMap ??= [];
                        replacedPrincipalMap.TryAdd(owningClrType, t);
                    }
                }
                else if (schema.ByClrType.TryGetValue(t, out var ownTable))
                {
                    targetList.Add((t, ownTable, IsReplacedProjection: false));
                }
            }
        }
        else
        {
            foreach (var kvp in schema.ByClrType)
            {
                targetList.Add((kvp.Key, kvp.Value, IsReplacedProjection: false));
            }
        }

        if (schema.EntityReplacements.Count > 0 && targetList.Count > 1)
        {
            ValidateNoDuplicateTableMappings(targetList);
        }

        foreach (var (clrType, table, isReplacedProjection) in targetList)
        {
            if (isReplacedProjection)
            {
                ApplyReplacedProjection(
                    modelBuilder,
                    clrType,
                    table,
                    providerBridge,
                    schema.ByClrType,
                    schema.EntityReplacements,
                    includedSet);
            }
            else
            {
                ApplyTableAndColumns(
                    modelBuilder,
                    clrType,
                    table,
                    providerBridge,
                    schema.ByClrType,
                    schema.EntityReplacements,
                    includedSet);
            }
        }

        // Configure FKs in a second pass so all principal entity types and primary keys exist,
        // and use IMutableEntityType.AddForeignKey so multiple FKs to the same principal do not overwrite each other.
        foreach (var (clrType, table, isReplacedProjection) in targetList)
        {
            if (isReplacedProjection)
            {
                continue;
            }

            ApplyForeignKeys(modelBuilder, clrType, table, clrTypeByEntityName, includedSet, replacedPrincipalMap);
        }
    }

    private static bool TryResolveReplacementTarget(
        DbMigratorModel schema,
        Type clrType,
        out Type owningClrType,
        out TableSchema owningTable)
    {
        if (schema.EntityReplacements.Count == 0)
        {
            owningClrType = null!;
            owningTable = null!;
            return false;
        }

        var current = clrType;
        HashSet<Type>? visited = null;
        while (schema.EntityReplacements.TryGetValue(current, out var next) && next != current)
        {
            visited ??= [clrType];
            if (!visited.Add(next))
            {
                break;
            }

            current = next;
        }

        if (current != clrType && schema.ByClrType.TryGetValue(current, out owningTable!))
        {
            owningClrType = current;
            return true;
        }

        owningClrType = null!;
        owningTable = null!;
        return false;
    }

    private static void ValidateNoDuplicateTableMappings(
        List<(Type ClrType, TableSchema Table, bool IsReplacedProjection)> targetList)
    {
        var seenByTable = new Dictionary<TableSchema, (Type ClrType, bool IsReplacedProjection)>(
            targetList.Count,
            ReferenceEqualityComparer.Instance);

        foreach (var (clrType, table, isReplacedProjection) in targetList)
        {
            if (!seenByTable.TryGetValue(table, out var existing))
            {
                seenByTable[table] = (clrType, isReplacedProjection);
                continue;
            }

            if (existing.IsReplacedProjection != isReplacedProjection)
            {
                var twinType = isReplacedProjection ? clrType : existing.ClrType;
                var owningType = isReplacedProjection ? existing.ClrType : clrType;
                throw new InvalidOperationException(
                    $"Both '{twinType.Name}' (replaced projection) and '{owningType.Name}' map to the same table '{table.QualifiedName}' on this DbContext. " +
                    "Remove either the manual twin property or the owning [BindEntityRegistry] binding.");
            }

            if (isReplacedProjection && HasPrimaryKeyProperties(clrType, table))
            {
                if (HasPrimaryKeyProperties(existing.ClrType, table))
                {
                    throw new InvalidOperationException(
                        $"Both '{existing.ClrType.Name}' and '{clrType.Name}' map to the same table '{table.QualifiedName}' on this DbContext. " +
                        "Keep only one keyed read-only twin per owning table on a DbContext.");
                }

                seenByTable[table] = (clrType, isReplacedProjection);
            }
        }
    }

    private static bool HasPrimaryKeyProperties(Type clrType, TableSchema table)
    {
        if (table.PrimaryKey is not { PropertyNames.Count: > 0 } pk)
        {
            return false;
        }

        var props = PublicInstancePropertyCache.GetValue(
            clrType,
            static t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance));

        foreach (var pkPropName in pk.PropertyNames)
        {
            var found = false;
            foreach (var propInfo in props)
            {
                if (propInfo.GetIndexParameters().Length == 0 &&
                    string.Equals(propInfo.Name, pkPropName, StringComparison.Ordinal))
                {
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                return false;
            }
        }

        return true;
    }

    private static void ApplyReplacedProjection(
        ModelBuilder modelBuilder,
        Type clrType,
        TableSchema owningTable,
        IEfCoreProviderBridge providerBridge,
        IReadOnlyDictionary<Type, TableSchema> allTablesByClrType,
        IReadOnlyDictionary<Type, Type> entityReplacements,
        HashSet<Type>? includedSet)
    {
        modelBuilder.Entity(clrType, entity =>
        {
            entity.ToTable(owningTable.TableName, owningTable.Schema, static tb => tb.ExcludeFromMigrations());

            var props = PublicInstancePropertyCache.GetValue(
                clrType,
                static t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance));
            var propNames = new HashSet<string>(props.Length, StringComparer.Ordinal);
            foreach (var propInfo in props)
            {
                if (propInfo.GetIndexParameters().Length == 0)
                {
                    propNames.Add(propInfo.Name);
                }
            }

            var hasKey = owningTable.PrimaryKey is { PropertyNames.Count: > 0 } pk &&
                         pk.PropertyNames.All(propNames.Contains);
            if (hasKey)
            {
                entity.HasKey([.. owningTable.PrimaryKey!.PropertyNames]);
            }
            else
            {
                entity.HasNoKey();
            }

            var mappedColumns = new HashSet<string>(StringComparer.Ordinal);
            foreach (var col in owningTable.Columns)
            {
                if (!col.IsOwnedColumn && propNames.Contains(col.PropertyName))
                {
                    mappedColumns.Add(col.PropertyName);
                    ApplyColumnFacets(ResolvePropertyBuilder(entity, col), col, providerBridge);
                }
            }

            if (hasKey && owningTable.OwnedNavigations is { Count: > 0 })
            {
                var propTypeByName = new Dictionary<string, Type>(props.Length, StringComparer.Ordinal);
                foreach (var p in props)
                {
                    if (p.GetIndexParameters().Length == 0)
                    {
                        propTypeByName.TryAdd(p.Name, p.PropertyType);
                    }
                }
                var matchingOwned = owningTable.OwnedNavigations
                    .Where(o => propTypeByName.TryGetValue(o.NavigationName, out var propType) && propType == o.OwnedClrType)
                    .ToList();
                if (matchingOwned.Count > 0)
                {
                    var ownedColsByOwner = new Dictionary<string, List<(string LocalProp, ColumnSchema Column)>>(StringComparer.Ordinal);
                    foreach (var col in owningTable.Columns)
                    {
                        if (!col.IsOwnedColumn) continue;
                        var lastDot = col.PropertyName.LastIndexOf('.');
                        if (lastDot > 0)
                        {
                            var ownerPath = col.PropertyName[..lastDot];
                            var localProp = col.PropertyName[(lastDot + 1)..];
                            if (!ownedColsByOwner.TryGetValue(ownerPath, out var list))
                            {
                                list = [];
                                ownedColsByOwner[ownerPath] = list;
                            }
                            list.Add((localProp, col));
                        }
                    }

                    foreach (var owned in matchingOwned)
                    {
                        mappedColumns.Add(owned.NavigationName);
                        entity.OwnsOne(owned.OwnedClrType, owned.NavigationName, ob =>
                            ApplyOwnedNavigation(ob, owned, ownedColsByOwner, ownedIndexesByOwner: null, providerBridge, owned.IsOptional));
                        entity.Navigation(owned.NavigationName).IsRequired(!owned.IsOptional);
                    }
                }
            }
            else if (!hasKey && owningTable.OwnedNavigations is { Count: > 0 })
            {
                var propTypeByName = new Dictionary<string, Type>(props.Length, StringComparer.Ordinal);
                foreach (var p in props)
                {
                    if (p.GetIndexParameters().Length == 0)
                    {
                        propTypeByName.TryAdd(p.Name, p.PropertyType);
                    }
                }

                foreach (var owned in owningTable.OwnedNavigations)
                {
                    if (propTypeByName.TryGetValue(owned.NavigationName, out var propType) && propType == owned.OwnedClrType)
                    {
                        entity.Ignore(owned.NavigationName);
                    }
                }
            }

            IgnoreUnboundNavigations(
                entity,
                props,
                owningTable.IgnoredProperties,
                mappedColumns,
                allTablesByClrType,
                entityReplacements,
                includedSet,
                ignoreListedProperties: true);

            if (owningTable.QueryFilter is not null)
            {
                entity.HasQueryFilter(RebindQueryFilter(owningTable.QueryFilter, clrType, owningTable.EntityName));
            }

            foreach (var (name, value) in owningTable.Annotations)
            {
                entity.Metadata.SetAnnotation(name, value);
            }

            foreach (var (filterKey, filter) in owningTable.NamedQueryFilters)
            {
                entity.HasQueryFilter(filterKey, filter is null ? null : RebindQueryFilter(filter, clrType, owningTable.EntityName));
            }
        });
    }

    private static System.Linq.Expressions.LambdaExpression RebindQueryFilter(
        System.Linq.Expressions.LambdaExpression filter,
        Type targetClrType,
        string owningEntityName)
    {
        if (filter.Parameters.Count != 1)
        {
            return filter;
        }

        var oldParam = filter.Parameters[0];
        if (oldParam.Type == targetClrType)
        {
            return filter;
        }

        var newParam = System.Linq.Expressions.Expression.Parameter(targetClrType, oldParam.Name);
        var rebinder = new QueryFilterRebinder(oldParam, newParam, targetClrType, owningEntityName);
        var newBody = rebinder.Visit(filter.Body)!;
        var delegateType = typeof(Func<,>).MakeGenericType(targetClrType, filter.ReturnType);
        return System.Linq.Expressions.Expression.Lambda(delegateType, newBody, newParam);
    }

    private sealed class QueryFilterRebinder(
        System.Linq.Expressions.ParameterExpression oldParam,
        System.Linq.Expressions.ParameterExpression newParam,
        Type targetClrType,
        string owningEntityName) : System.Linq.Expressions.ExpressionVisitor
    {
        protected override System.Linq.Expressions.Expression VisitParameter(System.Linq.Expressions.ParameterExpression node) =>
            ReferenceEquals(node, oldParam) ? newParam : base.VisitParameter(node);

        protected override System.Linq.Expressions.Expression VisitMember(System.Linq.Expressions.MemberExpression node)
        {
            if (ReferenceEquals(node.Expression, oldParam))
            {
                var props = PublicInstancePropertyCache.GetValue(
                    targetClrType,
                    static t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance));
                PropertyInfo? targetProp = null;
                foreach (var p in props)
                {
                    if (p.GetIndexParameters().Length == 0 &&
                        string.Equals(p.Name, node.Member.Name, StringComparison.Ordinal))
                    {
                        targetProp = p;
                        break;
                    }
                }

                if (targetProp is null)
                {
                    throw new InvalidOperationException(
                        $"Replaced entity projection '{targetClrType.Name}' is missing property '{node.Member.Name}' required by the query filter on '{owningEntityName}'.");
                }

                if (targetProp.PropertyType != node.Type)
                {
                    throw new InvalidOperationException(
                        $"Replaced entity projection '{targetClrType.Name}' declares property '{node.Member.Name}' as '{targetProp.PropertyType.Name}', " +
                        $"which does not match '{node.Type.Name}' required by the query filter on '{owningEntityName}'.");
                }

                return System.Linq.Expressions.Expression.Property(newParam, targetProp);
            }

            return base.VisitMember(node);
        }
    }

    private static void IgnoreUnboundNavigations(
        EntityTypeBuilder entity,
        PropertyInfo[] props,
        IReadOnlyCollection<string> ignoredProperties,
        HashSet<string>? skipPropertyNames,
        IReadOnlyDictionary<Type, TableSchema> allTablesByClrType,
        IReadOnlyDictionary<Type, Type> entityReplacements,
        HashSet<Type>? includedSet,
        bool ignoreListedProperties)
    {
        foreach (var propInfo in props)
        {
            if (propInfo.GetIndexParameters().Length > 0 ||
                (skipPropertyNames is not null && skipPropertyNames.Contains(propInfo.Name)))
            {
                continue;
            }

            if (ignoredProperties.Count > 0 && ignoredProperties.Contains(propInfo.Name))
            {
                if (ignoreListedProperties)
                {
                    entity.Ignore(propInfo.Name);
                }

                continue;
            }

            var targetType = UnwrapNavigationTargetType(propInfo.PropertyType);
            if (targetType is not null &&
                (allTablesByClrType.ContainsKey(targetType) || entityReplacements.ContainsKey(targetType)) &&
                (includedSet is null || !includedSet.Contains(targetType)))
            {
                entity.Ignore(propInfo.Name);
            }
        }
    }

    private static void ApplySequences(ModelBuilder modelBuilder, IReadOnlyList<SequenceSchema>? sequences)
    {
        if (sequences is not { Count: > 0 })
        {
            return;
        }

        foreach (var seq in sequences)
        {
            var seqClrType = seq.ClrTypeName switch
            {
                "short" => typeof(short),
                "int" => typeof(int),
                _ => typeof(long)
            };

            var seqBuilder = modelBuilder.HasSequence(seqClrType, seq.Name, seq.Schema)
                .StartsAt(seq.StartValue)
                .IncrementsBy(seq.IncrementBy);

            if (seq.MinValue.HasValue)
            {
                seqBuilder.HasMin(seq.MinValue.Value);
            }

            if (seq.MaxValue.HasValue)
            {
                seqBuilder.HasMax(seq.MaxValue.Value);
            }

            seqBuilder.IsCyclic(seq.IsCyclic);
        }
    }

    private static void ApplyTableAndColumns(
        ModelBuilder modelBuilder,
        Type clrType,
        TableSchema table,
        IEfCoreProviderBridge providerBridge,
        IReadOnlyDictionary<Type, TableSchema> allTablesByClrType,
        IReadOnlyDictionary<Type, Type> entityReplacements,
        HashSet<Type>? includedSet)
    {
        modelBuilder.Entity(clrType, entity =>
        {
            entity.ToTable(table.TableName, table.Schema, tb =>
            {
                if (table.ExcludeFromMigrations)
                {
                    tb.ExcludeFromMigrations();
                }

                if (!string.IsNullOrWhiteSpace(table.Comment))
                {
                    tb.HasComment(table.Comment);
                }

                foreach (var ck in table.CheckConstraints)
                {
                    tb.HasCheckConstraint(ck.Name, ck.Sql);
                }

                providerBridge.ConfigureTable(entity, tb, table);
            });

            foreach (var ignoredProp in table.IgnoredProperties)
            {
                entity.Ignore(ignoredProp);
            }

            if (includedSet is not null)
            {
                var props = PublicInstancePropertyCache.GetValue(
                    clrType,
                    static t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance));
                IgnoreUnboundNavigations(
                    entity,
                    props,
                    table.IgnoredProperties,
                    skipPropertyNames: null,
                    allTablesByClrType,
                    entityReplacements,
                    includedSet,
                    ignoreListedProperties: false);
            }

            if (table.QueryFilter is not null)
            {
                entity.HasQueryFilter(table.QueryFilter);
            }

            foreach (var (name, value) in table.Annotations)
            {
                entity.Metadata.SetAnnotation(name, value);
            }

            foreach (var (filterKey, filter) in table.NamedQueryFilters)
            {
                entity.HasQueryFilter(filterKey, filter);
            }

            var hasKey = table.PrimaryKey is not null && table.PrimaryKey.PropertyNames.Count > 0;
            var hasOwned = hasKey && table.OwnedNavigations is { Count: > 0 };
            Dictionary<string, List<(string LocalProp, ColumnSchema Column)>>? ownedColsByOwner = hasOwned ? [] : null;

            foreach (var col in table.Columns)
            {
                if (!col.IsOwnedColumn)
                {
                    ApplyColumnFacets(ResolvePropertyBuilder(entity, col), col, providerBridge);
                    continue;
                }

                if (ownedColsByOwner is not null)
                {
                    var lastDot = col.PropertyName.LastIndexOf('.');
                    if (lastDot > 0)
                    {
                        var ownerPath = col.PropertyName[..lastDot];
                        var localProp = col.PropertyName[(lastDot + 1)..];
                        if (!ownedColsByOwner.TryGetValue(ownerPath, out var list))
                        {
                            list = [];
                            ownedColsByOwner[ownerPath] = list;
                        }

                        list.Add((localProp, col));
                    }
                }
            }

            if (hasKey)
            {
                entity.HasKey([.. table.PrimaryKey!.PropertyNames])
                      .HasName(table.PrimaryKey.Name);
            }
            else
            {
                entity.HasNoKey();
            }

            Dictionary<string, List<(string[] LocalProps, IndexSchema Index)>>? ownedIndexesByOwner = null;
            foreach (var ix in table.Indexes)
            {
                if (ix.HasExpressionKeys || ix.PropertyNames.Count == 0)
                {
                    continue;
                }

                var firstProp = ix.PropertyNames[0];
                var firstLastDot = firstProp.LastIndexOf('.');
                if (firstLastDot < 0)
                {
                    if (ix.PropertyNames.Any(p => p.Contains('.', StringComparison.Ordinal)))
                    {
                        continue;
                    }

                    ApplyIndexFacets(entity.HasIndex([.. ix.PropertyNames]), ix, providerBridge);
                }
                else if (hasOwned)
                {
                    var ownerPath = firstProp[..firstLastDot];
                    var prefix = ownerPath + ".";
                    if (!ix.PropertyNames.All(p =>
                            p.StartsWith(prefix, StringComparison.Ordinal) &&
                            !p[prefix.Length..].Contains('.', StringComparison.Ordinal)))
                    {
                        continue;
                    }

                    ownedIndexesByOwner ??= [];
                    if (!ownedIndexesByOwner.TryGetValue(ownerPath, out var ixList))
                    {
                        ixList = [];
                        ownedIndexesByOwner[ownerPath] = ixList;
                    }

                    var localProps = new string[ix.PropertyNames.Count];
                    for (var i = 0; i < ix.PropertyNames.Count; i++)
                    {
                        localProps[i] = ix.PropertyNames[i][prefix.Length..];
                    }

                    ixList.Add((localProps, ix));
                }
            }

            if (hasOwned && table.OwnedNavigations is { Count: > 0 })
            {
                foreach (var owned in table.OwnedNavigations)
                {
                    entity.OwnsOne(owned.OwnedClrType, owned.NavigationName, ob =>
                        ApplyOwnedNavigation(ob, owned, ownedColsByOwner!, ownedIndexesByOwner, providerBridge, owned.IsOptional));

                    entity.Navigation(owned.NavigationName).IsRequired(!owned.IsOptional);
                }
            }
            else if (table.OwnedNavigations is { Count: > 0 })
            {
                foreach (var owned in table.OwnedNavigations)
                {
                    entity.Ignore(owned.NavigationName);
                }
            }
        });
    }

    private sealed class NavigationTargetCacheEntry(Type? targetType)
    {
        public Type? TargetType { get; } = targetType;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Type, NavigationTargetCacheEntry> NavigationTargetTypeCache = new();

    private static Type? UnwrapNavigationTargetType(Type propertyType)
    {
        if (propertyType == typeof(string) || propertyType.IsValueType)
        {
            return null;
        }

        return NavigationTargetTypeCache.GetValue(propertyType, static type => new NavigationTargetCacheEntry(UnwrapNavigationTargetTypeUncached(type))).TargetType;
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
                genDef == typeof(System.Collections.ObjectModel.Collection<>) ||
                genDef == typeof(System.Collections.ObjectModel.ReadOnlyCollection<>))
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

    private static void ApplyForeignKeys(
        ModelBuilder modelBuilder,
        Type clrType,
        TableSchema table,
        IReadOnlyDictionary<string, Type> clrTypeByEntityName,
        HashSet<Type>? includedSet,
        Dictionary<Type, Type>? replacedPrincipalMap)
    {
        if (table.ForeignKeys.Count == 0)
        {
            return;
        }

        var uniqueIndexKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ix in table.Indexes)
        {
            if (ix.IsUnique && !ix.HasExpressionKeys && string.IsNullOrWhiteSpace(ix.FilterSql) && ix.PropertyNames.Count > 0)
            {
                uniqueIndexKeys.Add(string.Join('\0', ix.PropertyNames));
            }
        }

        var pkKey = table.PrimaryKey is { PropertyNames.Count: > 0 }
            ? string.Join('\0', table.PrimaryKey.PropertyNames)
            : null;

        modelBuilder.Entity(clrType, entity =>
        {
            var mutableEntity = entity.Metadata;
            foreach (var fk in table.ForeignKeys)
            {
                if (string.IsNullOrWhiteSpace(fk.PrincipalEntityName) ||
                    !clrTypeByEntityName.TryGetValue(fk.PrincipalEntityName, out var principalClrType))
                {
                    continue;
                }

                var isReplacedProjectionPrincipal = false;
                if (includedSet is not null && !includedSet.Contains(principalClrType))
                {
                    if (replacedPrincipalMap is null || !replacedPrincipalMap.TryGetValue(principalClrType, out principalClrType))
                    {
                        continue;
                    }

                    isReplacedProjectionPrincipal = true;
                }

                var principalEntityBuilder = modelBuilder.Entity(principalClrType);
                var principalEntity = principalEntityBuilder.Metadata;

                if (isReplacedProjectionPrincipal &&
                    ((fk.PrincipalProperties.Count > 0 && fk.PrincipalProperties.Any(p => principalEntity.FindProperty(p) is null)) ||
                     (fk.PrincipalProperties.Count == 0 && principalEntity.FindPrimaryKey() is null)))
                {
                    continue;
                }

                IMutableKey principalKey;
                if (fk.PrincipalProperties.Count > 0)
                {
                    var prinProps = new List<IMutableProperty>(fk.PrincipalProperties.Count);
                    var targetsOwnedPrincipal = false;
                    foreach (var p in fk.PrincipalProperties)
                    {
                        var directProp = principalEntity.FindProperty(p);
                        if (directProp is not null)
                        {
                            prinProps.Add(directProp);
                        }
                        else if (FindOwnedProperty(principalEntity, p) is not null)
                        {
                            // EF Core forbids owned entity types on the principal side of a non-ownership FK;
                            // the physical FK is still enforced by the database DDL migration.
                            targetsOwnedPrincipal = true;
                            break;
                        }
                        else
                        {
                            prinProps.Add(principalEntityBuilder.Property(p).Metadata);
                        }
                    }

                    if (targetsOwnedPrincipal)
                    {
                        continue;
                    }

                    principalKey = principalEntity.FindKey(prinProps) ?? principalEntity.AddKey(prinProps);
                }
                else
                {
                    principalKey = principalEntity.FindPrimaryKey()
                        ?? throw new InvalidOperationException(
                            $"Principal entity '{principalClrType.Name}' has no primary key for foreign key '{fk.Name}'.");
                }

                var depProps = new List<IMutableProperty>(fk.DependentProperties.Count);
                foreach (var p in fk.DependentProperties)
                {
                    var prop = mutableEntity.FindProperty(p) ?? FindOwnedProperty(mutableEntity, p);
                    depProps.Add(prop ?? entity.Property(p).Metadata);
                }

                var fkDepKey = string.Join('\0', fk.DependentProperties);
                var isOneToOne = string.Equals(pkKey, fkDepKey, StringComparison.Ordinal) ||
                                 uniqueIndexKeys.Contains(fkDepKey);

                var depOwnerEntity = depProps.Count > 0 ? depProps[0].DeclaringType as IMutableEntityType ?? mutableEntity : mutableEntity;
                if (depProps.Any(dp => dp.DeclaringType != depOwnerEntity))
                {
                    // EF Core requires all properties of a composite FK to belong to the same entity type;
                    // the physical FK is still enforced by the database DDL migration.
                    continue;
                }

                var existingFk = depOwnerEntity.FindForeignKey(depProps, principalKey, principalEntity);
                var mutableFk = existingFk ?? depOwnerEntity.AddForeignKey(depProps, principalKey, principalEntity);
                mutableFk.IsUnique = isOneToOne;
                mutableFk.DeleteBehavior = MapDeleteBehavior(fk.OnDelete);
                mutableFk.SetConstraintName(fk.Name);
            }
        });
    }

    private static IMutableProperty? FindOwnedProperty(IMutableEntityType rootEntity, string dottedPath)
    {
        if (!dottedPath.Contains('.', StringComparison.Ordinal))
        {
            return null;
        }

        var segments = dottedPath.Split('.');
        IMutableEntityType current = rootEntity;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            var nav = current.FindNavigation(segments[i]);
            if (nav is null)
            {
                return null;
            }

            current = nav.TargetEntityType;
        }

        return current.FindProperty(segments[^1]);
    }

    private static void ApplyOwnedNavigation(
        OwnedNavigationBuilder ownedBuilder,
        OwnedNavigationSchema owned,
        IReadOnlyDictionary<string, List<(string LocalProp, ColumnSchema Column)>> ownedColsByOwner,
        IReadOnlyDictionary<string, List<(string[] LocalProps, IndexSchema Index)>>? ownedIndexesByOwner,
        IEfCoreProviderBridge providerBridge,
        bool insideOptionalOwned)
    {
        foreach (var ignoredProp in owned.IgnoredProperties)
        {
            ownedBuilder.Ignore(ignoredProp);
        }

        var mappedLocalProps = new HashSet<string>(StringComparer.Ordinal);
        if (ownedColsByOwner.TryGetValue(owned.PropertyPathPrefix, out var ownedCols))
        {
            foreach (var (localPropName, col) in ownedCols)
            {
                mappedLocalProps.Add(localPropName);
                // EF Core forbids marking all scalar properties optional on a table-shared optional dependent
                // that itself contains nested owned navigations (ValidateSharedTableCompatibility).
                ApplyColumnFacets(
                    ownedBuilder.Property(localPropName),
                    col,
                    providerBridge,
                    skipNullableOverride: insideOptionalOwned && owned.NestedNavigations.Count > 0);
            }
        }

        var nestedNavNames = new HashSet<string>(
            owned.NestedNavigations.Select(n => n.NavigationName),
            StringComparer.Ordinal);

        // Ignore any unconfigured CLR properties on the owned type (e.g. an unconfigured nested owned type
        // that is configured on another sibling OwnsOne of the same CLR type) so EF Core does not throw.
        var clrPropNames = OwnedClrPropertyCache.GetValue(owned.OwnedClrType, static t =>
            t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(static p => p.GetIndexParameters().Length == 0 && p.CanRead)
                .Select(static p => p.Name)
                .ToArray());

        foreach (var propName in clrPropNames)
        {
            if (!mappedLocalProps.Contains(propName) &&
                !nestedNavNames.Contains(propName) &&
                !owned.IgnoredProperties.Contains(propName))
            {
                ownedBuilder.Ignore(propName);
            }
        }

        if (ownedIndexesByOwner is not null &&
            ownedIndexesByOwner.TryGetValue(owned.PropertyPathPrefix, out var ownedIndexes))
        {
            var prefixWithDot = $"{owned.PropertyPathPrefix}.";
            foreach (var (localProps, ix) in ownedIndexes)
            {
                var effectiveIx = ix;
                if (ix.IncludedPropertyNames is { Count: > 0 } incProps)
                {
                    var localInc = incProps
                        .Where(p => p.StartsWith(prefixWithDot, StringComparison.Ordinal))
                        .Select(p => p[prefixWithDot.Length..])
                        .Where(p => !p.Contains('.', StringComparison.Ordinal))
                        .ToList();
                    effectiveIx = new IndexSchema
                    {
                        Name = ix.Name,
                        Keys = ix.Keys,
                        PropertyNames = ix.PropertyNames,
                        IsUnique = ix.IsUnique,
                        IsCreatedConcurrently = ix.IsCreatedConcurrently,
                        IsDroppedConcurrently = ix.IsDroppedConcurrently,
                        AreNullsDistinct = ix.AreNullsDistinct,
                        FilterSql = ix.FilterSql,
                        IncludedColumnNames = ix.IncludedColumnNames,
                        IncludedPropertyNames = localInc.Count > 0 ? localInc : null,
                        Method = ix.Method,
                        Tablespace = ix.Tablespace,
                        StorageParameters = ix.StorageParameters,
                        OperatorsByProperty = ix.OperatorsByProperty
                    };
                }

                ApplyIndexFacets(ownedBuilder.HasIndex(localProps), effectiveIx, providerBridge);
            }
        }

        foreach (var nested in owned.NestedNavigations)
        {
            var nestedOptional = insideOptionalOwned || nested.IsOptional;
            ownedBuilder.OwnsOne(nested.OwnedClrType, nested.NavigationName, nb =>
                ApplyOwnedNavigation(nb, nested, ownedColsByOwner, ownedIndexesByOwner, providerBridge, nestedOptional));

            ownedBuilder.Navigation(nested.NavigationName).IsRequired(!nestedOptional);
        }
    }

    private static void ApplyColumnFacets(
        PropertyBuilder prop,
        ColumnSchema col,
        IEfCoreProviderBridge providerBridge,
        bool skipNullableOverride = false)
    {
        prop.HasColumnName(col.ColumnName)
            .HasColumnType(col.SqlType);

        if (!skipNullableOverride)
        {
            var clrType = prop.Metadata.ClrType;
            var isNonNullableValueType = clrType.IsValueType && Nullable.GetUnderlyingType(clrType) is null;
            if (!col.IsNullable || !isNonNullableValueType)
            {
                prop.IsRequired(!col.IsNullable);
            }
        }

        var propUnderlyingClrType = Nullable.GetUnderlyingType(prop.Metadata.ClrType) ?? prop.Metadata.ClrType;
        if (col.ValueConverter is ValueConverter valueConverter)
        {
            var converterModelType = Nullable.GetUnderlyingType(valueConverter.ModelClrType) ?? valueConverter.ModelClrType;
            if (propUnderlyingClrType == converterModelType)
            {
                prop.HasConversion(valueConverter);
            }
        }
        else if (col.ProviderClrType is not null)
        {
            var providerUnderlyingType = Nullable.GetUnderlyingType(col.ProviderClrType) ?? col.ProviderClrType;
            if (propUnderlyingClrType != providerUnderlyingType)
            {
                prop.HasConversion(col.ProviderClrType);
            }
        }

        if (col.MaxLength.HasValue)
        {
            prop.HasMaxLength(col.MaxLength.Value);
        }

        if (col.IsUnicode.HasValue)
        {
            prop.IsUnicode(col.IsUnicode.Value);
        }

        if (col.Precision.HasValue)
        {
            if (col.Scale.HasValue)
            {
                prop.HasPrecision(col.Precision.Value, col.Scale.Value);
            }
            else
            {
                prop.HasPrecision(col.Precision.Value);
            }
        }

        if (!string.IsNullOrWhiteSpace(col.DefaultValueSql))
        {
            prop.HasDefaultValueSql(col.DefaultValueSql);
        }

        if (!string.IsNullOrWhiteSpace(col.ComputedColumnSql))
        {
            prop.HasComputedColumnSql(col.ComputedColumnSql, col.IsComputedStored);
        }

        if (!string.IsNullOrWhiteSpace(col.Comment))
        {
            prop.HasComment(col.Comment);
        }

        if (col.IsRowVersion)
        {
            prop.IsRowVersion();
        }
        else if (col.IsConcurrencyToken)
        {
            prop.IsConcurrencyToken();
        }

        if (col.HasSentinel)
        {
            var propClrType = prop.Metadata.ClrType;
            var propUnderlying = Nullable.GetUnderlyingType(propClrType) ?? propClrType;
            var sentinelCompatible = col.SentinelValue is null
                ? !propClrType.IsValueType || Nullable.GetUnderlyingType(propClrType) is not null
                : propUnderlying.IsAssignableFrom(col.SentinelValue.GetType());
            if (sentinelCompatible)
            {
                prop.HasSentinel(col.SentinelValue);
            }
        }

        if (col.ValueGenerated == ValueGenerationMode.Never)
        {
            prop.ValueGeneratedNever();
        }
        else if (col.ValueGenerated == ValueGenerationMode.OnAddOrUpdate)
        {
            prop.ValueGeneratedOnAddOrUpdate();
        }
        else if (col.IsIdentity)
        {
            providerBridge.ConfigureIdentity(prop, col);
        }
        else if (col.ValueGenerated == ValueGenerationMode.OnAdd)
        {
            prop.ValueGeneratedOnAdd();
        }

        foreach (var (name, value) in col.Annotations)
        {
            prop.Metadata.SetAnnotation(name, value);
        }
    }

    private static void ApplyIndexFacets(IndexBuilder ixBuilder, IndexSchema ix, IEfCoreProviderBridge providerBridge)
    {
        ixBuilder.HasDatabaseName(ix.Name)
            .IsUnique(ix.IsUnique);

        if (!string.IsNullOrWhiteSpace(ix.FilterSql))
        {
            ixBuilder.HasFilter(ix.FilterSql);
        }

        providerBridge.ConfigureIndex(ixBuilder, ix);

        if (ix.Keys.Any(static k => k.IsDescending))
        {
            ixBuilder.IsDescending(ix.Keys.Select(static k => k.IsDescending).ToArray());
        }
    }

    private static DeleteBehavior MapDeleteBehavior(DbReferentialAction action) => action switch
    {
        DbReferentialAction.Cascade => DeleteBehavior.Cascade,
        DbReferentialAction.SetNull => DeleteBehavior.SetNull,
        DbReferentialAction.Restrict => DeleteBehavior.Restrict,
        _ => DeleteBehavior.NoAction
    };

    private static PropertyBuilder ResolvePropertyBuilder(EntityTypeBuilder entity, ColumnSchema col)
    {
        var clrType = entity.Metadata.ClrType;
        if (clrType.GetProperty(col.PropertyName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) is not null)
        {
            return entity.Property(col.PropertyName);
        }

        var shadowType = ResolveClrType(col);
        return shadowType is not null
            ? entity.Property(shadowType, col.PropertyName)
            : entity.Property(col.PropertyName);
    }

    private static Type? ResolveClrType(ColumnSchema col)
    {
        if (col.ClrType is not null)
        {
            var clrType = col.ClrType;
            if (col.IsNullable && clrType.IsValueType && Nullable.GetUnderlyingType(clrType) is null)
            {
                return typeof(Nullable<>).MakeGenericType(clrType);
            }

            return clrType;
        }

        if (col.ProviderClrType is not null)
        {
            var providerType = col.ProviderClrType;
            if (col.IsNullable && providerType.IsValueType && Nullable.GetUnderlyingType(providerType) is null)
            {
                return typeof(Nullable<>).MakeGenericType(providerType);
            }

            return providerType;
        }

        var raw = col.ClrTypeName?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        var isNullableSuffix = raw.EndsWith('?');
        var coreName = isNullableSuffix ? raw[..^1] : raw;
        var baseType = coreName switch
        {
            "bool" or "Boolean" or "System.Boolean" => typeof(bool),
            "byte" or "Byte" or "System.Byte" => typeof(byte),
            "sbyte" or "SByte" or "System.SByte" => typeof(sbyte),
            "short" or "Int16" or "System.Int16" => typeof(short),
            "ushort" or "UInt16" or "System.UInt16" => typeof(ushort),
            "int" or "Int32" or "System.Int32" => typeof(int),
            "uint" or "UInt32" or "System.UInt32" => typeof(uint),
            "long" or "Int64" or "System.Int64" => typeof(long),
            "ulong" or "UInt64" or "System.UInt64" => typeof(ulong),
            "float" or "Single" or "System.Single" => typeof(float),
            "double" or "Double" or "System.Double" => typeof(double),
            "decimal" or "Decimal" or "System.Decimal" => typeof(decimal),
            "char" or "Char" or "System.Char" => typeof(char),
            "string" or "String" or "System.String" => typeof(string),
            "Guid" or "System.Guid" => typeof(Guid),
            "DateTime" or "System.DateTime" => typeof(DateTime),
            "DateTimeOffset" or "System.DateTimeOffset" => typeof(DateTimeOffset),
            "DateOnly" or "System.DateOnly" => typeof(DateOnly),
            "TimeOnly" or "System.TimeOnly" => typeof(TimeOnly),
            "TimeSpan" or "System.TimeSpan" => typeof(TimeSpan),
            "byte[]" or "Byte[]" or "System.Byte[]" => typeof(byte[]),
            _ => Type.GetType(coreName, throwOnError: false)
        };

        if (baseType is null)
        {
            return null;
        }

        if ((isNullableSuffix || col.IsNullable) && baseType.IsValueType && Nullable.GetUnderlyingType(baseType) is null)
        {
            return typeof(Nullable<>).MakeGenericType(baseType);
        }

        return baseType;
    }
}
