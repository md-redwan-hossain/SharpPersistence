using DotNetEnv;
using Oracle.ManagedDataAccess.Client;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Services;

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
                dropCmd.CommandText = $"BEGIN EXECUTE IMMEDIATE 'DROP TABLE \"{table}\" CASCADE CONSTRAINTS PURGE'; EXCEPTION WHEN OTHERS THEN IF SQLCODE != -942 THEN RAISE; END IF; END;";
                await dropCmd.ExecuteNonQueryAsync();
            }

            foreach (var id in scriptIds)
            {
                await using var delCmd = conn.CreateCommand();
                delCmd.BindByName = true;
                delCmd.CommandText = $"BEGIN DELETE FROM \"{DbMigratorConsts.HistoryTableName}\" WHERE \"script_id\" = :id; COMMIT; EXCEPTION WHEN OTHERS THEN NULL; END;";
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
                    $"ALTER TABLE \"{ItemTable}\" ADD \"DRIFT_EXTRA_COL\" VARCHAR2(50)"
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
}
