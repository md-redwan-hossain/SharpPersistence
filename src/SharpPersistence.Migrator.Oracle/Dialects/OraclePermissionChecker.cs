using System.Data.Common;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Dialects;

internal static class OraclePermissionChecker
{
    public static async Task<IReadOnlyList<DoctorCheckItem>> CheckAsync(
        DbConnection conn,
        DatabasePermissionRequirements req,
        CancellationToken ct)
    {
        var checks = new List<DoctorCheckItem>();
        var (currentUser, defaultTablespace) = await ReadUserInfoAsync(conn, ct).ConfigureAwait(false);
        await CheckParameterViewAccessAsync(conn, currentUser, checks, ct).ConfigureAwait(false);

        if (!req.HasAnyRequirements)
        {
            if (checks.Count == 0)
            {
                checks.Add(new DoctorCheckItem(DoctorSeverity.Pass, "No DDL permission requirements to verify"));
            }

            return checks;
        }

        var privs = await ReadSessionPrivilegesAsync(conn, ct).ConfigureAwait(false);

        string ResolveSchema(string? raw) =>
            string.IsNullOrWhiteSpace(raw) ? currentUser : raw.Trim().ToUpperInvariant();

        var otherSchemas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in req.SchemasTouched)
        {
            var resolved = ResolveSchema(s);
            if (!string.Equals(resolved, currentUser, StringComparison.OrdinalIgnoreCase))
            {
                otherSchemas.Add(resolved);
            }
        }

        foreach (var s in req.SchemasToCreate)
        {
            var resolved = ResolveSchema(s);
            if (!string.Equals(resolved, currentUser, StringComparison.OrdinalIgnoreCase))
            {
                otherSchemas.Add(resolved);
            }
        }

        var existingOtherSchemas = await ReadExistingUsersAsync(conn, otherSchemas, ct).ConfigureAwait(false);
        foreach (var schema in otherSchemas.OrderBy(static s => s, StringComparer.OrdinalIgnoreCase))
        {
            if (!existingOtherSchemas.Contains(schema))
            {
                checks.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    $"Schema '{schema}' does not exist in Oracle (current user: '{currentUser}').",
                    Hint: $"""Ask a DBA to create user/schema '{schema}' (CREATE USER "{schema}" ...)."""));
            }
        }

        CheckSystemPrivileges(currentUser, privs, req, ResolveSchema, otherSchemas.Count > 0, checks);

        if (!privs.Contains("UNLIMITED TABLESPACE") &&
            (req.TableCreateSchemas.Count > 0 || req.IndexCreateTables.Count > 0 || req.Tablespaces.Count > 0))
        {
            await CheckTablespaceQuotasAsync(conn, currentUser, defaultTablespace, req, ResolveSchema, checks, ct)
                .ConfigureAwait(false);
        }

        if (req.ForeignKeyReferences.Count > 0)
        {
            await CheckForeignKeyReferencesAsync(conn, currentUser, existingOtherSchemas, req, ResolveSchema, checks, ct)
                .ConfigureAwait(false);
        }

        if (!privs.Contains("EXECUTE ANY PROCEDURE"))
        {
            await CheckDbmsLockAccessAsync(conn, currentUser, checks, ct).ConfigureAwait(false);
        }

        if (checks.Count == 0)
        {
            checks.Add(new DoctorCheckItem(
                DoctorSeverity.Pass,
                $"Database permissions verified for Oracle user '{currentUser}'"));
        }

        return checks;
    }

    internal static void CheckSystemPrivileges(
        string currentUser,
        HashSet<string> privs,
        DatabasePermissionRequirements req,
        Func<string?, string> resolveSchema,
        bool touchesOtherSchemas,
        List<DoctorCheckItem> checks)
    {
        bool IsOwn(string? s) => string.Equals(resolveSchema(s), currentUser, StringComparison.OrdinalIgnoreCase);

        void Require(string privilege, string reason)
        {
            if (!privs.Contains(privilege))
            {
                checks.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    $"Oracle user '{currentUser}' lacks {privilege} privilege ({reason}).",
                    Hint: $"""GRANT {privilege} TO "{currentUser}"; (or run 'db-migrator sql migrator-user --dialect oracle')"""));
            }
        }

        void RequireGroup(string category, string reason, params string[] requiredPrivileges)
        {
            var missing = requiredPrivileges.Where(p => !privs.Contains(p)).ToList();
            if (missing.Count > 0)
            {
                var list = string.Join(", ", missing);
                checks.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    $"Oracle user '{currentUser}' lacks {category} privilege(s): {list} ({reason}).",
                    Hint: $"""GRANT {list} TO "{currentUser}"; (or run 'db-migrator sql migrator-user --dialect oracle')"""));
            }
        }

        if (touchesOtherSchemas)
        {
            // Core cross-schema DDL baseline: always verified so implicit Oracle requirements
            // (such as IDENTITY columns creating system sequences or COMMENT ON) never fail at runtime.
            RequireGroup(
                "cross-schema table",
                "required to create, alter, and drop tables in other schemas",
                "CREATE ANY TABLE", "ALTER ANY TABLE", "DROP ANY TABLE");

            RequireGroup(
                "cross-schema index",
                "required to create, alter, and drop indexes in other schemas",
                "CREATE ANY INDEX", "ALTER ANY INDEX", "DROP ANY INDEX");

            RequireGroup(
                "cross-schema sequence",
                "required for sequences and IDENTITY columns in other schemas",
                "CREATE ANY SEQUENCE", "ALTER ANY SEQUENCE", "DROP ANY SEQUENCE", "SELECT ANY SEQUENCE");

            Require("COMMENT ANY TABLE", "required for table and column comments in other schemas");
        }
        else
        {
            if (req.TableCreateSchemas.Any(IsOwn) && !privs.Contains("CREATE TABLE") && !privs.Contains("CREATE ANY TABLE"))
            {
                Require("CREATE TABLE", "required to create tables in own schema");
            }

            if (req.SequenceCreateSchemas.Any(IsOwn) && !privs.Contains("CREATE SEQUENCE") && !privs.Contains("CREATE ANY SEQUENCE"))
            {
                Require("CREATE SEQUENCE", "required for sequences and IDENTITY columns in own schema");
            }
        }

        // Script-driven checks: only required when pending scripts actually use these operations.
        if (req.ObjectGrants.Any(g => !IsOwn(g.ObjectSchema)))
        {
            Require("GRANT ANY OBJECT PRIVILEGE", "required to grant object privileges on tables in another schema");
        }

        if (req.ViewCreateSchemas.Any(IsOwn) && !privs.Contains("CREATE VIEW") && !privs.Contains("CREATE ANY VIEW"))
        {
            Require("CREATE VIEW", "required to create views in own schema");
        }

        if (req.ViewCreateSchemas.Any(s => !IsOwn(s)))
        {
            Require("CREATE ANY VIEW", "required to create views in another schema");
        }

        if (req.ViewDropSchemas.Any(s => !IsOwn(s)))
        {
            Require("DROP ANY VIEW", "required to drop views in another schema");
        }

        if (req.ProcedureCreateSchemas.Any(IsOwn) && !privs.Contains("CREATE PROCEDURE") && !privs.Contains("CREATE ANY PROCEDURE"))
        {
            Require("CREATE PROCEDURE", "required to create procedures/functions/packages in own schema");
        }

        if (req.ProcedureCreateSchemas.Any(s => !IsOwn(s)))
        {
            Require("CREATE ANY PROCEDURE", "required to create procedures/functions/packages in another schema");
        }

        if (req.ProcedureAlterSchemas.Any(s => !IsOwn(s)))
        {
            Require("ALTER ANY PROCEDURE", "required to alter procedures/functions/packages in another schema");
        }

        if (req.ProcedureDropSchemas.Any(s => !IsOwn(s)))
        {
            Require("DROP ANY PROCEDURE", "required to drop procedures/functions/packages in another schema");
        }

        if (req.TriggerCreateSchemas.Any(IsOwn) && !privs.Contains("CREATE TRIGGER") && !privs.Contains("CREATE ANY TRIGGER"))
        {
            Require("CREATE TRIGGER", "required to create triggers in own schema");
        }

        if (req.TriggerCreateSchemas.Any(s => !IsOwn(s)))
        {
            Require("CREATE ANY TRIGGER", "required to create triggers in another schema");
        }

        if (req.TriggerAlterSchemas.Any(s => !IsOwn(s)))
        {
            Require("ALTER ANY TRIGGER", "required to alter triggers in another schema");
        }

        if (req.TriggerDropSchemas.Any(s => !IsOwn(s)))
        {
            Require("DROP ANY TRIGGER", "required to drop triggers in another schema");
        }

        if (req.TypeCreateSchemas.Any(IsOwn) && !privs.Contains("CREATE TYPE") && !privs.Contains("CREATE ANY TYPE"))
        {
            Require("CREATE TYPE", "required to create types in own schema");
        }

        if (req.TypeCreateSchemas.Any(s => !IsOwn(s)))
        {
            Require("CREATE ANY TYPE", "required to create types in another schema");
        }

        if (req.TypeAlterSchemas.Any(s => !IsOwn(s)))
        {
            Require("ALTER ANY TYPE", "required to alter types in another schema");
        }

        if (req.TypeDropSchemas.Any(s => !IsOwn(s)))
        {
            Require("DROP ANY TYPE", "required to drop types in another schema");
        }

        if (req.SynonymCreateSchemas.Any(IsOwn) && !privs.Contains("CREATE SYNONYM") && !privs.Contains("CREATE ANY SYNONYM"))
        {
            Require("CREATE SYNONYM", "required to create synonyms in own schema");
        }

        if (req.SynonymCreateSchemas.Any(s => !IsOwn(s)))
        {
            Require("CREATE ANY SYNONYM", "required to create synonyms in another schema");
        }

        if (req.SynonymDropSchemas.Any(s => !IsOwn(s)))
        {
            Require("DROP ANY SYNONYM", "required to drop synonyms in another schema");
        }

        if (req.DmlSelectSchemas.Any(s => !IsOwn(s)))
        {
            Require("SELECT ANY TABLE", "required to query/update/delete tables in another schema");
        }

        if (req.DmlInsertSchemas.Any(s => !IsOwn(s)))
        {
            Require("INSERT ANY TABLE", "required to insert rows into tables in another schema");
        }

        if (req.DmlUpdateSchemas.Any(s => !IsOwn(s)))
        {
            Require("UPDATE ANY TABLE", "required to update rows in tables in another schema");
        }

        if (req.DmlDeleteSchemas.Any(s => !IsOwn(s)))
        {
            Require("DELETE ANY TABLE", "required to delete rows from tables in another schema");
        }
    }

    private static async Task CheckDbmsLockAccessAsync(
        DbConnection conn,
        string currentUser,
        List<DoctorCheckItem> checks,
        CancellationToken ct)
    {
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "SELECT COUNT(*) FROM ALL_TAB_PRIVS WHERE TABLE_SCHEMA = 'SYS' AND TABLE_NAME = 'DBMS_LOCK' AND PRIVILEGE = 'EXECUTE'";
            var count = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
            if (count == 0)
            {
                checks.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    $"Oracle user '{currentUser}' lacks EXECUTE privilege on SYS.DBMS_LOCK (required for migration locking).",
                    Hint: $"""GRANT EXECUTE ON SYS.DBMS_LOCK TO "{currentUser}";"""));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            checks.Add(new DoctorCheckItem(
                DoctorSeverity.Warning,
                $"Could not verify EXECUTE privilege on SYS.DBMS_LOCK for Oracle user '{currentUser}': {ex.Message}",
                Hint: $"""Ensure the user has been granted: GRANT EXECUTE ON SYS.DBMS_LOCK TO "{currentUser}";"""));
        }
    }

    private static async Task CheckParameterViewAccessAsync(
        DbConnection conn,
        string currentUser,
        List<DoctorCheckItem> checks,
        CancellationToken ct)
    {
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT NAME, VALUE FROM V$PARAMETER WHERE NAME IN ('compatible', 'max_string_size')";
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (IsPrivilegeOrMissingViewError(ex))
            {
                checks.Add(new DoctorCheckItem(
                    DoctorSeverity.Warning,
                    $"Oracle user '{currentUser}' lacks SELECT privilege on SYS.V_$PARAMETER (optional; only needed for 'doctor --check-db' Oracle compatibility and MAX_STRING_SIZE checks).",
                    Hint: $"""GRANT SELECT ON SYS.V_$PARAMETER TO "{currentUser}";"""));
            }
            else
            {
                checks.Add(new DoctorCheckItem(
                    DoctorSeverity.Warning,
                    $"Could not query Oracle V$PARAMETER for user '{currentUser}': {ex.Message}"));
            }
        }
    }

    internal static bool IsPrivilegeOrMissingViewError(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            var msg = current.Message;
            if (msg.Contains("ORA-00942", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("ORA-01031", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task CheckTablespaceQuotasAsync(
        DbConnection conn,
        string currentUser,
        string? defaultTablespace,
        DatabasePermissionRequirements req,
        Func<string?, string> resolveSchema,
        List<DoctorCheckItem> checks,
        CancellationToken ct)
    {
        var quotas = new Dictionary<string, (long MaxBytes, long UsedBytes)>(StringComparer.OrdinalIgnoreCase);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT TABLESPACE_NAME, MAX_BYTES, BYTES FROM USER_TS_QUOTAS";
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                quotas[reader.GetString(0)] = (
                    Convert.ToInt64(reader.GetValue(1), System.Globalization.CultureInfo.InvariantCulture),
                    Convert.ToInt64(reader.GetValue(2), System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        var requiredTs = new HashSet<string>(req.Tablespaces, StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(defaultTablespace) &&
            (req.TableCreateSchemas.Any(s => string.Equals(resolveSchema(s), currentUser, StringComparison.OrdinalIgnoreCase)) ||
             req.IndexCreateTables.Any(t => string.Equals(resolveSchema(t.Schema), currentUser, StringComparison.OrdinalIgnoreCase))))
        {
            requiredTs.Add(defaultTablespace);
        }

        foreach (var ts in requiredTs.OrderBy(static t => t, StringComparer.OrdinalIgnoreCase))
        {
            if (!quotas.TryGetValue(ts, out var q) || (q.MaxBytes >= 0 && q.MaxBytes <= q.UsedBytes))
            {
                checks.Add(new DoctorCheckItem(
                    DoctorSeverity.Error,
                    $"Oracle user '{currentUser}' has no available quota on tablespace '{ts}' (will trigger ORA-01950).",
                    Hint: $"""ALTER USER "{currentUser}" QUOTA UNLIMITED ON "{ts}";"""));
            }
        }
    }

    private static async Task CheckForeignKeyReferencesAsync(
        DbConnection conn,
        string currentUser,
        HashSet<string> existingOtherSchemas,
        DatabasePermissionRequirements req,
        Func<string?, string> resolveSchema,
        List<DoctorCheckItem> checks,
        CancellationToken ct)
    {
        var scriptGrantedRefs = new HashSet<(string Grantee, string Owner, string Table)>();
        foreach (var grant in req.ObjectGrants)
        {
            if (string.Equals(grant.Privilege, "REFERENCES", StringComparison.OrdinalIgnoreCase))
            {
                scriptGrantedRefs.Add((
                    resolveSchema(grant.Grantee),
                    resolveSchema(grant.ObjectSchema),
                    grant.ObjectName.ToUpperInvariant()));
            }
        }

        var crossRefs = req.ForeignKeyReferences
            .Select(f => (
                DependentSchema: resolveSchema(f.DependentSchema),
                PrincipalSchema: resolveSchema(f.PrincipalSchema),
                PrincipalTable: f.PrincipalTable.ToUpperInvariant(),
                f.ConstraintName))
            .Where(x =>
                !string.Equals(x.PrincipalSchema, x.DependentSchema, StringComparison.OrdinalIgnoreCase) &&
                (string.Equals(x.PrincipalSchema, currentUser, StringComparison.OrdinalIgnoreCase) ||
                 existingOtherSchemas.Contains(x.PrincipalSchema)) &&
                !scriptGrantedRefs.Contains((x.DependentSchema, x.PrincipalSchema, x.PrincipalTable)))
            .ToList();
        if (crossRefs.Count == 0) return;

        var targetSchemas = crossRefs.Select(x => x.PrincipalSchema).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var targetTableSet = crossRefs.Select(x => x.PrincipalTable).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var existingTables = new HashSet<(string Owner, string Table)>();
        foreach (var ownerBatch in targetSchemas.Chunk(SqlFormatHelper.OracleMaxInListSize))
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = 120;
            OracleCommandHelper.EnableBindByName(cmd);
            var ownerPredicate = SqlFormatHelper.BuildOracleChunkedInPredicate(cmd, "OWNER", "o", ownerBatch);
            cmd.CommandText = $"SELECT OWNER, TABLE_NAME FROM ALL_TABLES WHERE {ownerPredicate}";
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var tableName = reader.GetString(1);
                if (targetTableSet.Contains(tableName))
                {
                    existingTables.Add((reader.GetString(0).ToUpperInvariant(), tableName.ToUpperInvariant()));
                }
            }
        }

        var hasThirdPartyCrossRef = crossRefs.Any(x =>
            !string.Equals(x.DependentSchema, currentUser, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(x.PrincipalSchema, currentUser, StringComparison.OrdinalIgnoreCase));

        var grantedRefs = new HashSet<(string Grantee, string Owner, string Table)>();
        var usedDbaTabPrivs = false;
        if (hasThirdPartyCrossRef)
        {
            try
            {
                foreach (var schemaBatch in targetSchemas.Chunk(SqlFormatHelper.OracleMaxInListSize))
                {
                    await using var cmd = conn.CreateCommand();
                    OracleCommandHelper.EnableBindByName(cmd);
                    var inPredicate = SqlFormatHelper.BuildOracleChunkedInPredicate(cmd, "OWNER", "d", schemaBatch);
                    cmd.CommandText = $"""
                        SELECT GRANTEE, OWNER, TABLE_NAME
                        FROM DBA_TAB_PRIVS
                        WHERE PRIVILEGE = 'REFERENCES' AND {inPredicate}
                        """;
                    await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        grantedRefs.Add((
                            reader.GetString(0).ToUpperInvariant(),
                            reader.GetString(1).ToUpperInvariant(),
                            reader.GetString(2).ToUpperInvariant()));
                    }
                }

                usedDbaTabPrivs = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && IsPrivilegeOrMissingViewError(ex))
            {
                grantedRefs.Clear();
            }
        }

        if (!usedDbaTabPrivs)
        {
            foreach (var schemaBatch in targetSchemas.Chunk(SqlFormatHelper.OracleMaxInListSize))
            {
                await using var cmd = conn.CreateCommand();
                OracleCommandHelper.EnableBindByName(cmd);
                var inPredicate = SqlFormatHelper.BuildOracleChunkedInPredicate(cmd, "TABLE_SCHEMA", "g", schemaBatch);
                cmd.CommandText = $"""
                    SELECT GRANTEE, TABLE_SCHEMA, TABLE_NAME
                    FROM ALL_TAB_PRIVS
                    WHERE PRIVILEGE = 'REFERENCES' AND {inPredicate}
                    """;
                await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    grantedRefs.Add((
                        reader.GetString(0).ToUpperInvariant(),
                        reader.GetString(1).ToUpperInvariant(),
                        reader.GetString(2).ToUpperInvariant()));
                }
            }
        }

        var reported = new HashSet<(string Grantee, string Owner, string Table)>();
        foreach (var (depSchema, prinSchema, prinTable, constraintName) in crossRefs)
        {
            if (existingTables.Contains((prinSchema, prinTable)) &&
                !grantedRefs.Contains((depSchema, prinSchema, prinTable)) &&
                reported.Add((depSchema, prinSchema, prinTable)))
            {
                var fkLabel = string.IsNullOrWhiteSpace(constraintName) ? string.Empty : $" (required by '{constraintName}')";
                var isThirdPartyUnverifiable = !usedDbaTabPrivs &&
                    !string.Equals(depSchema, currentUser, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(prinSchema, currentUser, StringComparison.OrdinalIgnoreCase);

                if (isThirdPartyUnverifiable)
                {
                    checks.Add(new DoctorCheckItem(
                        DoctorSeverity.Warning,
                        $"Could not confirm via ALL_TAB_PRIVS whether Oracle schema '{depSchema}' has direct REFERENCES privilege on '{prinSchema}.{prinTable}'{fkLabel} (grants made by other users are hidden from '{currentUser}').",
                        Hint: $"""Ensure this grant exists or enable WithReferenceGrants(): GRANT REFERENCES ON "{prinSchema}"."{prinTable}" TO "{depSchema}";"""));
                }
                else
                {
                    checks.Add(new DoctorCheckItem(
                        DoctorSeverity.Error,
                        $"Oracle schema '{depSchema}' lacks direct REFERENCES privilege on '{prinSchema}.{prinTable}'{fkLabel}.",
                        Hint: $"""GRANT REFERENCES ON "{prinSchema}"."{prinTable}" TO "{depSchema}";"""));
                }
            }
        }
    }

    private static async Task<(string User, string? DefaultTablespace)> ReadUserInfoAsync(DbConnection conn, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT USERNAME, DEFAULT_TABLESPACE FROM USER_USERS";
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return (reader.GetString(0).ToUpperInvariant(), reader.IsDBNull(1) ? null : reader.GetString(1));
        }

        return ("USER", null);
    }

    private static async Task<HashSet<string>> ReadSessionPrivilegesAsync(DbConnection conn, CancellationToken ct)
    {
        var privs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT PRIVILEGE FROM SESSION_PRIVS";
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            privs.Add(reader.GetString(0));
        }

        return privs;
    }

    private static async Task<HashSet<string>> ReadExistingUsersAsync(
        DbConnection conn,
        HashSet<string> schemas,
        CancellationToken ct)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (schemas.Count == 0) return found;

        foreach (var schemaBatch in schemas.Chunk(SqlFormatHelper.OracleMaxInListSize))
        {
            await using var cmd = conn.CreateCommand();
            OracleCommandHelper.EnableBindByName(cmd);
            var inPredicate = SqlFormatHelper.BuildOracleChunkedInPredicate(cmd, "USERNAME", "u", schemaBatch);
            cmd.CommandText = $"SELECT USERNAME FROM ALL_USERS WHERE {inPredicate}";
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                found.Add(reader.GetString(0).ToUpperInvariant());
            }
        }

        return found;
    }
}
