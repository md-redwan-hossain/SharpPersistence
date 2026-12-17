using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Diffing;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;
using static SharpPersistence.Migrator.Dialects.SqlFormatHelper;

namespace SharpPersistence.Migrator.Cli.Translators;

internal sealed record TranslatedEfCoreMigration(string MigrationId, string SqlScript, string? DbContextName = null);

internal static partial class EfCoreMigrationTranslator
{
    private const string NpgsqlProviderName = "Npgsql.EntityFrameworkCore.PostgreSQL";
    private const string OracleProviderName = "Oracle.EntityFrameworkCore";
    private const string EfCoreMigrationBaseTypeName = "Microsoft.EntityFrameworkCore.Migrations.Migration";
    private const string EfCoreMigrationAttributeTypeName = "Microsoft.EntityFrameworkCore.Migrations.MigrationAttribute";
    private const string EfCoreMigrationBuilderTypeName = "Microsoft.EntityFrameworkCore.Migrations.MigrationBuilder";
    private const string EfCoreDbContextAttributeTypeName = "Microsoft.EntityFrameworkCore.Infrastructure.DbContextAttribute";

    [GeneratedRegex(@"\[\s*(?:[\w.]*\.)?Migration(?:Attribute)?\s*\(\s*""([^""]+)""\s*\)\s*\]", RegexOptions.CultureInvariant)]
    private static partial Regex MigrationAttrRegex();

    [GeneratedRegex(
        @"\AALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?(?:(?<schema>""(?:[^""]|"""")+""|[A-Za-z_][A-Za-z0-9_$]*)\s*\.\s*)?(?<table>""(?:[^""]|"""")+""|[A-Za-z_][A-Za-z0-9_$]*)\s+RENAME\s+CONSTRAINT\s+(?<old>""(?:[^""]|"""")+""|[A-Za-z_][A-Za-z0-9_$]*)\s+TO\s+(?<new>""(?:[^""]|"""")+""|[A-Za-z_][A-Za-z0-9_$]*)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex RenameConstraintSqlRegex();

    internal sealed record DiscoveredEfCoreMigration(
        string MigrationId,
        Type MigrationType,
        Type MigrationBaseType,
        string? DbContextName);

    internal static IReadOnlyList<DiscoveredEfCoreMigration> DiscoverCompiledMigrations(
        string efCoreMigrationsDirectory,
        IEnumerable<Assembly>? searchAssemblies = null)
    {
        if (string.IsNullOrWhiteSpace(efCoreMigrationsDirectory))
        {
            throw new ArgumentException("EF Core migrations directory path cannot be empty.", nameof(efCoreMigrationsDirectory));
        }

        if (!Directory.Exists(efCoreMigrationsDirectory))
        {
            throw new DirectoryNotFoundException($"EF Core migrations directory not found: '{efCoreMigrationsDirectory}'.");
        }

        var folderMigrationIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var csFile in Directory.EnumerateFiles(efCoreMigrationsDirectory, "*.cs", SearchOption.TopDirectoryOnly))
        {
            var text = File.ReadAllText(csFile);
            foreach (Match match in MigrationAttrRegex().Matches(text))
            {
                if (match.Success && !string.IsNullOrWhiteSpace(match.Groups[1].Value))
                {
                    folderMigrationIds.Add(match.Groups[1].Value);
                }
            }
        }

        if (folderMigrationIds.Count == 0)
        {
            return [];
        }

        var assemblies = (searchAssemblies ?? AppDomain.CurrentDomain.GetAssemblies().Where(IsCandidateMigrationAssembly))
            .Distinct()
            .ToList();
        var compiledById = new Dictionary<string, (Type MigrationType, Type MigrationBaseType)>(StringComparer.Ordinal);

        foreach (var asm in assemblies)
        {
            Type[] types;
            try
            {
                types = asm.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types.Where(t => t is not null).Cast<Type>().ToArray();
            }

            foreach (var type in types)
            {
                if (type.IsAbstract)
                {
                    continue;
                }

                var migrationBaseType = FindEfCoreMigrationBaseType(type);
                if (migrationBaseType is null)
                {
                    continue;
                }

                var migrationId = GetMigrationAttributeId(type);
                if (!string.IsNullOrWhiteSpace(migrationId) && folderMigrationIds.Contains(migrationId))
                {
                    compiledById[migrationId] = (type, migrationBaseType);
                }
            }
        }

        var missing = folderMigrationIds.Where(id => !compiledById.ContainsKey(id))
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();

        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"Found {missing.Count} EF Core migration(s) in '{efCoreMigrationsDirectory}' that are not compiled/loaded in the current process: " +
                $"{string.Join(", ", missing)}. Ensure the project containing these migrations is built and referenced.");
        }

        return compiledById
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new DiscoveredEfCoreMigration(
                kv.Key,
                kv.Value.MigrationType,
                kv.Value.MigrationBaseType,
                GetDbContextName(kv.Value.MigrationType)))
            .ToList();
    }

    public static IReadOnlyList<TranslatedEfCoreMigration> TranslateFromDirectory(
        string efCoreMigrationsDirectory,
        SqlDialect sqlDialect = SqlDialect.PostgreSql,
        OracleDbCompatibility oracleCompatibility = OracleDbCompatibility.Oracle19,
        IEnumerable<Assembly>? searchAssemblies = null)
    {
        var discovered = DiscoverCompiledMigrations(efCoreMigrationsDirectory, searchAssemblies);
        if (discovered.Count == 0)
        {
            return [];
        }

        ISqlDialectGenerator dialect = sqlDialect switch
        {
            SqlDialect.PostgreSql => new PostgresDialectGenerator(),
            SqlDialect.Oracle => new OracleDialectGenerator(oracleCompatibility),
            _ => throw new NotSupportedException($"SQL dialect '{sqlDialect}' is not supported for EF Core translation.")
        };
        var results = new List<TranslatedEfCoreMigration>(discovered.Count);

        foreach (var entry in discovered)
        {
            var migration = Activator.CreateInstance(entry.MigrationType, nonPublic: true)
                            ?? throw new InvalidOperationException($"Could not instantiate EF Core migration '{entry.MigrationType.FullName}'.");

            var providerName = sqlDialect == SqlDialect.Oracle
                ? OracleProviderName
                : NpgsqlProviderName;

            var migrationBuilderType = entry.MigrationBaseType.Assembly.GetType(EfCoreMigrationBuilderTypeName)
                ?? throw new InvalidOperationException(
                    $"Could not locate '{EfCoreMigrationBuilderTypeName}' in '{entry.MigrationBaseType.Assembly.FullName}'.");

            var builder = Activator.CreateInstance(migrationBuilderType, providerName)
                ?? throw new InvalidOperationException($"Could not instantiate '{EfCoreMigrationBuilderTypeName}'.");

            var upMethod = entry.MigrationType.GetMethod(
                "Up",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                null,
                [migrationBuilderType],
                null) ?? throw new InvalidOperationException($"Migration '{entry.MigrationId}' does not expose Up(MigrationBuilder).");

            upMethod.Invoke(migration, [builder]);

            var operations = GetEnumerable(builder, "Operations").ToList();
            var sql = TranslateOperations(entry.MigrationId, operations, dialect, sqlDialect);
            results.Add(new TranslatedEfCoreMigration(entry.MigrationId, sql, entry.DbContextName));
        }

        return results;
    }

    private static bool IsCandidateMigrationAssembly(Assembly assembly)
    {
        if (assembly.IsDynamic)
        {
            return false;
        }

        var name = assembly.GetName().Name;
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        return !name.Equals("System", StringComparison.OrdinalIgnoreCase) &&
               !name.StartsWith("System.", StringComparison.OrdinalIgnoreCase) &&
               !name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) &&
               !name.Equals("netstandard", StringComparison.OrdinalIgnoreCase) &&
               !name.Equals("mscorlib", StringComparison.OrdinalIgnoreCase);
    }

    private static Type? FindEfCoreMigrationBaseType(Type type)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (string.Equals(current.FullName, EfCoreMigrationBaseTypeName, StringComparison.Ordinal))
            {
                return current;
            }
        }

        return null;
    }

    private static string? GetDbContextName(Type type)
    {
        foreach (var attr in type.GetCustomAttributes(inherit: true))
        {
            if (string.Equals(attr.GetType().FullName, EfCoreDbContextAttributeTypeName, StringComparison.Ordinal))
            {
                return GetProp<Type>(attr, "ContextType")?.Name;
            }
        }

        return null;
    }
    private static string? GetMigrationAttributeId(Type type)
    {
        foreach (var attr in type.GetCustomAttributes(inherit: true))
        {
            if (string.Equals(attr.GetType().FullName, EfCoreMigrationAttributeTypeName, StringComparison.Ordinal))
            {
                return GetProp<string>(attr, "Id");
            }
        }

        return null;
    }

    internal static string TranslateOperations(
        string migrationId,
        IReadOnlyList<object> operations,
        ISqlDialectGenerator dialect,
        SqlDialect sqlDialect)
    {
        var wrapTx = sqlDialect == SqlDialect.PostgreSql;
        if (operations.Count == 0)
        {
            return wrapTx
                ? $"-- Translated from EF Core migration: {migrationId}{Environment.NewLine}BEGIN;{Environment.NewLine}COMMIT;{Environment.NewLine}"
                : $"-- Translated from EF Core migration: {migrationId}{Environment.NewLine}";
        }

        var body = new StringBuilder();
        var pendingSchemaOps = new List<SchemaOperation>();

        void FlushSchemaOps()
        {
            if (pendingSchemaOps.Count == 0)
            {
                return;
            }

            var generated = dialect.GenerateSql(pendingSchemaOps);
            pendingSchemaOps.Clear();
            var inner = StripTransactionWrapper(generated);
            if (!string.IsNullOrWhiteSpace(inner))
            {
                body.AppendLine(inner);
                body.AppendLine();
            }
        }

        foreach (var op in operations)
        {
            switch (op.GetType().Name)
            {
                case "EnsureSchemaOperation":
                    pendingSchemaOps.Add(new EnsureSchemaOp(GetRequiredString(op, "Name")));
                    break;

                case "CreateSequenceOperation":
                    pendingSchemaOps.Add(new CreateSequenceOp(MapSequence(
                        sqlDialect,
                        GetRequiredString(op, "Name"),
                        GetProp<string>(op, "Schema"),
                        GetProp<Type>(op, "ClrType") ?? typeof(long),
                        GetValueProp(op, "StartValue", 1L),
                        GetValueProp(op, "IncrementBy", 1),
                        GetProp<long?>(op, "MinValue"),
                        GetProp<long?>(op, "MaxValue"),
                        GetValueProp(op, "IsCyclic", false))));
                    break;

                case "AlterSequenceOperation":
                    var oldSeqObj = GetProp<object>(op, "OldSequence")!;
                    var seqName = GetRequiredString(op, "Name");
                    var seqSchema = GetProp<string>(op, "Schema");
                    var seqClrType = GetProp<Type>(op, "ClrType") ?? GetProp<Type>(oldSeqObj, "ClrType") ?? typeof(long);
                    var oldStartVal = GetValueProp(oldSeqObj, "StartValue", 1L);
                    var newStartVal = GetValueProp(op, "StartValue", oldStartVal);
                    var newSeq = MapSequence(sqlDialect, seqName, seqSchema, seqClrType, newStartVal,
                        GetValueProp(op, "IncrementBy", 1),
                        GetProp<long?>(op, "MinValue"),
                        GetProp<long?>(op, "MaxValue"),
                        GetValueProp(op, "IsCyclic", false));
                    var oldSeq = MapSequence(sqlDialect, seqName, seqSchema, seqClrType, oldStartVal,
                        GetValueProp(oldSeqObj, "IncrementBy", 1),
                        GetProp<long?>(oldSeqObj, "MinValue"),
                        GetProp<long?>(oldSeqObj, "MaxValue"),
                        GetValueProp(oldSeqObj, "IsCyclic", false));
                    pendingSchemaOps.Add(new AlterSequenceOp(oldSeq, newSeq));
                    break;

                case "DropSequenceOperation":
                    pendingSchemaOps.Add(new DropSequenceOp(GetProp<string>(op, "Schema"), GetRequiredString(op, "Name")));
                    break;

                case "CreateTableOperation":
                    var mappedTable = MapCreateTable(op, sqlDialect);
                    pendingSchemaOps.Add(new CreateTableOp(mappedTable));
                    if (!string.IsNullOrWhiteSpace(mappedTable.Comment))
                    {
                        pendingSchemaOps.Add(new SetTableCommentOp(mappedTable.Schema, mappedTable.TableName, mappedTable.Comment));
                    }

                    foreach (var col in mappedTable.Columns.Where(c => !string.IsNullOrWhiteSpace(c.Comment)))
                    {
                        pendingSchemaOps.Add(new SetColumnCommentOp(mappedTable.Schema, mappedTable.TableName, col.ColumnName, col.Comment));
                    }

                    foreach (var ck in mappedTable.CheckConstraints)
                    {
                        pendingSchemaOps.Add(new AddCheckConstraintOp(mappedTable.Schema, mappedTable.TableName, ck));
                    }

                    foreach (var fk in mappedTable.ForeignKeys)
                    {
                        pendingSchemaOps.Add(new AddForeignKeyOp(mappedTable.Schema, mappedTable.TableName, fk));
                    }

                    var ctSchema = GetProp<string>(op, "Schema");
                    var ctName = GetRequiredString(op, "Name");
                    foreach (var uc in GetEnumerable(op, "UniqueConstraints"))
                    {
                        var ucCols = GetStringArray(uc, "Columns");
                        pendingSchemaOps.Add(new CreateIndexOp(ctSchema, ctName, new IndexSchema
                        {
                            Name = GetRequiredString(uc, "Name"),
                            Keys = ucCols.Select(static c => new IndexKeySchema { ColumnName = c }).ToList(),
                            PropertyNames = [.. ucCols],
                            IsUnique = true
                        }));
                    }
                    break;

                case "DropTableOperation":
                    pendingSchemaOps.Add(new DropTableOp(GetProp<string>(op, "Schema"), GetRequiredString(op, "Name")));
                    break;

                case "RenameTableOperation":
                    var rtSchema = GetProp<string>(op, "Schema");
                    var rtName = GetRequiredString(op, "Name");
                    pendingSchemaOps.Add(new RenameTableOp(
                        rtSchema,
                        rtName,
                        GetProp<string>(op, "NewSchema") ?? rtSchema,
                        GetProp<string>(op, "NewName") ?? rtName));
                    break;

                case "AddColumnOperation":
                    pendingSchemaOps.Add(new AddColumnOp(
                        GetProp<string>(op, "Schema"),
                        GetRequiredString(op, "Table"),
                        MapColumn(op, sqlDialect)));
                    break;

                case "DropColumnOperation":
                    pendingSchemaOps.Add(new DropColumnOp(
                        GetProp<string>(op, "Schema"),
                        GetRequiredString(op, "Table"),
                        GetRequiredString(op, "Name")));
                    break;

                case "RenameColumnOperation":
                    pendingSchemaOps.Add(new RenameColumnOp(
                        GetProp<string>(op, "Schema"),
                        GetRequiredString(op, "Table"),
                        GetRequiredString(op, "Name"),
                        GetRequiredString(op, "NewName")));
                    break;

                case "AlterColumnOperation":
                    var oldCol = MapAlterOldColumn(op, sqlDialect);
                    var newCol = MapColumn(op, sqlDialect);
                    pendingSchemaOps.Add(new AlterColumnOp(
                        GetProp<string>(op, "Schema"),
                        GetRequiredString(op, "Table"),
                        oldCol,
                        newCol));
                    break;

                case "AddPrimaryKeyOperation":
                    var apkCols = GetStringArray(op, "Columns");
                    pendingSchemaOps.Add(new AddPrimaryKeyOp(
                        GetProp<string>(op, "Schema"),
                        GetRequiredString(op, "Table"),
                        new PrimaryKeySchema
                        {
                            Name = GetRequiredString(op, "Name"),
                            ColumnNames = [.. apkCols],
                            PropertyNames = [.. apkCols]
                        }));
                    break;

                case "DropPrimaryKeyOperation":
                    pendingSchemaOps.Add(new DropPrimaryKeyOp(
                        GetProp<string>(op, "Schema"),
                        GetRequiredString(op, "Table"),
                        GetRequiredString(op, "Name")));
                    break;

                case "AddForeignKeyOperation":
                    var afkCols = GetStringArray(op, "Columns");
                    var afkPrincipalCols = GetProp<string[]>(op, "PrincipalColumns") ?? afkCols;
                    pendingSchemaOps.Add(new AddForeignKeyOp(
                        GetProp<string>(op, "Schema"),
                        GetRequiredString(op, "Table"),
                        new ForeignKeySchema
                        {
                            Name = GetRequiredString(op, "Name"),
                            DependentColumns = [.. afkCols],
                            DependentProperties = [.. afkCols],
                            PrincipalSchema = GetProp<string>(op, "PrincipalSchema"),
                            PrincipalTable = GetRequiredString(op, "PrincipalTable"),
                            PrincipalColumns = [.. afkPrincipalCols],
                            PrincipalProperties = [.. afkPrincipalCols],
                            OnDelete = MapReferentialAction(GetProp<object>(op, "OnDelete"))
                        }));
                    break;

                case "DropForeignKeyOperation":
                    pendingSchemaOps.Add(new DropForeignKeyOp(
                        GetProp<string>(op, "Schema"),
                        GetRequiredString(op, "Table"),
                        GetRequiredString(op, "Name")));
                    break;

                case "CreateIndexOperation":
                    var ciCols = GetStringArray(op, "Columns");
                    var ciDesc = GetProp<bool[]>(op, "IsDescending");
                    pendingSchemaOps.Add(new CreateIndexOp(
                        GetProp<string>(op, "Schema"),
                        GetRequiredString(op, "Table"),
                        new IndexSchema
                        {
                            Name = GetRequiredString(op, "Name"),
                            Keys = ciCols.Select((c, idx) => new IndexKeySchema
                            {
                                ColumnName = c,
                                IsDescending = ciDesc is not null && (ciDesc.Length == 1 ? ciDesc[0] : idx < ciDesc.Length && ciDesc[idx])
                            }).ToList(),
                            PropertyNames = [.. ciCols],
                            IsUnique = GetValueProp(op, "IsUnique", false),
                            IsCreatedConcurrently = GetAnnotation(op, "Npgsql:CreatedConcurrently") is true,
                            FilterSql = GetProp<string>(op, "Filter"),
                            IncludedColumnNames = GetAnnotation(op, "Npgsql:IndexInclude") is IEnumerable<string> inc ? [.. inc] : null,
                            Method = GetAnnotation(op, "Npgsql:IndexMethod")?.ToString()
                        }));
                    break;

                case "DropIndexOperation":
                    pendingSchemaOps.Add(new DropIndexOp(
                        GetProp<string>(op, "Schema"),
                        GetProp<string>(op, "Table") ?? string.Empty,
                        GetRequiredString(op, "Name")));
                    break;

                case "RenameIndexOperation":
                    pendingSchemaOps.Add(new RenameIndexOp(
                        GetProp<string>(op, "Schema"),
                        GetProp<string>(op, "Table") ?? string.Empty,
                        GetRequiredString(op, "Name"),
                        GetRequiredString(op, "NewName")));
                    break;

                case "AddCheckConstraintOperation":
                    pendingSchemaOps.Add(new AddCheckConstraintOp(
                        GetProp<string>(op, "Schema"),
                        GetRequiredString(op, "Table"),
                        new CheckConstraintSchema
                        {
                            Name = GetRequiredString(op, "Name"),
                            Sql = GetRequiredString(op, "Sql")
                        }));
                    break;

                case "DropCheckConstraintOperation":
                    pendingSchemaOps.Add(new DropCheckConstraintOp(
                        GetProp<string>(op, "Schema"),
                        GetRequiredString(op, "Table"),
                        GetRequiredString(op, "Name")));
                    break;

                case "AddUniqueConstraintOperation":
                    var aucCols = GetStringArray(op, "Columns");
                    pendingSchemaOps.Add(new CreateIndexOp(
                        GetProp<string>(op, "Schema"),
                        GetRequiredString(op, "Table"),
                        new IndexSchema
                        {
                            Name = GetRequiredString(op, "Name"),
                            Keys = aucCols.Select(static c => new IndexKeySchema { ColumnName = c }).ToList(),
                            PropertyNames = [.. aucCols],
                            IsUnique = true
                        }));
                    break;

                case "DropUniqueConstraintOperation":
                    var ducSchema = GetProp<string>(op, "Schema");
                    var ducTable = GetRequiredString(op, "Table");
                    var ducName = GetRequiredString(op, "Name");
                    pendingSchemaOps.Add(new DropCheckConstraintOp(ducSchema, ducTable, ducName));
                    pendingSchemaOps.Add(new DropIndexOp(ducSchema, ducTable, ducName));
                    break;

                case "SqlOperation":
                    var rawSql = GetRequiredString(op, "Sql").Trim();
                    if (TryParseRenameConstraintOps(rawSql, sqlDialect, out var renameConstraintOps))
                    {
                        pendingSchemaOps.AddRange(renameConstraintOps);
                        break;
                    }

                    FlushSchemaOps();
                    if (!string.IsNullOrWhiteSpace(rawSql))
                    {
                        if (sqlDialect == SqlDialect.Oracle)
                        {
                            var trimmedEnd = rawSql.TrimEnd();
                            if (HasStandaloneSlashTerminator(trimmedEnd))
                            {
                                body.AppendLine(trimmedEnd);
                            }
                            else if (IsOraclePlSqlBlock(trimmedEnd))
                            {
                                body.AppendLine(trimmedEnd);
                                body.AppendLine("/");
                            }
                            else
                            {
                                body.AppendLine(trimmedEnd.EndsWith(';') ? trimmedEnd : $"{trimmedEnd};");
                            }
                        }
                        else
                        {
                            if (SqlTransactionScanner.ContainsNonOuterTransactionalControl(rawSql))
                            {
                                wrapTx = false;
                            }

                            body.AppendLine(rawSql.EndsWith(';') ? rawSql : $"{rawSql};");
                        }

                        body.AppendLine();
                    }
                    break;

                case "InsertDataOperation":
                    FlushSchemaOps();
                    AppendInsertData(body, op, sqlDialect);
                    body.AppendLine();
                    break;

                case "UpdateDataOperation":
                    FlushSchemaOps();
                    AppendUpdateData(body, op, sqlDialect);
                    body.AppendLine();
                    break;

                case "DeleteDataOperation":
                    FlushSchemaOps();
                    AppendDeleteData(body, op, sqlDialect);
                    body.AppendLine();
                    break;

                default:
                    FlushSchemaOps();
                    body.AppendLine($"-- Unsupported EF Core operation skipped: {op.GetType().Name}");
                    body.AppendLine();
                    break;
            }
        }

        FlushSchemaOps();

        var bodyText = body.ToString().TrimEnd();
        if (wrapTx && SqlTransactionScanner.ContainsNonOuterTransactionalControl(bodyText))
        {
            wrapTx = false;
        }

        var final = new StringBuilder();
        final.AppendLine($"-- Translated from EF Core migration: {migrationId}");
        if (wrapTx)
        {
            final.AppendLine("BEGIN;");
        }
        final.AppendLine();
        if (bodyText.Length > 0)
        {
            final.Append(bodyText);
            final.AppendLine();
            final.AppendLine();
        }
        if (wrapTx)
        {
            final.AppendLine("COMMIT;");
        }
        return final.ToString();
    }

    internal static bool HasStandaloneSlashTerminator(string trimmedEnd)
    {
        if (trimmedEnd.Length == 0 || trimmedEnd[^1] != '/')
        {
            return false;
        }

        var lastNewline = trimmedEnd.LastIndexOf('\n');
        var lastLine = lastNewline >= 0
            ? trimmedEnd.AsSpan(lastNewline + 1).Trim()
            : trimmedEnd.AsSpan().Trim();
        return lastLine.Length == 1 && lastLine[0] == '/';
    }

    private static bool IsOraclePlSqlBlock(string sql)
    {
        var noComments = SqlDdlPatterns.StripComments(sql).TrimStart();
        return noComments.StartsWith("DECLARE", StringComparison.OrdinalIgnoreCase) ||
               noComments.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase);
    }

    private static TableSchema MapCreateTable(object ct, SqlDialect sqlDialect)
    {
        var tableName = GetRequiredString(ct, "Name");
        var schema = GetProp<string>(ct, "Schema");
        var table = new TableSchema
        {
            EntityName = tableName,
            TableName = tableName,
            Schema = string.IsNullOrWhiteSpace(schema) ? null : schema,
            Comment = GetProp<string>(ct, "Comment")
        };

        foreach (var col in GetEnumerable(ct, "Columns"))
        {
            table.Columns.Add(MapColumn(col, sqlDialect));
        }

        var pk = GetProp<object>(ct, "PrimaryKey");
        if (pk is not null)
        {
            var pkCols = GetStringArray(pk, "Columns");
            table.PrimaryKey = new PrimaryKeySchema
            {
                Name = GetRequiredString(pk, "Name"),
                ColumnNames = [.. pkCols],
                PropertyNames = [.. pkCols]
            };
        }

        foreach (var fk in GetEnumerable(ct, "ForeignKeys"))
        {
            var fkCols = GetStringArray(fk, "Columns");
            var fkPrincipalCols = GetProp<string[]>(fk, "PrincipalColumns") ?? fkCols;
            table.ForeignKeys.Add(new ForeignKeySchema
            {
                Name = GetRequiredString(fk, "Name"),
                DependentColumns = [.. fkCols],
                DependentProperties = [.. fkCols],
                PrincipalSchema = GetProp<string>(fk, "PrincipalSchema"),
                PrincipalTable = GetRequiredString(fk, "PrincipalTable"),
                PrincipalColumns = [.. fkPrincipalCols],
                PrincipalProperties = [.. fkPrincipalCols],
                OnDelete = MapReferentialAction(GetProp<object>(fk, "OnDelete"))
            });
        }

        foreach (var ck in GetEnumerable(ct, "CheckConstraints"))
        {
            table.CheckConstraints.Add(new CheckConstraintSchema
            {
                Name = GetRequiredString(ck, "Name"),
                Sql = GetRequiredString(ck, "Sql")
            });
        }

        return table;
    }

    private static ColumnSchema MapColumn(object col, SqlDialect sqlDialect)
    {
        var (identityStrategy, identityOptions) = ExtractIdentity(col);
        var defaultValueSql = GetProp<string>(col, "DefaultValueSql");
        var defaultValue = GetProp<object>(col, "DefaultValue");

        var defaultSql = !string.IsNullOrWhiteSpace(defaultValueSql)
            ? defaultValueSql
            : (defaultValue is not null ? FormatLiteral(defaultValue, sqlDialect) : null);

        var colName = GetRequiredString(col, "Name");
        var clrType = GetProp<Type>(col, "ClrType") ?? typeof(string);
        var columnType = GetProp<string>(col, "ColumnType");
        var maxLength = GetProp<int?>(col, "MaxLength");
        var precision = GetProp<int?>(col, "Precision");
        var scale = GetProp<int?>(col, "Scale");
        var isUnicode = GetProp<bool?>(col, "IsUnicode");

        return new ColumnSchema
        {
            PropertyName = colName,
            ColumnName = colName,
            ClrTypeName = clrType.Name,
            SqlType = SqlTypeResolver.Resolve(sqlDialect, clrType, columnType, maxLength, precision, scale, isUnicode),
            IsNullable = GetValueProp(col, "IsNullable", false),
            MaxLength = maxLength,
            Precision = precision,
            Scale = scale,
            IsUnicode = isUnicode,
            DefaultValueSql = defaultSql,
            IdentityStrategy = identityStrategy,
            IdentityOptions = identityOptions,
            ComputedColumnSql = GetProp<string>(col, "ComputedColumnSql"),
            IsComputedStored = GetProp<bool?>(col, "IsStored") ?? false,
            Comment = GetProp<string>(col, "Comment"),
            IsRowVersion = GetValueProp(col, "IsRowVersion", false)
        };
    }

    private static ColumnSchema MapAlterOldColumn(object alc, SqlDialect sqlDialect)
    {
        var old = GetProp<object>(alc, "OldColumn")!;
        var (identityStrategy, identityOptions) = ExtractIdentity(old);
        var defaultValueSql = GetProp<string>(old, "DefaultValueSql");
        var defaultValue = GetProp<object>(old, "DefaultValue");

        var defaultSql = !string.IsNullOrWhiteSpace(defaultValueSql)
            ? defaultValueSql
            : (defaultValue is not null ? FormatLiteral(defaultValue, sqlDialect) : null);

        var colName = GetRequiredString(alc, "Name");
        var clrType = GetProp<Type>(old, "ClrType") ?? typeof(string);
        var columnType = GetProp<string>(old, "ColumnType");
        var maxLength = GetProp<int?>(old, "MaxLength");
        var precision = GetProp<int?>(old, "Precision");
        var scale = GetProp<int?>(old, "Scale");
        var isUnicode = GetProp<bool?>(old, "IsUnicode");

        return new ColumnSchema
        {
            PropertyName = colName,
            ColumnName = colName,
            ClrTypeName = clrType.Name,
            SqlType = SqlTypeResolver.Resolve(sqlDialect, clrType, columnType, maxLength, precision, scale, isUnicode),
            IsNullable = GetValueProp(old, "IsNullable", false),
            MaxLength = maxLength,
            Precision = precision,
            Scale = scale,
            IsUnicode = isUnicode,
            DefaultValueSql = defaultSql,
            IdentityStrategy = identityStrategy,
            IdentityOptions = identityOptions,
            ComputedColumnSql = GetProp<string>(old, "ComputedColumnSql"),
            IsComputedStored = GetProp<bool?>(old, "IsStored") ?? false,
            Comment = GetProp<string>(old, "Comment"),
            IsRowVersion = GetValueProp(old, "IsRowVersion", false)
        };
    }

    internal static (IdentityGenerationStrategy? Strategy, IdentityColumnOptions? Options) ExtractIdentity(object col)
    {
        var rawStrategy = GetAnnotation(col, "Npgsql:ValueGenerationStrategy")?.ToString()
                          ?? GetAnnotation(col, "Oracle:ValueGenerationStrategy")?.ToString()
                          ?? GetAnnotation(col, "Oracle:Identity")?.ToString()
                          ?? GetAnnotation(col, "SqlServer:Identity")?.ToString();

        IdentityGenerationStrategy? strategy = null;
        if (!string.IsNullOrWhiteSpace(rawStrategy) &&
            (rawStrategy.Contains("Identity", StringComparison.OrdinalIgnoreCase) ||
             rawStrategy.Contains("Serial", StringComparison.OrdinalIgnoreCase)))
        {
            strategy = rawStrategy.Contains("Always", StringComparison.OrdinalIgnoreCase)
                ? IdentityGenerationStrategy.Always
                : IdentityGenerationStrategy.ByDefault;
        }

        IdentityColumnOptions? options = null;
        if (GetAnnotation(col, "Npgsql:IdentityOptions")?.ToString() is { Length: > 0 } rawOptions)
        {
            var parts = rawOptions.Split(',', StringSplitOptions.TrimEntries);
            var startValue = parts.Length > 0 && long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var sv) ? sv : 1L;
            var incrementBy = parts.Length > 1 && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var inc) ? inc : 1L;
            long? minValue = parts.Length > 2 && long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var min) ? min : null;
            long? maxValue = parts.Length > 3 && long.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var max) ? max : null;
            bool? cyclic = parts.Length > 4 && bool.TryParse(parts[4], out var cyc) ? cyc : null;
            long? cache = parts.Length > 5 && long.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var c) ? c : null;

            options = new IdentityColumnOptions
            {
                StartValue = startValue,
                IncrementBy = incrementBy,
                MinValue = minValue,
                MaxValue = maxValue,
                Cyclic = cyclic,
                NumbersToCache = cache
            };
            strategy ??= IdentityGenerationStrategy.ByDefault;
        }

        return (strategy, options);
    }

    internal static SequenceSchema MapSequence(
        SqlDialect sqlDialect,
        string name,
        string? schema,
        Type clrType,
        long startValue,
        int incrementBy,
        long? minValue,
        long? maxValue,
        bool isCyclic) =>
        new()
        {
            Name = name,
            Schema = string.IsNullOrWhiteSpace(schema) ? null : schema,
            ClrTypeName = clrType.Name,
            SqlType = SqlTypeResolver.Resolve(sqlDialect, clrType, null, null, null, null, null),
            StartValue = startValue,
            IncrementBy = incrementBy,
            MinValue = minValue,
            MaxValue = maxValue,
            IsCyclic = isCyclic
        };

    internal static DbReferentialAction MapReferentialAction(object? action) =>
        action?.ToString() switch
        {
            "Restrict" => DbReferentialAction.Restrict,
            "Cascade" => DbReferentialAction.Cascade,
            "SetNull" => DbReferentialAction.SetNull,
            "SetDefault" => DbReferentialAction.SetDefault,
            _ => DbReferentialAction.NoAction
        };

    private static void AppendInsertData(StringBuilder sb, object ins, SqlDialect sqlDialect)
    {
        var values = GetProp<object?[,]>(ins, "Values");
        var columns = GetStringArray(ins, "Columns");
        if (values is null || values.GetLength(0) == 0 || columns.Length == 0)
        {
            return;
        }

        var rows = values.GetLength(0);
        var cols = columns.Length;
        var qualified = Qualify(GetProp<string>(ins, "Schema"), GetRequiredString(ins, "Table"));
        var singleLineCols = string.Join(", ", columns.Select(Quote));

        for (var r = 0; r < rows; r++)
        {
            var vals = new string[cols];
            for (var c = 0; c < cols; c++)
            {
                vals[c] = FormatLiteral(values[r, c], sqlDialect);
            }

            var singleLineVals = string.Join(", ", vals);
            var singleLine = $"INSERT INTO {qualified} ({singleLineCols}) VALUES ({singleLineVals});";

            if (cols <= 3 && singleLine.Length <= 100)
            {
                sb.AppendLine(singleLine);
            }
            else
            {
                sb.AppendLine($"INSERT INTO {qualified} (");
                for (var c = 0; c < cols; c++)
                {
                    var comma = c < cols - 1 ? "," : string.Empty;
                    sb.AppendLine($"    {Quote(columns[c])}{comma}");
                }
                sb.AppendLine(")");
                sb.AppendLine("VALUES (");
                for (var c = 0; c < cols; c++)
                {
                    var comma = c < cols - 1 ? "," : string.Empty;
                    sb.AppendLine($"    {vals[c]}{comma}");
                }
                sb.AppendLine(");");
            }
        }
    }

    private static void AppendUpdateData(StringBuilder sb, object upd, SqlDialect sqlDialect)
    {
        var values = GetProp<object?[,]>(upd, "Values");
        if (values is null || values.GetLength(0) == 0)
        {
            return;
        }

        var columns = GetStringArray(upd, "Columns");
        var keyColumns = GetStringArray(upd, "KeyColumns");
        var keyValues = GetProp<object?[,]>(upd, "KeyValues")!;
        var rows = values.GetLength(0);
        var qualified = Qualify(GetProp<string>(upd, "Schema"), GetRequiredString(upd, "Table"));

        for (var r = 0; r < rows; r++)
        {
            var sets = new string[columns.Length];
            for (var c = 0; c < columns.Length; c++)
            {
                sets[c] = $"{Quote(columns[c])} = {FormatLiteral(values[r, c], sqlDialect)}";
            }

            var wheres = new string[keyColumns.Length];
            for (var k = 0; k < keyColumns.Length; k++)
            {
                var kv = keyValues[r, k];
                wheres[k] = kv is null or DBNull
                    ? $"{Quote(keyColumns[k])} IS NULL"
                    : $"{Quote(keyColumns[k])} = {FormatLiteral(kv, sqlDialect)}";
            }

            var singleLine = $"UPDATE {qualified} SET {string.Join(", ", sets)} WHERE {string.Join(" AND ", wheres)};";
            if (sets.Length <= 2 && wheres.Length == 1 && singleLine.Length <= 100)
            {
                sb.AppendLine(singleLine);
            }
            else
            {
                sb.AppendLine($"UPDATE {qualified}");
                sb.AppendLine("SET");
                for (var c = 0; c < sets.Length; c++)
                {
                    var comma = c < sets.Length - 1 ? "," : string.Empty;
                    sb.AppendLine($"    {sets[c]}{comma}");
                }
                sb.AppendLine("WHERE");
                for (var k = 0; k < wheres.Length; k++)
                {
                    var suffix = k < wheres.Length - 1 ? " AND" : ";";
                    sb.AppendLine($"    {wheres[k]}{suffix}");
                }
            }
        }
    }

    private static void AppendDeleteData(StringBuilder sb, object del, SqlDialect sqlDialect)
    {
        var keyValues = GetProp<object?[,]>(del, "KeyValues");
        if (keyValues is null || keyValues.GetLength(0) == 0)
        {
            return;
        }

        var keyColumns = GetStringArray(del, "KeyColumns");
        var rows = keyValues.GetLength(0);
        var qualified = Qualify(GetProp<string>(del, "Schema"), GetRequiredString(del, "Table"));

        for (var r = 0; r < rows; r++)
        {
            var wheres = new string[keyColumns.Length];
            for (var k = 0; k < keyColumns.Length; k++)
            {
                var kv = keyValues[r, k];
                wheres[k] = kv is null or DBNull
                    ? $"{Quote(keyColumns[k])} IS NULL"
                    : $"{Quote(keyColumns[k])} = {FormatLiteral(kv, sqlDialect)}";
            }

            var singleLine = $"DELETE FROM {qualified} WHERE {string.Join(" AND ", wheres)};";
            if (wheres.Length == 1 && singleLine.Length <= 100)
            {
                sb.AppendLine(singleLine);
            }
            else
            {
                sb.AppendLine($"DELETE FROM {qualified}");
                sb.AppendLine("WHERE");
                for (var k = 0; k < wheres.Length; k++)
                {
                    var suffix = k < wheres.Length - 1 ? " AND" : ";";
                    sb.AppendLine($"    {wheres[k]}{suffix}");
                }
            }
        }
    }

    private static T? GetProp<T>(object instance, string propertyName)
    {
        var value = instance.GetType().GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public)?.GetValue(instance);
        return value is T typed ? typed : default;
    }

    private static T GetValueProp<T>(object instance, string propertyName, T fallback) where T : struct
    {
        var value = instance.GetType().GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public)?.GetValue(instance);
        return value is T typed ? typed : fallback;
    }

    private static string GetRequiredString(object instance, string propertyName) =>
        GetProp<string>(instance, propertyName) ?? string.Empty;

    private static string[] GetStringArray(object instance, string propertyName) =>
        GetProp<string[]>(instance, propertyName) ?? [];

    private static IEnumerable<object> GetEnumerable(object instance, string propertyName)
    {
        var value = instance.GetType().GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public)?.GetValue(instance);
        if (value is not IEnumerable enumerable)
        {
            return [];
        }

        var list = new List<object>();
        foreach (var item in enumerable)
        {
            if (item is not null)
            {
                list.Add(item);
            }
        }
        return list;
    }

    internal static object? GetAnnotation(object annotatable, string name)
    {
        var type = annotatable.GetType();
        var indexer = type.GetProperty("Item", BindingFlags.Instance | BindingFlags.Public, null, null, [typeof(string)], null);
        if (indexer is not null)
        {
            return indexer.GetValue(annotatable, [name]);
        }

        var findMethod = type.GetMethod("FindAnnotation", BindingFlags.Instance | BindingFlags.Public, null, [typeof(string)], null);
        if (findMethod is null)
        {
            foreach (var iface in type.GetInterfaces())
            {
                findMethod = iface.GetMethod("FindAnnotation", BindingFlags.Instance | BindingFlags.Public, null, [typeof(string)], null);
                if (findMethod is not null)
                {
                    break;
                }
            }
        }

        var annotation = findMethod?.Invoke(annotatable, [name]);
        return annotation?.GetType().GetProperty("Value", BindingFlags.Instance | BindingFlags.Public)?.GetValue(annotation);
    }

    internal static string FormatLiteral(object? value, SqlDialect sqlDialect)
    {
        if (value is null || value is DBNull) return "NULL";
        return value switch
        {
            bool b => sqlDialect == SqlDialect.Oracle
                ? (b ? "1" : "0")
                : (b ? "true" : "false"),
            byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal
                => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "0",
            Guid g => sqlDialect == SqlDialect.Oracle
                ? $"HEXTORAW('{Convert.ToHexString(g.ToByteArray())}')"
                : $"'{g:D}'",
            DateTimeOffset dto => sqlDialect == SqlDialect.Oracle
                ? $"TIMESTAMP '{dto.ToUniversalTime():yyyy-MM-dd HH:mm:ss.ffffff} +00:00'"
                : $"'{dto.ToUniversalTime():yyyy-MM-dd HH:mm:ss.ffffff+00:00}'",
            DateTime dt => sqlDialect == SqlDialect.Oracle
                ? $"TIMESTAMP '{dt:yyyy-MM-dd HH:mm:ss.ffffff}'"
                : $"'{dt:yyyy-MM-dd HH:mm:ss.ffffff}'",
            DateOnly d => sqlDialect == SqlDialect.Oracle
                ? $"DATE '{d:yyyy-MM-dd}'"
                : $"'{d:yyyy-MM-dd}'",
            TimeOnly t => $"'{t:HH:mm:ss.ffffff}'",
            byte[] bytes => sqlDialect == SqlDialect.Oracle
                ? $"HEXTORAW('{Convert.ToHexString(bytes)}')"
                : $"'\\x{Convert.ToHexStringLower(bytes)}'",
            Enum e => Enum.Format(e.GetType(), e, "D"),
            _ => $"'{value.ToString()!.Replace("'", "''")}'"
        };
    }

    private static string StripTransactionWrapper(string sql)
    {
        var lines = sql.Replace("\r\n", "\n").Split('\n').ToList();
        if (lines.Count > 0 && lines[0].Trim().Equals("BEGIN;", StringComparison.OrdinalIgnoreCase))
        {
            lines.RemoveAt(0);
        }

        for (var i = lines.Count - 1; i >= 0; i--)
        {
            var trimmed = lines[i].Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                continue;
            }

            if (trimmed.Equals("COMMIT;", StringComparison.OrdinalIgnoreCase))
            {
                lines.RemoveAt(i);
            }
            break;
        }

        return string.Join(Environment.NewLine, lines).Trim();
    }

    private static bool TryParseRenameConstraintOps(
        string rawSql,
        SqlDialect dialect,
        out List<RenameConstraintOp> ops)
    {
        ops = [];
        if (string.IsNullOrWhiteSpace(rawSql) ||
            rawSql.Contains('\'') ||
            rawSql.Contains("$$", StringComparison.Ordinal))
        {
            return false;
        }

        var start = 0;
        var inDoubleQuotes = false;
        for (var i = 0; i <= rawSql.Length; i++)
        {
            if (i < rawSql.Length)
            {
                var c = rawSql[i];
                if (inDoubleQuotes)
                {
                    if (c == '"')
                    {
                        if (i + 1 < rawSql.Length && rawSql[i + 1] == '"')
                        {
                            i++;
                        }
                        else
                        {
                            inDoubleQuotes = false;
                        }
                    }

                    continue;
                }

                if (c == '"')
                {
                    inDoubleQuotes = true;
                    continue;
                }

                if (c != ';')
                {
                    continue;
                }
            }

            var segment = rawSql.AsSpan(start, i - start).Trim();
            start = i + 1;
            if (segment.IsEmpty)
            {
                continue;
            }

            var match = RenameConstraintSqlRegex().Match(segment.ToString());
            if (!match.Success)
            {
                ops.Clear();
                return false;
            }

            var schemaGroup = match.Groups["schema"];
            var schema = schemaGroup.Success ? NormalizeSqlIdentifier(schemaGroup.Value, dialect) : null;
            var table = NormalizeSqlIdentifier(match.Groups["table"].Value, dialect);
            var oldName = NormalizeSqlIdentifier(match.Groups["old"].Value, dialect);
            var newName = NormalizeSqlIdentifier(match.Groups["new"].Value, dialect);
            ops.Add(new RenameConstraintOp(schema, table, oldName, newName));
        }

        return !inDoubleQuotes && ops.Count > 0;
    }

    private static string NormalizeSqlIdentifier(string rawIdentifier, SqlDialect dialect)
    {
        if (rawIdentifier.Length >= 2 && rawIdentifier[0] == '"' && rawIdentifier[^1] == '"')
        {
            return rawIdentifier[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal);
        }

        return dialect == SqlDialect.Oracle
            ? rawIdentifier.ToUpperInvariant()
            : rawIdentifier.ToLowerInvariant();
    }
}
