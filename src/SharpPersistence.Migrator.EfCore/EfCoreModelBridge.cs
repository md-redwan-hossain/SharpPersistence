using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.EfCore;

internal static class EfCoreModelBridge
{
    private static readonly ConcurrentDictionary<Type, string[]> OwnedClrPropertyCache = new();
    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> PublicInstancePropertyCache = new();

    internal static void ApplyDatabaseModel(
        this ModelBuilder modelBuilder,
        DatabaseModel schema,
        IEfCoreProviderBridge providerBridge,
        IEnumerable<Type>? includedEntityTypes = null)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(providerBridge);

        HashSet<Type>? includedSet = includedEntityTypes is null ? null : [.. includedEntityTypes];
        ApplySequences(modelBuilder, schema.Sequences);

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
        DatabaseModel schema,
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
        for (var i = 0; i < 8; i++)
        {
            if (!schema.EntityReplacements.TryGetValue(current, out var next) || next == current)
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

        var props = PublicInstancePropertyCache.GetOrAdd(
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

            var props = PublicInstancePropertyCache.GetOrAdd(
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

            if (owningTable.PrimaryKey is { PropertyNames.Count: > 0 } pk &&
                pk.PropertyNames.All(propNames.Contains))
            {
                entity.HasKey([.. pk.PropertyNames]);
            }
            else
            {
                entity.HasNoKey();
            }

            var mappedColumns = new HashSet<string>(StringComparer.Ordinal);
            foreach (var col in owningTable.Columns)
            {
                if (col.IsOwnedColumn || !propNames.Contains(col.PropertyName))
                {
                    continue;
                }

                mappedColumns.Add(col.PropertyName);
                ApplyColumnFacets(entity.Property(col.PropertyName), col, providerBridge);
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
        });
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

            if (ignoredProperties.Contains(propInfo.Name))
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
            });

            foreach (var ignoredProp in table.IgnoredProperties)
            {
                entity.Ignore(ignoredProp);
            }

            if (includedSet is not null)
            {
                var props = PublicInstancePropertyCache.GetOrAdd(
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

            if (table.PrimaryKey is not null && table.PrimaryKey.PropertyNames.Count > 0)
            {
                entity.HasKey([.. table.PrimaryKey.PropertyNames])
                      .HasName(table.PrimaryKey.Name);
            }

            var hasOwned = table.OwnedNavigations is { Count: > 0 };
            Dictionary<string, List<(string LocalProp, ColumnSchema Column)>>? ownedColsByOwner = hasOwned ? [] : null;

            foreach (var col in table.Columns)
            {
                if (!col.IsOwnedColumn)
                {
                    ApplyColumnFacets(entity.Property(col.PropertyName), col, providerBridge);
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

            if (table.OwnedNavigations is { Count: > 0 })
            {
                foreach (var owned in table.OwnedNavigations)
                {
                    entity.OwnsOne(owned.OwnedClrType, owned.NavigationName, ob =>
                        ApplyOwnedNavigation(ob, owned, ownedColsByOwner!, ownedIndexesByOwner, providerBridge, owned.IsOptional));

                    entity.Navigation(owned.NavigationName).IsRequired(!owned.IsOptional);
                }
            }
        });
    }

    private static Type? UnwrapNavigationTargetType(Type propertyType)
    {
        if (propertyType == typeof(string) || propertyType.IsValueType)
        {
            return null;
        }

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
                genDef == typeof(HashSet<>))
            {
                return propertyType.GetGenericArguments()[0];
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
            if (ix.IsUnique && string.IsNullOrWhiteSpace(ix.FilterSql) && ix.PropertyNames.Count > 0)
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

                var depProps = new List<IMutableProperty>(fk.DependentProperties.Count);
                foreach (var p in fk.DependentProperties)
                {
                    depProps.Add(mutableEntity.FindProperty(p) ?? entity.Property(p).Metadata);
                }

                IMutableKey principalKey;
                if (fk.PrincipalProperties.Count > 0)
                {
                    var prinProps = new List<IMutableProperty>(fk.PrincipalProperties.Count);
                    foreach (var p in fk.PrincipalProperties)
                    {
                        prinProps.Add(principalEntity.FindProperty(p) ?? principalEntityBuilder.Property(p).Metadata);
                    }

                    principalKey = principalEntity.FindKey(prinProps) ?? principalEntity.AddKey(prinProps);
                }
                else
                {
                    principalKey = principalEntity.FindPrimaryKey()
                        ?? throw new InvalidOperationException(
                            $"Principal entity '{principalClrType.Name}' has no primary key for foreign key '{fk.Name}'.");
                }

                var fkDepKey = string.Join('\0', fk.DependentProperties);
                var isOneToOne = string.Equals(pkKey, fkDepKey, StringComparison.Ordinal) ||
                                 uniqueIndexKeys.Contains(fkDepKey);

                var existingFk = mutableEntity.FindForeignKey(depProps, principalKey, principalEntity);
                var mutableFk = existingFk ?? mutableEntity.AddForeignKey(depProps, principalKey, principalEntity);
                mutableFk.IsUnique = isOneToOne;
                mutableFk.DeleteBehavior = MapDeleteBehavior(fk.OnDelete);
                mutableFk.SetConstraintName(fk.Name);
            }
        });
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
        var clrPropNames = OwnedClrPropertyCache.GetOrAdd(owned.OwnedClrType, static t =>
            t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(static p => p.GetIndexParameters().Length == 0 && p.CanRead && p.CanWrite)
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
            foreach (var (localProps, ix) in ownedIndexes)
            {
                ApplyIndexFacets(ownedBuilder.HasIndex(localProps), ix, providerBridge);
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
}
