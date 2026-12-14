using SharpPersistence.Enums;
using SharpPersistence.Migrator.Services;
using System.Text;
using System.Text.RegularExpressions;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Diffing;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;
using static SharpPersistence.Migrator.Dialects.SqlFormatHelper;

namespace SharpPersistence.Migrator.Dialects;

internal sealed partial class PostgresDialectGenerator
{
    private static void AppendRenameTable(StringBuilder sb, RenameTableOp rt)
    {
        var oldNs = string.IsNullOrWhiteSpace(rt.OldSchema) ? null : rt.OldSchema;
        var newNs = string.IsNullOrWhiteSpace(rt.NewSchema) ? null : rt.NewSchema;
        var schemaChanged = !string.Equals(oldNs, newNs, StringComparison.Ordinal);
        var nameChanged = !string.Equals(rt.OldTableName, rt.NewTableName, StringComparison.Ordinal);

        if (schemaChanged && !string.IsNullOrWhiteSpace(rt.NewSchema))
        {
            sb.AppendLine($"CREATE SCHEMA IF NOT EXISTS {Quote(rt.NewSchema)};");
        }

        if (schemaChanged && nameChanged)
        {
            var hashHex = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(
                    Encoding.UTF8.GetBytes($"{oldNs ?? string.Empty}.{rt.OldTableName}->{newNs ?? string.Empty}.{rt.NewTableName}")))[..12].ToLowerInvariant();
            var tempName = $"__sp_mv_{hashHex}";

            var inner = new StringBuilder();
            inner.AppendLine("    IF EXISTS (");
            inner.AppendLine("        SELECT 1 FROM pg_catalog.pg_class t");
            inner.AppendLine("        JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace");
            inner.AppendLine(
                $"        WHERE {SchemaPredicate(rt.OldSchema)} AND t.relname = '{EscapeLiteral(rt.OldTableName)}' AND t.relkind IN ('r', 'p')");
            inner.AppendLine("    ) AND NOT EXISTS (");
            inner.AppendLine("        SELECT 1 FROM pg_catalog.pg_class t");
            inner.AppendLine("        JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace");
            inner.AppendLine(
                $"        WHERE {SchemaPredicate(rt.NewSchema)} AND t.relname = '{EscapeLiteral(rt.NewTableName)}' AND t.relkind IN ('r', 'p')");
            inner.AppendLine("    ) THEN");
            inner.AppendLine("        IF NOT EXISTS (");
            inner.AppendLine("            SELECT 1 FROM pg_catalog.pg_class t");
            inner.AppendLine("            JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace");
            inner.AppendLine(
                $"            WHERE {SchemaPredicate(rt.OldSchema)} AND t.relname = '{EscapeLiteral(rt.NewTableName)}'");
            inner.AppendLine("        ) THEN");
            inner.AppendLine(
                $"            ALTER TABLE {Qualify(rt.OldSchema, rt.OldTableName)} RENAME TO {Quote(rt.NewTableName)};");
            AppendSetSchemaStatement(inner, "            ", rt.OldSchema, rt.NewTableName, rt.NewSchema);
            inner.AppendLine("        ELSE");
            inner.AppendLine(
                $"            ALTER TABLE {Qualify(rt.OldSchema, rt.OldTableName)} RENAME TO {Quote(tempName)};");
            AppendSetSchemaStatement(inner, "            ", rt.OldSchema, tempName, rt.NewSchema);
            if (string.IsNullOrWhiteSpace(rt.NewSchema))
            {
                inner.AppendLine(
                    $"            EXECUTE format('ALTER TABLE %I.%I RENAME TO %I', current_schema(), '{EscapeLiteral(tempName)}', '{EscapeLiteral(rt.NewTableName)}');");
            }
            else
            {
                inner.AppendLine(
                    $"            ALTER TABLE {Qualify(rt.NewSchema, tempName)} RENAME TO {Quote(rt.NewTableName)};");
            }
            inner.AppendLine("        END IF;");
            inner.AppendLine("    END IF;");
            AppendDoBlock(sb, inner.ToString());
            return;
        }

        if (schemaChanged)
        {
            var innerMove = new StringBuilder();
            innerMove.AppendLine("    IF EXISTS (");
            innerMove.AppendLine("        SELECT 1 FROM pg_catalog.pg_class t");
            innerMove.AppendLine("        JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace");
            innerMove.AppendLine(
                $"        WHERE {SchemaPredicate(rt.OldSchema)} AND t.relname = '{EscapeLiteral(rt.OldTableName)}' AND t.relkind IN ('r', 'p')");
            innerMove.AppendLine("    ) AND NOT EXISTS (");
            innerMove.AppendLine("        SELECT 1 FROM pg_catalog.pg_class t");
            innerMove.AppendLine("        JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace");
            innerMove.AppendLine(
                $"        WHERE {SchemaPredicate(rt.NewSchema)} AND t.relname = '{EscapeLiteral(rt.OldTableName)}' AND t.relkind IN ('r', 'p')");
            innerMove.AppendLine("    ) THEN");
            AppendSetSchemaStatement(innerMove, "        ", rt.OldSchema, rt.OldTableName, rt.NewSchema);
            innerMove.AppendLine("    END IF;");
            AppendDoBlock(sb, innerMove.ToString());
        }

        if (nameChanged)
        {
            var innerRename = new StringBuilder();
            innerRename.AppendLine("    IF EXISTS (");
            innerRename.AppendLine("        SELECT 1 FROM pg_catalog.pg_class t");
            innerRename.AppendLine("        JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace");
            innerRename.AppendLine(
                $"        WHERE {SchemaPredicate(rt.OldSchema)} AND t.relname = '{EscapeLiteral(rt.OldTableName)}' AND t.relkind IN ('r', 'p')");
            innerRename.AppendLine("    ) AND NOT EXISTS (");
            innerRename.AppendLine("        SELECT 1 FROM pg_catalog.pg_class t");
            innerRename.AppendLine("        JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace");
            innerRename.AppendLine(
                $"        WHERE {SchemaPredicate(rt.OldSchema)} AND t.relname = '{EscapeLiteral(rt.NewTableName)}' AND t.relkind IN ('r', 'p')");
            innerRename.AppendLine("    ) THEN");
            innerRename.AppendLine(
                $"        ALTER TABLE {Qualify(rt.OldSchema, rt.OldTableName)} RENAME TO {Quote(rt.NewTableName)};");
            innerRename.AppendLine("    END IF;");
            AppendDoBlock(sb, innerRename.ToString());
        }
    }

    private static void AppendRenameConstraint(StringBuilder sb, RenameConstraintOp rc)
    {
        var schemaPred = SchemaPredicate(rc.Schema);
        var rel = EscapeLiteral(rc.TableName);
        var oldCon = EscapeLiteral(rc.OldName);
        var newCon = EscapeLiteral(rc.NewName);

        var inner = new StringBuilder();
        inner.AppendLine("    IF EXISTS (");
        inner.AppendLine("        SELECT 1 FROM pg_catalog.pg_constraint c");
        inner.AppendLine("        JOIN pg_catalog.pg_class t ON t.oid = c.conrelid");
        inner.AppendLine("        JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace");
        inner.AppendLine($"        WHERE {schemaPred} AND t.relname = '{rel}' AND c.conname = '{oldCon}'");
        inner.AppendLine("    ) AND NOT EXISTS (");
        inner.AppendLine("        SELECT 1 FROM pg_catalog.pg_constraint c");
        inner.AppendLine("        JOIN pg_catalog.pg_class t ON t.oid = c.conrelid");
        inner.AppendLine("        JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace");
        inner.AppendLine($"        WHERE {schemaPred} AND t.relname = '{rel}' AND c.conname = '{newCon}'");
        inner.AppendLine("    ) THEN");
        inner.AppendLine(
            $"        ALTER TABLE {Qualify(rc.Schema, rc.TableName)} RENAME CONSTRAINT {Quote(rc.OldName)} TO {Quote(rc.NewName)};");
        inner.AppendLine("    END IF;");
        AppendDoBlock(sb, inner.ToString());
    }

    private static void AppendRenameColumn(StringBuilder sb, RenameColumnOp rc)
    {
        var schemaPred = SchemaPredicate(rc.Schema);
        var rel = EscapeLiteral(rc.TableName);
        var oldCol = EscapeLiteral(rc.OldName);
        var newCol = EscapeLiteral(rc.NewName);

        var inner = new StringBuilder();
        inner.AppendLine("    IF EXISTS (");
        inner.AppendLine("        SELECT 1 FROM pg_catalog.pg_attribute a");
        inner.AppendLine("        JOIN pg_catalog.pg_class t ON t.oid = a.attrelid");
        inner.AppendLine("        JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace");
        inner.AppendLine(
            $"        WHERE {schemaPred} AND t.relname = '{rel}' AND a.attname = '{oldCol}' AND NOT a.attisdropped");
        inner.AppendLine("    ) AND NOT EXISTS (");
        inner.AppendLine("        SELECT 1 FROM pg_catalog.pg_attribute a");
        inner.AppendLine("        JOIN pg_catalog.pg_class t ON t.oid = a.attrelid");
        inner.AppendLine("        JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace");
        inner.AppendLine(
            $"        WHERE {schemaPred} AND t.relname = '{rel}' AND a.attname = '{newCol}' AND NOT a.attisdropped");
        inner.AppendLine("    ) THEN");
        inner.AppendLine(
            $"        ALTER TABLE {Qualify(rc.Schema, rc.TableName)} RENAME COLUMN {Quote(rc.OldName)} TO {Quote(rc.NewName)};");
        inner.AppendLine("    END IF;");
        AppendDoBlock(sb, inner.ToString());
    }

    private static void AppendRenameIndex(StringBuilder sb, RenameIndexOp ri)
    {
        var schemaPred = SchemaPredicate(ri.Schema);
        var oldIx = EscapeLiteral(ri.OldName);
        var newIx = EscapeLiteral(ri.NewName);
        var qualifiedOld = Qualify(ri.Schema, ri.OldName);

        var inner = new StringBuilder();
        inner.AppendLine("    IF EXISTS (");
        inner.AppendLine("        SELECT 1 FROM pg_catalog.pg_class i");
        inner.AppendLine("        JOIN pg_catalog.pg_namespace n ON n.oid = i.relnamespace");
        inner.AppendLine($"        WHERE {schemaPred} AND i.relname = '{oldIx}' AND i.relkind IN ('i', 'I')");
        inner.AppendLine("    ) AND NOT EXISTS (");
        inner.AppendLine("        SELECT 1 FROM pg_catalog.pg_class i");
        inner.AppendLine("        JOIN pg_catalog.pg_namespace n ON n.oid = i.relnamespace");
        inner.AppendLine($"        WHERE {schemaPred} AND i.relname = '{newIx}' AND i.relkind IN ('i', 'I')");
        inner.AppendLine("    ) THEN");
        inner.AppendLine($"        ALTER INDEX {qualifiedOld} RENAME TO {Quote(ri.NewName)};");
        inner.AppendLine("    END IF;");
        AppendDoBlock(sb, inner.ToString());
    }

    private static void AppendAlterColumn(StringBuilder sb, AlterColumnOp alt)
    {
        var schemaPred = SchemaPredicate(alt.Schema);
        var schemaExpr = string.IsNullOrWhiteSpace(alt.Schema)
            ? "current_schema()"
            : $"'{EscapeLiteral(alt.Schema)}'";
        var rel = EscapeLiteral(alt.TableName);
        var colName = EscapeLiteral(alt.NewCol.ColumnName);
        var table = Qualify(alt.Schema, alt.TableName);
        var col = Quote(alt.NewCol.ColumnName);

        var oldComputed = string.IsNullOrWhiteSpace(alt.OldCol.ComputedColumnSql) ? null : alt.OldCol.ComputedColumnSql;
        var newComputed = string.IsNullOrWhiteSpace(alt.NewCol.ComputedColumnSql) ? null : alt.NewCol.ComputedColumnSql;
        var computedChanged = !string.Equals(oldComputed, newComputed, StringComparison.Ordinal)
                              || alt.OldCol.IsComputedStored != alt.NewCol.IsComputedStored;

        if (computedChanged && !string.IsNullOrWhiteSpace(alt.NewCol.ComputedColumnSql))
        {
            sb.AppendLine($"ALTER TABLE IF EXISTS {table} DROP COLUMN IF EXISTS {col};");
            sb.AppendLine($"ALTER TABLE IF EXISTS {table} ADD COLUMN IF NOT EXISTS {FormatColumnDef(alt.NewCol)};");
            return;
        }

        var inner = new StringBuilder();

        if (computedChanged && !string.IsNullOrWhiteSpace(alt.OldCol.ComputedColumnSql) &&
            string.IsNullOrWhiteSpace(alt.NewCol.ComputedColumnSql))
        {
            inner.AppendLine("    IF EXISTS (");
            inner.AppendLine("        SELECT 1 FROM pg_catalog.pg_attribute a");
            inner.AppendLine("        JOIN pg_catalog.pg_class t ON t.oid = a.attrelid");
            inner.AppendLine("        JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace");
            inner.AppendLine($"        WHERE {schemaPred} AND t.relname = '{rel}' AND a.attname = '{colName}'");
            inner.AppendLine("          AND NOT a.attisdropped AND a.attgenerated <> ''");
            inner.AppendLine("    ) THEN");
            inner.AppendLine($"        ALTER TABLE {table} ALTER COLUMN {col} DROP EXPRESSION;");
            inner.AppendLine("    END IF;");
        }

        var typeChanged = !string.Equals(alt.OldCol.SqlType, alt.NewCol.SqlType, StringComparison.OrdinalIgnoreCase);
        var defaultChanged = !string.Equals(alt.OldCol.DefaultValueSql, alt.NewCol.DefaultValueSql, StringComparison.Ordinal);
        var hadOldDefault = !string.IsNullOrWhiteSpace(alt.OldCol.DefaultValueSql);
        var hasNewDefault = !string.IsNullOrWhiteSpace(alt.NewCol.DefaultValueSql);
        var dropIdentity = alt.OldCol.IsIdentity && !alt.NewCol.IsIdentity;
        var addIdentity = !alt.OldCol.IsIdentity && alt.NewCol.IsIdentity;

        // 1. DROP IDENTITY before DROP NOT NULL / SET DEFAULT
        if (dropIdentity)
        {
            inner.AppendLine($"    ALTER TABLE {table} ALTER COLUMN {col} DROP IDENTITY IF EXISTS;");
        }

        // 2. DROP DEFAULT before TYPE change or ADD IDENTITY (or when clearing default)
        if (hadOldDefault && (!hasNewDefault || typeChanged || addIdentity))
        {
            inner.AppendLine("    IF EXISTS (");
            inner.AppendLine("        SELECT 1 FROM pg_catalog.pg_attrdef d");
            inner.AppendLine(
                "        JOIN pg_catalog.pg_attribute a ON a.attrelid = d.adrelid AND a.attnum = d.adnum");
            inner.AppendLine("        JOIN pg_catalog.pg_class t ON t.oid = a.attrelid");
            inner.AppendLine("        JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace");
            inner.AppendLine(
                $"        WHERE {schemaPred} AND t.relname = '{rel}' AND a.attname = '{colName}' AND NOT a.attisdropped");
            inner.AppendLine("    ) THEN");
            inner.AppendLine($"        ALTER TABLE {table} ALTER COLUMN {col} DROP DEFAULT;");
            inner.AppendLine("    END IF;");
        }

        // 3. ALTER COLUMN TYPE
        if (typeChanged)
        {
            var targetType = EscapeLiteral(PostgresMigrationDialect.NormalizeTypeName(alt.NewCol.SqlType));
            inner.AppendLine("    IF EXISTS (");
            inner.AppendLine("        SELECT 1 FROM pg_catalog.pg_attribute a");
            inner.AppendLine("        JOIN pg_catalog.pg_class t ON t.oid = a.attrelid");
            inner.AppendLine("        JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace");
            inner.AppendLine($"        WHERE {schemaPred} AND t.relname = '{rel}' AND a.attname = '{colName}'");
            inner.AppendLine(
                $"          AND NOT a.attisdropped AND pg_catalog.format_type(a.atttypid, a.atttypmod) <> '{targetType}'");
            inner.AppendLine("    ) THEN");
            var usingClause = alt.NewCol.TypeConversionUsingResolver is { } resolver
                ? $" USING {resolver(col, alt.NewCol.SqlType)}"
                : string.Empty;
            inner.AppendLine($"        ALTER TABLE {table} ALTER COLUMN {col} TYPE {alt.NewCol.SqlType}{usingClause};");
            inner.AppendLine("    END IF;");
        }

        // 4. SET/DROP NOT NULL (SET NOT NULL must precede ADD IDENTITY; DROP NOT NULL must follow DROP IDENTITY)
        if (alt.OldCol.IsNullable != alt.NewCol.IsNullable)
        {
            var expectedNotNull = alt.NewCol.IsNullable ? "TRUE" : "FALSE";
            inner.AppendLine("    IF EXISTS (");
            inner.AppendLine("        SELECT 1 FROM pg_catalog.pg_attribute a");
            inner.AppendLine("        JOIN pg_catalog.pg_class t ON t.oid = a.attrelid");
            inner.AppendLine("        JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace");
            inner.AppendLine($"        WHERE {schemaPred} AND t.relname = '{rel}' AND a.attname = '{colName}'");
            inner.AppendLine($"          AND NOT a.attisdropped AND a.attnotnull = {expectedNotNull}");
            inner.AppendLine("    ) THEN");
            if (!alt.NewCol.IsNullable && alt.NewCol.IsNotValid)
            {
                var nnName = NamingFormatter.FormatNotNullConstraintName(alt.TableName, alt.NewCol.ColumnName, SqlDialect.PostgreSql);
                inner.AppendLine($"        ALTER TABLE {table} ADD CONSTRAINT {Quote(nnName)} NOT NULL {col} NOT VALID;");
            }
            else
            {
                var setOrDrop = alt.NewCol.IsNullable ? "DROP NOT NULL" : "SET NOT NULL";
                inner.AppendLine($"        ALTER TABLE {table} ALTER COLUMN {col} {setOrDrop};");
            }

            inner.AppendLine("    END IF;");
        }
        else if (!alt.OldCol.IsNullable && !alt.NewCol.IsNullable && alt.OldCol.IsNotValid && !alt.NewCol.IsNotValid)
        {
            var nnName = NamingFormatter.FormatNotNullConstraintName(alt.TableName, alt.NewCol.ColumnName, SqlDialect.PostgreSql);
            var nnEsc = EscapeLiteral(nnName);
            inner.AppendLine("    IF EXISTS (");
            inner.AppendLine("        SELECT 1 FROM pg_catalog.pg_constraint c");
            inner.AppendLine("        JOIN pg_catalog.pg_class t ON t.oid = c.conrelid");
            inner.AppendLine("        JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace");
            inner.AppendLine($"        WHERE {schemaPred} AND t.relname = '{rel}' AND c.conname = '{nnEsc}' AND NOT c.convalidated");
            inner.AppendLine("    ) THEN");
            inner.AppendLine($"        ALTER TABLE {table} VALIDATE CONSTRAINT {Quote(nnName)};");
            inner.AppendLine("    ELSE");
            inner.AppendLine("        DECLARE");
            inner.AppendLine("            v_nn_name text;");
            inner.AppendLine("        BEGIN");
            inner.AppendLine("            FOR v_nn_name IN");
            inner.AppendLine("                SELECT c.conname");
            inner.AppendLine("                FROM pg_catalog.pg_constraint c");
            inner.AppendLine("                JOIN pg_catalog.pg_class t ON t.oid = c.conrelid");
            inner.AppendLine("                JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace");
            inner.AppendLine("                JOIN pg_catalog.pg_attribute a ON a.attrelid = t.oid AND a.attnum = ANY(c.conkey)");
            inner.AppendLine($"                WHERE {schemaPred} AND t.relname = '{rel}' AND a.attname = '{colName}'");
            inner.AppendLine("                  AND NOT a.attisdropped AND c.contype = 'n' AND NOT c.convalidated");
            inner.AppendLine("            LOOP");
            inner.AppendLine($"                EXECUTE format('ALTER TABLE %I.%I VALIDATE CONSTRAINT %I', {schemaExpr}, '{rel}', v_nn_name);");
            inner.AppendLine("            END LOOP;");
            inner.AppendLine("        END;");
            inner.AppendLine("    END IF;");
        }

        // 5. ADD IDENTITY (after NOT NULL and DROP DEFAULT)
        if (addIdentity)
        {
            inner.AppendLine("    IF EXISTS (");
            inner.AppendLine("        SELECT 1 FROM pg_catalog.pg_attribute a");
            inner.AppendLine("        JOIN pg_catalog.pg_class t ON t.oid = a.attrelid");
            inner.AppendLine("        JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace");
            inner.AppendLine($"        WHERE {schemaPred} AND t.relname = '{rel}' AND a.attname = '{colName}'");
            inner.AppendLine("          AND NOT a.attisdropped AND a.attidentity = ''");
            inner.AppendLine("    ) THEN");
            inner.AppendLine($"        ALTER TABLE {table} ALTER COLUMN {col} ADD{FormatIdentityClause(alt.NewCol)};");
            inner.AppendLine("    END IF;");
        }
        else if (alt.OldCol.IsIdentity && alt.NewCol.IsIdentity)
        {
            if (alt.OldCol.IdentityStrategy != alt.NewCol.IdentityStrategy)
            {
                var strategySql = alt.NewCol.IdentityStrategy == IdentityGenerationStrategy.Always ? "ALWAYS" : "BY DEFAULT";
                var expectedCode = alt.NewCol.IdentityStrategy == IdentityGenerationStrategy.Always ? "a" : "d";
                inner.AppendLine("    IF EXISTS (");
                inner.AppendLine("        SELECT 1 FROM pg_catalog.pg_attribute a");
                inner.AppendLine("        JOIN pg_catalog.pg_class t ON t.oid = a.attrelid");
                inner.AppendLine("        JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace");
                inner.AppendLine($"        WHERE {schemaPred} AND t.relname = '{rel}' AND a.attname = '{colName}'");
                inner.AppendLine($"          AND NOT a.attisdropped AND a.attidentity <> '' AND a.attidentity <> '{expectedCode}'");
                inner.AppendLine("    ) THEN");
                inner.AppendLine($"        ALTER TABLE {table} ALTER COLUMN {col} SET GENERATED {strategySql};");
                inner.AppendLine("    END IF;");
            }

            if (!Equals(alt.OldCol.IdentityOptions, alt.NewCol.IdentityOptions))
            {
                var optionClauses = BuildPostgresAlterIdentityOptionClauses(alt.OldCol.IdentityOptions, alt.NewCol.IdentityOptions);
                if (optionClauses.Count > 0)
                {
                    inner.AppendLine("    IF EXISTS (");
                    inner.AppendLine("        SELECT 1 FROM pg_catalog.pg_attribute a");
                    inner.AppendLine("        JOIN pg_catalog.pg_class t ON t.oid = a.attrelid");
                    inner.AppendLine("        JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace");
                    inner.AppendLine($"        WHERE {schemaPred} AND t.relname = '{rel}' AND a.attname = '{colName}'");
                    inner.AppendLine("          AND NOT a.attisdropped AND a.attidentity <> ''");
                    inner.AppendLine("    ) THEN");
                    inner.AppendLine($"        ALTER TABLE {table} ALTER COLUMN {col} {string.Join(' ', optionClauses)};");
                    inner.AppendLine("    END IF;");
                }
            }
        }

        // 6. SET DEFAULT (after TYPE change and DROP IDENTITY)
        if (!alt.NewCol.IsIdentity && hasNewDefault && (defaultChanged || typeChanged))
        {
            inner.AppendLine("    IF EXISTS (");
            inner.AppendLine("        SELECT 1 FROM pg_catalog.pg_attribute a");
            inner.AppendLine("        JOIN pg_catalog.pg_class t ON t.oid = a.attrelid");
            inner.AppendLine("        JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace");
            inner.AppendLine($"        WHERE {schemaPred} AND t.relname = '{rel}' AND a.attname = '{colName}'");
            inner.AppendLine("          AND NOT a.attisdropped");
            inner.AppendLine("    ) THEN");
            inner.AppendLine(
                $"        ALTER TABLE {table} ALTER COLUMN {col} SET DEFAULT ({alt.NewCol.DefaultValueSql});");
            inner.AppendLine("    END IF;");
        }

        if (inner.Length > 0)
        {
            AppendDoBlock(sb, inner.ToString());
        }
    }

    private static string SchemaPredicate(string? schema) =>
        string.IsNullOrWhiteSpace(schema)
            ? "n.nspname = current_schema()"
            : $"n.nspname = '{EscapeLiteral(schema)}'";

    private static string FormatColumnDef(ColumnSchema col, bool forceNullable = false)
    {
        var isNullable = forceNullable || col.IsNullable;
        var nullClause = isNullable ? "NULL" : "NOT NULL";

        if (!string.IsNullOrWhiteSpace(col.ComputedColumnSql))
        {
            if (col.IsComputedStored)
            {
                return $"{Quote(col.ColumnName)} {col.SqlType} GENERATED ALWAYS AS ({col.ComputedColumnSql}) STORED {nullClause}";
            }

            var virtualNullClause = isNullable ? string.Empty : " NOT NULL";
            return $"{Quote(col.ColumnName)} {col.SqlType} GENERATED ALWAYS AS ({col.ComputedColumnSql}) VIRTUAL{virtualNullClause}";
        }

        var defaultClause = col.IsIdentity || string.IsNullOrWhiteSpace(col.DefaultValueSql)
            ? string.Empty
            : $" DEFAULT ({col.DefaultValueSql})";
        var identityClause = FormatIdentityClause(col);
        var effectiveNullClause = col.IsIdentity && isNullable ? string.Empty : $" {nullClause}";

        return $"{Quote(col.ColumnName)} {col.SqlType}{effectiveNullClause}{defaultClause}{identityClause}";
    }

    private static string FormatIdentityClause(ColumnSchema col)
    {
        if (!col.IsIdentity)
        {
            return string.Empty;
        }

        var strategy = col.IdentityStrategy == IdentityGenerationStrategy.Always ? "ALWAYS" : "BY DEFAULT";
        var seqOptions = FormatPostgresIdentityOptions(col.IdentityOptions);
        return string.IsNullOrEmpty(seqOptions)
            ? $" GENERATED {strategy} AS IDENTITY"
            : $" GENERATED {strategy} AS IDENTITY ({seqOptions})";
    }

    private static string FormatPostgresIdentityOptions(IdentityColumnOptions? options)
    {
        if (options is null)
        {
            return string.Empty;
        }

        var parts = new List<string>(6)
        {
            $"START WITH {options.StartValue.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
            $"INCREMENT BY {options.IncrementBy.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
        };

        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (options.MinValue.HasValue) parts.Add($"MINVALUE {options.MinValue.Value.ToString(inv)}");
        if (options.MaxValue.HasValue) parts.Add($"MAXVALUE {options.MaxValue.Value.ToString(inv)}");
        if (options.NumbersToCache.HasValue) parts.Add($"CACHE {options.NumbersToCache.Value.ToString(inv)}");
        if (options.Cyclic.HasValue) parts.Add(options.Cyclic.Value ? "CYCLE" : "NO CYCLE");

        return string.Join(' ', parts);
    }

    private static List<string> BuildPostgresAlterIdentityOptionClauses(
        IdentityColumnOptions? oldOpts,
        IdentityColumnOptions? newOpts)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var clauses = new List<string>(6);

        if (newOpts is null)
        {
            if (oldOpts is not null)
            {
                if (oldOpts.MinValue.HasValue) clauses.Add("SET NO MINVALUE");
                if (oldOpts.MaxValue.HasValue) clauses.Add("SET NO MAXVALUE");
                clauses.Add("SET START WITH 1");
                clauses.Add("SET INCREMENT BY 1");
                if (oldOpts.NumbersToCache.HasValue) clauses.Add("SET CACHE 1");
                if (oldOpts.Cyclic == true) clauses.Add("SET NO CYCLE");
            }

            return clauses;
        }

        if (oldOpts?.MinValue != newOpts.MinValue)
        {
            clauses.Add(newOpts.MinValue.HasValue ? $"SET MINVALUE {newOpts.MinValue.Value.ToString(inv)}" : "SET NO MINVALUE");
        }

        if (oldOpts?.MaxValue != newOpts.MaxValue)
        {
            clauses.Add(newOpts.MaxValue.HasValue ? $"SET MAXVALUE {newOpts.MaxValue.Value.ToString(inv)}" : "SET NO MAXVALUE");
        }

        if (oldOpts is null || oldOpts.StartValue != newOpts.StartValue)
        {
            clauses.Add($"SET START WITH {newOpts.StartValue.ToString(inv)}");
        }

        if (oldOpts is null || oldOpts.IncrementBy != newOpts.IncrementBy)
        {
            clauses.Add($"SET INCREMENT BY {newOpts.IncrementBy.ToString(inv)}");
        }

        if (oldOpts?.NumbersToCache != newOpts.NumbersToCache)
        {
            clauses.Add(newOpts.NumbersToCache.HasValue ? $"SET CACHE {newOpts.NumbersToCache.Value.ToString(inv)}" : "SET CACHE 1");
        }

        if (oldOpts?.Cyclic != newOpts.Cyclic)
        {
            clauses.Add(newOpts.Cyclic == true ? "SET CYCLE" : "SET NO CYCLE");
        }

        return clauses;
    }

    private static string FormatExclusionConstraint(ExclusionConstraintSchema ex)
    {
        var elements = string.Join(", ", ex.Elements.Select(el =>
        {
            string target;
            if (el.ColumnName is not null)
            {
                target = string.IsNullOrWhiteSpace(el.OperatorClass)
                    ? Quote(el.ColumnName)
                    : $"{Quote(el.ColumnName)} {ValidatePgToken(el.OperatorClass, "operator class")}";
            }
            else
            {
                target = WrapExclusionExpressionIfNeeded(el.ExpressionSql!);
            }

            return $"{target} WITH {ValidatePgOperator(el.Operator)}";
        }));

        var includeClause = ex.IncludedColumnNames is { Count: > 0 }
            ? $" INCLUDE ({string.Join(", ", ex.IncludedColumnNames.Select(Quote))})"
            : string.Empty;
        var withClause = ex.StorageParameters is { Count: > 0 }
            ? $" WITH ({string.Join(", ", ex.StorageParameters.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).Select(FormatStorageParameterAssignment))})"
            : string.Empty;
        var tablespaceClause = string.IsNullOrWhiteSpace(ex.Tablespace)
            ? string.Empty
            : $" USING INDEX TABLESPACE {Quote(ex.Tablespace)}";
        var filterClause = string.IsNullOrWhiteSpace(ex.FilterSql)
            ? string.Empty
            : $" WHERE ({ex.FilterSql})";

        return $"CONSTRAINT {Quote(ex.Name)} EXCLUDE USING {ValidatePgToken(ex.Method, "exclusion method")} ({elements}){includeClause}{withClause}{tablespaceClause}{filterClause}";
    }

    private static string WrapExclusionExpressionIfNeeded(string expr)
    {
        var trimmed = expr.Trim();
        if (IsSingleParenthesizedExpression(trimmed))
        {
            return trimmed;
        }

        var parenDepth = 0;
        var inQuotes = false;
        var inDoubleQuotes = false;
        for (var i = 0; i < trimmed.Length; i++)
        {
            var c = trimmed[i];
            if (inQuotes)
            {
                if (c == '\'' && (i + 1 >= trimmed.Length || trimmed[i + 1] != '\'')) inQuotes = false;
                else if (c == '\'') i++;
                continue;
            }

            if (inDoubleQuotes)
            {
                if (c == '"' && (i + 1 >= trimmed.Length || trimmed[i + 1] != '"')) inDoubleQuotes = false;
                else if (c == '"') i++;
                continue;
            }

            if (c == '\'') { inQuotes = true; continue; }
            if (c == '"') { inDoubleQuotes = true; continue; }
            if (c == '(') { parenDepth++; continue; }
            if (c == ')') { parenDepth = Math.Max(0, parenDepth - 1); continue; }

            if (parenDepth == 0 && (char.IsWhiteSpace(c) || (!char.IsLetterOrDigit(c) && c is not '_' and not '.')))
            {
                return $"({trimmed})";
            }
        }

        return trimmed;
    }

    private static bool IsSingleParenthesizedExpression(string trimmed)
    {
        if (trimmed.Length < 2 || trimmed[0] != '(' || trimmed[^1] != ')')
        {
            return false;
        }

        var depth = 0;
        var inQuotes = false;
        var inDoubleQuotes = false;
        for (var i = 0; i < trimmed.Length; i++)
        {
            var c = trimmed[i];
            if (inQuotes)
            {
                if (c == '\'' && (i + 1 >= trimmed.Length || trimmed[i + 1] != '\'')) inQuotes = false;
                else if (c == '\'') i++;
                continue;
            }

            if (inDoubleQuotes)
            {
                if (c == '"' && (i + 1 >= trimmed.Length || trimmed[i + 1] != '"')) inDoubleQuotes = false;
                else if (c == '"') i++;
                continue;
            }

            if (c == '\'') { inQuotes = true; continue; }
            if (c == '"') { inDoubleQuotes = true; continue; }
            if (c == '(') depth++;
            else if (c == ')')
            {
                depth--;
                if (depth == 0 && i < trimmed.Length - 1)
                {
                    return false;
                }
            }
        }

        return depth == 0;
    }

    private static string ValidatePgToken(string value, string kind)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            throw new ArgumentException($"PostgreSQL {kind} cannot be empty.", nameof(value));
        }

        foreach (var c in trimmed)
        {
            if (!(char.IsLetterOrDigit(c) || c is '_' or '.'))
            {
                throw new ArgumentException($"Invalid PostgreSQL {kind} '{value}'.", nameof(value));
            }
        }

        return trimmed;
    }

    private static string ValidatePgOperator(string op)
    {
        var trimmed = op.Trim();
        if (trimmed.Length == 0 || trimmed.Contains(';', StringComparison.Ordinal) ||
            trimmed.Contains("--", StringComparison.Ordinal) || trimmed.Contains("/*", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Invalid PostgreSQL exclusion operator '{op}'.", nameof(op));
        }

        if (trimmed.StartsWith("OPERATOR(", StringComparison.OrdinalIgnoreCase))
        {
            if (!QualifiedExclusionOperatorRegex().IsMatch(trimmed))
            {
                throw new ArgumentException($"Invalid PostgreSQL exclusion operator '{op}'.", nameof(op));
            }

            return trimmed;
        }

        foreach (var c in trimmed)
        {
            if (c is not ('+' or '-' or '*' or '/' or '<' or '>' or '=' or '~' or '!' or '@' or '#' or '%' or '^' or '&' or '|' or '`' or '?'))
            {
                throw new ArgumentException($"Invalid PostgreSQL exclusion operator '{op}'.", nameof(op));
            }
        }

        return trimmed;
    }

    private static string ValidateStorageParameterKey(string key) => ValidatePgToken(key, "storage parameter key");

    private static string FormatStorageParameterAssignment(KeyValuePair<string, string> kv)
    {
        var validKey = ValidateStorageParameterKey(kv.Key);
        var val = kv.Value.Trim();
        if (val.Contains(';', StringComparison.Ordinal) ||
            val.Contains("--", StringComparison.Ordinal) ||
            val.Contains("/*", StringComparison.Ordinal) ||
            val.Any(char.IsControl))
        {
            throw new ArgumentException($"Invalid storage parameter value '{kv.Value}' for '{validKey}'.");
        }

        if (val.Equals("true", StringComparison.OrdinalIgnoreCase) ||
            val.Equals("false", StringComparison.OrdinalIgnoreCase) ||
            decimal.TryParse(val, System.Globalization.NumberStyles.AllowLeadingSign | System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out _))
        {
            return $"{validKey} = {val}";
        }

        if (val.Length >= 2 && val[0] == '\'' && val[^1] == '\'')
        {
            return $"{validKey} = '{EscapeLiteral(val[1..^1])}'";
        }

        foreach (var c in val)
        {
            if (!(char.IsLetterOrDigit(c) || c == '_'))
            {
                return $"{validKey} = '{EscapeLiteral(val)}'";
            }
        }

        return $"{validKey} = {val}";
    }

    private static string FormatForeignKeyConstraint(ForeignKeySchema fk)
    {
        var depCols = string.Join(", ", fk.DependentColumns.Select(Quote));
        var prinCols = string.Join(", ", fk.PrincipalColumns.Select(Quote));
        var onDelete = fk.OnDelete switch
        {
            DbReferentialAction.Cascade => " ON DELETE CASCADE",
            DbReferentialAction.SetNull => " ON DELETE SET NULL",
            DbReferentialAction.SetDefault => " ON DELETE SET DEFAULT",
            DbReferentialAction.Restrict => " ON DELETE RESTRICT",
            _ => string.Empty
        };

        var notValid = fk.IsNotValid ? " NOT VALID" : string.Empty;
        return
            $"CONSTRAINT {Quote(fk.Name)} FOREIGN KEY ({depCols}) REFERENCES {Qualify(fk.PrincipalSchema, fk.PrincipalTable)} ({prinCols}){onDelete}{notValid}";
    }

    private static void AppendValidateConstraint(StringBuilder sb, ValidateConstraintOp vc)
    {
        var schemaPred = SchemaPredicate(vc.Schema);
        var rel = EscapeLiteral(vc.TableName);
        var con = EscapeLiteral(vc.ConstraintName);

        var inner = new StringBuilder();
        inner.AppendLine("    IF EXISTS (");
        inner.AppendLine("        SELECT 1 FROM pg_catalog.pg_constraint c");
        inner.AppendLine("        JOIN pg_catalog.pg_class t ON t.oid = c.conrelid");
        inner.AppendLine("        JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace");
        inner.AppendLine($"        WHERE {schemaPred} AND t.relname = '{rel}' AND c.conname = '{con}' AND NOT c.convalidated");
        inner.AppendLine("    ) THEN");
        inner.AppendLine($"        ALTER TABLE {Qualify(vc.Schema, vc.TableName)} VALIDATE CONSTRAINT {Quote(vc.ConstraintName)};");
        inner.AppendLine("    END IF;");
        AppendDoBlock(sb, inner.ToString());
    }

    [GeneratedRegex(@"^OPERATOR\((?:[A-Za-z_][A-Za-z0-9_$]*\.)?[+\-*/<>=~!@#%^&|`?]+\)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QualifiedExclusionOperatorRegex();
}
