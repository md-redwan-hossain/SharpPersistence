using SharpPersistence.Enums;
using SharpPersistence.Migrator.Services;
using System.Globalization;
using System.Text;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Diffing;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;
using static SharpPersistence.Migrator.Dialects.SqlFormatHelper;

namespace SharpPersistence.Migrator.Dialects;

internal sealed class OracleDialectGenerator : ISqlDialectGenerator
{
    private readonly OracleDbCompatibility _compatibility;
    private readonly bool _emitReferenceGrants;

    public OracleDialectGenerator(
        OracleDbCompatibility compatibility = OracleDbCompatibility.Oracle19,
        bool emitReferenceGrants = true)
    {
        _compatibility = compatibility;
        _emitReferenceGrants = emitReferenceGrants;
    }

    private bool SupportsIfExists => _compatibility >= OracleDbCompatibility.Oracle23;

    public string GenerateSql(IReadOnlyList<SchemaOperation> ops) =>
        GenerateSql(ops, leadingComments: null);

    public string GenerateSql(
        IReadOnlyList<SchemaOperation> ops,
        IReadOnlyDictionary<SchemaOperation, string>? leadingComments)
    {
        if (ops.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        HashSet<(string PrincipalSchema, string PrincipalTable, string Grantee)>? emittedReferenceGrants = null;

        foreach (var op in ops)
        {
            if (leadingComments is not null && leadingComments.TryGetValue(op, out var comment) && !string.IsNullOrWhiteSpace(comment))
            {
                sb.AppendLine(comment);
            }

            switch (op)
            {
                case EnsureExtensionOp or AlterExtensionSchemaOp or DropExtensionOp or CreateEnumOp or AddEnumValueOp or DropEnumOp
                    or AddExclusionConstraintOp or DropExclusionConstraintOp
                    or SetTableLoggedOp or SetTableTablespaceOp or AlterTableStorageParametersOp
                    or SetIndexTablespaceOp or AlterIndexStorageParametersOp:
                    throw new NotSupportedException($"Operation '{op.GetType().Name}' is PostgreSQL-specific and not supported on Oracle.");

                case EnsureSchemaOp s:
                    sb.AppendLine($"-- Oracle schemas map to database users; ensure user {Quote(s.SchemaName)} exists.");
                    sb.AppendLine();
                    break;

                case CreateSequenceOp cs:
                    AppendCreateSequence(sb, cs.Sequence);
                    sb.AppendLine();
                    break;

                case AlterSequenceOp alts:
                    AppendAlterSequence(sb, alts);
                    sb.AppendLine();
                    break;

                case DropSequenceOp ds:
                    if (SupportsIfExists)
                    {
                        sb.AppendLine($"DROP SEQUENCE IF EXISTS {Qualify(ds.Schema, ds.Name)};");
                    }
                    else
                    {
                        AppendCatalogGuardedDdl(
                            sb,
                            BuildSequenceExistsQuery(ds.Schema, ds.Name),
                            executeWhenExists: true,
                            $"DROP SEQUENCE {Qualify(ds.Schema, ds.Name)}");
                    }
                    sb.AppendLine();
                    break;

                case CreateTableOp c:
                    AppendCreateTable(sb, c.Table);
                    sb.AppendLine();
                    break;

                case DropTableOp d:
                    if (SupportsIfExists)
                    {
                        sb.AppendLine($"DROP TABLE IF EXISTS {Qualify(d.Schema, d.TableName)};");
                    }
                    else
                    {
                        AppendCatalogGuardedDdl(
                            sb,
                            BuildTableExistsQuery(d.Schema, d.TableName),
                            executeWhenExists: true,
                            $"DROP TABLE {Qualify(d.Schema, d.TableName)}");
                    }
                    sb.AppendLine();
                    break;

                case RenameTableOp rt:
                    if (!string.Equals(
                            string.IsNullOrWhiteSpace(rt.OldSchema) ? string.Empty : rt.OldSchema.Trim(),
                            string.IsNullOrWhiteSpace(rt.NewSchema) ? string.Empty : rt.NewSchema.Trim(),
                            StringComparison.OrdinalIgnoreCase))
                    {
                        throw new NotSupportedException(
                            $"Oracle does not support moving table '{rt.OldTableName}' across schemas ('{rt.OldSchema}' -> '{rt.NewSchema}') via ALTER TABLE RENAME.");
                    }

                    AppendCatalogGuardedRename(
                        sb,
                        BuildTableExistsQuery(rt.OldSchema, rt.OldTableName),
                        BuildTableExistsQuery(rt.NewSchema, rt.NewTableName),
                        $"ALTER TABLE {Qualify(rt.OldSchema, rt.OldTableName)} RENAME TO {Quote(rt.NewTableName)}");
                    sb.AppendLine();
                    break;

                case DropIndexOp di:
                    if (di.IsConcurrent)
                    {
                        throw new NotSupportedException("DROP INDEX CONCURRENTLY is a PostgreSQL-only feature and is not supported on Oracle.");
                    }
                    if (SupportsIfExists)
                    {
                        sb.AppendLine($"DROP INDEX IF EXISTS {Qualify(di.Schema, di.Name)};");
                    }
                    else
                    {
                        AppendCatalogGuardedDdl(
                            sb,
                            BuildIndexExistsQuery(di.Schema, di.Name),
                            executeWhenExists: true,
                            $"DROP INDEX {Qualify(di.Schema, di.Name)}");
                    }
                    sb.AppendLine();
                    break;

                case RenameIndexOp ri:
                    AppendCatalogGuardedRename(
                        sb,
                        BuildIndexExistsQuery(ri.Schema, ri.OldName),
                        BuildIndexExistsQuery(ri.Schema, ri.NewName),
                        $"ALTER INDEX {Qualify(ri.Schema, ri.OldName)} RENAME TO {Quote(ri.NewName)}");
                    sb.AppendLine();
                    break;

                case CreateIndexOp ci:
                    AppendCreateIndex(sb, ci);
                    sb.AppendLine();
                    break;

                case SetTableCommentOp stc:
                    sb.AppendLine($"COMMENT ON TABLE {Qualify(stc.Schema, stc.TableName)} IS '{EscapeLiteral(stc.Comment ?? string.Empty)}';");
                    sb.AppendLine();
                    break;

                case SetColumnCommentOp scc:
                    sb.AppendLine($"COMMENT ON COLUMN {Qualify(scc.Schema, scc.TableName)}.{Quote(scc.ColumnName)} IS '{EscapeLiteral(scc.Comment ?? string.Empty)}';");
                    sb.AppendLine();
                    break;

                case DropPrimaryKeyOp dpk:
                    AppendDropConstraint(sb, dpk.Schema, dpk.TableName, dpk.Name);
                    sb.AppendLine();
                    break;

                case AddPrimaryKeyOp apk:
                    var pkCols = string.Join(", ", apk.PrimaryKey.ColumnNames.Select(Quote));
                    AppendCatalogGuardedDdl(
                        sb,
                        BuildConstraintExistsQuery(apk.Schema, apk.TableName, apk.PrimaryKey.Name),
                        executeWhenExists: false,
                        $"ALTER TABLE {Qualify(apk.Schema, apk.TableName)} ADD CONSTRAINT {Quote(apk.PrimaryKey.Name)} PRIMARY KEY ({pkCols})");
                    sb.AppendLine();
                    break;

                case DropCheckConstraintOp dck:
                    AppendDropConstraint(sb, dck.Schema, dck.TableName, dck.Name);
                    sb.AppendLine();
                    break;

                case AddCheckConstraintOp ack:
                    var ckNoValidate = ack.Constraint.IsNotValid ? " ENABLE NOVALIDATE" : string.Empty;
                    AppendCatalogGuardedDdl(
                        sb,
                        BuildConstraintExistsQuery(ack.Schema, ack.TableName, ack.Constraint.Name),
                        executeWhenExists: false,
                        $"ALTER TABLE {Qualify(ack.Schema, ack.TableName)} ADD CONSTRAINT {Quote(ack.Constraint.Name)} CHECK ({ack.Constraint.Sql}){ckNoValidate}");
                    sb.AppendLine();
                    break;

                case DropForeignKeyOp dfk:
                    AppendDropConstraint(sb, dfk.Schema, dfk.TableName, dfk.Name);
                    sb.AppendLine();
                    break;

                case AddForeignKeyOp afk:
                    AppendAddForeignKey(sb, afk, ref emittedReferenceGrants);
                    sb.AppendLine();
                    break;

                case ValidateConstraintOp vc:
                    AppendCatalogGuardedDdl(
                        sb,
                        BuildUnvalidatedConstraintExistsQuery(vc.Schema, vc.TableName, vc.ConstraintName),
                        executeWhenExists: true,
                        $"ALTER TABLE {Qualify(vc.Schema, vc.TableName)} MODIFY CONSTRAINT {Quote(vc.ConstraintName)} ENABLE VALIDATE");
                    sb.AppendLine();
                    break;

                case RenameConstraintOp rc:
                    AppendCatalogGuardedRename(
                        sb,
                        BuildConstraintExistsQuery(rc.Schema, rc.TableName, rc.OldName),
                        BuildConstraintExistsQuery(rc.Schema, rc.TableName, rc.NewName),
                        $"ALTER TABLE {Qualify(rc.Schema, rc.TableName)} RENAME CONSTRAINT {Quote(rc.OldName)} TO {Quote(rc.NewName)}");
                    sb.AppendLine();
                    break;

                case AddColumnOp ac:
                    AppendAddColumn(sb, ac);
                    sb.AppendLine();
                    break;

                case DropColumnOp dc:
                    AppendCatalogGuardedDdl(
                        sb,
                        BuildColumnExistsQuery(dc.Schema, dc.TableName, dc.ColumnName),
                        executeWhenExists: true,
                        $"ALTER TABLE {Qualify(dc.Schema, dc.TableName)} DROP COLUMN {Quote(dc.ColumnName)}");
                    sb.AppendLine();
                    break;

                case RenameColumnOp rnc:
                    AppendCatalogGuardedRename(
                        sb,
                        BuildColumnExistsQuery(rnc.Schema, rnc.TableName, rnc.OldName),
                        BuildColumnExistsQuery(rnc.Schema, rnc.TableName, rnc.NewName),
                        $"ALTER TABLE {Qualify(rnc.Schema, rnc.TableName)} RENAME COLUMN {Quote(rnc.OldName)} TO {Quote(rnc.NewName)}");
                    sb.AppendLine();
                    break;

                case AlterColumnOp alc:
                    AppendAlterColumn(sb, alc);
                    sb.AppendLine();
                    break;
            }
        }

        return sb.ToString();
    }

    private void AppendCreateSequence(StringBuilder sb, SequenceSchema seq)
    {
        var opts = new List<string>
        {
            $"START WITH {seq.StartValue.ToString(CultureInfo.InvariantCulture)}",
            $"INCREMENT BY {seq.IncrementBy.ToString(CultureInfo.InvariantCulture)}"
        };
        if (seq.MinValue.HasValue)
        {
            opts.Add($"MINVALUE {seq.MinValue.Value.ToString(CultureInfo.InvariantCulture)}");
        }
        if (seq.MaxValue.HasValue)
        {
            opts.Add($"MAXVALUE {seq.MaxValue.Value.ToString(CultureInfo.InvariantCulture)}");
        }
        opts.Add(seq.IsCyclic ? "CYCLE" : "NOCYCLE");

        var optsSql = string.Join(" ", opts);
        if (SupportsIfExists)
        {
            sb.AppendLine($"CREATE SEQUENCE IF NOT EXISTS {Qualify(seq.Schema, seq.Name)} {optsSql};");
        }
        else
        {
            AppendCatalogGuardedDdl(
                sb,
                BuildSequenceExistsQuery(seq.Schema, seq.Name),
                executeWhenExists: false,
                $"CREATE SEQUENCE {Qualify(seq.Schema, seq.Name)} {optsSql}");
        }
    }

    private static void AppendAlterSequence(StringBuilder sb, AlterSequenceOp op)
    {
        var parts = new List<string>();
        if (op.OldSeq.IncrementBy != op.NewSeq.IncrementBy)
        {
            parts.Add($"INCREMENT BY {op.NewSeq.IncrementBy.ToString(CultureInfo.InvariantCulture)}");
        }
        if (op.OldSeq.MinValue != op.NewSeq.MinValue)
        {
            parts.Add(op.NewSeq.MinValue.HasValue
                ? $"MINVALUE {op.NewSeq.MinValue.Value.ToString(CultureInfo.InvariantCulture)}"
                : "NOMINVALUE");
        }
        if (op.OldSeq.MaxValue != op.NewSeq.MaxValue)
        {
            parts.Add(op.NewSeq.MaxValue.HasValue
                ? $"MAXVALUE {op.NewSeq.MaxValue.Value.ToString(CultureInfo.InvariantCulture)}"
                : "NOMAXVALUE");
        }
        if (op.OldSeq.IsCyclic != op.NewSeq.IsCyclic)
        {
            parts.Add(op.NewSeq.IsCyclic ? "CYCLE" : "NOCYCLE");
        }

        if (parts.Count > 0)
        {
            AppendCatalogGuardedDdl(
                sb,
                BuildSequenceExistsQuery(op.NewSeq.Schema, op.NewSeq.Name),
                executeWhenExists: true,
                $"ALTER SEQUENCE {Qualify(op.NewSeq.Schema, op.NewSeq.Name)} {string.Join(" ", parts)}");
        }
    }

    private void AppendCreateTable(StringBuilder sb, TableSchema table)
    {
        var ddl = new StringBuilder();
        var ifNotExists = SupportsIfExists ? "IF NOT EXISTS " : string.Empty;
        ddl.AppendLine($"CREATE TABLE {ifNotExists}{Qualify(table.Schema, table.TableName)} (");

        var lines = new List<string>();
        foreach (var col in table.Columns.Where(c => !c.IsSystemColumn))
        {
            lines.Add($"    {FormatColumnDefinition(col, table.TableName)}");
        }

        if (table.PrimaryKey is not null && table.PrimaryKey.ColumnNames.Count > 0)
        {
            var pkCols = string.Join(", ", table.PrimaryKey.ColumnNames.Select(Quote));
            lines.Add($"    CONSTRAINT {Quote(table.PrimaryKey.Name)} PRIMARY KEY ({pkCols})");
        }

        for (var i = 0; i < lines.Count; i++)
        {
            var comma = i < lines.Count - 1 ? "," : string.Empty;
            ddl.AppendLine($"{lines[i]}{comma}");
        }

        ddl.Append(")");

        if (SupportsIfExists)
        {
            sb.AppendLine($"{ddl};");
        }
        else
        {
            AppendCatalogGuardedDdl(
                sb,
                BuildTableExistsQuery(table.Schema, table.TableName),
                executeWhenExists: false,
                ddl.ToString());
        }
    }

    private void AppendAddColumn(StringBuilder sb, AddColumnOp ac)
    {
        var colDef = FormatColumnDefinition(ac.Column, ac.TableName);
        AppendCatalogGuardedDdl(
            sb,
            BuildColumnExistsQuery(ac.Schema, ac.TableName, ac.Column.ColumnName),
            executeWhenExists: false,
            $"ALTER TABLE {Qualify(ac.Schema, ac.TableName)} ADD ({colDef})");
    }

    private void AppendAlterColumn(StringBuilder sb, AlterColumnOp alc)
    {
        var table = Qualify(alc.Schema, alc.TableName);
        var col = Quote(alc.NewCol.ColumnName);

        var oldComputed = string.IsNullOrWhiteSpace(alc.OldCol.ComputedColumnSql) ? null : alc.OldCol.ComputedColumnSql;
        var newComputed = string.IsNullOrWhiteSpace(alc.NewCol.ComputedColumnSql) ? null : alc.NewCol.ComputedColumnSql;

        if (!string.Equals(oldComputed, newComputed, StringComparison.Ordinal))
        {
            var dropGuardQuery = (oldComputed is not null, newComputed is not null) switch
            {
                (true, false) => BuildVirtualColumnExistsQuery(alc.Schema, alc.TableName, alc.NewCol.ColumnName, isVirtual: true),
                (false, true) => BuildVirtualColumnExistsQuery(alc.Schema, alc.TableName, alc.NewCol.ColumnName, isVirtual: false),
                _ => BuildColumnExistsQuery(alc.Schema, alc.TableName, alc.NewCol.ColumnName)
            };

            AppendCatalogGuardedDdl(
                sb,
                dropGuardQuery,
                executeWhenExists: true,
                $"ALTER TABLE {table} DROP COLUMN {col}");

            AppendCatalogGuardedDdl(
                sb,
                BuildColumnExistsQuery(alc.Schema, alc.TableName, alc.NewCol.ColumnName),
                executeWhenExists: false,
                $"ALTER TABLE {table} ADD ({FormatColumnDefinition(alc.NewCol, alc.TableName)})");

            return;
        }

        var dropIdentity = alc.OldCol.IsIdentity && !alc.NewCol.IsIdentity;
        var addIdentity = !alc.OldCol.IsIdentity && alc.NewCol.IsIdentity;
        var modifyIdentity = alc.OldCol.IsIdentity && alc.NewCol.IsIdentity
                             && (alc.OldCol.IdentityStrategy != alc.NewCol.IdentityStrategy
                                 || !Equals(alc.OldCol.IdentityOptions, alc.NewCol.IdentityOptions));

        if (dropIdentity)
        {
            AppendCatalogGuardedDdl(
                sb,
                BuildIdentityColumnExistsQuery(alc.Schema, alc.TableName, alc.NewCol.ColumnName),
                executeWhenExists: true,
                $"ALTER TABLE {table} MODIFY ({col} DROP IDENTITY)");
        }

        if (addIdentity)
        {
            throw new NotSupportedException(
                $"Oracle does not support adding IDENTITY to existing column '{alc.NewCol.ColumnName}' via ALTER TABLE MODIFY. Recreate the table or add a new identity column instead.");
        }

        if (modifyIdentity)
        {
            var startValueChanged = (alc.OldCol.IdentityOptions?.StartValue ?? 1) != (alc.NewCol.IdentityOptions?.StartValue ?? 1);
            AppendCatalogGuardedDdl(
                sb,
                BuildIdentityColumnExistsQuery(alc.Schema, alc.TableName, alc.NewCol.ColumnName),
                executeWhenExists: true,
                $"ALTER TABLE {table} MODIFY ({col} {FormatOracleIdentityClause(alc.NewCol, includeStartWith: startValueChanged, oldOptions: alc.OldCol.IdentityOptions)})");
        }

        var typeChanged = !string.Equals(alc.OldCol.SqlType, alc.NewCol.SqlType, StringComparison.OrdinalIgnoreCase);
        var defaultChanged = !string.Equals(alc.OldCol.DefaultValueSql, alc.NewCol.DefaultValueSql, StringComparison.Ordinal);
        var hasNewDefault = !string.IsNullOrWhiteSpace(alc.NewCol.DefaultValueSql);
        var applyDefaultChange = !alc.NewCol.IsIdentity && !addIdentity && defaultChanged;
        var defaultClause = applyDefaultChange
            ? (hasNewDefault
                ? $"DEFAULT {NormalizeOracleDefault(alc.NewCol.DefaultValueSql!, alc.NewCol.SqlType)}"
                : "DEFAULT NULL")
            : string.Empty;

        if (typeChanged)
        {
            if (applyDefaultChange)
            {
                var modifyTypeAndDefault = $"ALTER TABLE {table} MODIFY ({col} {alc.NewCol.SqlType} {defaultClause})";
                var modifyDefaultOnly = $"ALTER TABLE {table} MODIFY ({col} {defaultClause})";
                var needsClob = NeedsClobChunking(modifyTypeAndDefault) || NeedsClobChunking(modifyDefaultOnly);
                sb.AppendLine("DECLARE");
                sb.AppendLine("    v_cnt NUMBER := 0;");
                if (needsClob)
                {
                    sb.AppendLine("    v_sql CLOB;");
                }

                sb.AppendLine("BEGIN");
                sb.AppendLine($"    {BuildColumnTypeDiffersQuery(alc.Schema, alc.TableName, alc.NewCol.ColumnName, alc.NewCol.SqlType)}");
                sb.AppendLine("    IF v_cnt > 0 THEN");
                AppendExecuteImmediate(sb, modifyTypeAndDefault, "        ", NeedsClobChunking(modifyTypeAndDefault));
                sb.AppendLine("    ELSE");
                sb.AppendLine($"        {BuildColumnExistsQuery(alc.Schema, alc.TableName, alc.NewCol.ColumnName)}");
                sb.AppendLine("        IF v_cnt > 0 THEN");
                AppendExecuteImmediate(sb, modifyDefaultOnly, "            ", NeedsClobChunking(modifyDefaultOnly));
                sb.AppendLine("        END IF;");
                sb.AppendLine("    END IF;");
                sb.AppendLine("END;");
                sb.AppendLine("/");
            }
            else
            {
                AppendCatalogGuardedDdl(
                    sb,
                    BuildColumnTypeDiffersQuery(alc.Schema, alc.TableName, alc.NewCol.ColumnName, alc.NewCol.SqlType),
                    executeWhenExists: true,
                    $"ALTER TABLE {table} MODIFY ({col} {alc.NewCol.SqlType})");
            }
        }
        else if (applyDefaultChange)
        {
            AppendCatalogGuardedDdl(
                sb,
                BuildColumnExistsQuery(alc.Schema, alc.TableName, alc.NewCol.ColumnName),
                executeWhenExists: true,
                $"ALTER TABLE {table} MODIFY ({col} {defaultClause})");
        }

        if (alc.OldCol.IsNullable != alc.NewCol.IsNullable)
        {
            if (alc.NewCol.IsNullable && alc.OldCol.IsNotValid)
            {
                var nnName = NamingFormatter.FormatNotNullConstraintName(alc.TableName, alc.NewCol.ColumnName, SqlDialect.Oracle);
                var isSchemaQualified = !string.IsNullOrWhiteSpace(alc.Schema);
                var viewPrefix = isSchemaQualified ? "ALL" : "USER";
                var ownerJoin = isSchemaQualified ? "cc.OWNER = c.OWNER AND " : string.Empty;
                var ownerWhere = isSchemaQualified ? $"c.OWNER = '{EscapeLiteral(alc.Schema!)}'\n                      AND " : string.Empty;
                sb.AppendLine("DECLARE");
                sb.AppendLine("    v_cnt NUMBER := 0;");
                sb.AppendLine("BEGIN");
                sb.AppendLine($"    {BuildColumnNullabilityQuery(alc.Schema, alc.TableName, alc.NewCol.ColumnName, "N")}");
                sb.AppendLine("    IF v_cnt > 0 THEN");
                sb.AppendLine($"        EXECUTE IMMEDIATE 'ALTER TABLE {EscapeLiteral(table)} MODIFY ({EscapeLiteral(col)} NULL)';");
                sb.AppendLine("    END IF;");
                sb.AppendLine($$"""
                        FOR r IN (
                            SELECT c.CONSTRAINT_NAME, c.SEARCH_CONDITION
                            FROM {{viewPrefix}}_CONSTRAINTS c
                            JOIN {{viewPrefix}}_CONS_COLUMNS cc ON {{ownerJoin}}cc.CONSTRAINT_NAME = c.CONSTRAINT_NAME AND cc.TABLE_NAME = c.TABLE_NAME
                            WHERE {{ownerWhere}}c.TABLE_NAME = '{{EscapeLiteral(alc.TableName)}}'
                              AND cc.COLUMN_NAME = '{{EscapeLiteral(alc.NewCol.ColumnName)}}'
                              AND c.CONSTRAINT_TYPE = 'C'
                              AND (c.CONSTRAINT_NAME = '{{EscapeLiteral(nnName)}}' OR c.CONSTRAINT_NAME LIKE 'NN\_%' ESCAPE '\')
                        ) LOOP
                            IF r.CONSTRAINT_NAME = '{{EscapeLiteral(nnName)}}' OR UPPER(TRIM(r.SEARCH_CONDITION)) LIKE '%IS NOT NULL' THEN
                                EXECUTE IMMEDIATE 'ALTER TABLE {{EscapeLiteral(table)}} DROP CONSTRAINT "' || REPLACE(r.CONSTRAINT_NAME, '"', '""') || '"';
                            END IF;
                        END LOOP;
                """);
                sb.AppendLine("END;");
                sb.AppendLine("/");
            }
            else if (!alc.NewCol.IsNullable && alc.NewCol.IsNotValid)
            {
                var nnName = NamingFormatter.FormatNotNullConstraintName(alc.TableName, alc.NewCol.ColumnName, SqlDialect.Oracle);
                AppendCatalogGuardedDdl(
                    sb,
                    BuildConstraintExistsQuery(alc.Schema, alc.TableName, nnName),
                    executeWhenExists: false,
                    $"ALTER TABLE {table} MODIFY ({col} CONSTRAINT {Quote(nnName)} NOT NULL ENABLE NOVALIDATE)");
            }
            else
            {
                var expectedCurrentNullable = alc.NewCol.IsNullable ? "N" : "Y";
                var nullClause = alc.NewCol.IsNullable ? "NULL" : "NOT NULL";
                var nullStmt = $"ALTER TABLE {table} MODIFY ({col} {nullClause})";

                AppendCatalogGuardedDdl(
                    sb,
                    BuildColumnNullabilityQuery(alc.Schema, alc.TableName, alc.NewCol.ColumnName, expectedCurrentNullable),
                    executeWhenExists: true,
                    nullStmt);
            }
        }
        else if (!alc.OldCol.IsNullable && !alc.NewCol.IsNullable && alc.OldCol.IsNotValid && !alc.NewCol.IsNotValid)
        {
            var nnName = NamingFormatter.FormatNotNullConstraintName(alc.TableName, alc.NewCol.ColumnName, SqlDialect.Oracle);
            var isSchemaQualified = !string.IsNullOrWhiteSpace(alc.Schema);
            var viewPrefix = isSchemaQualified ? "ALL" : "USER";
            var ownerJoin = isSchemaQualified ? "cc.OWNER = c.OWNER AND " : string.Empty;
            var ownerWhere = isSchemaQualified ? $"c.OWNER = '{EscapeLiteral(alc.Schema!)}'\n                  AND " : string.Empty;

            sb.AppendLine("DECLARE");
            sb.AppendLine("    v_cnt NUMBER := 0;");
            sb.AppendLine("BEGIN");
            sb.AppendLine($"    {BuildUnvalidatedConstraintExistsQuery(alc.Schema, alc.TableName, nnName)}");
            sb.AppendLine("    IF v_cnt > 0 THEN");
            sb.AppendLine($"        EXECUTE IMMEDIATE 'ALTER TABLE {EscapeLiteral(table)} MODIFY CONSTRAINT {EscapeLiteral(Quote(nnName))} ENABLE VALIDATE';");
            sb.AppendLine("    ELSE");
            sb.AppendLine($$"""
                        FOR r IN (
                            SELECT c.CONSTRAINT_NAME
                            FROM {{viewPrefix}}_CONSTRAINTS c
                            JOIN {{viewPrefix}}_CONS_COLUMNS cc ON {{ownerJoin}}cc.CONSTRAINT_NAME = c.CONSTRAINT_NAME AND cc.TABLE_NAME = c.TABLE_NAME
                            WHERE {{ownerWhere}}c.TABLE_NAME = '{{EscapeLiteral(alc.TableName)}}'
                              AND cc.COLUMN_NAME = '{{EscapeLiteral(alc.NewCol.ColumnName)}}'
                              AND c.CONSTRAINT_TYPE = 'C'
                              AND c.CONSTRAINT_NAME LIKE 'NN\_%' ESCAPE '\'
                              AND c.VALIDATED <> 'VALIDATED'
                        ) LOOP
                            EXECUTE IMMEDIATE 'ALTER TABLE {{EscapeLiteral(table)}} MODIFY CONSTRAINT "' || REPLACE(r.CONSTRAINT_NAME, '"', '""') || '" ENABLE VALIDATE';
                        END LOOP;
                """);
            sb.AppendLine("    END IF;");
            sb.AppendLine("END;");
            sb.AppendLine("/");
        }
    }

    private void AppendAddForeignKey(
        StringBuilder sb,
        AddForeignKeyOp afk,
        ref HashSet<(string PrincipalSchema, string PrincipalTable, string Grantee)>? emittedReferenceGrants)
    {
        if (_emitReferenceGrants)
        {
            var prinTable = afk.ForeignKey.PrincipalTable.Trim();
            if (!string.IsNullOrWhiteSpace(afk.ForeignKey.PrincipalSchema))
            {
                var prinSchema = afk.ForeignKey.PrincipalSchema.Trim();

                if (!string.IsNullOrWhiteSpace(afk.Schema))
                {
                    var depSchema = afk.Schema.Trim();
                    if (!string.Equals(depSchema, prinSchema, StringComparison.OrdinalIgnoreCase))
                    {
                        var grantKey = (
                            prinSchema.ToUpperInvariant(),
                            prinTable.ToUpperInvariant(),
                            depSchema.ToUpperInvariant());

                        emittedReferenceGrants ??= [];
                        if (emittedReferenceGrants.Add(grantKey))
                        {
                            AppendCatalogGuardedDdl(
                                sb,
                                BuildReferencePrivilegeExistsQuery(depSchema, prinSchema, prinTable),
                                executeWhenExists: false,
                                $"GRANT REFERENCES ON {Qualify(prinSchema, prinTable)} TO {Quote(depSchema)}");
                            sb.AppendLine();
                        }
                    }
                }
                else
                {
                    var grantKey = (
                        prinSchema.ToUpperInvariant(),
                        prinTable.ToUpperInvariant(),
                        string.Empty);

                    emittedReferenceGrants ??= [];
                    if (emittedReferenceGrants.Add(grantKey))
                    {
                        AppendCurrentUserReferenceGrant(sb, prinSchema, prinTable);
                        sb.AppendLine();
                    }
                }
            }
            else if (!string.IsNullOrWhiteSpace(afk.Schema))
            {
                var depSchema = afk.Schema.Trim();
                var grantKey = (
                    string.Empty,
                    prinTable.ToUpperInvariant(),
                    depSchema.ToUpperInvariant());

                emittedReferenceGrants ??= [];
                if (emittedReferenceGrants.Add(grantKey))
                {
                    AppendCurrentUserTableReferenceGrant(sb, prinTable, depSchema);
                    sb.AppendLine();
                }
            }
        }

        var clause = FormatForeignKeyClause(afk.ForeignKey);
        AppendCatalogGuardedDdl(
            sb,
            BuildConstraintExistsQuery(afk.Schema, afk.TableName, afk.ForeignKey.Name),
            executeWhenExists: false,
            $"ALTER TABLE {Qualify(afk.Schema, afk.TableName)} ADD {clause}");
    }

    private static string BuildReferencePrivilegeExistsQuery(string grantee, string principalSchema, string principalTable) =>
        $"SELECT COUNT(*) INTO v_cnt FROM ALL_TAB_PRIVS WHERE GRANTEE = '{EscapeLiteral(grantee)}' AND TABLE_SCHEMA = '{EscapeLiteral(principalSchema)}' AND TABLE_NAME = '{EscapeLiteral(principalTable)}' AND PRIVILEGE = 'REFERENCES';";

    private static void AppendCurrentUserReferenceGrant(StringBuilder sb, string principalSchema, string principalTable)
    {
        var escapedPrinSchema = EscapeLiteral(principalSchema);
        var escapedPrinTable = EscapeLiteral(principalTable);
        var escapedTarget = EscapeLiteral(Qualify(principalSchema, principalTable));
        sb.AppendLine("DECLARE");
        sb.AppendLine("    v_cnt NUMBER := 0;");
        sb.AppendLine("BEGIN");
        sb.AppendLine($"    IF USER <> '{escapedPrinSchema}' THEN");
        sb.AppendLine($"        SELECT COUNT(*) INTO v_cnt FROM ALL_TAB_PRIVS WHERE GRANTEE = USER AND TABLE_SCHEMA = '{escapedPrinSchema}' AND TABLE_NAME = '{escapedPrinTable}' AND PRIVILEGE = 'REFERENCES';");
        sb.AppendLine("        IF v_cnt = 0 THEN");
        sb.AppendLine($"            EXECUTE IMMEDIATE 'GRANT REFERENCES ON {escapedTarget} TO \"' || REPLACE(USER, '\"', '\"\"') || '\"';");
        sb.AppendLine("        END IF;");
        sb.AppendLine("    END IF;");
        sb.AppendLine("END;");
        sb.AppendLine("/");
    }

    private static void AppendCurrentUserTableReferenceGrant(StringBuilder sb, string principalTable, string granteeSchema)
    {
        var escapedPrinTable = EscapeLiteral(principalTable);
        var escapedGrantee = EscapeLiteral(granteeSchema);
        var escapedGrantTarget = EscapeLiteral(Quote(principalTable));
        var escapedGranteeIdent = EscapeLiteral(Quote(granteeSchema));
        sb.AppendLine("DECLARE");
        sb.AppendLine("    v_cnt NUMBER := 0;");
        sb.AppendLine("BEGIN");
        sb.AppendLine($"    IF USER <> '{escapedGrantee}' THEN");
        sb.AppendLine($"        SELECT COUNT(*) INTO v_cnt FROM ALL_TAB_PRIVS WHERE GRANTEE = '{escapedGrantee}' AND TABLE_SCHEMA = USER AND TABLE_NAME = '{escapedPrinTable}' AND PRIVILEGE = 'REFERENCES';");
        sb.AppendLine("        IF v_cnt = 0 THEN");
        sb.AppendLine($"            EXECUTE IMMEDIATE 'GRANT REFERENCES ON {escapedGrantTarget} TO {escapedGranteeIdent}';");
        sb.AppendLine("        END IF;");
        sb.AppendLine("    END IF;");
        sb.AppendLine("END;");
        sb.AppendLine("/");
    }

    private void AppendCreateIndex(StringBuilder sb, CreateIndexOp ci)
    {
        if (ci.Index.IsCreatedConcurrently)
        {
            throw new NotSupportedException($"CREATE INDEX CONCURRENTLY on index '{ci.Index.Name}' is PostgreSQL-specific and not supported on Oracle.");
        }

        if (ci.Index.AreNullsDistinct == false)
        {
            throw new NotSupportedException($"NULLS NOT DISTINCT on index '{ci.Index.Name}' is PostgreSQL-specific and not supported on Oracle.");
        }

        if (!string.IsNullOrWhiteSpace(ci.Index.FilterSql))
        {
            throw new NotSupportedException(
                $"Filtered partial index '{ci.Index.Name}' (HasFilter) is not supported in Oracle CREATE INDEX DDL. " +
                "Use HasFunctionalIndex(...) with Case().When(...).Then(...).ElseNull() instead.");
        }

        if (ci.Index.IncludedColumnNames is { Count: > 0 })
        {
            throw new NotSupportedException($"Included non-key columns on index '{ci.Index.Name}' (IncludeProperties) are not supported on Oracle.");
        }

        var unique = ci.Index.IsUnique ? "UNIQUE " : string.Empty;
        var cols = string.Join(", ", ci.Index.Keys.Select(key =>
        {
            var keyExpr = key.IsExpression ? key.ExpressionSql! : Quote(key.ColumnName!);
            return key.IsDescending ? $"{keyExpr} DESC" : keyExpr;
        }));

        var ifNotExists = SupportsIfExists ? "IF NOT EXISTS " : string.Empty;
        var indexName = Qualify(ci.Schema, ci.Index.Name);
        var stmt = $"CREATE {unique}INDEX {ifNotExists}{indexName} ON {Qualify(ci.Schema, ci.TableName)} ({cols})";

        if (SupportsIfExists)
        {
            sb.AppendLine($"{stmt};");
        }
        else
        {
            AppendCatalogGuardedDdl(
                sb,
                BuildIndexExistsQuery(ci.Schema, ci.Index.Name),
                executeWhenExists: false,
                stmt);
        }
    }

    private static void AppendDropConstraint(StringBuilder sb, string? schema, string tableName, string constraintName)
    {
        AppendCatalogGuardedDdl(
            sb,
            BuildConstraintExistsQuery(schema, tableName, constraintName),
            executeWhenExists: true,
            $"ALTER TABLE {Qualify(schema, tableName)} DROP CONSTRAINT {Quote(constraintName)}");
    }

    private static string BuildTableExistsQuery(string? schema, string tableName) =>
        string.IsNullOrWhiteSpace(schema)
            ? $"SELECT COUNT(*) INTO v_cnt FROM USER_TABLES WHERE TABLE_NAME = '{EscapeLiteral(tableName)}';"
            : $"SELECT COUNT(*) INTO v_cnt FROM ALL_TABLES WHERE OWNER = '{EscapeLiteral(schema)}' AND TABLE_NAME = '{EscapeLiteral(tableName)}';";

    private static string BuildColumnExistsQuery(string? schema, string tableName, string columnName) =>
        string.IsNullOrWhiteSpace(schema)
            ? $"SELECT COUNT(*) INTO v_cnt FROM USER_TAB_COLUMNS WHERE TABLE_NAME = '{EscapeLiteral(tableName)}' AND COLUMN_NAME = '{EscapeLiteral(columnName)}';"
            : $"SELECT COUNT(*) INTO v_cnt FROM ALL_TAB_COLUMNS WHERE OWNER = '{EscapeLiteral(schema)}' AND TABLE_NAME = '{EscapeLiteral(tableName)}' AND COLUMN_NAME = '{EscapeLiteral(columnName)}';";

    private static string BuildVirtualColumnExistsQuery(string? schema, string tableName, string columnName, bool isVirtual)
    {
        var flag = isVirtual ? "YES" : "NO";
        return string.IsNullOrWhiteSpace(schema)
            ? $"SELECT COUNT(*) INTO v_cnt FROM USER_TAB_COLS WHERE TABLE_NAME = '{EscapeLiteral(tableName)}' AND COLUMN_NAME = '{EscapeLiteral(columnName)}' AND VIRTUAL_COLUMN = '{flag}';"
            : $"SELECT COUNT(*) INTO v_cnt FROM ALL_TAB_COLS WHERE OWNER = '{EscapeLiteral(schema)}' AND TABLE_NAME = '{EscapeLiteral(tableName)}' AND COLUMN_NAME = '{EscapeLiteral(columnName)}' AND VIRTUAL_COLUMN = '{flag}';";
    }

    private static string BuildUnvalidatedConstraintExistsQuery(string? schema, string tableName, string constraintName) =>
        string.IsNullOrWhiteSpace(schema)
            ? $"SELECT COUNT(*) INTO v_cnt FROM USER_CONSTRAINTS WHERE TABLE_NAME = '{EscapeLiteral(tableName)}' AND CONSTRAINT_NAME = '{EscapeLiteral(constraintName)}' AND VALIDATED <> 'VALIDATED';"
            : $"SELECT COUNT(*) INTO v_cnt FROM ALL_CONSTRAINTS WHERE OWNER = '{EscapeLiteral(schema)}' AND TABLE_NAME = '{EscapeLiteral(tableName)}' AND CONSTRAINT_NAME = '{EscapeLiteral(constraintName)}' AND VALIDATED <> 'VALIDATED';";

    private static string BuildConstraintExistsQuery(string? schema, string tableName, string constraintName) =>
        string.IsNullOrWhiteSpace(schema)
            ? $"SELECT COUNT(*) INTO v_cnt FROM USER_CONSTRAINTS WHERE TABLE_NAME = '{EscapeLiteral(tableName)}' AND CONSTRAINT_NAME = '{EscapeLiteral(constraintName)}';"
            : $"SELECT COUNT(*) INTO v_cnt FROM ALL_CONSTRAINTS WHERE OWNER = '{EscapeLiteral(schema)}' AND TABLE_NAME = '{EscapeLiteral(tableName)}' AND CONSTRAINT_NAME = '{EscapeLiteral(constraintName)}';";

    private static string BuildIndexExistsQuery(string? schema, string indexName) =>
        string.IsNullOrWhiteSpace(schema)
            ? $"SELECT COUNT(*) INTO v_cnt FROM USER_INDEXES WHERE INDEX_NAME = '{EscapeLiteral(indexName)}';"
            : $"SELECT COUNT(*) INTO v_cnt FROM ALL_INDEXES WHERE OWNER = '{EscapeLiteral(schema)}' AND INDEX_NAME = '{EscapeLiteral(indexName)}';";

    private static string BuildSequenceExistsQuery(string? schema, string sequenceName) =>
        string.IsNullOrWhiteSpace(schema)
            ? $"SELECT COUNT(*) INTO v_cnt FROM USER_SEQUENCES WHERE SEQUENCE_NAME = '{EscapeLiteral(sequenceName)}';"
            : $"SELECT COUNT(*) INTO v_cnt FROM ALL_SEQUENCES WHERE SEQUENCE_OWNER = '{EscapeLiteral(schema)}' AND SEQUENCE_NAME = '{EscapeLiteral(sequenceName)}';";

    private static string BuildIdentityColumnExistsQuery(string? schema, string tableName, string columnName) =>
        string.IsNullOrWhiteSpace(schema)
            ? $"SELECT COUNT(*) INTO v_cnt FROM USER_TAB_IDENTITY_COLS WHERE TABLE_NAME = '{EscapeLiteral(tableName)}' AND COLUMN_NAME = '{EscapeLiteral(columnName)}';"
            : $"SELECT COUNT(*) INTO v_cnt FROM ALL_TAB_IDENTITY_COLS WHERE OWNER = '{EscapeLiteral(schema)}' AND TABLE_NAME = '{EscapeLiteral(tableName)}' AND COLUMN_NAME = '{EscapeLiteral(columnName)}';";

    private static string BuildColumnNullabilityQuery(string? schema, string tableName, string columnName, string expectedNullable) =>
        string.IsNullOrWhiteSpace(schema)
            ? $"SELECT COUNT(*) INTO v_cnt FROM USER_TAB_COLUMNS WHERE TABLE_NAME = '{EscapeLiteral(tableName)}' AND COLUMN_NAME = '{EscapeLiteral(columnName)}' AND NULLABLE = '{expectedNullable}';"
            : $"SELECT COUNT(*) INTO v_cnt FROM ALL_TAB_COLUMNS WHERE OWNER = '{EscapeLiteral(schema)}' AND TABLE_NAME = '{EscapeLiteral(tableName)}' AND COLUMN_NAME = '{EscapeLiteral(columnName)}' AND NULLABLE = '{expectedNullable}';";

    private static string BuildColumnTypeDiffersQuery(string? schema, string tableName, string columnName, string targetSqlType)
    {
        var matchPredicate = BuildOracleTypeMatchPredicate(targetSqlType);
        return string.IsNullOrWhiteSpace(schema)
            ? $"SELECT COUNT(*) INTO v_cnt FROM USER_TAB_COLUMNS WHERE TABLE_NAME = '{EscapeLiteral(tableName)}' AND COLUMN_NAME = '{EscapeLiteral(columnName)}' AND NOT ({matchPredicate});"
            : $"SELECT COUNT(*) INTO v_cnt FROM ALL_TAB_COLUMNS WHERE OWNER = '{EscapeLiteral(schema)}' AND TABLE_NAME = '{EscapeLiteral(tableName)}' AND COLUMN_NAME = '{EscapeLiteral(columnName)}' AND NOT ({matchPredicate});";
    }

    private static string BuildOracleTypeMatchPredicate(string targetSqlType)
    {
        var upper = (targetSqlType ?? string.Empty).Trim().ToUpperInvariant();
        if (TryParseOracleTypeArgs(upper, out var baseType, out var arg1, out var arg2, out var lengthUnit))
        {
            if (baseType == "VARCHAR")
            {
                baseType = "VARCHAR2";
            }

            if (baseType is "VARCHAR2" or "NVARCHAR2" or "CHAR" or "NCHAR")
            {
                if (lengthUnit == "BYTE")
                {
                    return $"DATA_TYPE = '{baseType}' AND DATA_LENGTH = {arg1} AND CHAR_USED = 'B'";
                }

                if (lengthUnit == "CHAR")
                {
                    return $"DATA_TYPE = '{baseType}' AND CHAR_LENGTH = {arg1} AND CHAR_USED = 'C'";
                }

                return $"DATA_TYPE = '{baseType}' AND CHAR_LENGTH = {arg1}";
            }

            if (baseType == "RAW")
            {
                return $"DATA_TYPE = 'RAW' AND DATA_LENGTH = {arg1}";
            }

            if (baseType == "FLOAT")
            {
                return $"DATA_TYPE = 'FLOAT' AND NVL(DATA_PRECISION, 126) = {arg1}";
            }

            if (baseType is "NUMBER" or "DECIMAL" or "NUMERIC" or "DEC")
            {
                var scale = arg2 ?? 0;
                if (arg1 == 38 && scale == 0)
                {
                    return "DATA_TYPE = 'NUMBER' AND ((NVL(DATA_PRECISION, -1) = 38 AND NVL(DATA_SCALE, 0) = 0) OR (DATA_PRECISION IS NULL AND DATA_SCALE = 0))";
                }

                return $"DATA_TYPE = 'NUMBER' AND NVL(DATA_PRECISION, -1) = {arg1} AND NVL(DATA_SCALE, 0) = {scale}";
            }
        }

        if (upper is "FLOAT" or "DOUBLE PRECISION")
        {
            return "DATA_TYPE = 'FLOAT' AND NVL(DATA_PRECISION, 126) = 126";
        }

        if (upper == "REAL")
        {
            return "DATA_TYPE = 'FLOAT' AND NVL(DATA_PRECISION, -1) = 63";
        }

        if (upper is "NUMBER" or "DECIMAL" or "NUMERIC" or "DEC")
        {
            return "DATA_TYPE = 'NUMBER' AND DATA_PRECISION IS NULL AND DATA_SCALE IS NULL";
        }

        if (upper is "INT" or "INTEGER" or "SMALLINT")
        {
            return "DATA_TYPE = 'NUMBER' AND ((DATA_PRECISION = 38 AND NVL(DATA_SCALE, 0) = 0) OR (DATA_PRECISION IS NULL AND DATA_SCALE = 0))";
        }

        var normalizedDataType = upper switch
        {
            "TIMESTAMP" => "TIMESTAMP(6)",
            "TIMESTAMP WITH TIME ZONE" => "TIMESTAMP(6) WITH TIME ZONE",
            "TIMESTAMP WITH LOCAL TIME ZONE" => "TIMESTAMP(6) WITH LOCAL TIME ZONE",
            _ => upper
        };

        return $"UPPER(DATA_TYPE) = '{EscapeLiteral(normalizedDataType)}'";
    }

    private static bool TryParseOracleTypeArgs(
        string upperType,
        out string baseType,
        out int arg1,
        out int? arg2,
        out string? lengthUnit)
    {
        baseType = string.Empty;
        arg1 = 0;
        arg2 = null;
        lengthUnit = null;

        var open = upperType.IndexOf('(');
        var close = upperType.IndexOf(')', open + 1);
        if (open <= 0 || close <= open + 1 || close != upperType.Length - 1)
        {
            return false;
        }

        baseType = upperType[..open].Trim();
        var inner = upperType[(open + 1)..close].Trim();
        var parts = inner.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return false;
        }

        var firstTokens = parts[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (firstTokens.Length == 0)
        {
            return false;
        }

        if (firstTokens[0] == "*")
        {
            arg1 = -1;
        }
        else if (!int.TryParse(firstTokens[0], NumberStyles.None, CultureInfo.InvariantCulture, out arg1))
        {
            return false;
        }

        if (firstTokens.Length >= 2 && firstTokens[1] is "BYTE" or "CHAR")
        {
            lengthUnit = firstTokens[1];
        }

        if (parts.Length >= 2 &&
            int.TryParse(parts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed2))
        {
            arg2 = parsed2;
        }

        return true;
    }

    private static void AppendCatalogGuardedRename(
        StringBuilder sb,
        string oldExistsQuery,
        string newExistsQuery,
        string statement)
    {
        var oldQuery = oldExistsQuery.Replace("INTO v_cnt", "INTO v_old", StringComparison.Ordinal);
        var newQuery = newExistsQuery.Replace("INTO v_cnt", "INTO v_new", StringComparison.Ordinal);
        sb.AppendLine("DECLARE");
        sb.AppendLine("    v_old NUMBER := 0;");
        sb.AppendLine("    v_new NUMBER := 0;");
        sb.AppendLine("BEGIN");
        sb.AppendLine($"    {oldQuery}");
        sb.AppendLine($"    {newQuery}");
        sb.AppendLine("    IF v_old > 0 AND v_new = 0 THEN");
        sb.AppendLine($"        EXECUTE IMMEDIATE '{EscapeLiteral(statement)}';");
        sb.AppendLine("    END IF;");
        sb.AppendLine("END;");
        sb.AppendLine("/");
    }

    private static void AppendCatalogGuardedDdl(
        StringBuilder sb,
        string catalogCountQuery,
        bool executeWhenExists,
        string statement)
    {
        var condition = executeWhenExists ? "v_cnt > 0" : "v_cnt = 0";
        sb.AppendLine("DECLARE");
        sb.AppendLine("    v_cnt NUMBER := 0;");
        var needsClob = NeedsClobChunking(statement);
        if (needsClob)
        {
            sb.AppendLine("    v_sql CLOB;");
        }

        sb.AppendLine("BEGIN");
        sb.AppendLine($"    {catalogCountQuery}");
        sb.AppendLine($"    IF {condition} THEN");
        AppendExecuteImmediate(sb, statement, "        ", needsClob);
        sb.AppendLine("    END IF;");
        sb.AppendLine("END;");
        sb.AppendLine("/");
    }

    private static bool NeedsClobChunking(string statement) =>
        Encoding.UTF8.GetByteCount(EscapeLiteral(statement)) > 30_000;

    private static void AppendExecuteImmediate(StringBuilder sb, string statement, string indent, bool useClob)
    {
        if (!useClob)
        {
            sb.AppendLine($"{indent}EXECUTE IMMEDIATE '{EscapeLiteral(statement)}';");
            return;
        }

        sb.AppendLine($"{indent}v_sql := EMPTY_CLOB();");
        const int maxChunkBytes = 3500;
        var chunkBuf = new StringBuilder(maxChunkBytes);
        var chunkBytes = 0;
        for (var i = 0; i < statement.Length; i++)
        {
            var c = statement[i];
            int stepChars = 1;
            int charBytes;
            if (char.IsHighSurrogate(c) && i + 1 < statement.Length && char.IsLowSurrogate(statement[i + 1]))
            {
                stepChars = 2;
                charBytes = 4;
            }
            else
            {
                charBytes = c == '\'' ? 2 : Encoding.UTF8.GetByteCount(new ReadOnlySpan<char>(ref c));
            }

            if (chunkBytes + charBytes > maxChunkBytes && chunkBuf.Length > 0)
            {
                sb.AppendLine($"{indent}v_sql := v_sql || TO_CLOB('{chunkBuf}');");
                chunkBuf.Clear();
                chunkBytes = 0;
            }

            if (stepChars == 2)
            {
                chunkBuf.Append(c);
                chunkBuf.Append(statement[i + 1]);
                i++;
            }
            else if (c == '\'')
            {
                chunkBuf.Append("''");
            }
            else
            {
                chunkBuf.Append(c);
            }

            chunkBytes += charBytes;
        }

        if (chunkBuf.Length > 0)
        {
            sb.AppendLine($"{indent}v_sql := v_sql || TO_CLOB('{chunkBuf}');");
        }

        sb.AppendLine($"{indent}EXECUTE IMMEDIATE v_sql;");
    }

    private static string FormatColumnDefinition(ColumnSchema col, string? tableName = null)
    {
        if (!string.IsNullOrWhiteSpace(col.ComputedColumnSql))
        {
            var virtualDef = $"{Quote(col.ColumnName)} {col.SqlType} GENERATED ALWAYS AS ({col.ComputedColumnSql}) VIRTUAL";
            return col.IsNullable ? virtualDef : $"{virtualDef} NOT NULL";
        }

        var parts = new List<string> { Quote(col.ColumnName), col.SqlType };

        if (col.IsIdentity)
        {
            parts.Add(FormatOracleIdentityClause(col));
            if (!col.IsNullable)
            {
                parts.Add("NOT NULL");
            }

            return string.Join(" ", parts);
        }

        if (!string.IsNullOrWhiteSpace(col.DefaultValueSql))
        {
            parts.Add($"DEFAULT {NormalizeOracleDefault(col.DefaultValueSql, col.SqlType)}");
        }

        if (!col.IsNullable && col.IsNotValid && !string.IsNullOrWhiteSpace(tableName))
        {
            var nnName = NamingFormatter.FormatNotNullConstraintName(tableName, col.ColumnName, SqlDialect.Oracle);
            parts.Add($"CONSTRAINT {Quote(nnName)} NOT NULL ENABLE NOVALIDATE");
        }
        else
        {
            parts.Add(col.IsNullable ? "NULL" : "NOT NULL");
        }
        return string.Join(" ", parts);
    }

    private static string FormatOracleIdentityClause(
        ColumnSchema col,
        bool includeStartWith = true,
        IdentityColumnOptions? oldOptions = null)
    {
        var baseClause = col.IdentityStrategy == IdentityGenerationStrategy.Always
            ? "GENERATED ALWAYS AS IDENTITY"
            : "GENERATED BY DEFAULT ON NULL AS IDENTITY";

        var opts = col.IdentityOptions;
        var parts = new List<string>(6);

        if (opts is not null)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            if (includeStartWith)
            {
                parts.Add($"START WITH {opts.StartValue.ToString(inv)}");
            }
            parts.Add($"INCREMENT BY {opts.IncrementBy.ToString(inv)}");

            if (opts.MinValue.HasValue) parts.Add($"MINVALUE {opts.MinValue.Value.ToString(inv)}");
            else if (oldOptions?.MinValue.HasValue == true) parts.Add("NOMINVALUE");

            if (opts.MaxValue.HasValue) parts.Add($"MAXVALUE {opts.MaxValue.Value.ToString(inv)}");
            else if (oldOptions?.MaxValue.HasValue == true) parts.Add("NOMAXVALUE");

            if (opts.NumbersToCache.HasValue) parts.Add(opts.NumbersToCache.Value == 1 ? "NOCACHE" : $"CACHE {opts.NumbersToCache.Value.ToString(inv)}");
            else if (oldOptions?.NumbersToCache.HasValue == true) parts.Add("NOCACHE");

            if (opts.Cyclic.HasValue) parts.Add(opts.Cyclic.Value ? "CYCLE" : "NOCYCLE");
            else if (oldOptions?.Cyclic == true) parts.Add("NOCYCLE");
        }
        else if (oldOptions is not null)
        {
            if (includeStartWith) parts.Add("START WITH 1");
            if (oldOptions.IncrementBy != 1) parts.Add("INCREMENT BY 1");
            if (oldOptions.MinValue.HasValue) parts.Add("NOMINVALUE");
            if (oldOptions.MaxValue.HasValue) parts.Add("NOMAXVALUE");
            if (oldOptions.NumbersToCache.HasValue) parts.Add("NOCACHE");
            if (oldOptions.Cyclic == true) parts.Add("NOCYCLE");
        }

        return parts.Count == 0
            ? baseClause
            : $"{baseClause} ({string.Join(' ', parts)})";
    }

    private static string NormalizeOracleDefault(string defaultSql, string sqlType)
    {
        var compactType = sqlType.Replace(" ", string.Empty, StringComparison.Ordinal);
        var trimmedDefault = defaultSql.Trim();
        if (string.Equals(compactType, "NUMBER(1)", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(compactType, "NUMBER(1,0)", StringComparison.OrdinalIgnoreCase))
        {
            if (trimmedDefault.Equals("TRUE", StringComparison.OrdinalIgnoreCase)) return "1";
            if (trimmedDefault.Equals("FALSE", StringComparison.OrdinalIgnoreCase)) return "0";
        }
        else if (string.Equals(compactType, "BOOLEAN", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(compactType, "BOOL", StringComparison.OrdinalIgnoreCase))
        {
            if (trimmedDefault == "1") return "TRUE";
            if (trimmedDefault == "0") return "FALSE";
        }

        return defaultSql;
    }

    private static string FormatForeignKeyClause(ForeignKeySchema fk)
    {
        var depCols = string.Join(", ", fk.DependentColumns.Select(Quote));
        var prinCols = string.Join(", ", fk.PrincipalColumns.Select(Quote));
        var onDelete = fk.OnDelete switch
        {
            DbReferentialAction.Cascade => " ON DELETE CASCADE",
            DbReferentialAction.SetNull => " ON DELETE SET NULL",
            DbReferentialAction.SetDefault => throw new NotSupportedException(
                $"Oracle does not support ON DELETE SET DEFAULT on foreign key '{fk.Name}'."),
            _ => string.Empty
        };

        var noValidate = fk.IsNotValid ? " ENABLE NOVALIDATE" : string.Empty;
        return $"CONSTRAINT {Quote(fk.Name)} FOREIGN KEY ({depCols}) " +
               $"REFERENCES {Qualify(fk.PrincipalSchema, fk.PrincipalTable)} ({prinCols}){onDelete}{noValidate}";
    }
}
