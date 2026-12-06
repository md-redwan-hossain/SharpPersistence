using System.Data.Common;

namespace SharpPersistence.Migrator.Cli.Ui;

internal static class PostgresDdlCatalogReader
{
    private const int BatchSize = 2000;
    private const int CatalogCommandTimeoutSeconds = 120;

    private static void ApplyCatalogCommandTimeout(DbCommand cmd)
    {
        if (cmd.CommandTimeout > 0 && cmd.CommandTimeout < CatalogCommandTimeoutSeconds)
        {
            cmd.CommandTimeout = CatalogCommandTimeoutSeconds;
        }
    }

    public static async Task<bool> CheckExistsAsync(DbConnection conn, UiDdlCheckRequestDto req, CancellationToken ct)
    {
        var schema = string.IsNullOrWhiteSpace(req.Schema) ? "public" : req.Schema;
        await using var cmd = conn.CreateCommand();
        ApplyCatalogCommandTimeout(cmd);

        switch (req.ObjectType)
        {
            case "Schema":
                cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_namespace WHERE nspname = @n)";
                UiDdlCatalogChecker.AddParam(cmd, "@n", req.ObjectName);
                break;
            case "Table":
                cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @s AND c.relname = @n AND c.relkind IN ('r','p'))";
                UiDdlCatalogChecker.AddParam(cmd, "@s", schema);
                UiDdlCatalogChecker.AddParam(cmd, "@n", req.ObjectName);
                break;
            case "Column":
                cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_attribute a JOIN pg_catalog.pg_class c ON c.oid = a.attrelid JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @s AND c.relname = @t AND a.attname = @n AND a.attnum > 0 AND NOT a.attisdropped)";
                UiDdlCatalogChecker.AddParam(cmd, "@s", schema);
                UiDdlCatalogChecker.AddParam(cmd, "@t", req.TableName ?? string.Empty);
                UiDdlCatalogChecker.AddParam(cmd, "@n", req.ObjectName);
                break;
            case "Index":
                cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @s AND c.relname = @n AND c.relkind IN ('i','I'))";
                UiDdlCatalogChecker.AddParam(cmd, "@s", schema);
                UiDdlCatalogChecker.AddParam(cmd, "@n", req.ObjectName);
                break;
            case "Constraint":
                cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_constraint con JOIN pg_catalog.pg_class c ON c.oid = con.conrelid JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @s AND c.relname = @t AND con.conname = @n)";
                UiDdlCatalogChecker.AddParam(cmd, "@s", schema);
                UiDdlCatalogChecker.AddParam(cmd, "@t", req.TableName ?? string.Empty);
                UiDdlCatalogChecker.AddParam(cmd, "@n", req.ObjectName);
                break;
            case "Sequence":
                cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @s AND c.relname = @n AND c.relkind = 'S')";
                UiDdlCatalogChecker.AddParam(cmd, "@s", schema);
                UiDdlCatalogChecker.AddParam(cmd, "@n", req.ObjectName);
                break;
            case "Extension":
                cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_extension WHERE extname = @n)";
                UiDdlCatalogChecker.AddParam(cmd, "@n", req.ObjectName);
                break;
            case "Type":
                cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_type t JOIN pg_catalog.pg_namespace n ON n.oid = t.typnamespace WHERE n.nspname = @s AND t.typname = @n)";
                UiDdlCatalogChecker.AddParam(cmd, "@s", schema);
                UiDdlCatalogChecker.AddParam(cmd, "@n", req.ObjectName);
                break;
            default:
                return false;
        }

        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
    }


    public static async Task<List<UiDdlCheckResultDto>> EvaluateBatchAsync(
        DbConnection conn,
        IReadOnlyList<UiDdlStatementDto> statements,
        CancellationToken ct)
    {
        var existingSchemas = new HashSet<string>(StringComparer.Ordinal);
        var existingRelations = new HashSet<(string Schema, string Name, string Kind)>();
        var existingColumns = new HashSet<(string Schema, string Table, string Col)>();
        var existingConstraints = new HashSet<(string Schema, string Table, string Name)>();
        var existingExtensions = new HashSet<string>(StringComparer.Ordinal);
        var existingTypes = new HashSet<(string Schema, string Name)>();

        static string SchemaOf(UiDdlStatementDto s) =>
            string.IsNullOrWhiteSpace(s.Schema) ? "public" : s.Schema;

        var schemaNames = statements.Where(s => s.ObjectType == "Schema").Select(s => s.ObjectName).Distinct(StringComparer.Ordinal).ToArray();
        foreach (var chunk in schemaNames.Chunk(BatchSize))
        {
            await using var cmd = conn.CreateCommand();
            ApplyCatalogCommandTimeout(cmd);
            UiDdlCatalogChecker.AddParam(cmd, "@sn", chunk);
            cmd.CommandText = "SELECT nspname FROM pg_catalog.pg_namespace WHERE nspname = ANY(@sn)";
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) existingSchemas.Add(r.GetString(0));
        }

        var relPairs = statements
            .Where(s => s.ObjectType is "Table" or "Index" or "Sequence")
            .Select(s => (Schema: SchemaOf(s), Name: s.ObjectName))
            .Distinct()
            .ToArray();
        foreach (var chunk in relPairs.Chunk(BatchSize))
        {
            await using var cmd = conn.CreateCommand();
            ApplyCatalogCommandTimeout(cmd);
            UiDdlCatalogChecker.AddParam(cmd, "@sc", chunk.Select(p => p.Schema).ToArray());
            UiDdlCatalogChecker.AddParam(cmd, "@rl", chunk.Select(p => p.Name).ToArray());
            cmd.CommandText = """
                SELECT n.nspname, c.relname, c.relkind::text
                FROM unnest(@sc::text[], @rl::text[]) AS q(nspname, relname)
                JOIN pg_catalog.pg_namespace n ON n.nspname = q.nspname
                JOIN pg_catalog.pg_class c ON c.relnamespace = n.oid AND c.relname = q.relname
                WHERE c.relkind IN ('r','p','i','I','S')
                """;
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) existingRelations.Add((r.GetString(0), r.GetString(1), r.GetString(2)));
        }

        var colTriples = statements
            .Where(s => s.ObjectType == "Column")
            .Select(s => (Schema: SchemaOf(s), Table: s.TableName ?? string.Empty, Col: s.ObjectName))
            .Distinct()
            .ToArray();
        foreach (var chunk in colTriples.Chunk(BatchSize))
        {
            await using var cmd = conn.CreateCommand();
            ApplyCatalogCommandTimeout(cmd);
            UiDdlCatalogChecker.AddParam(cmd, "@sc", chunk.Select(p => p.Schema).ToArray());
            UiDdlCatalogChecker.AddParam(cmd, "@tb", chunk.Select(p => p.Table).ToArray());
            UiDdlCatalogChecker.AddParam(cmd, "@cl", chunk.Select(p => p.Col).ToArray());
            cmd.CommandText = """
                SELECT n.nspname, c.relname, a.attname
                FROM unnest(@sc::text[], @tb::text[], @cl::text[]) AS q(nspname, relname, attname)
                JOIN pg_catalog.pg_namespace n ON n.nspname = q.nspname
                JOIN pg_catalog.pg_class c ON c.relnamespace = n.oid AND c.relname = q.relname
                JOIN pg_catalog.pg_attribute a ON a.attrelid = c.oid AND a.attname = q.attname
                WHERE a.attnum > 0 AND NOT a.attisdropped
                """;
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) existingColumns.Add((r.GetString(0), r.GetString(1), r.GetString(2)));
        }

        var conTriples = statements
            .Where(s => s.ObjectType == "Constraint")
            .Select(s => (Schema: SchemaOf(s), Table: s.TableName ?? string.Empty, Name: s.ObjectName))
            .Distinct()
            .ToArray();
        foreach (var chunk in conTriples.Chunk(BatchSize))
        {
            await using var cmd = conn.CreateCommand();
            ApplyCatalogCommandTimeout(cmd);
            UiDdlCatalogChecker.AddParam(cmd, "@sc", chunk.Select(p => p.Schema).ToArray());
            UiDdlCatalogChecker.AddParam(cmd, "@tb", chunk.Select(p => p.Table).ToArray());
            UiDdlCatalogChecker.AddParam(cmd, "@cn", chunk.Select(p => p.Name).ToArray());
            cmd.CommandText = """
                SELECT n.nspname, c.relname, con.conname
                FROM unnest(@sc::text[], @tb::text[], @cn::text[]) AS q(nspname, relname, conname)
                JOIN pg_catalog.pg_namespace n ON n.nspname = q.nspname
                JOIN pg_catalog.pg_class c ON c.relnamespace = n.oid AND c.relname = q.relname
                JOIN pg_catalog.pg_constraint con ON con.conrelid = c.oid AND con.conname = q.conname
                """;
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) existingConstraints.Add((r.GetString(0), r.GetString(1), r.GetString(2)));
        }

        var extNames = statements.Where(s => s.ObjectType == "Extension").Select(s => s.ObjectName).Distinct(StringComparer.Ordinal).ToArray();
        foreach (var chunk in extNames.Chunk(BatchSize))
        {
            await using var cmd = conn.CreateCommand();
            ApplyCatalogCommandTimeout(cmd);
            UiDdlCatalogChecker.AddParam(cmd, "@ex", chunk);
            cmd.CommandText = "SELECT extname FROM pg_catalog.pg_extension WHERE extname = ANY(@ex)";
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) existingExtensions.Add(r.GetString(0));
        }

        var typePairs = statements
            .Where(s => s.ObjectType == "Type")
            .Select(s => (Schema: SchemaOf(s), Name: s.ObjectName))
            .Distinct()
            .ToArray();
        foreach (var chunk in typePairs.Chunk(BatchSize))
        {
            await using var cmd = conn.CreateCommand();
            ApplyCatalogCommandTimeout(cmd);
            UiDdlCatalogChecker.AddParam(cmd, "@sc", chunk.Select(p => p.Schema).ToArray());
            UiDdlCatalogChecker.AddParam(cmd, "@ty", chunk.Select(p => p.Name).ToArray());
            cmd.CommandText = """
                SELECT n.nspname, t.typname
                FROM unnest(@sc::text[], @ty::text[]) AS q(nspname, typname)
                JOIN pg_catalog.pg_namespace n ON n.nspname = q.nspname
                JOIN pg_catalog.pg_type t ON t.typnamespace = n.oid AND t.typname = q.typname
                """;
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) existingTypes.Add((r.GetString(0), r.GetString(1)));
        }

        var results = new List<UiDdlCheckResultDto>(statements.Count);
        foreach (var s in statements)
        {
            var sc = string.IsNullOrWhiteSpace(s.Schema) ? "public" : s.Schema;
            var exists = s.ObjectType switch
            {
                "Schema" => existingSchemas.Contains(s.ObjectName),
                "Table" => existingRelations.Contains((sc, s.ObjectName, "r")) || existingRelations.Contains((sc, s.ObjectName, "p")),
                "Index" => existingRelations.Contains((sc, s.ObjectName, "i")) || existingRelations.Contains((sc, s.ObjectName, "I")),
                "Sequence" => existingRelations.Contains((sc, s.ObjectName, "S")),
                "Column" => existingColumns.Contains((sc, s.TableName ?? string.Empty, s.ObjectName)),
                "Constraint" => existingConstraints.Contains((sc, s.TableName ?? string.Empty, s.ObjectName)),
                "Extension" => existingExtensions.Contains(s.ObjectName),
                "Type" => existingTypes.Contains((sc, s.ObjectName)),
                _ => false
            };

            results.Add(UiDdlCatalogChecker.BuildCheckResult(s, exists));
        }

        return results;
    }

}

