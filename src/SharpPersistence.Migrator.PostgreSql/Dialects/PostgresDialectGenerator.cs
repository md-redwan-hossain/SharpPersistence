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
        var preTxSchemaOps = new List<EnsureSchemaOp>();
        var preTxEnumValueOps = new List<AddEnumValueOp>();
        var postTxEnumValueOps = new List<AddEnumValueOp>();
        var transactionalOps = new List<SchemaOperation>(ops.Count);
        var concurrentIndexOps = new List<CreateIndexOp>();
        var hasConstraintOrTableDrop = false;
        var tablesWithColumnMutation = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var transactionalIndexNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static string MakeKey(string? schema, string name) => $"{PostgresMigrationDialect.NormalizeSchema(schema)}\0{name}";

        HashSet<string>? createdEnumKeys = null;
        HashSet<string>? enumValueSchemas = null;
        foreach (var op in ops)
        {
            if (op is CreateEnumOp ce)
            {
                (createdEnumKeys ??= new HashSet<string>(StringComparer.Ordinal)).Add(MakeKey(ce.Enum.Schema, ce.Enum.Name));
            }
            else if (op is AddEnumValueOp aev && !string.IsNullOrWhiteSpace(aev.Schema))
            {
                (enumValueSchemas ??= new HashSet<string>(StringComparer.Ordinal)).Add(aev.Schema);
            }
        }

        foreach (var op in ops)
        {
            if (op is DropIndexOp { IsConcurrent: true } dropIx)
            {
                concurrentDropIndexOps.Add(dropIx);
            }
            else if (op is EnsureSchemaOp ensureSchemaOp &&
                     enumValueSchemas is not null &&
                     enumValueSchemas.Contains(ensureSchemaOp.SchemaName))
            {
                preTxSchemaOps.Add(ensureSchemaOp);
            }
            else if (op is AddEnumValueOp addEnumValueOp)
            {
                if (createdEnumKeys is not null && createdEnumKeys.Contains(MakeKey(addEnumValueOp.Schema, addEnumValueOp.EnumName)))
                {
                    postTxEnumValueOps.Add(addEnumValueOp);
                }
                else
                {
                    preTxEnumValueOps.Add(addEnumValueOp);
                }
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

        foreach (var s in preTxSchemaOps)
        {
            AppendLeadingComment(sb, s, leadingComments);
            sb.AppendLine($"CREATE SCHEMA IF NOT EXISTS {Quote(s.SchemaName)};");
            sb.AppendLine();
        }

        foreach (var aev in preTxEnumValueOps)
        {
            AppendLeadingComment(sb, aev, leadingComments);
            sb.AppendLine(
                $"ALTER TYPE {Qualify(aev.Schema, aev.EnumName)} ADD VALUE IF NOT EXISTS '{EscapeLiteral(aev.Value)}';");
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

        if (postTxEnumValueOps.Count > 0)
        {
            if (transactionalOps.Count > 0)
            {
                sb.AppendLine();
            }

            foreach (var aev in postTxEnumValueOps)
            {
                AppendLeadingComment(sb, aev, leadingComments);
                sb.AppendLine(
                    $"ALTER TYPE {Qualify(aev.Schema, aev.EnumName)} ADD VALUE IF NOT EXISTS '{EscapeLiteral(aev.Value)}';");
                sb.AppendLine();
            }
        }

        if (postTxConcurrentDrops.Count > 0)
        {
            if (transactionalOps.Count > 0 && postTxEnumValueOps.Count == 0)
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

}
