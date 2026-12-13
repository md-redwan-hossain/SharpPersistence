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

internal sealed partial class PostgresDialectGenerator : ISqlDialectGenerator
{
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

        static void AppendLeadingComment(StringBuilder sb, SchemaOperation op, IReadOnlyDictionary<SchemaOperation, string>? comments)
        {
            if (comments is not null && comments.TryGetValue(op, out var comment) && !string.IsNullOrWhiteSpace(comment))
            {
                sb.AppendLine(comment);
            }
        }

        var concurrentDropIndexOps = new List<DropIndexOp>();
        var transactionalOps = new List<SchemaOperation>(ops.Count);
        var concurrentIndexOps = new List<CreateIndexOp>();
        var hasConstraintOrTableDrop = false;
        var tablesWithColumnMutation = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var transactionalIndexNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static string MakeKey(string? schema, string name) => $"{PostgresMigrationDialect.NormalizeSchema(schema)}\0{name}";

        foreach (var op in ops)
        {
            if (op is DropIndexOp { IsConcurrent: true } dropIx)
            {
                concurrentDropIndexOps.Add(dropIx);
            }
            else if (op is CreateIndexOp { Index.IsCreatedConcurrently: true } concurrentIx)
            {
                concurrentIndexOps.Add(concurrentIx);
            }
            else
            {
                transactionalOps.Add(op);
                switch (op)
                {
                    case DropForeignKeyOp:
                    case DropTableOp:
                        hasConstraintOrTableDrop = true;
                        break;
                    case AlterColumnOp ac:
                        tablesWithColumnMutation.Add(MakeKey(ac.Schema, ac.TableName));
                        break;
                    case DropColumnOp dc:
                        tablesWithColumnMutation.Add(MakeKey(dc.Schema, dc.TableName));
                        break;
                    case RenameTableOp rt:
                        tablesWithColumnMutation.Add(MakeKey(rt.OldSchema, rt.OldTableName));
                        break;
                    case CreateIndexOp txIx:
                        transactionalIndexNames.Add(MakeKey(txIx.Schema, txIx.Index.Name));
                        break;
                    case RenameIndexOp rx:
                        transactionalIndexNames.Add(MakeKey(rx.Schema, rx.OldName));
                        transactionalIndexNames.Add(MakeKey(rx.Schema, rx.NewName));
                        break;
                }
            }
        }

        List<AddForeignKeyOp>? postConcurrentFkOps = null;
        if (concurrentIndexOps.Count > 0)
        {
            static string MakeUniqueColsKey(string? schema, string table, IReadOnlyList<string> cols) =>
                $"{PostgresMigrationDialect.NormalizeSchema(schema)}\0{table}\0{string.Join('\u001f', cols)}";

            HashSet<string>? concurrentUniqueKeys = null;
            foreach (var ci in concurrentIndexOps)
            {
                if (ci.Index.IsUnique &&
                    string.IsNullOrWhiteSpace(ci.Index.FilterSql) &&
                    ci.Index.Keys.Count > 0 &&
                    ci.Index.Keys.All(k => !k.IsExpression && !string.IsNullOrWhiteSpace(k.ColumnName)))
                {
                    var keyCols = ci.Index.Keys.Select(k => k.ColumnName!).ToArray();
                    (concurrentUniqueKeys ??= new HashSet<string>(StringComparer.Ordinal))
                        .Add(MakeUniqueColsKey(ci.Schema, ci.TableName, keyCols));
                }
            }

            if (concurrentUniqueKeys is not null)
            {
                for (var idx = transactionalOps.Count - 1; idx >= 0; idx--)
                {
                    if (transactionalOps[idx] is AddForeignKeyOp fkOp &&
                        concurrentUniqueKeys.Contains(MakeUniqueColsKey(
                            fkOp.ForeignKey.PrincipalSchema,
                            fkOp.ForeignKey.PrincipalTable,
                            fkOp.ForeignKey.PrincipalColumns)))
                    {
                        (postConcurrentFkOps ??= []).Add(fkOp);
                        transactionalOps.RemoveAt(idx);
                    }
                }

                postConcurrentFkOps?.Reverse();
            }
        }

        var preTxConcurrentDrops = new List<DropIndexOp>();
        var postTxConcurrentDrops = new List<DropIndexOp>();
        foreach (var dropIx in concurrentDropIndexOps)
        {
            var tableKey = MakeKey(dropIx.Schema, dropIx.TableName);
            var indexKey = MakeKey(dropIx.Schema, dropIx.Name);
            if (hasConstraintOrTableDrop
                && !tablesWithColumnMutation.Contains(tableKey)
                && !transactionalIndexNames.Contains(indexKey))
            {
                postTxConcurrentDrops.Add(dropIx);
            }
            else
            {
                preTxConcurrentDrops.Add(dropIx);
            }
        }

        var sb = new StringBuilder();
        foreach (var dropIx in preTxConcurrentDrops)
        {
            AppendLeadingComment(sb, dropIx, leadingComments);
            sb.AppendLine($"DROP INDEX CONCURRENTLY IF EXISTS {Qualify(dropIx.Schema, dropIx.Name)};");
            sb.AppendLine();
        }

        if (transactionalOps.Count > 0)
        {
            sb.AppendLine("BEGIN;");
            sb.AppendLine();
        }

        for (var i = 0; i < transactionalOps.Count; i++)
        {
            var op = transactionalOps[i];
            AppendLeadingComment(sb, op, leadingComments);
            switch (op)
            {
                case EnsureExtensionOp ext:
                    var extSchema = string.IsNullOrWhiteSpace(ext.Schema)
                        ? string.Empty
                        : $" WITH SCHEMA {Quote(ext.Schema)}";
                    sb.AppendLine($"CREATE EXTENSION IF NOT EXISTS {Quote(ext.Name)}{extSchema};");
                    sb.AppendLine();
                    break;

                case AlterExtensionSchemaOp aext:
                    var targetExtSchema = string.IsNullOrWhiteSpace(aext.NewSchema) ? "public" : aext.NewSchema;
                    sb.AppendLine("DO $$");
                    sb.AppendLine("BEGIN");
                    sb.AppendLine("    IF EXISTS (");
                    sb.AppendLine("        SELECT 1 FROM pg_extension e");
                    sb.AppendLine("        JOIN pg_namespace n ON n.oid = e.extnamespace");
                    sb.AppendLine($"        WHERE e.extname = '{EscapeLiteral(aext.Name)}' AND n.nspname <> '{EscapeLiteral(targetExtSchema)}'");
                    sb.AppendLine("    ) THEN");
                    sb.AppendLine($"        ALTER EXTENSION {Quote(aext.Name)} SET SCHEMA {Quote(targetExtSchema)};");
                    sb.AppendLine("    END IF;");
                    sb.AppendLine("END $$;");
                    sb.AppendLine();
                    break;

                case DropExtensionOp dext:
                    sb.AppendLine($"DROP EXTENSION IF EXISTS {Quote(dext.Name)};");
                    sb.AppendLine();
                    break;

                case CreateEnumOp ce:
                    AppendCreateEnum(sb, ce.Enum);
                    sb.AppendLine();
                    break;

                case AddEnumValueOp aev:
                    sb.AppendLine(
                        $"ALTER TYPE {Qualify(aev.Schema, aev.EnumName)} ADD VALUE IF NOT EXISTS '{EscapeLiteral(aev.Value)}';");
                    sb.AppendLine();
                    if (i + 1 < transactionalOps.Count && transactionalOps[i + 1] is not AddEnumValueOp)
                    {
                        // PostgreSQL requires newly added enum values to be committed before they can be used in defaults, constraints, or indexes.
                        sb.AppendLine("COMMIT;");
                        sb.AppendLine();
                        sb.AppendLine("BEGIN;");
                        sb.AppendLine();
                    }
                    break;

                case DropEnumOp de:
                    sb.AppendLine($"DROP TYPE IF EXISTS {Qualify(de.Schema, de.Name)};");
                    sb.AppendLine();
                    break;

                case EnsureSchemaOp s:
                    sb.AppendLine($"CREATE SCHEMA IF NOT EXISTS {Quote(s.SchemaName)};");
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
                    sb.AppendLine($"DROP SEQUENCE IF EXISTS {Qualify(ds.Schema, ds.Name)};");
                    sb.AppendLine();
                    break;

                case CreateTableOp c:
                    AppendCreateTable(sb, c.Table);
                    sb.AppendLine();
                    break;

                case DropTableOp d:
                    sb.AppendLine($"DROP TABLE IF EXISTS {Qualify(d.Schema, d.TableName)};");
                    sb.AppendLine();
                    break;

                case RenameTableOp rt:
                    AppendRenameTable(sb, rt);
                    sb.AppendLine();
                    break;

                case DropIndexOp di:
                    sb.AppendLine($"DROP INDEX IF EXISTS {Qualify(di.Schema, di.Name)};");
                    sb.AppendLine();
                    break;

                case RenameIndexOp ri:
                    AppendRenameIndex(sb, ri);
                    sb.AppendLine();
                    break;

                case CreateIndexOp ci:
                    AppendCreateIndex(sb, ci);
                    sb.AppendLine();
                    break;

                case SetTableCommentOp stc:
                    var tableComment = stc.Comment is null ? "NULL" : $"'{EscapeLiteral(stc.Comment)}'";
                    sb.AppendLine($"COMMENT ON TABLE {Qualify(stc.Schema, stc.TableName)} IS {tableComment};");
                    sb.AppendLine();
                    break;

                case SetColumnCommentOp scc:
                    var colComment = scc.Comment is null ? "NULL" : $"'{EscapeLiteral(scc.Comment)}'";
                    sb.AppendLine(
                        $"COMMENT ON COLUMN {Qualify(scc.Schema, scc.TableName)}.{Quote(scc.ColumnName)} IS {colComment};");
                    sb.AppendLine();
                    break;

                case SetTableLoggedOp stl:
                    var loggedClause = stl.IsUnlogged ? "SET UNLOGGED" : "SET LOGGED";
                    sb.AppendLine($"ALTER TABLE IF EXISTS {Qualify(stl.Schema, stl.TableName)} {loggedClause};");
                    sb.AppendLine();
                    break;

                case SetTableTablespaceOp stt:
                    sb.AppendLine($"ALTER TABLE IF EXISTS {Qualify(stt.Schema, stt.TableName)} SET TABLESPACE {Quote(stt.Tablespace)};");
                    sb.AppendLine();
                    break;

                case AlterTableStorageParametersOp asp:
                    if (asp.SetParameters.Count > 0)
                    {
                        var setClause = string.Join(", ", asp.SetParameters
                            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                            .Select(FormatStorageParameterAssignment));
                        sb.AppendLine($"ALTER TABLE IF EXISTS {Qualify(asp.Schema, asp.TableName)} SET ({setClause});");
                    }
                    if (asp.ResetParameters.Count > 0)
                    {
                        var resetClause = string.Join(", ", asp.ResetParameters.Select(ValidateStorageParameterKey));
                        sb.AppendLine($"ALTER TABLE IF EXISTS {Qualify(asp.Schema, asp.TableName)} RESET ({resetClause});");
                    }
                    sb.AppendLine();
                    break;

                case SetIndexTablespaceOp sit:
                    sb.AppendLine($"ALTER INDEX IF EXISTS {Qualify(sit.Schema, sit.IndexName)} SET TABLESPACE {Quote(sit.Tablespace)};");
                    sb.AppendLine();
                    break;

                case AlterIndexStorageParametersOp aisp:
                    var qualifiedParamIx = Qualify(aisp.Schema, aisp.IndexName);
                    if (aisp.SetParameters.Count > 0)
                    {
                        var setClause = string.Join(", ", aisp.SetParameters
                            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                            .Select(FormatStorageParameterAssignment));
                        sb.AppendLine($"ALTER INDEX IF EXISTS {qualifiedParamIx} SET ({setClause});");
                    }
                    if (aisp.ResetParameters.Count > 0)
                    {
                        var resetClause = string.Join(", ", aisp.ResetParameters.Select(ValidateStorageParameterKey));
                        sb.AppendLine($"ALTER INDEX IF EXISTS {qualifiedParamIx} RESET ({resetClause});");
                    }
                    sb.AppendLine();
                    break;

                case DropPrimaryKeyOp dpk:
                    sb.AppendLine(
                        $"ALTER TABLE IF EXISTS {Qualify(dpk.Schema, dpk.TableName)} DROP CONSTRAINT IF EXISTS {Quote(dpk.Name)};");
                    sb.AppendLine();
                    break;

                case AddPrimaryKeyOp apk:
                    var pkCols = string.Join(", ", apk.PrimaryKey.ColumnNames.Select(Quote));
                    AppendAddConstraintIdempotent(
                        sb,
                        apk.Schema,
                        apk.TableName,
                        apk.PrimaryKey.Name,
                        $"CONSTRAINT {Quote(apk.PrimaryKey.Name)} PRIMARY KEY ({pkCols})");
                    sb.AppendLine();
                    break;

                case DropCheckConstraintOp dck:
                    sb.AppendLine(
                        $"ALTER TABLE IF EXISTS {Qualify(dck.Schema, dck.TableName)} DROP CONSTRAINT IF EXISTS {Quote(dck.Name)};");
                    sb.AppendLine();
                    break;

                case AddCheckConstraintOp ack:
                    var ckNotValid = ack.Constraint.IsNotValid ? " NOT VALID" : string.Empty;
                    AppendAddConstraintIdempotent(
                        sb,
                        ack.Schema,
                        ack.TableName,
                        ack.Constraint.Name,
                        $"CONSTRAINT {Quote(ack.Constraint.Name)} CHECK ({ack.Constraint.Sql}){ckNotValid}");
                    sb.AppendLine();
                    break;

                case DropExclusionConstraintOp dex:
                    sb.AppendLine(
                        $"ALTER TABLE IF EXISTS {Qualify(dex.Schema, dex.TableName)} DROP CONSTRAINT IF EXISTS {Quote(dex.Name)};");
                    sb.AppendLine();
                    break;

                case AddExclusionConstraintOp aex:
                    AppendAddConstraintIdempotent(
                        sb,
                        aex.Schema,
                        aex.TableName,
                        aex.Constraint.Name,
                        FormatExclusionConstraint(aex.Constraint));
                    sb.AppendLine();
                    break;

                case DropForeignKeyOp dfk:
                    sb.AppendLine(
                        $"ALTER TABLE IF EXISTS {Qualify(dfk.Schema, dfk.TableName)} DROP CONSTRAINT IF EXISTS {Quote(dfk.Name)};");
                    sb.AppendLine();
                    break;

                case AddForeignKeyOp afk:
                    AppendAddConstraintIdempotent(
                        sb,
                        afk.Schema,
                        afk.TableName,
                        afk.ForeignKey.Name,
                        FormatForeignKeyConstraint(afk.ForeignKey));
                    sb.AppendLine();
                    break;

                case ValidateConstraintOp vcon:
                    AppendValidateConstraint(sb, vcon);
                    sb.AppendLine();
                    break;

                case RenameConstraintOp rcon:
                    AppendRenameConstraint(sb, rcon);
                    sb.AppendLine();
                    break;

                case RenameColumnOp rc:
                    AppendRenameColumn(sb, rc);
                    sb.AppendLine();
                    break;

                case DropColumnOp dc:
                    sb.AppendLine(
                        $"ALTER TABLE IF EXISTS {Qualify(dc.Schema, dc.TableName)} DROP COLUMN IF EXISTS {Quote(dc.ColumnName)};");
                    sb.AppendLine();
                    break;

                case AddColumnOp ac:
                    if (!ac.Column.IsNullable && ac.Column.IsNotValid)
                    {
                        var nnName = NamingFormatter.FormatNotNullConstraintName(ac.TableName, ac.Column.ColumnName, SqlDialect.PostgreSql);
                        sb.AppendLine(
                            $"ALTER TABLE IF EXISTS {Qualify(ac.Schema, ac.TableName)} ADD COLUMN IF NOT EXISTS {FormatColumnDef(ac.Column, forceNullable: true)};");
                        AppendAddConstraintIdempotent(
                            sb,
                            ac.Schema,
                            ac.TableName,
                            nnName,
                            $"CONSTRAINT {Quote(nnName)} NOT NULL {Quote(ac.Column.ColumnName)} NOT VALID");
                    }
                    else
                    {
                        sb.AppendLine(
                            $"ALTER TABLE IF EXISTS {Qualify(ac.Schema, ac.TableName)} ADD COLUMN IF NOT EXISTS {FormatColumnDef(ac.Column)};");
                    }
                    sb.AppendLine();
                    break;

                case AlterColumnOp alt:
                    AppendAlterColumn(sb, alt);
                    sb.AppendLine();
                    break;
            }
        }

        if (transactionalOps.Count > 0)
        {
            sb.AppendLine("COMMIT;");
        }

        if (postTxConcurrentDrops.Count > 0)
        {
            if (transactionalOps.Count > 0)
            {
                sb.AppendLine();
            }

            foreach (var dropIx in postTxConcurrentDrops)
            {
                AppendLeadingComment(sb, dropIx, leadingComments);
                sb.AppendLine($"DROP INDEX CONCURRENTLY IF EXISTS {Qualify(dropIx.Schema, dropIx.Name)};");
                sb.AppendLine();
            }
        }

        if (concurrentIndexOps.Count > 0)
        {
            if (transactionalOps.Count > 0 && postTxConcurrentDrops.Count == 0)
            {
                sb.AppendLine();
            }

            foreach (var ci in concurrentIndexOps)
            {
                AppendLeadingComment(sb, ci, leadingComments);
                AppendCreateIndex(sb, ci);
                sb.AppendLine();
            }
        }

        if (postConcurrentFkOps is { Count: > 0 })
        {
            foreach (var afk in postConcurrentFkOps)
            {
                AppendLeadingComment(sb, afk, leadingComments);
                AppendAddConstraintIdempotent(
                    sb,
                    afk.Schema,
                    afk.TableName,
                    afk.ForeignKey.Name,
                    FormatForeignKeyConstraint(afk.ForeignKey));
                sb.AppendLine();
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static void AppendCreateIndex(StringBuilder sb, CreateIndexOp ci)
    {
        var unique = ci.Index.IsUnique ? "UNIQUE " : string.Empty;
        var concurrent = ci.Index.IsCreatedConcurrently ? "CONCURRENTLY " : string.Empty;
        var usingClause = string.IsNullOrWhiteSpace(ci.Index.Method)
            ? string.Empty
            : $" USING {ValidatePgToken(ci.Index.Method, "index method")}";
        var cols = string.Join(", ", ci.Index.Keys.Select(key =>
        {
            var keyExpr = key.IsExpression
                ? $"({key.ExpressionSql})"
                : Quote(key.ColumnName!);

            if (!string.IsNullOrWhiteSpace(key.OperatorClass))
            {
                keyExpr = $"{keyExpr} {ValidatePgToken(key.OperatorClass, "operator class")}";
            }

            return key.IsDescending ? $"{keyExpr} DESC" : keyExpr;
        }));
        if (ci.Index.AreNullsDistinct == false && !ci.Index.IsUnique)
        {
            throw new InvalidOperationException(
                $"Index '{ci.Index.Name}' sets AreNullsDistinct(false), which PostgreSQL only supports on UNIQUE indexes. Call .IsUnique() as well.");
        }

        var includeClause = ci.Index.IncludedColumnNames is { Count: > 0 }
            ? $" INCLUDE ({string.Join(", ", ci.Index.IncludedColumnNames.Select(Quote))})"
            : string.Empty;
        var nullsDistinctClause = ci.Index.AreNullsDistinct == false
            ? " NULLS NOT DISTINCT"
            : string.Empty;
        var indexWithClause = ci.Index.StorageParameters is { Count: > 0 }
            ? $" WITH ({string.Join(", ", ci.Index.StorageParameters.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).Select(FormatStorageParameterAssignment))})"
            : string.Empty;
        var indexTablespace = string.IsNullOrWhiteSpace(ci.Index.Tablespace)
            ? string.Empty
            : $" TABLESPACE {Quote(ci.Index.Tablespace)}";
        var filter = string.IsNullOrWhiteSpace(ci.Index.FilterSql)
            ? string.Empty
            : $" WHERE {ci.Index.FilterSql}";
        sb.AppendLine(
            $"CREATE {unique}INDEX {concurrent}IF NOT EXISTS {Quote(ci.Index.Name)} ON {Qualify(ci.Schema, ci.TableName)}{usingClause} ({cols}){includeClause}{nullsDistinctClause}{indexWithClause}{indexTablespace}{filter};");
    }

    private static void AppendDoBlock(StringBuilder sb, string innerBody)
    {
        var tag = "$$";
        if (innerBody.Contains(tag, StringComparison.Ordinal))
        {
            var suffix = 0;
            do
            {
                tag = suffix == 0 ? "$__sp_do__$" : $"$__sp_do_{suffix}__$";
                suffix++;
            }
            while (innerBody.Contains(tag, StringComparison.Ordinal));
        }

        sb.AppendLine($"DO {tag}");
        sb.AppendLine("BEGIN");
        sb.Append(innerBody);
        if (!innerBody.EndsWith('\n'))
        {
            sb.AppendLine();
        }
        sb.AppendLine($"END {tag};");
    }

    private static void AppendCreateEnum(StringBuilder sb, PostgresEnumSchema pgEnum)
    {
        var schemaPred = SchemaPredicate(pgEnum.Schema);
        var typ = EscapeLiteral(pgEnum.Name);
        var labels = string.Join(", ", pgEnum.Labels.Select(l => $"'{EscapeLiteral(l)}'"));

        var inner = new StringBuilder();
        inner.AppendLine("    IF NOT EXISTS (");
        inner.AppendLine("        SELECT 1 FROM pg_catalog.pg_type t");
        inner.AppendLine("        JOIN pg_catalog.pg_namespace n ON n.oid = t.typnamespace");
        inner.AppendLine($"        WHERE {schemaPred} AND t.typname = '{typ}'");
        inner.AppendLine("    ) THEN");
        inner.AppendLine($"        CREATE TYPE {Qualify(pgEnum.Schema, pgEnum.Name)} AS ENUM ({labels});");
        inner.AppendLine("    END IF;");
        AppendDoBlock(sb, inner.ToString());
    }

    private static void AppendCreateSequence(StringBuilder sb, SequenceSchema seq)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var parts = new List<string>
        {
            $"CREATE SEQUENCE IF NOT EXISTS {Qualify(seq.Schema, seq.Name)}",
            $"AS {seq.SqlType}",
            $"INCREMENT BY {seq.IncrementBy.ToString(inv)}"
        };

        if (seq.MinValue.HasValue)
        {
            parts.Add($"MINVALUE {seq.MinValue.Value.ToString(inv)}");
        }

        if (seq.MaxValue.HasValue)
        {
            parts.Add($"MAXVALUE {seq.MaxValue.Value.ToString(inv)}");
        }

        parts.Add($"START WITH {seq.StartValue.ToString(inv)}");
        parts.Add(seq.IsCyclic ? "CYCLE" : "NO CYCLE");

        sb.AppendLine($"{string.Join(" ", parts)};");
    }

    private static void AppendAlterSequence(StringBuilder sb, AlterSequenceOp alt)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var s = alt.NewSeq;
        var parts = new List<string>
        {
            $"ALTER SEQUENCE IF EXISTS {Qualify(s.Schema, s.Name)}"
        };

        if (!string.Equals(alt.OldSeq.SqlType, s.SqlType, StringComparison.OrdinalIgnoreCase))
        {
            parts.Add($"AS {s.SqlType}");
        }

        parts.Add($"INCREMENT BY {s.IncrementBy.ToString(inv)}");
        parts.Add(s.MinValue.HasValue ? $"MINVALUE {s.MinValue.Value.ToString(inv)}" : "NO MINVALUE");
        parts.Add(s.MaxValue.HasValue ? $"MAXVALUE {s.MaxValue.Value.ToString(inv)}" : "NO MAXVALUE");
        parts.Add(s.IsCyclic ? "CYCLE" : "NO CYCLE");

        sb.AppendLine($"{string.Join(" ", parts)};");
    }

    private static void AppendCreateTable(StringBuilder sb, TableSchema table)
    {
        var unloggedClause = table.IsUnlogged ? "UNLOGGED " : string.Empty;
        sb.AppendLine($"CREATE {unloggedClause}TABLE IF NOT EXISTS {Qualify(table.Schema, table.TableName)} (");
        var lines = new List<string>();

        foreach (var col in table.Columns.Where(c => !c.IsSystemColumn))
        {
            lines.Add($"    {FormatColumnDef(col)}");
        }

        if (table.PrimaryKey is not null && table.PrimaryKey.ColumnNames.Count > 0)
        {
            var pkCols = string.Join(", ", table.PrimaryKey.ColumnNames.Select(Quote));
            lines.Add($"    CONSTRAINT {Quote(table.PrimaryKey.Name)} PRIMARY KEY ({pkCols})");
        }

        sb.AppendLine(string.Join("," + Environment.NewLine, lines));

        var hasWith = table.StorageParameters is { Count: > 0 };
        var hasTablespace = !string.IsNullOrWhiteSpace(table.Tablespace);

        if (!hasWith && !hasTablespace)
        {
            sb.AppendLine(");");
            return;
        }

        sb.AppendLine(")");
        if (hasWith)
        {
            sb.AppendLine("WITH (");
            var paramLines = table.StorageParameters!
                .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => $"    {FormatStorageParameterAssignment(kv)}")
                .ToList();
            sb.AppendLine(string.Join("," + Environment.NewLine, paramLines));
            sb.AppendLine(hasTablespace ? ")" : ");");
        }

        if (hasTablespace)
        {
            sb.AppendLine($"TABLESPACE {Quote(table.Tablespace!)};");
        }
    }

    private static void AppendAddConstraintIdempotent(
        StringBuilder sb,
        string? schema,
        string tableName,
        string constraintName,
        string constraintDefinitionSql)
    {
        var schemaPred = SchemaPredicate(schema);
        var rel = EscapeLiteral(tableName);
        var con = EscapeLiteral(constraintName);

        var inner = new StringBuilder();
        inner.AppendLine("    IF NOT EXISTS (");
        inner.AppendLine("        SELECT 1 FROM pg_catalog.pg_constraint c");
        inner.AppendLine("        JOIN pg_catalog.pg_class t ON t.oid = c.conrelid");
        inner.AppendLine("        JOIN pg_catalog.pg_namespace n ON n.oid = t.relnamespace");
        inner.AppendLine($"        WHERE {schemaPred} AND t.relname = '{rel}' AND c.conname = '{con}'");
        inner.AppendLine("    ) THEN");
        inner.AppendLine($"        ALTER TABLE {Qualify(schema, tableName)} ADD {constraintDefinitionSql};");
        inner.AppendLine("    END IF;");
        AppendDoBlock(sb, inner.ToString());
    }

    private static void AppendSetSchemaStatement(
        StringBuilder sb,
        string indent,
        string? fromSchema,
        string tableName,
        string? toSchema)
    {
        if (string.IsNullOrWhiteSpace(toSchema))
        {
            if (string.IsNullOrWhiteSpace(fromSchema))
            {
                sb.AppendLine(
                    $"{indent}EXECUTE format('ALTER TABLE %I SET SCHEMA %I', '{EscapeLiteral(tableName)}', current_schema());");
            }
            else
            {
                sb.AppendLine(
                    $"{indent}EXECUTE format('ALTER TABLE %I.%I SET SCHEMA %I', '{EscapeLiteral(fromSchema)}', '{EscapeLiteral(tableName)}', current_schema());");
            }
        }
        else
        {
            sb.AppendLine($"{indent}ALTER TABLE {Qualify(fromSchema, tableName)} SET SCHEMA {Quote(toSchema)};");
        }
    }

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
            if (char.IsControl(c) || c is '\'' or '"' or ';' or '(' or ')')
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