using DotNetEnv;
using Oracle.ManagedDataAccess.Client;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Services;
using SharpPersistence.Migrator.Models;

namespace SharpPersistence.Migrator.Tests;

/// <summary>
/// Opt-in live Oracle integration tests.
/// Loads <c>SHARP_PERSISTENCE_ORACLE_TEST_CONN</c> from a gitignored <c>.env</c> file or environment variable.
/// Automatically skipped in CI (<c>CI=true</c>) or when the connection string is unset.
/// </summary>
public sealed class OracleIntegrationTests
{
    private const string EnvVarName = "SHARP_PERSISTENCE_ORACLE_TEST_CONN";
    private static readonly Lazy<string?> CachedConnectionString = new(ResolveConnectionString);

    private static string? ResolveConnectionString()
    {
        if (string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        Env.TraversePath().Load();
        var value = Environment.GetEnvironmentVariable(EnvVarName);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static string RequireOracleConnectionString()
    {
        if (string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase))
        {
            Assert.Skip("Oracle integration tests are disabled in CI.");
        }

        var connStr = CachedConnectionString.Value;
        if (string.IsNullOrWhiteSpace(connStr))
        {
            Assert.Skip($"Set {EnvVarName} in a gitignored .env file or environment variable to run live Oracle integration tests.");
        }

        return connStr!;
    }

    private sealed class OraCategory
    {
        public long Id { get; set; }
        public string Code { get; set; } = string.Empty;
    }

    private sealed class OraItem
    {
        public long Id { get; set; }
        public long CategoryId { get; set; }
        public string Name { get; set; } = string.Empty;
        public decimal Price { get; set; }
    }

#if NET11_0_OR_GREATER
    private const string TfmTag = "N11";
#else
    private const string TfmTag = "N10";
#endif

    private const string CatTable = $"SP_IT_{TfmTag}_CAT";
    private const string ItemTable = $"SP_IT_{TfmTag}_ITEM";
    private const string CatCodeUx = $"UX_SP_IT_{TfmTag}_CAT_CODE";
    private const string ItemCatFk = $"FK_SP_IT_{TfmTag}_ITEM_CAT";
    private const string ItemCatIx = $"IX_SP_IT_{TfmTag}_ITEM_CAT";
    private const string ItemPriceCk = $"CK_SP_IT_{TfmTag}_ITEM_PRICE";

    private sealed class OraCategoryConfig : IEntityConfiguration<OraCategory>
    {
        public void Configure(EntityBuilder<OraCategory> builder)
        {
            builder.ToTable(CatTable);
            builder.Property(x => x.Code).HasMaxLength(64);
            builder.HasIndex(x => x.Code)
                .IsUnique()
                .HasDatabaseName(CatCodeUx);
        }
    }

    private sealed class OraItemConfig : IEntityConfiguration<OraItem>
    {
        public void Configure(EntityBuilder<OraItem> builder)
        {
            builder.ToTable(ItemTable);
            builder.Property(x => x.Name).HasMaxLength(120);
            builder.Property(x => x.Price).HasPrecision(18, 2);
            builder.HasForeignKey(x => x.CategoryId)
                .References<OraCategory>(c => c.Id)
                .HasConstraintName(ItemCatFk)
                .OnDelete(DbReferentialAction.Restrict);
            builder.HasIndex(x => x.CategoryId)
                .HasDatabaseName(ItemCatIx);
            builder.HasCheckConstraint(
                ItemPriceCk,
                expr => expr.Column(x => x.Price).GreaterThanOrEqual(0));
        }
    }

    private sealed class OraTestRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder builder)
        {
            builder.Map<OraCategory, OraCategoryConfig>();
            builder.Map<OraItem, OraItemConfig>();
        }
    }

    private static (DbMigrator Migrator, string TempDir) CreateMigrator(string connStr)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sp_ora_it_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var options = new DbMigratorOptionsBuilder()
            .UseOracle(() => new OracleConnection(connStr))
            .UseNamingConvention(SqlIdentifierCase.UpperSnakeCase)
            .AddRegistry<OraTestRegistry>()
            .Build();

        options.OverrideRootPath(tempDir);

        var migrator = new DbMigrator(options, new EmptyServiceProvider());
        return (migrator, tempDir);
    }

    private static async Task CleanupOracleObjectsAsync(string connStr, IReadOnlyList<Guid> scriptIds)
    {
        try
        {
            await using var conn = new OracleConnection(connStr);
            await conn.OpenAsync();

            foreach (var table in new[] { ItemTable, CatTable })
            {
                await using var dropCmd = conn.CreateCommand();
                dropCmd.CommandText = $"""BEGIN EXECUTE IMMEDIATE 'DROP TABLE "{table}" CASCADE CONSTRAINTS PURGE'; EXCEPTION WHEN OTHERS THEN IF SQLCODE != -942 THEN RAISE; END IF; END;""";
                await dropCmd.ExecuteNonQueryAsync();
            }

            foreach (var id in scriptIds)
            {
                await using var delCmd = conn.CreateCommand();
                delCmd.BindByName = true;
                delCmd.CommandText = $"""BEGIN DELETE FROM "{DbMigratorConsts.HistoryTableName}" WHERE "script_id" = :id; COMMIT; EXCEPTION WHEN OTHERS THEN NULL; END;""";
                delCmd.Parameters.Add("id", id.ToString("N"));
                await delCmd.ExecuteNonQueryAsync();
            }
        }
        catch
        {
            // Best-effort cleanup for external sandbox DB.
        }
    }

    [Fact]
    public async Task EndToEnd_GenerateMigrateAndDoctorCheckDb_PassesOnCleanOracleSchema()
    {
        var connStr = RequireOracleConnectionString();
        var ct = TestContext.Current.CancellationToken;
        var (migrator, tempDir) = CreateMigrator(connStr);
        var generatedIds = new List<Guid>();

        try
        {
            await CleanupOracleObjectsAsync(connStr, []);
            var generated = await migrator.GenerateAsync("InitialOracle", interactiveRenamePrompt: false, ct: ct);
            Assert.NotEmpty(generated);
            foreach (var item in generated)
            {
                if (!string.IsNullOrWhiteSpace(item.ScriptPath) &&
                    MigrationScriptHeader.TryParseIdFromFileName(item.ScriptPath, out var id))
                {
                    generatedIds.Add(id);
                }
            }

            var applied = await migrator.MigrateAsync(cancellationToken: ct);
            Assert.NotEmpty(applied);

            var doctor = await migrator.DiagnoseAsync(checkDatabase: true, ct: ct);
            Assert.False(doctor.HasErrors, string.Join(Environment.NewLine, doctor.DatabaseChecks.Select(c => $"{c.Severity}: {c.Message}")));
        }
        finally
        {
            await CleanupOracleObjectsAsync(connStr, generatedIds);
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task DoctorSchemaDrift_DetectsDroppedFkIndexCheckAndExtraColumnOnOracle()
    {
        var connStr = RequireOracleConnectionString();
        var ct = TestContext.Current.CancellationToken;
        var (migrator, tempDir) = CreateMigrator(connStr);
        var generatedIds = new List<Guid>();

        try
        {
            await CleanupOracleObjectsAsync(connStr, []);
            var generated = await migrator.GenerateAsync("InitialDriftOracle", interactiveRenamePrompt: false, ct: ct);
            foreach (var item in generated)
            {
                if (!string.IsNullOrWhiteSpace(item.ScriptPath) &&
                    MigrationScriptHeader.TryParseIdFromFileName(item.ScriptPath, out var id))
                {
                    generatedIds.Add(id);
                }
            }

            await migrator.MigrateAsync(cancellationToken: ct);

            await using (var conn = new OracleConnection(connStr))
            {
                await conn.OpenAsync(ct);
                foreach (var sql in new[]
                {
                    $"ALTER TABLE \"{ItemTable}\" DROP CONSTRAINT \"{ItemCatFk}\"",
                    $"DROP INDEX \"{ItemCatIx}\"",
                    $"ALTER TABLE \"{ItemTable}\" DROP CONSTRAINT \"{ItemPriceCk}\"",
                    $"""ALTER TABLE "{ItemTable}" ADD "DRIFT_EXTRA_COL" VARCHAR2(50)"""
                })
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = sql;
                    await cmd.ExecuteNonQueryAsync(ct);
                }
            }

            var doctor = await migrator.DiagnoseAsync(checkDatabase: true, ct: ct);
            Assert.True(doctor.HasErrors);
            var dbMessages = doctor.DatabaseChecks.Select(c => c.Message).ToList();
            Assert.Contains(dbMessages, m => m.Contains(ItemCatFk, StringComparison.OrdinalIgnoreCase));
            Assert.Contains(dbMessages, m => m.Contains(ItemCatIx, StringComparison.OrdinalIgnoreCase));
            Assert.Contains(dbMessages, m => m.Contains(ItemPriceCk, StringComparison.OrdinalIgnoreCase));
            Assert.Contains(dbMessages, m => m.Contains("DRIFT_EXTRA_COL", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            await CleanupOracleObjectsAsync(connStr, generatedIds);
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private const string UndoTable = $"SP_IT_{TfmTag}_UNDO";
    private const string UndoFuncIx = $"IX_SP_IT_{TfmTag}_UNDO_LCODE";

    private sealed class OraUndoEntityV1
    {
        public long Id { get; set; }
        public string Code { get; set; } = string.Empty;
    }

    private sealed class OraUndoEntityV2
    {
        public long Id { get; set; }
        public string Code { get; set; } = string.Empty;
        public string? Note { get; set; }
    }

    private static bool _useUndoV2;

    private sealed class OraUndoEntityV1Config : IEntityConfiguration<OraUndoEntityV1>
    {
        public void Configure(EntityBuilder<OraUndoEntityV1> builder)
        {
            builder.ToTable(UndoTable);
            builder.Property(x => x.Code).HasMaxLength(64);
        }
    }

    private sealed class OraUndoEntityV2Config : IEntityConfiguration<OraUndoEntityV2>
    {
        public void Configure(EntityBuilder<OraUndoEntityV2> builder)
        {
            builder.ToTable(UndoTable);
            builder.Property(x => x.Code).HasMaxLength(64);
            builder.Property(x => x.Note).HasMaxLength(200);
            builder.HasFunctionalIndex(UndoFuncIx, expr => expr.Column(x => x.Code).Lower());
        }
    }

    private sealed class OraUndoRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder builder)
        {
            if (!_useUndoV2)
            {
                builder.Map<OraUndoEntityV1, OraUndoEntityV1Config>();
            }
            else
            {
                builder.Map<OraUndoEntityV2, OraUndoEntityV2Config>();
            }
        }
    }

    [Fact]
    public async Task LiveOracle_FunctionalIndex_And_Undo_EndToEnd()
    {
        var connStr = RequireOracleConnectionString();
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), $"sp_ora_undo_it_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var generatedIds = new List<Guid>();

        DbMigrator BuildMgr()
        {
            var options = new DbMigratorOptionsBuilder()
                .UseOracle(() => new OracleConnection(connStr))
                .UseNamingConvention(SqlIdentifierCase.UpperSnakeCase)
                .AllowMigrationUndoIf(() => true)
                .AddRegistry<OraUndoRegistry>()
                .Build();
            options.OverrideRootPath(tempDir);
            return new DbMigrator(options, new EmptyServiceProvider());
        }

        async Task CleanupUndoAsync()
        {
            try
            {
                await using var conn = new OracleConnection(connStr);
                await conn.OpenAsync();
                await using (var dropCmd = conn.CreateCommand())
                {
                    dropCmd.CommandText = $"""BEGIN EXECUTE IMMEDIATE 'DROP TABLE "{UndoTable}" CASCADE CONSTRAINTS PURGE'; EXCEPTION WHEN OTHERS THEN IF SQLCODE != -942 THEN RAISE; END IF; END;""";
                    await dropCmd.ExecuteNonQueryAsync();
                }

                foreach (var id in generatedIds)
                {
                    await using var delCmd = conn.CreateCommand();
                    delCmd.BindByName = true;
                    delCmd.CommandText = $"""BEGIN DELETE FROM "{DbMigratorConsts.HistoryTableName}" WHERE "script_id" = :id; COMMIT; EXCEPTION WHEN OTHERS THEN NULL; END;""";
                    delCmd.Parameters.Add("id", id.ToString("N"));
                    await delCmd.ExecuteNonQueryAsync();
                }
            }
            catch
            {
                // Best-effort cleanup for external sandbox DB.
            }
        }

        try
        {
            await CleanupUndoAsync();

            // Step 1: Generate & migrate V1 table
            _useUndoV2 = false;
            var mgr1 = BuildMgr();
            var gen1 = await mgr1.GenerateAsync("InitUndoOracle", interactiveRenamePrompt: false, ct: ct);
            var id1 = MigrationScriptHeader.TryParseIdFromFileName(gen1[0].ScriptPath!, out var parsed1) ? parsed1 : Guid.Empty;
            generatedIds.Add(id1);
            await mgr1.MigrateAsync(cancellationToken: ct);

            // Step 2: Generate & migrate V2 (adds Note column + LOWER(CODE) functional index)
            await Task.Delay(1100, ct);
            _useUndoV2 = true;
            var mgr2 = BuildMgr();
            var gen2 = await mgr2.GenerateAsync("AddNoteAndFuncIdx", interactiveRenamePrompt: false, ct: ct);
            var id2 = MigrationScriptHeader.TryParseIdFromFileName(gen2[0].ScriptPath!, out var parsed2) ? parsed2 : Guid.Empty;
            generatedIds.Add(id2);
            await mgr2.MigrateAsync(cancellationToken: ct);

            // Verify live Oracle drift check passes with functional index present
            var doctorV2 = await mgr2.DiagnoseAsync(checkDatabase: true, ct: ct);
            Assert.False(doctorV2.HasErrors, string.Join(Environment.NewLine, doctorV2.DatabaseChecks.Select(c => $"{c.Severity}: {c.Message}")));

            // Step 3: Undo V2 -> drops Note column, drops functional index, deletes history row for id2
            var undo2 = await mgr2.UndoAsync(new UndoOptions { RegistryName = nameof(OraUndoRegistry), Steps = 1 }, cancellationToken: ct);
            Assert.Single(undo2.UndoneScripts);

            var appliedAfterUndo2 = await mgr1.GetAppliedMigrationsAsync(ct);
            Assert.Contains(appliedAfterUndo2, a => a.ScriptId == id1);
            Assert.DoesNotContain(appliedAfterUndo2, a => a.ScriptId == id2);

            // Step 4: Undo V1 -> drops UndoTable, deletes history row for id1
            var undo1 = await mgr1.UndoAsync(new UndoOptions { RegistryName = nameof(OraUndoRegistry), Steps = 1 }, cancellationToken: ct);
            Assert.Single(undo1.UndoneScripts);

            var appliedAfterUndo1 = await mgr1.GetAppliedMigrationsAsync(ct);
            Assert.DoesNotContain(appliedAfterUndo1, a => a.ScriptId == id1);

            await using var checkConn = new OracleConnection(connStr);
            await checkConn.OpenAsync(ct);
            await using var checkCmd = checkConn.CreateCommand();
            checkCmd.CommandText = $"SELECT COUNT(*) FROM USER_TABLES WHERE TABLE_NAME = '{UndoTable}'";
            var tableCount = Convert.ToInt32(await checkCmd.ExecuteScalarAsync(ct));
            Assert.Equal(0, tableCount);
        }
        finally
        {
            _useUndoV2 = false;
            await CleanupUndoAsync();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Oracle_AllTabPrivsGrantReferencesGuardAndPermissionChecker_WorkOnLiveOracle()
    {
        var connStr = RequireOracleConnectionString();
        var ct = TestContext.Current.CancellationToken;
        const string parentTable = "SP_TEST_REF_GRANT_PARENT";

        await using var conn = new OracleConnection(connStr);
        await conn.OpenAsync(ct);

        string currentUser;
        await using (var userCmd = conn.CreateCommand())
        {
            userCmd.CommandText = "SELECT USER FROM DUAL";
            currentUser = ((string)(await userCmd.ExecuteScalarAsync(ct))!).Trim().ToUpperInvariant();
        }

        try
        {
            await using (var createCmd = conn.CreateCommand())
            {
                createCmd.CommandText = $"""
                    BEGIN
                        EXECUTE IMMEDIATE 'DROP TABLE "{currentUser}"."{parentTable}" CASCADE CONSTRAINTS';
                    EXCEPTION
                        WHEN OTHERS THEN IF SQLCODE != -942 THEN RAISE; END IF;
                    END;
                    """;
                await createCmd.ExecuteNonQueryAsync(ct);

                createCmd.CommandText = $"""CREATE TABLE "{currentUser}"."{parentTable}" ("ID" NUMBER(19) PRIMARY KEY)""";
                await createCmd.ExecuteNonQueryAsync(ct);
            }

            var dialect = new SharpPersistence.Migrator.Dialects.OracleMigrationDialect();
            var sql = new SharpPersistence.Migrator.Dialects.OracleDialectGenerator().GenerateSql(
            [
                new SharpPersistence.Migrator.Diffing.AddForeignKeyOp(
                    "PUBLIC",
                    "DUMMY_CHILD",
                    new SharpPersistence.Migrator.Models.ForeignKeySchema
                    {
                        Name = "FK_DUMMY_REF_TEST",
                        DependentColumns = ["PARENT_ID"],
                        PrincipalSchema = currentUser,
                        PrincipalTable = parentTable,
                        PrincipalColumns = ["ID"]
                    })
            ]);

            var statements = dialect.SplitScriptStatements(sql).ToList();
            Assert.Equal(2, statements.Count);
            var grantBlock = statements[0];
            Assert.Contains("ALL_TAB_PRIVS", grantBlock, StringComparison.Ordinal);
            Assert.Contains("GRANT REFERENCES ON", grantBlock, StringComparison.Ordinal);

            // Execute the generated ALL_TAB_PRIVS + GRANT REFERENCES PL/SQL block twice (grant + idempotent no-op)
            await using (var execCmd = conn.CreateCommand())
            {
                execCmd.CommandText = grantBlock;
                await execCmd.ExecuteNonQueryAsync(ct);
                await execCmd.ExecuteNonQueryAsync(ct);
            }

            // Verify OraclePermissionChecker's ALL_TAB_PRIVS / DBA_TAB_PRIVS SQL executes cleanly on live Oracle
            var req = SqlPermissionRequirementExtractor.Extract(
                [sql],
                new DbMigratorOptions { Dialect = SqlDialect.Oracle },
                dialect,
                historyTableExists: true);
            var checks = await SharpPersistence.Migrator.Dialects.OraclePermissionChecker.CheckAsync(conn, req, ct);
            Assert.DoesNotContain(checks, c => c.Message.Contains("ORA-", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            await using var dropCmd = conn.CreateCommand();
            dropCmd.CommandText = $"""
                BEGIN
                    EXECUTE IMMEDIATE 'DROP TABLE "{currentUser}"."{parentTable}" CASCADE CONSTRAINTS';
                EXCEPTION
                    WHEN OTHERS THEN IF SQLCODE != -942 THEN RAISE; END IF;
                END;
                """;
            await dropCmd.ExecuteNonQueryAsync(ct);
        }
    }
}
