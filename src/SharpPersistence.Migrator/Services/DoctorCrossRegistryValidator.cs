using SharpPersistence.Enums;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Services;

internal sealed class DoctorCrossRegistryValidator(
    DbMigratorOptions options,
    ISqlDialectMetadata dialect)
{
    public void Validate(
        Dictionary<Type, (string RegistryName, TableDefinition Table)> allTables,
        List<DoctorCheckItem> checks,
        bool hasRegistryErrors)
    {
        var isPostgres = options.Dialect == SqlDialect.PostgreSql;
        var idComparer = isPostgres ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var seenTables = new Dictionary<string, (string RegistryName, TableDefinition Table)>(idComparer);
        var seenIndexes = new Dictionary<(string Schema, string IndexName), (string RegistryName, string TableName)>(new PairComparer(idComparer));
        var seenConstraints = new Dictionary<(string Schema, string TableScope, string ConstraintName), (string RegistryName, string TableName)>(new TripleComparer(idComparer));
        var excludedTables = new List<(string RegistryName, TableDefinition Table, string NormalizedSchema, string QualifiedName)>();

        foreach (var (_, (regName, tb)) in allTables)
        {
            var normalizedSchema = dialect.NormalizeSchemaName(tb.Schema);
            var schemaLabel = string.IsNullOrEmpty(normalizedSchema) ? "(default)" : normalizedSchema;
            var displayQualifiedName = string.IsNullOrWhiteSpace(normalizedSchema)
                ? tb.TableName
                : $"{normalizedSchema}.{tb.TableName}";

            if (tb.ExcludeFromMigrations)
            {
                excludedTables.Add((regName, tb, normalizedSchema, displayQualifiedName));
                continue;
            }

            if (seenTables.TryGetValue(displayQualifiedName, out var existing))
            {
                checks.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    $"Table ownership collision: '{displayQualifiedName}' is mapped by both {existing.RegistryName} ({existing.Table.EntityType.Name}) and {regName} ({tb.EntityType.Name}).",
                    Hint: "Use distinct table or schema names, or mark one as ExcludeFromMigrations()."));
            }
            else
            {
                seenTables[displayQualifiedName] = (regName, tb);
            }

            void TrackIndex(string ixName)
            {
                var ixKey = (normalizedSchema, ixName);
                if (seenIndexes.TryGetValue(ixKey, out var existingIx))
                {
                    checks.Add(new DoctorCheckItem(
                        DoctorSeverity.Error,
                        $"Duplicate index name '{ixName}' in schema '{schemaLabel}' on both {existingIx.RegistryName}.{existingIx.TableName} and {regName}.{tb.TableName}.",
                        Hint: "Use .HasDatabaseName(...) to give each index a unique name."));
                }
                else
                {
                    seenIndexes[ixKey] = (regName, tb.TableName);
                }
            }

            foreach (var ix in tb.Indexes)
            {
                TrackIndex(tb.ResolveIndexName(ix));
            }

            void TrackConstraint(string constraintName)
            {
                // PostgreSQL scopes constraint names per table; Oracle scopes them per schema.
                var key = (normalizedSchema, isPostgres ? tb.TableName : string.Empty, constraintName);
                if (seenConstraints.TryGetValue(key, out var existingConstraint))
                {
                    checks.Add(new DoctorCheckItem(
                        DoctorSeverity.Error,
                        $"Duplicate constraint name '{constraintName}' in schema '{schemaLabel}' on both {existingConstraint.RegistryName}.{existingConstraint.TableName} and {regName}.{tb.TableName}.",
                        Hint: "Give each constraint a unique name."));
                }
                else
                {
                    seenConstraints[key] = (regName, tb.TableName);
                }
            }

            if (tb.PkProperties.Count > 0)
            {
                var pkPrefix = NamingFormatter.FormatPrefix("pk", tb.IdentifierCase);
                TrackConstraint(NamingFormatter.TruncateIdentifier(tb.PkName ?? $"{pkPrefix}_{tb.TableName}", tb.Dialect));
            }

            foreach (var fk in tb.ForeignKeys)
            {
                if (!string.IsNullOrWhiteSpace(fk.ConstraintName))
                {
                    TrackConstraint(NamingFormatter.TruncateIdentifier(fk.ConstraintName, tb.Dialect));
                }

                var autoIxName = tb.TryResolveAutoForeignKeyIndexName(fk);
                if (autoIxName is not null)
                {
                    TrackIndex(autoIxName);
                }
            }

            foreach (var ckName in tb.CheckConstraints.Keys)
            {
                TrackConstraint(NamingFormatter.TruncateIdentifier(ckName, tb.Dialect));
            }

            foreach (var exName in tb.ExclusionConstraints.Keys)
            {
                TrackConstraint(NamingFormatter.TruncateIdentifier(exName, tb.Dialect));
            }
        }

        var enumLookup = options.PostgreSql.Enums.ToDictionary(e => e.ClrTypeName, StringComparer.Ordinal);
        var ownerColsCache = new Dictionary<TableDefinition, Dictionary<string, ColumnDefinition>>();
        foreach (var (regName, excludedTb, _, qualifiedName) in excludedTables)
        {
            if (!seenTables.TryGetValue(qualifiedName, out var owner))
            {
                continue;
            }

            if (!ownerColsCache.TryGetValue(owner.Table, out var ownerCols))
            {
                ownerCols = new Dictionary<string, ColumnDefinition>(owner.Table.ColumnsByProp.Count, idComparer);
                foreach (var col in owner.Table.ColumnsByProp.Values)
                {
                    ownerCols.TryAdd(col.ColumnName, col);
                }

                ownerColsCache[owner.Table] = ownerCols;
            }

            foreach (var stubCol in excludedTb.ColumnsByProp.Values)
            {
                if (!ownerCols.TryGetValue(stubCol.ColumnName, out var ownerCol))
                {
                    checks.Add(new DoctorCheckItem(
                        DoctorSeverity.Error,
                        $"External ref mismatch: {regName}.{excludedTb.EntityType.Name} maps column '{stubCol.ColumnName}', which does not exist on {owner.RegistryName}.{owner.Table.EntityType.Name} ('{qualifiedName}').",
                        Hint: $"Update {excludedTb.EntityType.Name} configuration to match {owner.Table.EntityType.Name}."));
                    continue;
                }

                try
                {
                    var stubType = excludedTb.ResolveColumnSqlType(stubCol, enumLookup);
                    var ownerType = owner.Table.ResolveColumnSqlType(ownerCol, enumLookup);
                    if (!dialect.AreSqlTypesCompatible(stubType, ownerType))
                    {
                        checks.Add(new DoctorCheckItem(
                            DoctorSeverity.Error,
                            $"External ref mismatch: {regName}.{excludedTb.EntityType.Name} maps column '{stubCol.ColumnName}' as {stubType}, but {owner.RegistryName}.{owner.Table.EntityType.Name} defines {ownerType}.",
                            Hint: $"Update {excludedTb.EntityType.Name} configuration to match {owner.Table.EntityType.Name}."));
                    }
                }
                catch
                {
                    // Individual column type errors are already reported under entity checks.
                }
            }
        }

        foreach (var (sourceType, targetType) in options.EntityReplacements)
        {
            if (options.EntityReplacements.ContainsKey(targetType))
            {
                checks.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    $"Invalid entity replacement: '{sourceType.Name}' is replaced with '{targetType.Name}', which is itself registered as a replaced entity.",
                    Hint: $"Replace '{sourceType.Name}' directly with the owning entity instead of chaining replacements."));
                continue;
            }

            if (!allTables.TryGetValue(targetType, out var targetEntry))
            {
                checks.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    $"Invalid entity replacement: '{sourceType.Name}' is replaced with '{targetType.Name}', which is not registered in any IEntityRegistry.",
                    Hint: $"Register '{targetType.Name}' in its owning IEntityRegistry."));
                continue;
            }

            if (targetEntry.Table.ExcludeFromMigrations)
            {
                checks.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    $"Invalid entity replacement: '{sourceType.Name}' is replaced with '{targetType.Name}' in {targetEntry.RegistryName}, which is marked ExcludeFromMigrations().",
                    Hint: $"Replace '{sourceType.Name}' with the non-excluded owning entity instead."));
            }
        }

        if (!hasRegistryErrors && options.Registries.Count > 1)
        {
            try
            {
                RegistryDependencyResolver.ValidateNoCycles(
                    options.Registries,
                    allTables,
                    options.EntityReplacements,
                    options.Dialect);
            }
            catch (Exception ex)
            {
                checks.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    ex.Message,
                    Hint: "Mark one side of the cycle with .IsCircular() on its foreign key configuration."));
            }
        }
    }

    private sealed class PairComparer(StringComparer comparer) : IEqualityComparer<(string A, string B)>
    {
        public bool Equals((string A, string B) x, (string A, string B) y) =>
            comparer.Equals(x.A, y.A) && comparer.Equals(x.B, y.B);

        public int GetHashCode((string A, string B) obj) =>
            HashCode.Combine(comparer.GetHashCode(obj.A), comparer.GetHashCode(obj.B));
    }

    private sealed class TripleComparer(StringComparer comparer) : IEqualityComparer<(string A, string B, string C)>
    {
        public bool Equals((string A, string B, string C) x, (string A, string B, string C) y) =>
            comparer.Equals(x.A, y.A) && comparer.Equals(x.B, y.B) && comparer.Equals(x.C, y.C);

        public int GetHashCode((string A, string B, string C) obj) =>
            HashCode.Combine(comparer.GetHashCode(obj.A), comparer.GetHashCode(obj.B), comparer.GetHashCode(obj.C));
    }
}
