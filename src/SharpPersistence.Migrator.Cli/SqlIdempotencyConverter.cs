using System.Text;
using System.Text.RegularExpressions;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Cli.Ui;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Cli;

internal enum SqlIdempotencyStatus
{
    Converted,
    AlreadyIdempotent,
    ManualReview
}

internal sealed record SqlIdempotencyStatementItem
{
    public required int Index { get; init; }
    public required string Action { get; init; }
    public required string ObjectType { get; init; }
    public required string Target { get; init; }
    public required SqlIdempotencyStatus Status { get; init; }
    public required string? Reason { get; init; }
    public required string OriginalSql { get; init; }
    public required string OutputSql { get; init; }
}

internal sealed record SqlIdempotencyResult
{
    public required SqlDialect Dialect { get; init; }
    public required string OutputSql { get; init; }
    public required IReadOnlyList<SqlIdempotencyStatementItem> Statements { get; init; }
    public required IReadOnlyList<string> Warnings { get; init; }
    public required int ConvertedCount { get; init; }
    public required int AlreadyIdempotentCount { get; init; }
    public required int ManualReviewCount { get; init; }
}

internal static partial class SqlIdempotencyConverter
{
    public static SqlIdempotencyResult Convert(string sql, SqlDialect dialect)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return new SqlIdempotencyResult
            {
                Dialect = dialect,
                OutputSql = string.Empty,
                Statements = [],
                Warnings = [],
                ConvertedCount = 0,
                AlreadyIdempotentCount = 0,
                ManualReviewCount = 0
            };
        }

        var normalized = sql.Replace("\r\n", "\n", StringComparison.Ordinal);
        var (header, body) = ExtractLeadingHeader(normalized);
        var dialectImpl = MigrationDialectRegistry.Get(dialect);

        var hasOuterTransaction = dialectImpl.TryStripOuterTransaction(body, out var innerSql);
        var workingBody = hasOuterTransaction ? innerSql : body;

        var rawStatements = dialectImpl.SplitTopLevelStatements(workingBody);
        var items = new List<SqlIdempotencyStatementItem>();
        var outputChunks = new List<string>();
        var warnings = new List<string>();

        var convertedCount = 0;
        var alreadyIdempotentCount = 0;
        var manualReviewCount = 0;
        var hasConcurrentIndexOp = false;

        foreach (var raw in rawStatements)
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            var noComments = SqlDdlPatterns.StripComments(trimmed).Trim();
            if (noComments.Length == 0)
            {
                outputChunks.Add(trimmed);
                continue;
            }

            if (ConcurrentIndexRx().IsMatch(noComments))
            {
                hasConcurrentIndexOp = true;
            }

            var parsedDdls = SqlDdlScriptParser.ParseScriptDdls(trimmed, dialect, includeRenames: true);

            if (parsedDdls.Count <= 1 && ScriptRepairService.IsAlreadyIdempotent(trimmed, dialect))
            {
                var terminated = ScriptRepairService.EnsureTerminator(trimmed, dialect);
                var first = parsedDdls.Count > 0 ? parsedDdls[0] : null;
                items.Add(new SqlIdempotencyStatementItem
                {
                    Index = items.Count + 1,
                    Action = first?.Action ?? DetectGenericAction(noComments),
                    ObjectType = first?.ObjectType ?? "Statement",
                    Target = first?.Target ?? SummarizeSql(noComments),
                    Status = SqlIdempotencyStatus.AlreadyIdempotent,
                    Reason = "Already guarded for idempotent execution.",
                    OriginalSql = trimmed,
                    OutputSql = terminated
                });
                outputChunks.Add(terminated);
                alreadyIdempotentCount++;
                continue;
            }

            if (parsedDdls.Count == 0)
            {
                var terminated = ScriptRepairService.EnsureTerminator(trimmed, dialect);
                items.Add(new SqlIdempotencyStatementItem
                {
                    Index = items.Count + 1,
                    Action = DetectGenericAction(noComments),
                    ObjectType = "Statement",
                    Target = SummarizeSql(noComments),
                    Status = SqlIdempotencyStatus.ManualReview,
                    Reason = "Not an auto-convertible DDL statement (passed through unchanged).",
                    OriginalSql = trimmed,
                    OutputSql = terminated
                });
                outputChunks.Add(terminated);
                manualReviewCount++;
                continue;
            }

            foreach (var ddl in parsedDdls)
            {
                var ddlRaw = ddl.Sql.Trim();
                if (parsedDdls.Count > 1 && ScriptRepairService.IsAlreadyIdempotent(ddlRaw, dialect))
                {
                    var terminated = ScriptRepairService.EnsureTerminator(ddlRaw, dialect);
                    items.Add(new SqlIdempotencyStatementItem
                    {
                        Index = items.Count + 1,
                        Action = ddl.Action,
                        ObjectType = ddl.ObjectType,
                        Target = ddl.Target,
                        Status = SqlIdempotencyStatus.AlreadyIdempotent,
                        Reason = "Already guarded for idempotent execution.",
                        OriginalSql = ddlRaw,
                        OutputSql = terminated
                    });
                    outputChunks.Add(terminated);
                    alreadyIdempotentCount++;
                    continue;
                }

                var (convertedSql, status, reason) = ConvertParsedDdl(ddl, dialect);
                items.Add(new SqlIdempotencyStatementItem
                {
                    Index = items.Count + 1,
                    Action = ddl.Action,
                    ObjectType = ddl.ObjectType,
                    Target = ddl.Target,
                    Status = status,
                    Reason = reason,
                    OriginalSql = ddlRaw,
                    OutputSql = convertedSql
                });
                outputChunks.Add(convertedSql);

                switch (status)
                {
                    case SqlIdempotencyStatus.Converted:
                        convertedCount++;
                        break;
                    case SqlIdempotencyStatus.AlreadyIdempotent:
                        alreadyIdempotentCount++;
                        break;
                    default:
                        manualReviewCount++;
                        break;
                }
            }
        }

        if (hasOuterTransaction && dialect == SqlDialect.PostgreSql && hasConcurrentIndexOp)
        {
            warnings.Add("Statement uses CONCURRENTLY inside a BEGIN; ... COMMIT; transaction block. PostgreSQL requires CONCURRENTLY index operations to run outside a transaction.");
        }

        var outputSql = AssembleOutput(header, hasOuterTransaction, outputChunks);

        return new SqlIdempotencyResult
        {
            Dialect = dialect,
            OutputSql = outputSql,
            Statements = items,
            Warnings = warnings,
            ConvertedCount = convertedCount,
            AlreadyIdempotentCount = alreadyIdempotentCount,
            ManualReviewCount = manualReviewCount
        };
    }

    private static (string OutputSql, SqlIdempotencyStatus Status, string? Reason) ConvertParsedDdl(
        UiDdlStatementDto ddl,
        SqlDialect dialect)
    {
        var raw = ddl.Sql.Trim();
        var baseline = ScriptRepairService.EnsureTerminator(raw, dialect);

        if (ddl.Action.Equals("CREATE", StringComparison.OrdinalIgnoreCase) ||
            ddl.Action.Equals("ADD", StringComparison.OrdinalIgnoreCase))
        {
            var converted = ScriptRepairService.EnsureIdempotentSql(ddl, dialect);
            return !string.Equals(converted, baseline, StringComparison.Ordinal)
                ? (converted, SqlIdempotencyStatus.Converted, null)
                : (baseline, SqlIdempotencyStatus.ManualReview, $"No automatic idempotency wrapper for {ddl.Action} {ddl.ObjectType}.");
        }

        if (ddl.Action.Equals("RENAME", StringComparison.OrdinalIgnoreCase))
        {
            var converted = dialect == SqlDialect.PostgreSql
                ? WrapPostgresRenameIdempotent(ddl, raw)
                : WrapOracleRenameIdempotent(ddl, raw);
            return converted is not null
                ? (converted, SqlIdempotencyStatus.Converted, null)
                : (baseline, SqlIdempotencyStatus.ManualReview, $"Could not auto-wrap RENAME {ddl.ObjectType}.");
        }

        if (ddl.Action.Equals("DROP", StringComparison.OrdinalIgnoreCase))
        {
            var converted = dialect == SqlDialect.PostgreSql
                ? MakePostgresDropIdempotent(ddl, raw)
                : WrapOracleDropIdempotent(ddl, raw);
            return converted is not null
                ? (converted, SqlIdempotencyStatus.Converted, null)
                : (baseline, SqlIdempotencyStatus.ManualReview, $"Could not auto-wrap DROP {ddl.ObjectType}.");
        }

        return (baseline, SqlIdempotencyStatus.ManualReview, $"Action '{ddl.Action}' requires manual review.");
    }

    private static string? WrapPostgresRenameIdempotent(UiDdlStatementDto ddl, string rawSql)
    {
        if (string.IsNullOrWhiteSpace(ddl.NewName))
        {
            return null;
        }

        var oldQuery = ScriptRepairService.BuildPostgresExistsQuery(ddl.ObjectType, ddl.Schema, ddl.TableName, ddl.ObjectName);
        var newQuery = ScriptRepairService.BuildPostgresExistsQuery(ddl.ObjectType, ddl.Schema, ddl.TableName, ddl.NewName);
        if (oldQuery is null || newQuery is null)
        {
            return null;
        }

        var terminated = ScriptRepairService.EnsureTerminator(rawSql, SqlDialect.PostgreSql);
        var indented = ScriptRepairService.IndentLines(terminated, "        ");
        var tag = ScriptRepairService.ChooseDollarTag("sp_idem", indented, oldQuery, newQuery);

        return $$"""
            DO {{tag}}
            BEGIN
                IF EXISTS (
                    {{oldQuery}}
                ) AND NOT EXISTS (
                    {{newQuery}}
                ) THEN
            {{indented}}
                END IF;
            END {{tag}};
            """;
    }

    private static string? MakePostgresDropIdempotent(UiDdlStatementDto ddl, string rawSql)
    {
        var terminated = ScriptRepairService.EnsureTerminator(rawSql, SqlDialect.PostgreSql);
        var updated = ddl.ObjectType switch
        {
            "Column" => PgDropColumnRx().Replace(terminated, "$1IF EXISTS ", count: 1),
            "Constraint" => PgDropConstraintRx().Replace(terminated, "$1IF EXISTS ", count: 1),
            "Table" or "Index" or "Sequence" or "Type" or "Extension" or "Schema" =>
                PgDropObjectRx().Replace(terminated, "$1IF EXISTS ", count: 1),
            _ => terminated
        };

        return !string.Equals(updated, terminated, StringComparison.Ordinal) ? updated : null;
    }

    private static string? WrapOracleRenameIdempotent(UiDdlStatementDto ddl, string rawSql)
    {
        if (string.IsNullOrWhiteSpace(ddl.NewName))
        {
            return null;
        }

        var oldQuery = ScriptRepairService.BuildOracleCountQuery(ddl.ObjectType, ddl.Schema, ddl.TableName, ddl.ObjectName, "v_old_count");
        var newQuery = ScriptRepairService.BuildOracleCountQuery(ddl.ObjectType, ddl.Schema, ddl.TableName, ddl.NewName, "v_new_count");
        if (oldQuery is null || newQuery is null)
        {
            return null;
        }

        var inner = rawSql.TrimEnd().TrimEnd(';').TrimEnd();
        var escapedInner = ScriptRepairService.EscapeSqlLiteral(inner);
        return $$"""
            DECLARE
                v_old_count NUMBER;
                v_new_count NUMBER;
            BEGIN
                {{oldQuery}};
                {{newQuery}};
                IF v_old_count > 0 AND v_new_count = 0 THEN
                    EXECUTE IMMEDIATE '{{escapedInner}}';
                END IF;
            END;
            /
            """;
    }

    private static string? WrapOracleDropIdempotent(UiDdlStatementDto ddl, string rawSql)
    {
        var countQuery = ScriptRepairService.BuildOracleCountQuery(ddl.ObjectType, ddl.Schema, ddl.TableName, ddl.ObjectName, "v_count");
        if (countQuery is null)
        {
            return null;
        }

        var inner = rawSql.TrimEnd().TrimEnd(';').TrimEnd();
        var escapedInner = ScriptRepairService.EscapeSqlLiteral(inner);
        return $$"""
            DECLARE
                v_count NUMBER;
            BEGIN
                {{countQuery}};
                IF v_count > 0 THEN
                    EXECUTE IMMEDIATE '{{escapedInner}}';
                END IF;
            END;
            /
            """;
    }

    private static (string Header, string Body) ExtractLeadingHeader(string normalizedSql)
    {
        var lines = normalizedSql.Split('\n');
        var idx = 0;
        while (idx < lines.Length)
        {
            var trimmed = lines[idx].Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("--", StringComparison.Ordinal))
            {
                idx++;
                continue;
            }

            break;
        }

        if (idx == 0)
        {
            return (string.Empty, normalizedSql);
        }

        var header = string.Join('\n', lines[..idx]).TrimEnd();
        var body = string.Join('\n', lines[idx..]);
        return (header, body);
    }

    private static string AssembleOutput(string header, bool hasOuterTransaction, List<string> chunks)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(header))
        {
            sb.AppendLine(header);
        }

        if (hasOuterTransaction)
        {
            sb.AppendLine("BEGIN;");
            sb.AppendLine();
        }

        for (var i = 0; i < chunks.Count; i++)
        {
            if (i > 0)
            {
                sb.AppendLine();
            }

            sb.AppendLine(chunks[i]);
        }

        if (hasOuterTransaction)
        {
            sb.AppendLine();
            sb.Append("COMMIT;");
        }

        return sb.ToString().TrimEnd() + "\n";
    }

    private static string DetectGenericAction(string sqlNoComments)
    {
        var idx = 0;
        while (idx < sqlNoComments.Length && !char.IsWhiteSpace(sqlNoComments[idx]) && sqlNoComments[idx] != '(')
        {
            idx++;
        }

        return idx > 0 ? sqlNoComments[..idx].ToUpperInvariant() : "SQL";
    }

    private static string SummarizeSql(string sqlNoComments)
    {
        var singleLine = WhitespaceRunRx().Replace(sqlNoComments, " ").Trim();
        return singleLine.Length <= 80 ? singleLine : singleLine[..77] + "...";
    }

    [GeneratedRegex(@"\b(?:CREATE\s+(?:UNIQUE\s+)?INDEX|DROP\s+INDEX)\s+CONCURRENTLY\b", RegexOptions.IgnoreCase)]
    private static partial Regex ConcurrentIndexRx();

    [GeneratedRegex("""\A((?:\s|--[^\r\n]*(?:\r?\n|$)|/\*[\s\S]*?\*/)*ALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?(?:"(?:[^"]|"")+"|\w+)(?:\s*\.\s*(?:"(?:[^"]|"")+"|\w+))?\s+DROP\s+(?:COLUMN\s+)?)(?!IF\s+EXISTS\b)""", RegexOptions.IgnoreCase)]
    private static partial Regex PgDropColumnRx();

    [GeneratedRegex("""\A((?:\s|--[^\r\n]*(?:\r?\n|$)|/\*[\s\S]*?\*/)*ALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?(?:"(?:[^"]|"")+"|\w+)(?:\s*\.\s*(?:"(?:[^"]|"")+"|\w+))?\s+DROP\s+CONSTRAINT\s+)(?!IF\s+EXISTS\b)""", RegexOptions.IgnoreCase)]
    private static partial Regex PgDropConstraintRx();

    [GeneratedRegex("""\A((?:\s|--[^\r\n]*(?:\r?\n|$)|/\*[\s\S]*?\*/)*DROP\s+(?:TABLE|INDEX(?:\s+CONCURRENTLY)?|SEQUENCE|TYPE|EXTENSION|SCHEMA)\s+)(?!IF\s+EXISTS\b)""", RegexOptions.IgnoreCase)]
    private static partial Regex PgDropObjectRx();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRunRx();
}
