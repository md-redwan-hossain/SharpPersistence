using System.Text.RegularExpressions;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Services;

internal static class SqlPermissionRequirementExtractor
{
    public static DatabasePermissionRequirements Create(
        DbMigratorOptions options,
        IMigrationDialect dialect,
        bool historyTableExists)
    {
        var defaultSchema = dialect.NormalizeSchemaName(null);
        var historySchema = string.IsNullOrWhiteSpace(options.HistorySchema)
            ? defaultSchema
            : dialect.NormalizeSchemaName(options.HistorySchema);

        var req = new DatabasePermissionRequirements
        {
            HistorySchema = string.IsNullOrWhiteSpace(historySchema) ? null : historySchema,
            HistoryTableName = DbMigratorConsts.HistoryTableName,
            RequiresHistoryTableCreation = !historyTableExists
        };

        if (!historyTableExists)
        {
            AddSchema(req.TableCreateSchemas, historySchema);
            AddSchema(req.SchemasTouched, historySchema);
            if (!string.IsNullOrWhiteSpace(options.HistorySchema))
            {
                req.SchemasToCreate.Add(historySchema);
            }
        }

        return req;
    }

    public static DatabasePermissionRequirements Extract(
        IEnumerable<string> scriptBodies,
        DbMigratorOptions options,
        IMigrationDialect dialect,
        bool historyTableExists)
    {
        var req = Create(options, dialect, historyTableExists);
        foreach (var rawSql in scriptBodies)
        {
            AddScript(req, rawSql, dialect);
        }

        return req;
    }

    public static void AddScript(DatabasePermissionRequirements req, string rawSql, IMigrationDialect dialect)
    {
        if (string.IsNullOrWhiteSpace(rawSql))
        {
            return;
        }

        var defaultSchema = dialect.NormalizeSchemaName(null);
        var split = dialect.TryStripOuterTransaction(rawSql, out var innerSql)
            ? dialect.SplitScriptStatements(innerSql)
            : dialect.SplitScriptStatements(rawSql);

        foreach (var stmt in SqlDdlPatterns.EnumerateSanitizedStatements(split))
        {
            AnalyzeStatement(stmt, defaultSchema, dialect.Dialect, req);
        }
    }

    private static void AnalyzeStatement(string stmt, string defaultSchema, SqlDialect dialect, DatabasePermissionRequirements req)
    {
        var isOracle = dialect == SqlDialect.Oracle;
        var isPostgres = dialect == SqlDialect.PostgreSql;

        if (isPostgres && stmt.Contains("SCHEMA", StringComparison.OrdinalIgnoreCase))
        {
            foreach (Match m in SqlDdlPatterns.CreateSchema().Matches(stmt))
            {
                var schema = SqlDdlPatterns.FirstNonEmpty(m, 1, 2);
                if (!string.IsNullOrWhiteSpace(schema))
                {
                    req.SchemasToCreate.Add(schema);
                    req.SchemasTouched.Add(schema);
                }
            }
        }

        string? dependentSchema = null;
        if (stmt.Contains("TABLE", StringComparison.OrdinalIgnoreCase))
        {
            var hasGeneratedIdentity = isOracle &&
                stmt.Contains("IDENTITY", StringComparison.OrdinalIgnoreCase) &&
                SqlDdlPatterns.GeneratedIdentity().IsMatch(stmt);

            foreach (Match m in SqlDdlPatterns.CreateTable().Matches(stmt))
            {
                var (schema, _) = SqlDdlPatterns.ParseQualified(m, 1, defaultSchema);
                dependentSchema = schema;
                AddSchema(req.TableCreateSchemas, schema);
                AddSchema(req.SchemasTouched, schema);
                if (hasGeneratedIdentity)
                {
                    AddSchema(req.SequenceCreateSchemas, schema);
                }
            }

            foreach (Match m in SqlDdlPatterns.AlterTable().Matches(stmt))
            {
                var (schema, name) = SqlDdlPatterns.ParseQualified(m, 1, defaultSchema);
                dependentSchema = schema;
                req.TableAlters.Add(new QualifiedObjectName(schema, name));
                AddSchema(req.SchemasTouched, schema);
                if (hasGeneratedIdentity)
                {
                    AddSchema(req.SequenceCreateSchemas, schema);
                    AddSchema(req.SequenceAlterSchemas, schema);
                }
            }

            foreach (Match m in SqlDdlPatterns.DropTable().Matches(stmt))
            {
                var (schema, name) = SqlDdlPatterns.ParseQualified(m, 1, defaultSchema);
                req.TableDrops.Add(new QualifiedObjectName(schema, name));
                AddSchema(req.SchemasTouched, schema);
            }
        }

        if (stmt.Contains("SEQUENCE", StringComparison.OrdinalIgnoreCase))
        {
            foreach (Match m in SqlDdlPatterns.CreateSequence().Matches(stmt))
            {
                var (schema, _) = SqlDdlPatterns.ParseQualified(m, 1, defaultSchema);
                AddSchema(req.SequenceCreateSchemas, schema);
                AddSchema(req.SchemasTouched, schema);
            }

            foreach (Match m in SqlDdlPatterns.AlterSequence().Matches(stmt))
            {
                var (schema, _) = SqlDdlPatterns.ParseQualified(m, 1, defaultSchema);
                AddSchema(req.SequenceAlterSchemas, schema);
                AddSchema(req.SchemasTouched, schema);
            }

            foreach (Match m in SqlDdlPatterns.DropSequence().Matches(stmt))
            {
                var (schema, _) = SqlDdlPatterns.ParseQualified(m, 1, defaultSchema);
                AddSchema(req.SequenceDropSchemas, schema);
                AddSchema(req.SchemasTouched, schema);
            }
        }

        if (stmt.Contains("INDEX", StringComparison.OrdinalIgnoreCase))
        {
            foreach (Match m in SqlDdlPatterns.CreateIndex().Matches(stmt))
            {
                var (schema, table) = SqlDdlPatterns.ParseQualified(m, 5, defaultSchema);
                req.IndexCreateTables.Add(new QualifiedObjectName(schema, table));
                AddSchema(req.SchemasTouched, schema);
            }

            foreach (Match m in SqlDdlPatterns.DropIndex().Matches(stmt))
            {
                var (schema, _) = SqlDdlPatterns.ParseQualified(m, 1, defaultSchema);
                AddSchema(req.IndexDropSchemas, schema);
                AddSchema(req.SchemasTouched, schema);
            }
        }

        if (stmt.Contains("TYPE", StringComparison.OrdinalIgnoreCase))
        {
            foreach (Match m in SqlDdlPatterns.TypeDdl().Matches(stmt))
            {
                var verb = m.Groups[1].Value;
                var (schema, _) = SqlDdlPatterns.ParseQualified(m, 2, defaultSchema);
                AddSchema(req.TypeSchemas, schema);
                AddSchema(req.SchemasTouched, schema);
                if (verb.Equals("CREATE", StringComparison.OrdinalIgnoreCase))
                {
                    AddSchema(req.TypeCreateSchemas, schema);
                }
                else if (verb.Equals("ALTER", StringComparison.OrdinalIgnoreCase))
                {
                    AddSchema(req.TypeAlterSchemas, schema);
                }
                else if (verb.Equals("DROP", StringComparison.OrdinalIgnoreCase))
                {
                    AddSchema(req.TypeDropSchemas, schema);
                }
            }
        }

        if (stmt.Contains("VIEW", StringComparison.OrdinalIgnoreCase))
        {
            foreach (Match m in SqlDdlPatterns.ViewDdl().Matches(stmt))
            {
                var verb = m.Groups[1].Value;
                var (schema, _) = SqlDdlPatterns.ParseQualified(m, 2, defaultSchema);
                AddSchema(req.SchemasTouched, schema);
                if (verb.Equals("CREATE", StringComparison.OrdinalIgnoreCase))
                {
                    AddSchema(req.ViewCreateSchemas, schema);
                }
                else if (verb.Equals("DROP", StringComparison.OrdinalIgnoreCase))
                {
                    AddSchema(req.ViewDropSchemas, schema);
                }
            }
        }

        if (stmt.Contains("PROCEDURE", StringComparison.OrdinalIgnoreCase) ||
            stmt.Contains("FUNCTION", StringComparison.OrdinalIgnoreCase) ||
            stmt.Contains("PACKAGE", StringComparison.OrdinalIgnoreCase))
        {
            foreach (Match m in SqlDdlPatterns.ProcedureDdl().Matches(stmt))
            {
                var verb = m.Groups[1].Value;
                var (schema, _) = SqlDdlPatterns.ParseQualified(m, 2, defaultSchema);
                AddSchema(req.SchemasTouched, schema);
                if (verb.Equals("CREATE", StringComparison.OrdinalIgnoreCase))
                {
                    AddSchema(req.ProcedureCreateSchemas, schema);
                }
                else if (verb.Equals("ALTER", StringComparison.OrdinalIgnoreCase))
                {
                    AddSchema(req.ProcedureAlterSchemas, schema);
                }
                else if (verb.Equals("DROP", StringComparison.OrdinalIgnoreCase))
                {
                    AddSchema(req.ProcedureDropSchemas, schema);
                }
            }
        }

        if (isOracle && stmt.Contains("TRIGGER", StringComparison.OrdinalIgnoreCase))
        {
            foreach (Match m in SqlDdlPatterns.TriggerDdl().Matches(stmt))
            {
                var verb = m.Groups[1].Value;
                var (schema, _) = SqlDdlPatterns.ParseQualified(m, 2, defaultSchema);
                AddSchema(req.SchemasTouched, schema);
                if (verb.Equals("CREATE", StringComparison.OrdinalIgnoreCase))
                {
                    AddSchema(req.TriggerCreateSchemas, schema);
                }
                else if (verb.Equals("ALTER", StringComparison.OrdinalIgnoreCase))
                {
                    AddSchema(req.TriggerAlterSchemas, schema);
                }
                else if (verb.Equals("DROP", StringComparison.OrdinalIgnoreCase))
                {
                    AddSchema(req.TriggerDropSchemas, schema);
                }
            }
        }

        if (isOracle && stmt.Contains("SYNONYM", StringComparison.OrdinalIgnoreCase))
        {
            foreach (Match m in SqlDdlPatterns.SynonymDdl().Matches(stmt))
            {
                var verb = m.Groups[1].Value;
                var (schema, _) = SqlDdlPatterns.ParseQualified(m, 2, defaultSchema);
                AddSchema(req.SchemasTouched, schema);
                if (verb.Equals("CREATE", StringComparison.OrdinalIgnoreCase))
                {
                    AddSchema(req.SynonymCreateSchemas, schema);
                }
                else if (verb.Equals("DROP", StringComparison.OrdinalIgnoreCase))
                {
                    AddSchema(req.SynonymDropSchemas, schema);
                }
            }
        }

        if (stmt.Contains("INSERT", StringComparison.OrdinalIgnoreCase))
        {
            foreach (Match m in SqlDdlPatterns.InsertDml().Matches(stmt))
            {
                var (schema, name) = SqlDdlPatterns.ParseQualified(m, 1, defaultSchema);
                AddSchema(req.DmlInsertSchemas, schema);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    req.DmlInsertTables.Add(new QualifiedObjectName(schema, name));
                }
                AddSchema(req.SchemasTouched, schema);
            }
        }

        if (stmt.Contains("UPDATE", StringComparison.OrdinalIgnoreCase))
        {
            foreach (Match m in SqlDdlPatterns.UpdateDml().Matches(stmt))
            {
                var (schema, name) = SqlDdlPatterns.ParseQualified(m, 1, defaultSchema);
                AddSchema(req.DmlUpdateSchemas, schema);
                AddSchema(req.DmlSelectSchemas, schema);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    req.DmlUpdateTables.Add(new QualifiedObjectName(schema, name));
                }
                AddSchema(req.SchemasTouched, schema);
            }
        }

        if (stmt.Contains("DELETE", StringComparison.OrdinalIgnoreCase))
        {
            foreach (Match m in SqlDdlPatterns.DeleteDml().Matches(stmt))
            {
                var (schema, name) = SqlDdlPatterns.ParseQualified(m, 1, defaultSchema);
                AddSchema(req.DmlDeleteSchemas, schema);
                AddSchema(req.DmlSelectSchemas, schema);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    req.DmlDeleteTables.Add(new QualifiedObjectName(schema, name));
                }
                AddSchema(req.SchemasTouched, schema);
            }
        }

        if (stmt.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase))
        {
            foreach (Match m in SqlDdlPatterns.TruncateTable().Matches(stmt))
            {
                var (schema, name) = SqlDdlPatterns.ParseQualified(m, 1, defaultSchema);
                AddSchema(req.DmlDeleteSchemas, schema);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    var qualified = new QualifiedObjectName(schema, name);
                    req.TableDrops.Add(qualified);
                    req.DmlDeleteTables.Add(qualified);
                }
                AddSchema(req.SchemasTouched, schema);
            }
        }

        if (stmt.Contains("MERGE", StringComparison.OrdinalIgnoreCase))
        {
            var hasDeleteClause = stmt.Contains("DELETE", StringComparison.OrdinalIgnoreCase) &&
                SqlDdlPatterns.MergeDeleteClause().IsMatch(stmt);
            foreach (Match m in SqlDdlPatterns.MergeDml().Matches(stmt))
            {
                var (schema, name) = SqlDdlPatterns.ParseQualified(m, 1, defaultSchema);
                AddSchema(req.DmlInsertSchemas, schema);
                AddSchema(req.DmlUpdateSchemas, schema);
                AddSchema(req.DmlSelectSchemas, schema);
                if (hasDeleteClause)
                {
                    AddSchema(req.DmlDeleteSchemas, schema);
                }
                if (!string.IsNullOrWhiteSpace(name))
                {
                    var qualified = new QualifiedObjectName(schema, name);
                    req.DmlInsertTables.Add(qualified);
                    req.DmlUpdateTables.Add(qualified);
                    if (hasDeleteClause)
                    {
                        req.DmlDeleteTables.Add(qualified);
                    }
                }
                AddSchema(req.SchemasTouched, schema);
            }
        }

        if (isPostgres && stmt.Contains("EXTENSION", StringComparison.OrdinalIgnoreCase))
        {
            foreach (Match m in SqlDdlPatterns.CreateExtension().Matches(stmt))
            {
                var extName = SqlDdlPatterns.FirstNonEmpty(m, 1, 2);
                if (!string.IsNullOrWhiteSpace(extName))
                {
                    req.Extensions.Add(extName);
                }

                var extSchema = SqlDdlPatterns.FirstNonEmpty(m, 3, 4);
                if (!string.IsNullOrWhiteSpace(extSchema))
                {
                    AddSchema(req.SchemasTouched, extSchema);
                }
            }

            foreach (Match m in SqlDdlPatterns.DropExtension().Matches(stmt))
            {
                var extName = SqlDdlPatterns.FirstNonEmpty(m, 1, 2);
                if (!string.IsNullOrWhiteSpace(extName))
                {
                    req.Extensions.Add(extName);
                }
            }
        }

        if (stmt.Contains("REFERENCES", StringComparison.OrdinalIgnoreCase))
        {
            foreach (Match m in SqlDdlPatterns.ForeignKeyReference().Matches(stmt))
            {
                var constraintName = SqlDdlPatterns.FirstNonEmpty(m, 1, 2);
                var (prinSchema, prinTable) = SqlDdlPatterns.ParseQualified(m, 3, defaultSchema);
                if (!string.IsNullOrWhiteSpace(prinTable))
                {
                    req.ForeignKeyReferences.Add(new ForeignKeyReferenceRequirement(
                        dependentSchema,
                        prinSchema,
                        prinTable,
                        string.IsNullOrWhiteSpace(constraintName) ? null : constraintName));
                    AddSchema(req.SchemasTouched, prinSchema);
                }
            }
        }

        if (isOracle && stmt.Contains("GRANT", StringComparison.OrdinalIgnoreCase))
        {
            foreach (Match m in SqlDdlPatterns.GrantObjectPrivilege().Matches(stmt))
            {
                var rawPrivs = m.Groups[1].Value;
                var (objSchema, objName) = SqlDdlPatterns.ParseQualified(m, 2, defaultSchema);
                var grantee = SqlDdlPatterns.FirstNonEmpty(m, 6, 7);
                if (string.IsNullOrWhiteSpace(objName) || string.IsNullOrWhiteSpace(grantee))
                {
                    continue;
                }

                foreach (var rawPriv in rawPrivs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!string.IsNullOrWhiteSpace(rawPriv))
                    {
                        req.ObjectGrants.Add(new ObjectGrantRequirement(
                            objSchema,
                            objName,
                            grantee,
                            rawPriv.ToUpperInvariant()));
                    }
                }

                AddSchema(req.SchemasTouched, objSchema);
            }
        }

        if (stmt.Contains("TABLESPACE", StringComparison.OrdinalIgnoreCase))
        {
            foreach (Match m in SqlDdlPatterns.Tablespace().Matches(stmt))
            {
                var ts = SqlDdlPatterns.FirstNonEmpty(m, 1, 2);
                if (!string.IsNullOrWhiteSpace(ts))
                {
                    req.Tablespaces.Add(ts);
                }
            }
        }
    }

    private static void AddSchema(HashSet<string> set, string? schema) =>
        set.Add(schema ?? string.Empty);
}
