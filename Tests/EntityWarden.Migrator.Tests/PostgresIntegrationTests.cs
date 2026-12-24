using EntityWarden.Builders;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using EntityWarden.Abstractions;
using EntityWarden.Configuration;
using EntityWarden.Dialects;
using EntityWarden.Diffing;
using EntityWarden.Enums;
using EntityWarden.Models;
using EntityWarden.PostgreSql;
using EntityWarden.Services;
using Shouldly;
using Testcontainers.PostgreSql;

namespace EntityWarden.Migrator.Tests;

[CollectionDefinition(Name)]
public sealed class PostgresIntegrationCollection : ICollectionFixture<PostgresContainerFixture>
{
    public const string Name = "PostgresIntegration";
}

public sealed class PostgresContainerFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:18")
        .WithDatabase("migrator_test_db")
        .WithUsername("migrator_test_user")
        .WithPassword("migrator_test_user")
        .Build();

    public string ConnectionString => _postgres.GetConnectionString();

    public async ValueTask InitializeAsync() => await _postgres.StartAsync();

    public async ValueTask DisposeAsync() => await _postgres.DisposeAsync();

    public async Task<string> CreateIsolatedDatabaseAsync(CancellationToken ct)
    {
        var dbName = $"sp_mig_{Guid.NewGuid():N}";
        await using var adminConn = new NpgsqlConnection(ConnectionString);
        await adminConn.OpenAsync(ct);

        await using var cmd = adminConn.CreateCommand();
        cmd.CommandText = $"""CREATE DATABASE "{dbName}";""";
        await cmd.ExecuteNonQueryAsync(ct);

        var csb = new NpgsqlConnectionStringBuilder(ConnectionString)
        {
            Database = dbName
        };
        return csb.ConnectionString;
    }
}

[Collection(PostgresIntegrationCollection.Name)]
[Trait("Category", "Integration")]
public sealed class PostgresIntegrationTests(PostgresContainerFixture fixture)
{
    private enum BookingStatus
    {
        Pending,
        Confirmed,
        Cancelled
    }

    private sealed class PgCustomer
    {
        public Guid Id { get; set; }
        public string FullName { get; set; } = string.Empty;
        public string? Email { get; set; }
    }

    private sealed class PgBooking
    {
        public long Id { get; set; }
        public Guid CustomerId { get; set; }
        public int RoomId { get; set; }
        public decimal Amount { get; set; }
        public BookingStatus Status { get; set; }
        public DateTimeOffset StartsAt { get; set; }
        public DateTimeOffset EndsAt { get; set; }
    }

    private sealed class PgBookingRegistryV1 : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Entity<PgCustomer>(e =>
            {
                e.ToTable("pg_customers");
                e.Property(x => x.FullName).HasMaxLength(150);
                e.Ignore(x => x.Email);
            });

            registry.Entity<PgBooking>(e =>
            {
                e.ToTable("pg_bookings");
                e.HasForeignKey(x => x.CustomerId)
                    .References<PgCustomer>(c => c.Id)
                    .HasConstraintName("fk_pg_bookings_customer_id")
                    .OnDelete(DbReferentialAction.Restrict);
                e.HasCheckConstraint("ck_pg_bookings_amount", cc => cc.Column(x => x.Amount).GreaterThan(0));
                e.HasExclusionConstraint("excl_pg_bookings_room_slot")
                    .WithElement(x => x.RoomId, PostgresExclusionOperator.Equals)
                    .WithExpression(
                        expr => expr.Raw("""tstzrange("starts_at", "ends_at", '[)')"""),
                        PostgresExclusionOperator.Overlaps);
                e.HasIndex(x => x.CustomerId).HasDatabaseName("ix_pg_bookings_customer_id");
            });
        }
    }

    private sealed class PgBookingRegistryV2 : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Entity<PgCustomer>(e =>
            {
                e.ToTable("pg_customers");
                e.Property(x => x.FullName).HasMaxLength(200);
                e.Property(x => x.Email).HasMaxLength(255);
                e.HasIndex(x => x.Email).IsUnique().HasDatabaseName("uq_pg_customers_email");
            });

            registry.Entity<PgBooking>(e =>
            {
                e.ToTable("pg_bookings");
                e.HasForeignKey(x => x.CustomerId)
                    .References<PgCustomer>(c => c.Id)
                    .HasConstraintName("fk_pg_bookings_customer_id")
                    .OnDelete(DbReferentialAction.Restrict);
                e.HasCheckConstraint("ck_pg_bookings_amount", cc => cc.Column(x => x.Amount).GreaterThan(0));
                e.HasExclusionConstraint("excl_pg_bookings_room_slot")
                    .WithElement(x => x.RoomId, PostgresExclusionOperator.Equals)
                    .WithExpression(
                        expr => expr.Raw("""tstzrange("starts_at", "ends_at", '[)')"""),
                        PostgresExclusionOperator.Overlaps);
                e.HasIndex(x => x.CustomerId).HasDatabaseName("ix_pg_bookings_customer_id");
            });
        }
    }

    private static DbMigrator BuildManager(
        string connectionString,
        string tempRoot,
        IEntityRegistry registry)
    {
        var services = new ServiceCollection();
        services.AddDbMigrator(opt =>
        {
            opt.UsePostgreSql(() => new NpgsqlConnection(connectionString))
                .HasPostgresExtension("btree_gist")
                .HasPostgresEnum<BookingStatus>("booking_status");
            opt.UseRootPath(tempRoot)
                .AddRegistry(registry);
        });

        var provider = services.BuildServiceProvider();
        return (DbMigrator)provider.GetRequiredService<IDbMigrator>();
    }

    [Fact]
    public async Task GenerateAndMigrate_CreatesExtensionsEnumsTablesConstraintsAndEnforcesRulesInPostgres()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConnectionString = await fixture.CreateIsolatedDatabaseAsync(ct);
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sp_pg_int_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var manager = BuildManager(dbConnectionString, tempRoot, new PgBookingRegistryV1());

            var generated = await manager.GenerateAsync("Initial", interactiveRenamePrompt: false, ct: ct);
            generated.Count.ShouldBe(2); // _global (btree_gist + enum) + PgBookingRegistryV1

            var applied = await manager.MigrateAsync(cancellationToken: ct);
            applied.Count.ShouldBe(2);

            (await manager.GetPendingMigrationsAsync(ct)).ShouldBeEmpty();
            var report = await manager.DiagnoseAsync(checkDatabase: true, ct: ct);
            report.HasErrors.ShouldBeFalse();

            // Verify live PostgreSQL enforces check constraint & GiST exclusion constraint
            await using var conn = new NpgsqlConnection(dbConnectionString);
            await conn.OpenAsync(ct);

            var customerId = Guid.NewGuid();
            await using (var insertCustomer = conn.CreateCommand())
            {
                insertCustomer.CommandText = """INSERT INTO "pg_customers" ("id", "full_name") VALUES (@id, 'Alice');""";
                insertCustomer.Parameters.AddWithValue("@id", customerId);
                await insertCustomer.ExecuteNonQueryAsync(ct);
            }

            // Valid booking succeeds
            await using (var validBooking = conn.CreateCommand())
            {
                validBooking.CommandText = """
                    INSERT INTO "pg_bookings" ("id", "customer_id", "room_id", "amount", "status", "starts_at", "ends_at")
                    VALUES (1, @cid, 101, 250.00, 'confirmed'::"booking_status", '2026-12-01T10:00:00Z', '2026-12-01T12:00:00Z');
                    """;
                validBooking.Parameters.AddWithValue("@cid", customerId);
                await validBooking.ExecuteNonQueryAsync(ct);
            }

            // Check constraint rejects amount <= 0 (SQLSTATE 23514)
            var checkEx = await Should.ThrowAsync<PostgresException>(async () =>
            {
                await using var badAmount = conn.CreateCommand();
                badAmount.CommandText = """
                    INSERT INTO "pg_bookings" ("id", "customer_id", "room_id", "amount", "status", "starts_at", "ends_at")
                    VALUES (2, @cid, 102, 0.00, 'pending'::"booking_status", '2026-12-01T10:00:00Z', '2026-12-01T12:00:00Z');
                    """;
                badAmount.Parameters.AddWithValue("@cid", customerId);
                await badAmount.ExecuteNonQueryAsync(ct);
            });
            checkEx.SqlState.ShouldBe("23514");

            // Exclusion constraint rejects overlapping booking in same room (SQLSTATE 23P01)
            var exclEx = await Should.ThrowAsync<PostgresException>(async () =>
            {
                await using var overlapping = conn.CreateCommand();
                overlapping.CommandText = """
                    INSERT INTO "pg_bookings" ("id", "customer_id", "room_id", "amount", "status", "starts_at", "ends_at")
                    VALUES (3, @cid, 101, 150.00, 'pending'::"booking_status", '2026-12-01T11:00:00Z', '2026-12-01T13:00:00Z');
                    """;
                overlapping.Parameters.AddWithValue("@cid", customerId);
                await overlapping.ExecuteNonQueryAsync(ct);
            });
            exclEx.SqlState.ShouldBe("23P01");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task IncrementalMigration_AppliesV1ThenV2AndMatchesLiveSchema()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConnectionString = await fixture.CreateIsolatedDatabaseAsync(ct);
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sp_pg_inc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var managerV1 = BuildManager(dbConnectionString, tempRoot, new PgBookingRegistryV1());
            await managerV1.GenerateAsync("Initial", interactiveRenamePrompt: false, ct: ct);
            await managerV1.MigrateAsync(cancellationToken: ct);

            // Copy V1 snapshot under V2's registry name to simulate evolving the same registry
            var stateDir = Path.Combine(tempRoot, DbMigratorConsts.SnapshotsDirectory);
            File.Copy(
                Path.Combine(stateDir, $"{nameof(PgBookingRegistryV1)}.json"),
                Path.Combine(stateDir, $"{nameof(PgBookingRegistryV2)}.json"));

            var managerV2 = BuildManager(dbConnectionString, tempRoot, new PgBookingRegistryV2());
            var v2Generated = await managerV2.GenerateAsync("AddCustomerEmail", interactiveRenamePrompt: false, ct: ct);
            v2Generated.ShouldContain(g => g.RegistryName == nameof(PgBookingRegistryV2));

            var v2Applied = await managerV2.MigrateAsync(cancellationToken: ct);
            v2Applied.ShouldContain(s => s.Contains("add_customer_email", StringComparison.Ordinal));

            var v2Report = await managerV2.DiagnoseAsync(checkDatabase: true, ct: ct);
            v2Report.HasErrors.ShouldBeFalse();
            var statuses = await managerV2.GetStatusAsync(ct);
            statuses.ShouldAllBe(s => s.IsApplied && !s.HasChecksumMismatch);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task DoctorCheckDb_IsReadOnlyBeforeMigrate_PassesAfterMigrate_AndDetectsLiveDiffsAndTamperedScripts()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConnectionString = await fixture.CreateIsolatedDatabaseAsync(ct);
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sp_pg_doc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var manager = BuildManager(dbConnectionString, tempRoot, new PgBookingRegistryV1());
            var generated = await manager.GenerateAsync("Initial", interactiveRenamePrompt: false, ct: ct);
            var mainScriptPath = generated.First(g => g.RegistryName == nameof(PgBookingRegistryV1)).ScriptPath!;

            // 1. Before MigrateAsync: doctor --check-db must NOT create __entity_warden_logs
            var beforeReport = await manager.DiagnoseAsync(checkDatabase: true, ct: ct);
            beforeReport.DatabaseChecks.ShouldContain(c =>
                c.Severity == DoctorSeverity.Warning &&
                c.Message.Contains("__entity_warden_logs", StringComparison.Ordinal) &&
                c.Message.Contains("does not exist yet", StringComparison.Ordinal));
            beforeReport.DatabaseChecks.ShouldContain(c =>
                c.Severity == DoctorSeverity.Error &&
                c.Message.Contains("Live database does not match your migration scripts", StringComparison.Ordinal));

            // Confirm __entity_warden_logs was genuinely not created (read-only guarantee)
            await using (var verifyConn = new NpgsqlConnection(dbConnectionString))
            {
                await verifyConn.OpenAsync(ct);
                await using var checkCmd = verifyConn.CreateCommand();
                checkCmd.CommandText = """SELECT to_regclass('"public"."__entity_warden_logs"') IS NOT NULL;""";
                (await checkCmd.ExecuteScalarAsync(ct)).ShouldBe(false);
            }

            // 2. Apply migrations -> doctor --check-db passes cleanly
            await manager.MigrateAsync(cancellationToken: ct);
            var healthyReport = await manager.DiagnoseAsync(checkDatabase: true, ct: ct);
            healthyReport.HasErrors.ShouldBeFalse();
            healthyReport.MigrationCoverageChecks.ShouldContain(c =>
                c.Severity == DoctorSeverity.Pass &&
                c.Message == "All entity changes are covered by migration scripts");
            healthyReport.DatabaseChecks.ShouldContain(c =>
                c.Severity == DoctorSeverity.Pass &&
                c.Message == "Live database matches your migration scripts");

            // 3. Manually alter live DB + tamper with an applied script -> doctor catches BOTH
            await using (var tamperConn = new NpgsqlConnection(dbConnectionString))
            {
                await tamperConn.OpenAsync(ct);
                await using var alterCmd = tamperConn.CreateCommand();
                alterCmd.CommandText = """ALTER TABLE "pg_customers" ADD COLUMN "manual_extra" text;""";
                await alterCmd.ExecuteNonQueryAsync(ct);
            }

            await File.AppendAllTextAsync(mainScriptPath, $"{Environment.NewLine}-- tampered{Environment.NewLine}", ct);

            var driftedReport = await manager.DiagnoseAsync(checkDatabase: true, ct: ct);
            driftedReport.HasErrors.ShouldBeTrue();
            driftedReport.DatabaseChecks.ShouldContain(c =>
                c.Severity == DoctorSeverity.Error &&
                c.Message.Contains("modified script(s) after being applied", StringComparison.Ordinal));
            driftedReport.DatabaseChecks.ShouldContain(c =>
                c.Severity == DoctorSeverity.Error &&
                c.Message.Contains("manual_extra", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ConcurrentMigrateAsync_AdvisoryLockSerializesExecutionWithoutErrors()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConnectionString = await fixture.CreateIsolatedDatabaseAsync(ct);
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sp_pg_lock_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var managerA = BuildManager(dbConnectionString, tempRoot, new PgBookingRegistryV1());
            var managerB = BuildManager(dbConnectionString, tempRoot, new PgBookingRegistryV1());

            await managerA.GenerateAsync("Initial", interactiveRenamePrompt: false, ct: ct);

            var results = await Task.WhenAll(
                managerA.MigrateAsync(cancellationToken: ct),
                managerB.MigrateAsync(cancellationToken: ct));

            var totalApplied = results[0].Count + results[1].Count;
            totalApplied.ShouldBe(2);
            (await managerA.GetPendingMigrationsAsync(ct)).ShouldBeEmpty();
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CanConnectHasPendingAndDesignTimeState_WorkAsExpected()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbConnectionString = await fixture.CreateIsolatedDatabaseAsync(ct);
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sp_pg_api_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            DbMigratorState.IsDesignTime.ShouldBeFalse();
            AppContext.SetData(DbMigratorState.DesignTimeDataKey, true);
            try
            {
                DbMigratorState.IsDesignTime.ShouldBeTrue();
            }
            finally
            {
                AppContext.SetData(DbMigratorState.DesignTimeDataKey, null);
            }

            var manager = BuildManager(dbConnectionString, tempRoot, new PgBookingRegistryV1());
            (await manager.CanConnectToDatabaseAsync(ct)).ShouldBeTrue();

            var badManager = BuildManager("Host=127.0.0.1;Port=1;Database=nope;Timeout=1", tempRoot, new PgBookingRegistryV1());
            (await badManager.CanConnectToDatabaseAsync(ct)).ShouldBeFalse();

            using var canceledCts = new CancellationTokenSource();
            await canceledCts.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => manager.CanConnectToDatabaseAsync(canceledCts.Token));

            (await manager.HasPendingMigrationAsync(ct)).ShouldBeFalse();
            (await manager.GetPendingMigrationsAsync(ct)).ShouldBeEmpty();

            await manager.GenerateAsync("Initial", interactiveRenamePrompt: false, ct: ct);

            (await manager.HasPendingMigrationAsync(ct)).ShouldBeTrue();
            (await manager.GetPendingMigrationsAsync(ct)).Count.ShouldBe(2);

            await manager.MigrateAsync(cancellationToken: ct);

            (await manager.HasPendingMigrationAsync(ct)).ShouldBeFalse();
            (await manager.GetPendingMigrationsAsync(ct)).ShouldBeEmpty();
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task PermissionPreflight_BlocksRestrictedRoleBeforeDdl_AndDoctorDetectsRevokedGrantAfterApply()
    {
        var ct = TestContext.Current.CancellationToken;
        var adminConnStr = await fixture.CreateIsolatedDatabaseAsync(ct);
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sp_pg_perms_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        var roleName = $"limited_{Guid.NewGuid():N}"[..16];
        var rolePassword = "TestRolePassword123!";
        var adminCsb = new NpgsqlConnectionStringBuilder(adminConnStr);
        var restrictedCsb = new NpgsqlConnectionStringBuilder(adminConnStr)
        {
            Username = roleName,
            Password = rolePassword
        };

        try
        {
            await using (var adminConn = new NpgsqlConnection(adminConnStr))
            {
                await adminConn.OpenAsync(ct);
                await using var cmd = adminConn.CreateCommand();
                cmd.CommandText = $"""
                    CREATE ROLE "{roleName}" LOGIN PASSWORD '{rolePassword}';
                    REVOKE CREATE ON SCHEMA public FROM PUBLIC;
                    GRANT CONNECT ON DATABASE "{adminCsb.Database}" TO "{roleName}";
                    GRANT USAGE ON SCHEMA public TO "{roleName}";
                    """;
                await cmd.ExecuteNonQueryAsync(ct);
            }

            var restrictedManager = BuildManager(restrictedCsb.ConnectionString, tempRoot, new PgBookingRegistryV1());
            await restrictedManager.GenerateAsync("Initial", interactiveRenamePrompt: false, ct: ct);

            // 1. MigrateAsync fails fast before creating __entity_warden_logs or running any DDL
            var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
                restrictedManager.MigrateAsync(cancellationToken: ct));
            ex.Message.ShouldContain("missing required permissions");
            ex.Message.ShouldContain("CREATE privilege on schema 'public'");

            await using (var verifyConn = new NpgsqlConnection(adminConnStr))
            {
                await verifyConn.OpenAsync(ct);
                await using var checkCmd = verifyConn.CreateCommand();
                checkCmd.CommandText = """SELECT to_regclass('"public"."__entity_warden_logs"') IS NOT NULL;""";
                (await checkCmd.ExecuteScalarAsync(ct)).ShouldBe(false);
            }

            // 2. doctor --check-db reports the exact missing privilege + GRANT hint
            var beforeDoctor = await restrictedManager.DiagnoseAsync(checkDatabase: true, ct: ct);
            beforeDoctor.DatabaseChecks.ShouldContain(c =>
                c.Severity == DoctorSeverity.Error &&
                c.Message.Contains("CREATE privilege on schema 'public'", StringComparison.Ordinal) &&
                c.Hint != null &&
                c.Hint.Contains("""GRANT CREATE ON SCHEMA "public" """.Trim(), StringComparison.Ordinal));

            // 3. Grant CREATE on public + database -> MigrateAsync succeeds
            await using (var adminConn = new NpgsqlConnection(adminConnStr))
            {
                await adminConn.OpenAsync(ct);
                await using var cmd = adminConn.CreateCommand();
                cmd.CommandText = $"""
                    GRANT CREATE ON DATABASE "{adminCsb.Database}" TO "{roleName}";
                    GRANT CREATE ON SCHEMA public TO "{roleName}";
                    """;
                await cmd.ExecuteNonQueryAsync(ct);
            }

            var applied = await restrictedManager.MigrateAsync(cancellationToken: ct);
            applied.Count.ShouldBe(2);

            // 4. Revoke CREATE on public after migrations are applied -> doctor --check-db still catches it
            await using (var adminConn = new NpgsqlConnection(adminConnStr))
            {
                await adminConn.OpenAsync(ct);
                await using var cmd = adminConn.CreateCommand();
                cmd.CommandText = $"""REVOKE CREATE ON SCHEMA public FROM "{roleName}";""";
                await cmd.ExecuteNonQueryAsync(ct);
            }

            var afterRevokeDoctor = await restrictedManager.DiagnoseAsync(checkDatabase: true, ct: ct);
            afterRevokeDoctor.DatabaseChecks.ShouldContain(c =>
                c.Severity == DoctorSeverity.Error &&
                c.Message.Contains("CREATE privilege on schema 'public'", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task MixedConcurrentIndexes_AreNullsDistinct_AndPg18NotNullNotValid_ApplyCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        var connStr = await fixture.CreateIsolatedDatabaseAsync(ct);
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sp_pg_zd_{Guid.NewGuid():N}");
        var scriptsDir = Path.Combine(tempRoot, "EntityWarden", "Scripts", "ZeroDowntime");
        Directory.CreateDirectory(scriptsDir);

        try
        {
            var id1 = Guid.CreateVersion7();
            var id2 = Guid.CreateVersion7();
            var id3 = Guid.CreateVersion7();

            var gen = new PostgresDialectGenerator();
            var s1 = """
                BEGIN;
                CREATE TABLE IF NOT EXISTS "public"."zd_items" (
                    "id" bigint NOT NULL,
                    "code" text NULL,
                    "region" text NULL,
                    CONSTRAINT "pk_zd_items" PRIMARY KEY ("id")
                );
                CREATE INDEX IF NOT EXISTS "ix_zd_items_old_code" ON "public"."zd_items" ("code");
                COMMIT;
                """;

            var s2 = gen.GenerateSql([
                new DropIndexOp("public", "zd_items", "ix_zd_items_old_code", IsConcurrent: true),
                new AddColumnOp("public", "zd_items", new ColumnSchema { ColumnName = "notes", SqlType = "text", IsNullable = true }),
                new AlterColumnOp(
                    "public",
                    "zd_items",
                    new ColumnSchema { ColumnName = "region", SqlType = "text", IsNullable = true },
                    new ColumnSchema { ColumnName = "region", SqlType = "text", IsNullable = false, IsNotValid = true }),
                new CreateIndexOp("public", "zd_items", new IndexSchema
                {
                    Name = "ix_zd_items_new_code",
                    Keys = [new IndexKeySchema { ColumnName = "code" }],
                    IsUnique = true,
                    AreNullsDistinct = false,
                    IsCreatedConcurrently = true
                })
            ]);

            var s3 = gen.GenerateSql([
                new AlterColumnOp(
                    "public",
                    "zd_items",
                    new ColumnSchema { ColumnName = "region", SqlType = "text", IsNullable = false, IsNotValid = true },
                    new ColumnSchema { ColumnName = "region", SqlType = "text", IsNullable = false, IsNotValid = false })
            ]);

            await File.WriteAllTextAsync(Path.Combine(scriptsDir, $"{id1:N}_20260101000001_init.sql"), s1, ct);
            await File.WriteAllTextAsync(Path.Combine(scriptsDir, $"{id2:N}_20260101000002_mixed_concurrent.sql"), s2, ct);
            await File.WriteAllTextAsync(Path.Combine(scriptsDir, $"{id3:N}_20260101000003_validate_nn.sql"), s3, ct);

            var optionsBuilder = new DbMigratorOptionsBuilder();
            optionsBuilder.UsePostgreSql(() => new NpgsqlConnection(connStr))
                .UseRootPath(tempRoot)
                .ConfigureMigrationExecution(exec => exec
                    .WithLockWaitTimeout(TimeSpan.FromSeconds(5))
                    .WithStatementTimeout(TimeSpan.FromSeconds(30))
                    .WithMaxLockRetries(2));
            var options = optionsBuilder.Build();
            await new MigrationRunlistManager(options, new MigrationScriptStore(options)).SyncAsync(ct: ct);

            var migrator = new DbMigrator(options, new EmptyServiceProvider());
            var applied = await migrator.MigrateAsync(cancellationToken: ct);
            applied.Count.ShouldBe(3);

            await using var verifyConn = new NpgsqlConnection(connStr);
            await verifyConn.OpenAsync(ct);

            await using (var cmd = verifyConn.CreateCommand())
            {
                cmd.CommandText = """SELECT to_regclass('"public"."ix_zd_items_old_code"') IS NULL;""";
                (await cmd.ExecuteScalarAsync(ct)).ShouldBe(true);
            }

            await using (var cmd = verifyConn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT i.indisvalid AND i.indnullsnotdistinct
                    FROM pg_catalog.pg_index i
                    JOIN pg_catalog.pg_class c ON c.oid = i.indexrelid
                    WHERE c.relname = 'ix_zd_items_new_code';
                    """;
                (await cmd.ExecuteScalarAsync(ct)).ShouldBe(true);
            }

            await using (var cmd = verifyConn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT c.convalidated
                    FROM pg_catalog.pg_constraint c
                    WHERE c.conname = 'nn_zd_items_region';
                    """;
                (await cmd.ExecuteScalarAsync(ct)).ShouldBe(true);
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task LockWaitTimeout_RetriesMixedConcurrentScriptOn55P03_AndSucceedsAfterLockReleases()
    {
        var ct = TestContext.Current.CancellationToken;
        var connStr = await fixture.CreateIsolatedDatabaseAsync(ct);
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sp_pg_retry_{Guid.NewGuid():N}");
        var scriptsDir = Path.Combine(tempRoot, "EntityWarden", "Scripts", "RetryTest");
        Directory.CreateDirectory(scriptsDir);

        try
        {
            // Seed base table + old index directly
            await using (var setupConn = new NpgsqlConnection(connStr))
            {
                await setupConn.OpenAsync(ct);
                await using var cmd = setupConn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE "public"."lock_retry_items" ("id" bigint PRIMARY KEY, "code" text);
                    CREATE INDEX "ix_lock_retry_old" ON "public"."lock_retry_items" ("code");
                    """;
                await cmd.ExecuteNonQueryAsync(ct);
            }

            var id1 = Guid.CreateVersion7();
            var gen = new PostgresDialectGenerator();
            var mixedSql = gen.GenerateSql([
                new DropIndexOp("public", "lock_retry_items", "ix_lock_retry_old", IsConcurrent: true),
                new AddColumnOp("public", "lock_retry_items", new ColumnSchema { ColumnName = "extra", SqlType = "text", IsNullable = true }),
                new CreateIndexOp("public", "lock_retry_items", new IndexSchema
                {
                    Name = "ix_lock_retry_new",
                    Keys = [new IndexKeySchema { ColumnName = "code" }],
                    IsCreatedConcurrently = true
                })
            ]);
            await File.WriteAllTextAsync(Path.Combine(scriptsDir, $"{id1:N}_20260101000001_mixed_retry.sql"), mixedSql, ct);

            var optionsBuilder = new DbMigratorOptionsBuilder();
            optionsBuilder.UsePostgreSql(() => new NpgsqlConnection(connStr))
                .UseRootPath(tempRoot)
                .ConfigureMigrationExecution(exec => exec
                    .WithLockWaitTimeout(TimeSpan.FromMilliseconds(250))
                    .WithStatementTimeout(TimeSpan.FromSeconds(10))
                    .WithMaxLockRetries(8)
                    .WithInitialRetryDelay(TimeSpan.FromMilliseconds(150)));
            var options = optionsBuilder.Build();
            await new MigrationRunlistManager(options, new MigrationScriptStore(options)).SyncAsync(ct: ct);

            // Hold ACCESS SHARE lock on a second connection for 800ms so ALTER TABLE hits 55P03 and must retry cleanly
            await using var blockerConn = new NpgsqlConnection(connStr);
            await blockerConn.OpenAsync(ct);
            await using var blockerTx = await blockerConn.BeginTransactionAsync(ct);
            await using (var lockCmd = blockerConn.CreateCommand())
            {
                lockCmd.Transaction = blockerTx;
                lockCmd.CommandText = """LOCK TABLE "public"."lock_retry_items" IN ACCESS SHARE MODE;""";
                await lockCmd.ExecuteNonQueryAsync(ct);
            }

            var releaseTask = Task.Run(async () =>
            {
                await Task.Delay(800, ct);
                await blockerTx.CommitAsync(ct);
            }, ct);

            var migrator = new DbMigrator(options, new EmptyServiceProvider());
            var applied = await migrator.MigrateAsync(cancellationToken: ct);
            await releaseTask;

            applied.Count.ShouldBe(1);

            await using var verifyConn = new NpgsqlConnection(connStr);
            await verifyConn.OpenAsync(ct);
            await using var checkCmd = verifyConn.CreateCommand();
            checkCmd.CommandText = """
                SELECT EXISTS (
                    SELECT 1 FROM information_schema.columns
                    WHERE table_schema = 'public' AND table_name = 'lock_retry_items' AND column_name = 'extra'
                );
                """;
            (await checkCmd.ExecuteScalarAsync(ct)).ShouldBe(true);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SyncEfCoreHistory_DiscoversMultiSchemaAndSnakeCaseTables_AndSupportsCustomTableFilter()
    {
        var ct = TestContext.Current.CancellationToken;
        var connStr = await fixture.CreateIsolatedDatabaseAsync(ct);
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sp-sync-ef-{Guid.NewGuid():N}");
        var translatedDir = Path.Combine(tempRoot, DbMigratorConsts.ScriptsDirectory, "_translated");
        Directory.CreateDirectory(translatedDir);

        try
        {
            await using (var setupConn = new NpgsqlConnection(connStr))
            {
                await setupConn.OpenAsync(ct);
                await using var cmd = setupConn.CreateCommand();
                cmd.CommandText = """
                    CREATE SCHEMA module_a;
                    CREATE TABLE module_a."__EFMigrationsHistory" (
                        "MigrationId" varchar(150) NOT NULL PRIMARY KEY,
                        "ProductVersion" varchar(32) NOT NULL
                    );
                    INSERT INTO module_a."__EFMigrationsHistory" ("MigrationId", "ProductVersion")
                    VALUES ('20260107112354_InitialModuleA', '11.0.0');

                    CREATE SCHEMA module_b;
                    CREATE TABLE module_b.__ef_migrations_history (
                        migration_id varchar(150) NOT NULL PRIMARY KEY,
                        product_version varchar(32) NOT NULL
                    );
                    INSERT INTO module_b.__ef_migrations_history (migration_id, product_version)
                    VALUES ('20260726050844_UpdatedModuleB', '11.0.0');

                    CREATE TABLE module_b.custom_ef_history (
                        "MigrationId" varchar(150) NOT NULL PRIMARY KEY
                    );
                    INSERT INTO module_b.custom_ef_history ("MigrationId")
                    VALUES ('20261108154654_CustomTableEntry');
                    """;
                await cmd.ExecuteNonQueryAsync(ct);
            }

            var idA = Guid.CreateVersion7();
            var idB = Guid.CreateVersion7();
            var idCustom = Guid.CreateVersion7();
            Directory.CreateDirectory(Path.Combine(translatedDir, "ModuleADbContext"));
            Directory.CreateDirectory(Path.Combine(translatedDir, "ModuleBDbContext"));
            await File.WriteAllTextAsync(Path.Combine(translatedDir, "ModuleADbContext", $"{idA:N}_20260107112354_initial_module_a.sql"), "SELECT 1;", ct);
            await File.WriteAllTextAsync(Path.Combine(translatedDir, "ModuleBDbContext", $"{idB:N}_20260726050844_updated_module_b.sql"), "SELECT 2;", ct);
            await File.WriteAllTextAsync(Path.Combine(translatedDir, $"{idCustom:N}_20261108154654_custom_table_entry.sql"), "SELECT 3;", ct);

            var options = new DbMigratorOptionsBuilder()
                .UsePostgreSql(() => new NpgsqlConnection(connStr))
                .UseRootPath(tempRoot)
                .Build();
            var migrator = new DbMigrator(options, new EmptyServiceProvider());

            // Dry-run discovers both module_a."__EFMigrationsHistory" and module_b.__ef_migrations_history
            var dryResult = await migrator.SyncEfCoreHistoryDetailedAsync(dryRun: true, ct: ct);
            dryResult.DiscoveredTables.Count.ShouldBe(2);
            dryResult.SyncedScripts.Count.ShouldBe(2);
            dryResult.SyncedScripts.ShouldContain($"_translated/ModuleADbContext/{idA:N}_20260107112354_initial_module_a.sql");
            dryResult.SyncedScripts.ShouldContain($"_translated/ModuleBDbContext/{idB:N}_20260726050844_updated_module_b.sql");

            // Real sync records both and is idempotent on re-run
            var realResult = await migrator.SyncEfCoreHistoryDetailedAsync(dryRun: false, ct: ct);
            realResult.SyncedScripts.Count.ShouldBe(2);

            var rerunResult = await migrator.SyncEfCoreHistoryDetailedAsync(dryRun: false, ct: ct);
            rerunResult.SyncedScripts.Count.ShouldBe(0);
            rerunResult.AlreadySyncedCount.ShouldBe(2);

            // Explicit custom history table + schema filter picks up the 3rd script
            var customResult = await migrator.SyncEfCoreHistoryDetailedAsync(
                dryRun: false,
                schema: "module_b",
                efHistoryTable: "custom_ef_history",
                ct: ct);
            customResult.DiscoveredTables.ShouldBe(["module_b.custom_ef_history"]);
            customResult.SyncedScripts.ShouldBe([$"_translated/{idCustom:N}_20261108154654_custom_table_entry.sql"]);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }
    private sealed class DriftParentEntity
    {
        public long Id { get; set; }
        public string Code { get; set; } = string.Empty;
    }

    private sealed class DriftChildEntity
    {
        public long Id { get; set; }
        public long ParentId { get; set; }
        public decimal Amount { get; set; }
        public string Tag { get; set; } = string.Empty;
    }

    private sealed class DriftParentConfig : IEntityConfiguration<DriftParentEntity>
    {
        public void Configure(EntityBuilder<DriftParentEntity> builder)
        {
            builder.ToTable("drift_parents");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Code).HasMaxLength(64).IsRequired();
            builder.HasIndex(x => x.Code).IsUnique().HasDatabaseName("ux_drift_parents_code");
        }
    }

    private sealed class DriftChildConfig : IEntityConfiguration<DriftChildEntity>
    {
        public void Configure(EntityBuilder<DriftChildEntity> builder)
        {
            builder.ToTable("drift_children");
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Tag).HasMaxLength(50).IsRequired();
            builder.HasForeignKey(x => x.ParentId)
                .References<DriftParentEntity>(p => p.Id)
                .HasConstraintName("fk_drift_children_parent_id")
                .OnDelete(DbReferentialAction.Restrict);
            builder.HasIndex(x => x.Tag).HasDatabaseName("ix_drift_children_tag");
            builder.HasCheckConstraint("ck_drift_children_amount_pos", "amount >= 0");
        }
    }

    private sealed class DriftObjectRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder builder)
        {
            builder.Entity<DriftParentEntity>(e => new DriftParentConfig().Configure(e));
            builder.Entity<DriftChildEntity>(e => new DriftChildConfig().Configure(e));
        }
    }

    [Fact]
    public async Task DoctorSchemaDrift_DetectsMissingAndExtraForeignKeysIndexesAndCheckConstraints()
    {
        var ct = TestContext.Current.CancellationToken;
        var connStr = await fixture.CreateIsolatedDatabaseAsync(ct);
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sp-drift-objs-{Guid.NewGuid():N}");

        try
        {
            var options = new DbMigratorOptionsBuilder()
                .UsePostgreSql(() => new NpgsqlConnection(connStr))
                .UseRootPath(tempRoot)
                .AddRegistry(new DriftObjectRegistry())
                .Build();

            var migrator = new DbMigrator(options, new EmptyServiceProvider());
            await migrator.GenerateAsync("initial_drift_objs", interactiveRenamePrompt: false, ct: ct);
            await migrator.MigrateAsync(cancellationToken: ct);

            // 1. Clean migrated DB must report ZERO drift (no false positives on PK, FK, indexes, or check constraints)
            var cleanReport = await migrator.DiagnoseAsync(checkDatabase: true, ct: ct);
            cleanReport.DatabaseChecks
                .Where(c => c.Severity == DoctorSeverity.Error)
                .ShouldBeEmpty();

            // 2. Manually mutate the DB: drop FK, drop index, add extra index, drop check, add extra check
            await using (var conn = new NpgsqlConnection(connStr))
            {
                await conn.OpenAsync(ct);
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    ALTER TABLE public.drift_children DROP CONSTRAINT fk_drift_children_parent_id;
                    DROP INDEX public.ix_drift_children_tag;
                    CREATE INDEX ix_drift_children_rogue ON public.drift_children (amount);
                    ALTER TABLE public.drift_children DROP CONSTRAINT ck_drift_children_amount_pos;
                    ALTER TABLE public.drift_children ADD CONSTRAINT ck_drift_children_rogue CHECK (amount < 999999);
                    """;
                await cmd.ExecuteNonQueryAsync(ct);
            }

            var driftReport = await migrator.DiagnoseAsync(checkDatabase: true, ct: ct);
            var driftErrors = driftReport.DatabaseChecks.Where(c => c.Severity == DoctorSeverity.Error).ToList();

            driftErrors.ShouldContain(c => c.ColumnName == "FK: fk_drift_children_parent_id" && c.Actual == "Missing");
            driftErrors.ShouldContain(c => c.ColumnName == "INDEX: ix_drift_children_tag" && c.Actual == "Missing");
            driftErrors.ShouldContain(c => c.ColumnName == "INDEX: ix_drift_children_rogue" && c.Expected == "Not mapped");
            driftErrors.ShouldContain(c => c.ColumnName == "CHECK: ck_drift_children_amount_pos" && c.Actual == "Missing");
            driftErrors.ShouldContain(c => c.ColumnName == "CHECK: ck_drift_children_rogue" && c.Expected == "Not mapped");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Migrate_StepsAndToScriptId_AppliesPartialAndResumes()
    {
        var ct = TestContext.Current.CancellationToken;
        var connStr = await fixture.CreateIsolatedDatabaseAsync(ct);
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sp_pg_steps_{Guid.NewGuid():N}");
        var scriptsDir = Path.Combine(tempRoot, DbMigratorConsts.ScriptsDirectory, "StepRegistry");
        Directory.CreateDirectory(scriptsDir);

        try
        {
            var id1 = Guid.CreateVersion7();
            var id2 = Guid.CreateVersion7();
            var id3 = Guid.CreateVersion7();

            await File.WriteAllTextAsync(
                Path.Combine(scriptsDir, $"{id1:N}_20260101000001_step1.sql"),
                "CREATE TABLE IF NOT EXISTS public.step_test_1 (id int PRIMARY KEY);",
                ct);
            await File.WriteAllTextAsync(
                Path.Combine(scriptsDir, $"{id2:N}_20260101000002_step2.sql"),
                "CREATE TABLE IF NOT EXISTS public.step_test_2 (id int PRIMARY KEY);",
                ct);
            await File.WriteAllTextAsync(
                Path.Combine(scriptsDir, $"{id3:N}_20260101000003_step3.sql"),
                "CREATE TABLE IF NOT EXISTS public.step_test_3 (id int PRIMARY KEY);",
                ct);

            var options = new DbMigratorOptionsBuilder()
                .UsePostgreSql(() => new NpgsqlConnection(connStr))
                .UseRootPath(tempRoot)
                .UseHistorySchema("public")
                .Build();

            var migrator = new DbMigrator(options, new EmptyServiceProvider());
            await migrator.CreateRunlistManager().SyncAsync(prune: false, dryRun: false, ct: ct);

            // Validation edge cases
            await Should.ThrowAsync<ArgumentException>(() =>
                migrator.MigrateAsync(new MigrateOptions { DryRun = false, SkipPermissionCheck = true, Steps = 1, ToScriptId = id1 }, cancellationToken: ct));
            await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
                migrator.MigrateAsync(new MigrateOptions { DryRun = false, SkipPermissionCheck = true, Steps = 0 }, cancellationToken: ct));
            await Should.ThrowAsync<InvalidOperationException>(() =>
                migrator.MigrateAsync(new MigrateOptions { DryRun = true, SkipPermissionCheck = true, ToScriptId = Guid.CreateVersion7() }, cancellationToken: ct));

            // Dry-run with --steps 1 previews only script 1
            var dryStep1 = await migrator.MigrateAsync(new MigrateOptions { DryRun = true, SkipPermissionCheck = true, Steps = 1 }, cancellationToken: ct);
            dryStep1.Count.ShouldBe(1);
            dryStep1[0].ShouldContain("step1.sql");

            // Apply --steps 1
            var applied1 = await migrator.MigrateAsync(new MigrateOptions { DryRun = false, SkipPermissionCheck = true, Steps = 1 }, cancellationToken: ct);
            applied1.Count.ShouldBe(1);
            applied1[0].ShouldContain("step1.sql");
            (await migrator.GetPendingMigrationsAsync(ct)).Count.ShouldBe(2);

            // Apply --to id1 (already applied) -> no-op
            var alreadyApplied = await migrator.MigrateAsync(new MigrateOptions { DryRun = false, SkipPermissionCheck = true, ToScriptId = id1 }, cancellationToken: ct);
            alreadyApplied.ShouldBeEmpty();

            // Apply --to id2 -> applies only script 2, leaves script 3 pending
            var applied2 = await migrator.MigrateAsync(new MigrateOptions { DryRun = false, SkipPermissionCheck = true, ToScriptId = id2 }, cancellationToken: ct);
            applied2.Count.ShouldBe(1);
            applied2[0].ShouldContain("step2.sql");
            (await migrator.GetPendingMigrationsAsync(ct)).Count.ShouldBe(1);

            // Resume without limit -> applies remaining script 3
            var applied3 = await migrator.MigrateAsync(new MigrateOptions { DryRun = false, SkipPermissionCheck = true }, cancellationToken: ct);
            applied3.Count.ShouldBe(1);
            applied3[0].ShouldContain("step3.sql");
            (await migrator.GetPendingMigrationsAsync(ct)).ShouldBeEmpty();
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task MigrateAsync_LegacyHistoryTable_AutoRenamesWithoutRerunningAppliedScripts()
    {
        var ct = TestContext.Current.CancellationToken;
        var connStr = await fixture.CreateIsolatedDatabaseAsync(ct);
        var tempRoot = Path.Combine(Path.GetTempPath(), $"ew_legacy_history_{Guid.NewGuid():N}");
        var scriptsDir = Path.Combine(tempRoot, "EntityWarden", "Scripts", "LegacyHistory");
        Directory.CreateDirectory(scriptsDir);

        try
        {
            var id1 = Guid.CreateVersion7();
            var id2 = Guid.CreateVersion7();
            var script1Path = Path.Combine(scriptsDir, $"{id1:N}_20260101000001_legacy_init.sql");
            var script2Path = Path.Combine(scriptsDir, $"{id2:N}_20260101000002_new_step.sql");

            // Script 1 intentionally creates a non-IF-NOT-EXISTS table so re-executing it would fail!
            await File.WriteAllTextAsync(script1Path, """
                CREATE TABLE "legacy_history_s1" ("id" int PRIMARY KEY);
                """, ct);
            await File.WriteAllTextAsync(script2Path, """
                CREATE TABLE "legacy_history_s2" ("id" int PRIMARY KEY);
                """, ct);

            var checksum1 = await MigrationScriptStore.ComputeFileSha256Async(script1Path, ct);



            // Seed legacy __db_migrator_logs table + script 1's table directly in PostgreSQL
            await using (var conn = new NpgsqlConnection(connStr))
            {
                await conn.OpenAsync(ct);
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = $"""
                    DROP TABLE IF EXISTS "legacy_history_schema"."__entity_warden_logs";
                    DROP TABLE IF EXISTS "legacy_history_schema"."__db_migrator_logs";
                    DROP TABLE IF EXISTS "legacy_history_s1";
                    DROP TABLE IF EXISTS "legacy_history_s2";
                    CREATE SCHEMA IF NOT EXISTS "legacy_history_schema";
                    CREATE TABLE "legacy_history_schema"."__db_migrator_logs" (
                        "script_id" uuid NOT NULL,
                        "script_name" varchar(512) NOT NULL,
                        "checksum_sha256" varchar(64) NOT NULL,
                        "applied_at" timestamp with time zone NOT NULL DEFAULT now(),
                        CONSTRAINT "pk___db_migrator_logs" PRIMARY KEY ("script_id")
                    );
                    INSERT INTO "legacy_history_schema"."__db_migrator_logs" ("script_id", "script_name", "checksum_sha256")
                    VALUES (@id, 'LegacyHistory/{id1:N}_20260101000001_legacy_init.sql', @sum);
                    CREATE TABLE "legacy_history_s1" ("id" int PRIMARY KEY);
                    """;
                cmd.Parameters.AddWithValue("@id", id1);
                cmd.Parameters.AddWithValue("@sum", checksum1);
                await cmd.ExecuteNonQueryAsync(ct);
            }

            var options = new DbMigratorOptionsBuilder()
                .UsePostgreSql(() => new NpgsqlConnection(connStr))
                .UseRootPath(tempRoot)
                .UseHistorySchema("legacy_history_schema")
                .Build();
            var migrator = new DbMigrator(options, new EmptyServiceProvider());
            await migrator.CreateRunlistManager().SyncAsync(prune: false, dryRun: false, ct: ct);

            // Read-only status and dry-run must see script 1 as already applied and only script 2 as pending
            var pendingBefore = await migrator.GetPendingMigrationsAsync(ct);
            pendingBefore.Count.ShouldBe(1);
            pendingBefore[0].ShouldContain("new_step.sql");

            var dryRun = await migrator.MigrateAsync(new MigrateOptions { DryRun = true, SkipPermissionCheck = true }, cancellationToken: ct);
            dryRun.Count.ShouldBe(1);
            dryRun[0].ShouldContain("new_step.sql");

            // Real migrate renames __db_migrator_logs -> __entity_warden_logs and applies ONLY script 2
            var executed = await migrator.MigrateAsync(new MigrateOptions { DryRun = false, SkipPermissionCheck = true }, cancellationToken: ct);
            executed.Count.ShouldBe(1);
            executed[0].ShouldContain("new_step.sql");

            await using (var conn = new NpgsqlConnection(connStr))
            {
                await conn.OpenAsync(ct);
                await using var checkCmd = conn.CreateCommand();
                checkCmd.CommandText = """
                    SELECT
                        to_regclass('"legacy_history_schema"."__db_migrator_logs"') IS NULL AS legacy_gone,
                        to_regclass('"legacy_history_schema"."__entity_warden_logs"') IS NOT NULL AS new_exists,
                        (SELECT COUNT(*) FROM "legacy_history_schema"."__entity_warden_logs") AS row_count;
                    """;
                await using var reader = await checkCmd.ExecuteReaderAsync(ct);
                (await reader.ReadAsync(ct)).ShouldBeTrue();
                reader.GetBoolean(0).ShouldBeTrue();
                reader.GetBoolean(1).ShouldBeTrue();
                reader.GetInt64(2).ShouldBe(2);
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }
}
