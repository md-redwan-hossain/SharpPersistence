using SharpPersistence.Enums;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Services;

internal sealed class DoctorEntityValidator(
    DbMigratorOptions options,
    ISqlDialectMetadata dialect)
{
    public void ValidateTable(
        TableDefinition tb,
        Dictionary<Type, (string RegistryName, TableDefinition Table)> allTables,
        IReadOnlyDictionary<string, PostgresEnumSchema> enumLookup,
        List<DoctorCheckItem> items)
    {
        var startIndex = items.Count;
        var entityName = tb.EntityType.Name;
        var fullTableName = string.IsNullOrWhiteSpace(tb.Schema)
            ? tb.TableName
            : $"{tb.Schema}.{tb.TableName}";

        ValidatePrimaryKey(tb, entityName, items);
        var resolvedSqlTypes = ValidateColumns(tb, entityName, enumLookup, items);
        var resolvedIndexes = ValidateIndexes(tb, entityName, resolvedSqlTypes, items);
        ValidateCheckConstraints(tb, entityName, items);
        ValidateExclusionConstraints(tb, entityName, items);
        ValidateForeignKeys(tb, entityName, allTables, resolvedSqlTypes, resolvedIndexes, enumLookup, items);

        for (var i = startIndex; i < items.Count; i++)
        {
            var item = items[i];
            if (string.IsNullOrWhiteSpace(item.TableName))
            {
                items[i] = item with { TableName = fullTableName };
            }
        }
    }

    private static void ValidatePrimaryKey(TableDefinition tb, string entityName, List<DoctorCheckItem> items)
    {
        if (tb.PkProperties.Count == 0)
        {
            if (!tb.ExcludeFromMigrations)
            {
                items.Add(new DoctorCheckItem(
                    DoctorSeverity.Warning,
                    "No primary key configured and no 'Id' property found.",
                    Hint: "Call .HasKey(x => ...) if this table requires a primary key.",
                    EntityName: entityName));
            }

            return;
        }

        foreach (var pkProp in tb.PkProperties)
        {
            if (!tb.ColumnsByProp.ContainsKey(pkProp))
            {
                items.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    $"Primary key references property '{pkProp}', which is ignored or not mapped as a column.",
                    EntityName: entityName));
            }
        }
    }

    private static Dictionary<string, string> ValidateColumns(
        TableDefinition tb,
        string entityName,
        IReadOnlyDictionary<string, PostgresEnumSchema> enumLookup,
        List<DoctorCheckItem> items)
    {
        var resolvedSqlTypes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var cb in tb.ColumnsByProp.Values)
        {
            if (cb.RequiresNullableColumn && !cb.IsNullable)
            {
                items.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    $"Column '{cb.PropertyName}' belongs to nullable owned navigation '{cb.OwnedNavigationPath}' and must be nullable.",
                    Hint: "Remove .IsRequired() on this owned property or make the navigation property non-nullable.",
                    EntityName: entityName,
                    ColumnName: cb.ColumnName));
            }

            try
            {
                _ = SchemaFinalizer.ResolveAndValidateIdentity(cb, entityName);
            }
            catch (InvalidOperationException ex)
            {
                items.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    ex.Message,
                    EntityName: entityName,
                    ColumnName: cb.ColumnName));
            }

            try
            {
                resolvedSqlTypes[cb.PropertyName] = tb.ResolveColumnSqlType(cb, enumLookup);
            }
            catch (Exception ex)
            {
                items.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    $"Column '{cb.PropertyName}' cannot resolve a SQL type: {ex.Message}",
                    Hint: "Add .HasColumnType(...) or .HasConversion(...) for this property.",
                    EntityName: entityName));
            }

            if (cb.ComputedColumnSqlRenderer is not null)
            {
                try
                {
                    var sql = cb.ComputedColumnSqlRenderer(
                        tb.Dialect,
                        tb.IdentifierCase,
                        tb.SqlExpressionOptions.DelimitIdentifiers,
                        tb.SqlExpressionOptions.NestedColumnSeparator,
                        tb.ResolveMappedColumnName);
                    if (string.IsNullOrWhiteSpace(sql))
                    {
                        items.Add(new DoctorCheckItem(
                            DoctorSeverity.Error,
                            $"Computed column '{cb.PropertyName}' produced empty SQL.",
                            EntityName: entityName));
                    }
                }
                catch (Exception ex)
                {
                    items.Add(new DoctorCheckItem(
                        DoctorSeverity.Error,
                        $"Computed column '{cb.PropertyName}' expression failed to render: {ex.Message}",
                        EntityName: entityName));
                }
            }
        }

        if (!tb.ExcludeFromMigrations)
        {
            var colPairs = tb.ColumnsByProp.Values
                .Select(static c => (c.PropertyName, c.ColumnName))
                .ToList();
            foreach (var (firstProp, secondProp, colName) in SchemaFinalizer.FindColumnNameCollisions(colPairs, tb.Dialect))
            {
                items.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    $"Duplicate column name '{colName}' mapped by both '{firstProp}' and '{secondProp}'.",
                    Hint: "Use .HasColumnName(...) to assign distinct column names (or check dialect identifier truncation).",
                    EntityName: entityName,
                    ColumnName: colName));
            }
        }

        return resolvedSqlTypes;
    }

    private static List<IndexSchema>? ValidateIndexes(
        TableDefinition tb,
        string entityName,
        IReadOnlyDictionary<string, string> resolvedSqlTypes,
        List<DoctorCheckItem> items)
    {
        var resolvedIndexes = tb.ExcludeFromMigrations ? null : new List<IndexSchema>(tb.Indexes.Count);

        foreach (var ix in tb.Indexes)
        {
            var indexHasError = false;

            foreach (var prop in ix.PropertyNames)
            {
                if (!tb.ColumnsByProp.ContainsKey(prop))
                {
                    indexHasError = true;
                    items.Add(new DoctorCheckItem(
                        DoctorSeverity.Error,
                        $"Index '{ix.IndexName ?? string.Join("_", ix.PropertyNames)}' references unmapped or ignored property '{prop}'.",
                        EntityName: entityName));
                }
            }

            if (ix.IncludedPropertyNames is not null)
            {
                foreach (var incProp in ix.IncludedPropertyNames)
                {
                    if (!tb.ColumnsByProp.ContainsKey(incProp))
                    {
                        indexHasError = true;
                        items.Add(new DoctorCheckItem(
                            DoctorSeverity.Error,
                            $"Index INCLUDE references unmapped or ignored property '{incProp}'.",
                            EntityName: entityName));
                    }
                }
            }

            if (ix.FilterRenderer is not null)
            {
                try
                {
                    _ = ix.FilterRenderer(
                        tb.Dialect,
                        tb.IdentifierCase,
                        tb.SqlExpressionOptions.DelimitIdentifiers,
                        tb.SqlExpressionOptions.NestedColumnSeparator,
                        tb.ResolveMappedColumnName);
                }
                catch (Exception ex)
                {
                    indexHasError = true;
                    items.Add(new DoctorCheckItem(
                        DoctorSeverity.Error,
                        $"Index filter failed to render: {ex.Message}",
                        EntityName: entityName));
                }
            }

            if (!indexHasError && resolvedIndexes is not null)
            {
                try
                {
                    resolvedIndexes.Add(SchemaFinalizer.BuildIndexSchema(tb, ix));
                }
                catch (Exception ex)
                {
                    items.Add(new DoctorCheckItem(
                        DoctorSeverity.Error,
                        $"Index '{ix.IndexName ?? string.Join("_", ix.PropertyNames)}' failed to finalize: {ex.Message}",
                        EntityName: entityName));
                }
            }
        }

        if (resolvedIndexes is null)
        {
            return null;
        }

        foreach (var fk in tb.ForeignKeys)
        {
            if (!fk.DependentProps.All(tb.ColumnsByProp.ContainsKey))
            {
                continue;
            }

            var depCols = fk.DependentProps.Select(p => tb.ColumnsByProp[p].ColumnName).ToList();
            var autoIxName = tb.TryResolveAutoForeignKeyIndexName(fk, depCols);
            if (autoIxName is not null)
            {
                resolvedIndexes.Add(new IndexSchema
                {
                    Name = autoIxName,
                    Keys = depCols.Select(static c => new IndexKeySchema { ColumnName = c }).ToList(),
                    PropertyNames = [.. fk.DependentProps],
                    IsUnique = true
                });
            }
        }

        List<string>? pkCols = null;
        string? pkName = null;
        if (tb.PkProperties.Count > 0 && tb.PkProperties.All(tb.ColumnsByProp.ContainsKey))
        {
            pkCols = tb.PkProperties.Select(p => tb.ColumnsByProp[p].ColumnName).ToList();
            var pkPrefix = NamingFormatter.FormatPrefix("pk", tb.IdentifierCase);
            pkName = NamingFormatter.TruncateIdentifier(tb.PkName ?? $"{pkPrefix}_{tb.TableName}", tb.Dialect);
        }

        var fullTableName = string.IsNullOrWhiteSpace(tb.Schema)
            ? tb.TableName
            : $"{tb.Schema}.{tb.TableName}";

        foreach (var collision in SchemaFinalizer.FindIndexCollisions(pkName, pkCols, resolvedIndexes))
        {
            items.Add(new DoctorCheckItem(
                DoctorSeverity.Error,
                SchemaFinalizer.FormatIndexCollisionMessage(fullTableName, collision),
                Hint: collision.IsPrimaryKeyOverlap
                    ? "Remove this redundant index; the primary key already creates an index on these columns."
                    : "Remove one of the duplicate HasIndex(...) calls, or add a distinct .HasFilter(...) if a partial index was intended.",
                EntityName: entityName));
        }

        var colsByName = new Dictionary<string, (string PropertyName, string ColumnName, string SqlType)>(
            tb.ColumnsByProp.Count,
            StringComparer.OrdinalIgnoreCase);
        foreach (var col in tb.ColumnsByProp.Values)
        {
            if (resolvedSqlTypes.TryGetValue(col.PropertyName, out var sqlType))
            {
                colsByName.TryAdd(col.ColumnName, (col.PropertyName, col.ColumnName, sqlType));
            }
        }

        foreach (var v in SchemaFinalizer.FindNonIndexableColumnViolations(
            pkName,
            pkCols,
            resolvedIndexes,
            tb.Dialect,
            colName => colsByName.TryGetValue(colName, out var c) ? c : null))
        {
            items.Add(new DoctorCheckItem(
                DoctorSeverity.Error,
                SchemaFinalizer.FormatNonIndexableColumnMessage(fullTableName, v, tb.Dialect),
                Hint: v.Hint,
                EntityName: entityName,
                ColumnName: v.ColumnName));
        }

        return resolvedIndexes;
    }

    private static void ValidateCheckConstraints(TableDefinition tb, string entityName, List<DoctorCheckItem> items)
    {
        var resolvedChecks = tb.ExcludeFromMigrations ? null : new List<(string Name, string Sql)>(tb.CheckConstraints.Count);
        foreach (var (ckName, ckDef) in tb.CheckConstraints.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            try
            {
                var sql = ckDef.RenderSql(tb.Dialect, tb.IdentifierCase, tb.SqlExpressionOptions, tb.ResolveMappedColumnName);
                if (string.IsNullOrWhiteSpace(sql))
                {
                    items.Add(new DoctorCheckItem(
                        DoctorSeverity.Error,
                        $"Check constraint '{ckName}' produced empty SQL.",
                        EntityName: entityName));
                }
                else
                {
                    resolvedChecks?.Add((NamingFormatter.TruncateIdentifier(ckName, tb.Dialect), sql));
                }
            }
            catch (Exception ex)
            {
                items.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    $"Check constraint '{ckName}' failed to render: {ex.Message}",
                    EntityName: entityName));
            }
        }

        if (resolvedChecks is { Count: > 1 })
        {
            var fullTableName = string.IsNullOrWhiteSpace(tb.Schema) ? tb.TableName : $"{tb.Schema}.{tb.TableName}";
            foreach (var collision in SchemaFinalizer.FindCheckConstraintCollisions(resolvedChecks, tb.Dialect))
            {
                items.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    SchemaFinalizer.FormatNamedCollisionMessage("check constraint", fullTableName, collision),
                    Hint: collision.IsNameCollision
                        ? "Use distinct check constraint names that remain unique after dialect identifier truncation."
                        : "Remove one of the duplicate check constraints.",
                    EntityName: entityName));
            }
        }
    }

    private void ValidateExclusionConstraints(TableDefinition tb, string entityName, List<DoctorCheckItem> items)
    {
        var resolvedExclusions = tb.ExcludeFromMigrations ? null : new List<ExclusionConstraintSchema>(tb.ExclusionConstraints.Count);

        foreach (var (exName, exDef) in tb.ExclusionConstraints.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            if (tb.Dialect != SqlDialect.PostgreSql)
            {
                items.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    $"Exclusion constraint '{exName}' is only supported on PostgreSQL (current dialect: {tb.Dialect}).",
                    EntityName: entityName));
                continue;
            }

            if (exDef.Elements.Count == 0)
            {
                items.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    $"Exclusion constraint '{exName}' must define at least one element via WithElement, WithRange, or WithExpression.",
                    EntityName: entityName));
                continue;
            }

            var hasError = false;
            var hasBtreeGist = options.PostgreSql.Extensions.Any(e =>
                string.Equals(e.Name, "btree_gist", StringComparison.OrdinalIgnoreCase));

            foreach (var el in exDef.Elements)
            {
                if (el.PropertyName is not null)
                {
                    if (!tb.ColumnsByProp.TryGetValue(el.PropertyName, out var col))
                    {
                        hasError = true;
                        items.Add(new DoctorCheckItem(
                            DoctorSeverity.Error,
                            $"Exclusion constraint '{exName}' references unmapped or ignored property '{el.PropertyName}'.",
                            EntityName: entityName));
                    }
                    else if (string.Equals(exDef.Method, "gist", StringComparison.OrdinalIgnoreCase) && !hasBtreeGist)
                    {
                        items.Add(new DoctorCheckItem(
                            DoctorSeverity.Warning,
                            $"Exclusion constraint '{exName}' uses GiST on scalar column '{col.ColumnName}', which usually requires the 'btree_gist' extension.",
                            Hint: "Add .HasPostgresExtension(\"btree_gist\") inside AddDbMigrator.",
                            EntityName: entityName));
                    }
                }
                else if (el.ExpressionRenderer is not null)
                {
                    try
                    {
                        _ = el.ExpressionRenderer(prop =>
                            tb.ColumnsByProp.TryGetValue(prop, out var col)
                                ? SqlFormatHelper.Quote(col.ColumnName)
                                : throw new InvalidOperationException($"Property '{prop}' is not mapped as a column."));
                    }
                    catch (Exception ex)
                    {
                        hasError = true;
                        items.Add(new DoctorCheckItem(
                            DoctorSeverity.Error,
                            $"Exclusion constraint '{exName}' expression failed: {ex.Message}",
                            EntityName: entityName));
                    }
                }
                else if (el.SqlExpressionRenderer is not null)
                {
                    try
                    {
                        var sql = el.SqlExpressionRenderer(
                            tb.Dialect,
                            tb.IdentifierCase,
                            tb.SqlExpressionOptions.DelimitIdentifiers,
                            tb.SqlExpressionOptions.NestedColumnSeparator,
                            tb.ResolveMappedColumnName);
                        if (string.IsNullOrWhiteSpace(sql))
                        {
                            hasError = true;
                            items.Add(new DoctorCheckItem(
                                DoctorSeverity.Error,
                                $"Exclusion constraint '{exName}' expression produced empty SQL.",
                                EntityName: entityName));
                        }
                    }
                    catch (Exception ex)
                    {
                        hasError = true;
                        items.Add(new DoctorCheckItem(
                            DoctorSeverity.Error,
                            $"Exclusion constraint '{exName}' expression failed to render: {ex.Message}",
                            EntityName: entityName));
                    }
                }
            }

            if (exDef.FilterRenderer is not null)
            {
                try
                {
                    _ = exDef.FilterRenderer(
                        tb.Dialect,
                        tb.IdentifierCase,
                        tb.SqlExpressionOptions.DelimitIdentifiers,
                        tb.SqlExpressionOptions.NestedColumnSeparator,
                        tb.ResolveMappedColumnName);
                }
                catch (Exception ex)
                {
                    hasError = true;
                    items.Add(new DoctorCheckItem(
                        DoctorSeverity.Error,
                        $"Exclusion constraint '{exName}' filter failed to render: {ex.Message}",
                        EntityName: entityName));
                }
            }

            if (!hasError && resolvedExclusions is not null)
            {
                try
                {
                    resolvedExclusions.Add(SchemaFinalizer.BuildExclusionConstraintSchema(tb, exName, exDef));
                }
                catch (Exception ex)
                {
                    items.Add(new DoctorCheckItem(
                        DoctorSeverity.Error,
                        $"Exclusion constraint '{exName}' failed to finalize: {ex.Message}",
                        EntityName: entityName));
                }
            }
        }

        if (resolvedExclusions is { Count: > 1 })
        {
            var fullTableName = string.IsNullOrWhiteSpace(tb.Schema) ? tb.TableName : $"{tb.Schema}.{tb.TableName}";
            foreach (var collision in SchemaFinalizer.FindExclusionConstraintCollisions(resolvedExclusions, tb.Dialect))
            {
                items.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    SchemaFinalizer.FormatNamedCollisionMessage("exclusion constraint", fullTableName, collision),
                    Hint: collision.IsNameCollision
                        ? "Use distinct exclusion constraint names that remain unique after dialect identifier truncation."
                        : "Remove one of the duplicate exclusion constraints.",
                    EntityName: entityName));
            }
        }
    }

    private void ValidateForeignKeys(
        TableDefinition tb,
        string entityName,
        Dictionary<Type, (string RegistryName, TableDefinition Table)> allTables,
        Dictionary<string, string> resolvedSqlTypes,
        IReadOnlyList<IndexSchema>? resolvedIndexes,
        IReadOnlyDictionary<string, PostgresEnumSchema> enumLookup,
        List<DoctorCheckItem> items)
    {
        var resolvedFks = tb.ExcludeFromMigrations ? null : new List<ForeignKeySchema>(tb.ForeignKeys.Count);
        var cascadePrincipals = new Dictionary<Type, int>();

        foreach (var fk in tb.ForeignKeys)
        {
            var resolvedPrincipalType = SchemaFinalizer.ResolveEntityReplacement(fk.PrincipalType, options.EntityReplacements);
            var fkDisplayName = fk.ConstraintName ?? $"{tb.TableName} -> {resolvedPrincipalType.Name}";
            if (!allTables.TryGetValue(resolvedPrincipalType, out var principalEntry))
            {
                var viaReplacement = resolvedPrincipalType != fk.PrincipalType
                    ? $" (resolved from replaced entity '{fk.PrincipalType.Name}')"
                    : string.Empty;
                items.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    $"Foreign key '{fkDisplayName}' references principal entity '{resolvedPrincipalType.Name}'{viaReplacement}, which is not registered in any IEntityRegistry.",
                    Hint: $"Map '{resolvedPrincipalType.Name}' in an IEntityRegistry or configure a replacement in ReplaceEntityTypes.",
                    EntityName: entityName));
                continue;
            }

            var principalTb = principalEntry.Table;
            if (fk.DependentProps.Count != fk.PrincipalProps.Count)
            {
                items.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    $"Foreign key '{fkDisplayName}' has {fk.DependentProps.Count} dependent column(s) but {fk.PrincipalProps.Count} principal column(s).",
                    EntityName: entityName));
                continue;
            }

            var fkValid = true;
            for (var i = 0; i < fk.DependentProps.Count; i++)
            {
                var depProp = fk.DependentProps[i];
                var prinProp = fk.PrincipalProps[i];

                if (!tb.ColumnsByProp.ContainsKey(depProp))
                {
                    fkValid = false;
                    items.Add(new DoctorCheckItem(
                        DoctorSeverity.Error,
                        $"Foreign key '{fkDisplayName}' references unmapped dependent property '{depProp}'.",
                        EntityName: entityName));
                    continue;
                }

                if (!principalTb.ColumnsByProp.TryGetValue(prinProp, out var prinCol))
                {
                    fkValid = false;
                    items.Add(new DoctorCheckItem(
                        DoctorSeverity.Error,
                        $"Foreign key '{fkDisplayName}' references unmapped principal property '{principalTb.EntityType.Name}.{prinProp}'.",
                        EntityName: entityName));
                    continue;
                }

                if (resolvedSqlTypes.TryGetValue(depProp, out var depSqlType))
                {
                    try
                    {
                        var prinSqlType = principalTb.ResolveColumnSqlType(prinCol, enumLookup);
                        if (!dialect.AreSqlTypesCompatible(depSqlType, prinSqlType))
                        {
                            items.Add(new DoctorCheckItem(
                                DoctorSeverity.Error,
                                $"Foreign key '{fkDisplayName}' references {principalTb.EntityType.Name}.{prinProp} ({prinSqlType}), but {entityName}.{depProp} is mapped as {depSqlType}.",
                                Hint: "Align the column types or add a value converter.",
                                EntityName: entityName));
                        }
                    }
                    catch
                    {
                        // Principal column error is already reported under the principal entity.
                    }
                }
            }

            if (fk.OnDelete == DbReferentialAction.Cascade)
            {
                cascadePrincipals[resolvedPrincipalType] = cascadePrincipals.GetValueOrDefault(resolvedPrincipalType) + 1;
            }

            if (fkValid && resolvedFks is not null)
            {
                var depCols = fk.DependentProps.Select(p => tb.ColumnsByProp[p].ColumnName).ToList();
                var prinCols = fk.PrincipalProps.Select(p => principalTb.ColumnsByProp[p].ColumnName).ToList();
                var fkPrefix = NamingFormatter.FormatPrefix("fk", tb.IdentifierCase);
                var fkName = NamingFormatter.TruncateIdentifier(
                    fk.ConstraintName ?? $"{fkPrefix}_{tb.TableName}_{principalTb.TableName}_{string.Join("_", depCols)}",
                    tb.Dialect);

                resolvedFks.Add(new ForeignKeySchema
                {
                    Name = fkName,
                    DependentColumns = depCols,
                    DependentProperties = [.. fk.DependentProps],
                    PrincipalEntityName = resolvedPrincipalType.FullName ?? resolvedPrincipalType.Name,
                    PrincipalSchema = string.IsNullOrWhiteSpace(principalTb.Schema) ? null : principalTb.Schema,
                    PrincipalTable = principalTb.TableName,
                    PrincipalColumns = prinCols,
                    PrincipalProperties = [.. fk.PrincipalProps],
                    OnDelete = fk.OnDelete,
                    IsCircular = fk.IsCircular,
                    IsNotValid = fk.IsNotValid
                });
            }
        }

        foreach (var (prinType, count) in cascadePrincipals)
        {
            if (count > 1)
            {
                items.Add(new DoctorCheckItem(
                    DoctorSeverity.Warning,
                    $"Entity '{entityName}' defines {count} ON DELETE CASCADE foreign keys referencing '{prinType.Name}'.",
                    Hint: "Multiple cascading delete paths to the same principal table can cause ambiguous or rejected deletes.",
                    EntityName: entityName));
            }
        }

        if (resolvedFks is null)
        {
            return;
        }

        var fullTableName = string.IsNullOrWhiteSpace(tb.Schema) ? tb.TableName : $"{tb.Schema}.{tb.TableName}";
        foreach (var collision in SchemaFinalizer.FindForeignKeyCollisions(resolvedFks, tb.Dialect))
        {
            items.Add(new DoctorCheckItem(
                DoctorSeverity.Error,
                SchemaFinalizer.FormatNamedCollisionMessage("foreign key", fullTableName, collision),
                Hint: collision.IsNameCollision
                    ? "Use .HasConstraintName(...) with distinct names that remain unique after dialect identifier truncation."
                    : "Remove one of the duplicate HasForeignKey(...) calls.",
                EntityName: entityName));
        }

        if (resolvedIndexes is not null)
        {
            var pkCols = tb.PkProperties.Count > 0 && tb.PkProperties.All(tb.ColumnsByProp.ContainsKey)
                ? tb.PkProperties.Select(p => tb.ColumnsByProp[p].ColumnName).ToList()
                : null;

            foreach (var fk in resolvedFks)
            {
                if (!SchemaFinalizer.IsForeignKeyCoveredByIndexOrPrimaryKey(fk.DependentColumns, pkCols, resolvedIndexes))
                {
                    items.Add(new DoctorCheckItem(
                        DoctorSeverity.Info,
                        $"Foreign key '{fk.Name}' ({string.Join(", ", fk.DependentColumns)}) has no covering index.",
                        Hint: "Consider adding .HasIndex(...) on the foreign key column(s) to speed up joins and avoid parent-table locks on Oracle.",
                        EntityName: entityName));
                }
            }
        }
    }
}
