using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Diffing;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.PostgreSql;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Tests;

public sealed class PostgresDialectGeneratorTests
{
    private readonly PostgresDialectGenerator _generator = new();

    [Fact]
    public void GenerateSql_CreateTable_EmitsIdempotentTransactionAndSkipsSystemColumns()
    {
        var table = new TableSchema
        {
            EntityName = "User",
            TableName = "users",
            Schema = "public",
            PrimaryKey = new PrimaryKeySchema { Name = "pk_users", ColumnNames = ["id"], PropertyNames = ["Id"] },
            Columns =
            [
                new ColumnSchema { PropertyName = "Id", ColumnName = "id", SqlType = "uuid", IsNullable = false },
                new ColumnSchema { PropertyName = "Email", ColumnName = "email", SqlType = "character varying(256)", IsNullable = false },
                new ColumnSchema { PropertyName = "Version", ColumnName = "xmin", SqlType = "xid", IsNullable = false, IsSystemColumn = true }
            ]
        };

        var sql = _generator.GenerateSql([new CreateTableOp(table)]);

        Assert.Contains("BEGIN;", sql);
        Assert.Contains("COMMIT;", sql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS \"public\".\"users\"", sql);
        Assert.Contains("\"email\" character varying(256) NOT NULL", sql);
        Assert.DoesNotContain("\"xmin\"", sql);
    }

    [Fact]
    public void GenerateSql_AddCheckConstraint_UsesPgCatalogGuard()
    {
        var op = new AddCheckConstraintOp(
            "public",
            "users",
            new CheckConstraintSchema { Name = "ck_users_role", Sql = "role IN ('admin', 'user')" });

        var sql = _generator.GenerateSql([op]);

        Assert.Contains("pg_catalog.pg_constraint", sql);
        Assert.Contains("role IN ('admin', 'user')", sql);
    }

    [Fact]
    public void RenameTable_SchemaMoveAndRename_RenamesInOldSchemaBeforeMoving_WithTempFallback()
    {
        var sql = _generator.GenerateSql([new RenameTableOp("public", "orders", "sales", "customer_orders")]);

        // Single guarded DO block checking EXISTS(public.orders) AND NOT EXISTS(sales.customer_orders)
        var doCount = sql.Split("DO $$", StringSplitOptions.None).Length - 1;
        Assert.Equal(1, doCount);
        Assert.Contains("n.nspname = 'public' AND t.relname = 'orders'", sql);
        Assert.Contains("n.nspname = 'sales' AND t.relname = 'customer_orders'", sql);
        Assert.DoesNotContain("n.nspname = 'sales' AND t.relname = 'orders'", sql);

        // Primary branch: rename inside old schema first, then SET SCHEMA
        var renameIdx = sql.IndexOf("ALTER TABLE \"public\".\"orders\" RENAME TO \"customer_orders\";", StringComparison.Ordinal);
        var moveIdx = sql.IndexOf("ALTER TABLE \"public\".\"customer_orders\" SET SCHEMA \"sales\";", StringComparison.Ordinal);
        Assert.True(renameIdx >= 0 && moveIdx > renameIdx);

        // Fallback branch when public.customer_orders already exists: rename via temp name
        Assert.Contains("n.nspname = 'public' AND t.relname = 'customer_orders'", sql);
        Assert.Contains("__sp_mv_", sql);
    }

    private sealed class SearchUser
    {
        public Guid Id { get; set; }
        public Guid TenantId { get; set; }
        public string Email { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
    }

    private sealed class OperatorRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Entity<SearchUser>(b =>
            {
                b.ToTable("search_users");

                b.HasIndex(x => x.Email)
                    .HasMethod(PostgresIndexMethod.Gin)
                    .HasOperator("gin_trgm_ops");

                b.HasIndex(x => new { x.TenantId, x.Email })
                    .HasOperator(k => k.Email, "varchar_pattern_ops")
                    .IncludeProperties(x => x.Name);
            });
        }
    }

    [Fact]
    public void GenerateDiff_PostgresIndexOperators_EmitsSingleAndCompositeOperators()
    {
        var registry = new OperatorRegistry();
        var schema = SchemaScanner.ScanRegistry(
            registry,
            SqlDialect.PostgreSql,
            SqlIdentifierCase.LowerSnakeCase,
            [registry]);

        var diff = StandaloneSchemaDiffer.GenerateDiff(schema, null, SqlDialect.PostgreSql, interactiveRenamePrompt: false);

        Assert.Contains("USING gin (\"email\" gin_trgm_ops);", diff.SqlScript);
        Assert.Contains("(\"tenant_id\", \"email\" varchar_pattern_ops) INCLUDE (\"name\");", diff.SqlScript);
    }

    private sealed class StorageRegistryV1 : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Entity<SearchUser>(b =>
            {
                b.ToTable("search_users")
                    .IsUnlogged()
                    .UseTablespace("fast_ssd")
                    .HasStorageParameter(PostgresStorageParameter.Fillfactor, 80)
                    .HasStorageParameter(PostgresStorageParameter.AutovacuumVacuumScaleFactor, 0.05)
                    .HasStorageParameter(PostgresStorageParameter.AutovacuumEnabled, true);

                b.HasIndex(x => x.Email)
                    .UseTablespace("idx_disk")
                    .HasStorageParameter(PostgresIndexStorageParameter.Fillfactor, 70)
                    .HasStorageParameter(PostgresIndexStorageParameter.DeduplicateItems, false);
            });
        }
    }

    private sealed class StorageRegistryV2 : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Entity<SearchUser>(b =>
            {
                b.ToTable("search_users")
                    .IsUnlogged(false)
                    .UseTablespace("archive_disk")
                    .HasStorageParameter(PostgresStorageParameter.Fillfactor, 90);

                b.HasIndex(x => x.Email)
                    .UseTablespace("idx_archive")
                    .HasStorageParameter(PostgresIndexStorageParameter.Fillfactor, 85);
            });
        }
    }

    [Fact]
    public void GenerateDiff_PostgresUnloggedTablespaceAndStorageParameters_InitialAndIncremental()
    {
        var reg1 = new StorageRegistryV1();
        var schema1 = SchemaScanner.ScanRegistry(reg1, SqlDialect.PostgreSql, SqlIdentifierCase.LowerSnakeCase, [reg1]);
        var initial = StandaloneSchemaDiffer.GenerateDiff(schema1, null, SqlDialect.PostgreSql, interactiveRenamePrompt: false);

        Assert.Contains("CREATE UNLOGGED TABLE IF NOT EXISTS \"search_users\"", initial.SqlScript);
        Assert.Contains("WITH (", initial.SqlScript);
        Assert.Contains("autovacuum_enabled = true", initial.SqlScript);
        Assert.Contains("autovacuum_vacuum_scale_factor = 0.05", initial.SqlScript);
        Assert.Contains("fillfactor = 80", initial.SqlScript);
        Assert.Contains("TABLESPACE \"fast_ssd\";", initial.SqlScript);
        Assert.Contains("WITH (deduplicate_items = false, fillfactor = 70) TABLESPACE \"idx_disk\";", initial.SqlScript);

        var reg2 = new StorageRegistryV2();
        var schema2 = SchemaScanner.ScanRegistry(reg2, SqlDialect.PostgreSql, SqlIdentifierCase.LowerSnakeCase, [reg2]);
        var incremental = StandaloneSchemaDiffer.GenerateDiff(schema2, initial.UpdatedSnapshotJson, SqlDialect.PostgreSql, interactiveRenamePrompt: false);

        Assert.Contains("ALTER TABLE IF EXISTS \"search_users\" SET LOGGED;", incremental.SqlScript);
        Assert.Contains("ALTER TABLE IF EXISTS \"search_users\" SET TABLESPACE \"archive_disk\";", incremental.SqlScript);
        Assert.Contains("ALTER TABLE IF EXISTS \"search_users\" SET (fillfactor = 90);", incremental.SqlScript);
        Assert.Contains("ALTER TABLE IF EXISTS \"search_users\" RESET (autovacuum_enabled, autovacuum_vacuum_scale_factor);", incremental.SqlScript);
        Assert.Contains("ALTER INDEX IF EXISTS \"ix_search_users_email\" SET TABLESPACE \"idx_archive\";", incremental.SqlScript);
        Assert.Contains("ALTER INDEX IF EXISTS \"ix_search_users_email\" SET (fillfactor = 85);", incremental.SqlScript);
        Assert.Contains("ALTER INDEX IF EXISTS \"ix_search_users_email\" RESET (deduplicate_items);", incremental.SqlScript);
    }

    private sealed class RoomBooking
    {
        public Guid Id { get; set; }
        public string Room { get; set; } = string.Empty;
        public string Period { get; set; } = string.Empty;
        public string GuestName { get; set; } = string.Empty;
        public DateTimeOffset? CancelledAt { get; set; }
    }

    private sealed class BookingExclusionRegistryV1 : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Entity<RoomBooking>(b =>
            {
                b.ToTable("room_bookings");
                b.Property(x => x.Period).HasColumnType("tstzrange");

                b.HasExclusionConstraint("ex_bookings_no_overlap")
                    .HasMethod(PostgresIndexMethod.Gist)
                    .WithElement(x => x.Room, PostgresExclusionOperator.Equals)
                    .WithElement(x => x.Period, PostgresExclusionOperator.Overlaps)
                    .IncludeProperties(x => x.GuestName)
                    .HasStorageParameter(PostgresIndexStorageParameter.Fillfactor, 80)
                    .UseTablespace("idx_disk")
                    .HasFilter(cc => cc.Column(x => x.CancelledAt).IsNull());
            });
        }
    }

    private sealed class BookingExclusionRegistryV2Renamed : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Entity<RoomBooking>(b =>
            {
                b.ToTable("room_bookings");
                b.Property(x => x.Period).HasColumnType("tstzrange");

                b.HasExclusionConstraint("ex_room_bookings_no_overlap")
                    .HasMethod(PostgresIndexMethod.Gist)
                    .WithElement(x => x.Room, PostgresExclusionOperator.Equals)
                    .WithElement(x => x.Period, PostgresExclusionOperator.Overlaps)
                    .IncludeProperties(x => x.GuestName)
                    .HasStorageParameter(PostgresIndexStorageParameter.Fillfactor, 80)
                    .UseTablespace("idx_disk")
                    .HasFilter(cc => cc.Column(x => x.CancelledAt).IsNull());
            });
        }
    }

    private sealed class BookingExclusionRegistryV3Dropped : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Entity<RoomBooking>(b =>
            {
                b.ToTable("room_bookings");
                b.Property(x => x.Period).HasColumnType("tstzrange");
            });
        }
    }

    [Fact]
    public void GenerateDiff_PostgresExclusionConstraint_InitialRenameAndDrop()
    {
        var reg1 = new BookingExclusionRegistryV1();
        var schema1 = SchemaScanner.ScanRegistry(reg1, SqlDialect.PostgreSql, SqlIdentifierCase.LowerSnakeCase, [reg1]);
        var initial = StandaloneSchemaDiffer.GenerateDiff(schema1, null, SqlDialect.PostgreSql, interactiveRenamePrompt: false);

        Assert.Contains(
            "CONSTRAINT \"ex_bookings_no_overlap\" EXCLUDE USING gist (\"room\" WITH =, \"period\" WITH &&) INCLUDE (\"guest_name\") WITH (fillfactor = 80) USING INDEX TABLESPACE \"idx_disk\" WHERE (\"cancelled_at\" IS NULL);",
            initial.SqlScript);

        var reg2 = new BookingExclusionRegistryV2Renamed();
        var schema2 = SchemaScanner.ScanRegistry(reg2, SqlDialect.PostgreSql, SqlIdentifierCase.LowerSnakeCase, [reg2]);
        var renamed = StandaloneSchemaDiffer.GenerateDiff(schema2, initial.UpdatedSnapshotJson, SqlDialect.PostgreSql, interactiveRenamePrompt: false);

        Assert.Contains("RENAME CONSTRAINT \"ex_bookings_no_overlap\" TO \"ex_room_bookings_no_overlap\";", renamed.SqlScript);

        var reg3 = new BookingExclusionRegistryV3Dropped();
        var schema3 = SchemaScanner.ScanRegistry(reg3, SqlDialect.PostgreSql, SqlIdentifierCase.LowerSnakeCase, [reg3]);
        var dropped = StandaloneSchemaDiffer.GenerateDiff(schema3, renamed.UpdatedSnapshotJson, SqlDialect.PostgreSql, interactiveRenamePrompt: false);

        Assert.Contains("DROP CONSTRAINT IF EXISTS \"ex_room_bookings_no_overlap\";", dropped.SqlScript);
    }

    private enum BookingStatus
    {
        Active,
        Cancelled
    }

    private sealed class FluentConventionsRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Entity<RoomBooking>(b =>
            {
                b.ToTable("room_bookings");
                b.HasKey(x => x.Id).HasName("pk_custom_room_bookings");
                b.HasIndex(x => x.Room)
                    .HasDatabaseName("ix_active_room_bookings")
                    .HasFilter(cc => cc.Column(x => x.CancelledAt).IsNull());
            });
        }
    }

    [Fact]
    public void EfCoreConventions_KeyBuilderIndexDatabaseNameTypedFilterAndOptions()
    {
        var optionsBuilder = new DbMigratorOptionsBuilder();
        optionsBuilder
            .UsePostgreSql()
            .HasPostgresExtension("btree_gist")
            .HasPostgresEnum<BookingStatus>();

        var options = optionsBuilder.Build();
        Assert.Single(options.PostgreSql.Extensions, e => e.Name == "btree_gist");
        Assert.Single(options.PostgreSql.Enums, e => e.Name == "booking_status");

        var reg = new FluentConventionsRegistry();
        var schema = SchemaScanner.ScanRegistry(reg, SqlDialect.PostgreSql, SqlIdentifierCase.LowerSnakeCase, [reg]);
        var diff = StandaloneSchemaDiffer.GenerateDiff(schema, null, SqlDialect.PostgreSql, interactiveRenamePrompt: false);

        Assert.Contains("CONSTRAINT \"pk_custom_room_bookings\" PRIMARY KEY (\"id\")", diff.SqlScript);
        Assert.Contains("CREATE INDEX IF NOT EXISTS \"ix_active_room_bookings\" ON \"room_bookings\" (\"room\") WHERE \"cancelled_at\" IS NULL;", diff.SqlScript);
    }

    private sealed class Reservation
    {
        public Guid Id { get; set; }
        public string RoomCode { get; set; } = string.Empty;
        public DateTimeOffset StartsAt { get; set; }
        public DateTimeOffset EndsAt { get; set; }
        public DateOnly ValidFrom { get; set; }
        public DateOnly ValidTo { get; set; }
    }

    private sealed class ReservationRangeRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Entity<Reservation>(b =>
            {
                b.ToTable("reservations");
                b.Property(x => x.StartsAt).HasColumnName("start_time");

                b.HasExclusionConstraint("ex_reservations_no_overlap")
                    .WithExpression(e => e.Column(x => x.RoomCode).Lower(), PostgresExclusionOperator.Equals)
                    .WithRange(x => x.StartsAt, x => x.EndsAt, PostgresExclusionOperator.Overlaps)
                    .WithRange(x => x.ValidFrom, x => x.ValidTo, PostgresExclusionOperator.Overlaps, PostgresRangeBounds.Inclusive);
            });
        }
    }

    [Fact]
    public void GenerateDiff_PostgresExclusionConstraint_TypedWithRangeAndWithExpression()
    {
        var reg = new ReservationRangeRegistry();
        var schema = SchemaScanner.ScanRegistry(reg, SqlDialect.PostgreSql, SqlIdentifierCase.LowerSnakeCase, [reg]);
        var diff = StandaloneSchemaDiffer.GenerateDiff(schema, null, SqlDialect.PostgreSql, interactiveRenamePrompt: false);

        Assert.Contains(
            "CONSTRAINT \"ex_reservations_no_overlap\" EXCLUDE USING gist (LOWER(\"room_code\") WITH =, tstzrange(\"start_time\", \"ends_at\", '[)') WITH &&, daterange(\"valid_from\", \"valid_to\", '[]') WITH &&);",
            diff.SqlScript);
    }

    private sealed class CrtpChainedIndexRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Entity<SearchUser>(b =>
            {
                b.ToTable("search_users");

                // Base CRTP methods (HasDatabaseName, IsUnique, IncludeProperties) must preserve IndexBuilder<TEntity, TKey>
                // so HasOperator(k => k.Email, ...) remains directly chainable.
                b.HasIndex(x => new { x.TenantId, x.Email })
                    .HasDatabaseName("uq_crtp_tenant_email")
                    .IsUnique()
                    .IncludeProperties(x => x.Name)
                    .HasOperator(k => k.Email, "varchar_pattern_ops");
            });
        }
    }

    [Fact]
    public void IndexBuilder_CrtpChaining_PreservesKeyTypeForPostgresOperators()
    {
        var reg = new CrtpChainedIndexRegistry();
        var schema = SchemaScanner.ScanRegistry(reg, SqlDialect.PostgreSql, SqlIdentifierCase.LowerSnakeCase, [reg]);
        var diff = StandaloneSchemaDiffer.GenerateDiff(schema, null, SqlDialect.PostgreSql, interactiveRenamePrompt: false);

        Assert.Contains(
            "CREATE UNIQUE INDEX IF NOT EXISTS \"uq_crtp_tenant_email\" ON \"search_users\" (\"tenant_id\", \"email\" varchar_pattern_ops) INCLUDE (\"name\");",
            diff.SqlScript);
    }

    [Fact]
    public void UsePostgreSql_FluentChain_ConfiguresOptionsAndNamingConvention()
    {
        var options = new DbMigratorOptionsBuilder()
            .UsePostgreSql()
            .HasPostgresExtension("btree_gist")
            .HasPostgresEnum<BookingStatus>()
            .UseNamingConvention(SqlIdentifierCase.LowerSnakeCase)
            .Build();

        Assert.Equal(SqlDialect.PostgreSql, options.Dialect);
        Assert.Equal(SqlIdentifierCase.LowerSnakeCase, options.IdentifierCase);
        Assert.Single(options.PostgreSql.Extensions, e => e.Name == "btree_gist");
        Assert.Single(options.PostgreSql.Enums, e => e.Name == "booking_status");
    }

    [Fact]
    public void GenerateSql_EscapesDollarTagOnCollision_CommitsEnumAddBeforeUse_AndSkipsDefaultOnIdentity()
    {
        var sql = _generator.GenerateSql([
            new AddEnumValueOp("public", "status", "pending"),
            new CreateTableOp(new TableSchema
            {
                EntityName = "Job",
                TableName = "jobs",
                Schema = "public",
                Columns = [new ColumnSchema { PropertyName = "Id", ColumnName = "id", SqlType = "bigint", IsNullable = false }]
            }),
            new AlterColumnOp("public", "jobs",
                new ColumnSchema { ColumnName = "tag", SqlType = "text", IsNullable = true },
                new ColumnSchema { ColumnName = "tag", SqlType = "text", IsNullable = true, DefaultValueSql = "$$raw$$" }),
            new AlterColumnOp("public", "jobs",
                new ColumnSchema { ColumnName = "id", SqlType = "integer", IsNullable = false, IsIdentity = false, DefaultValueSql = "1" },
                new ColumnSchema { ColumnName = "id", SqlType = "bigint", IsNullable = false, IsIdentity = true, DefaultValueSql = "1" })
        ]);

        Assert.True(sql.IndexOf("ADD VALUE", StringComparison.Ordinal) >= 0 && sql.IndexOf("BEGIN;", StringComparison.Ordinal) > sql.IndexOf("ADD VALUE", StringComparison.Ordinal));
        Assert.Contains("DO $__sp_do__$", sql);
        Assert.Contains("END $__sp_do__$;", sql);
        Assert.DoesNotContain("SET DEFAULT (1);", sql);
    }

    [Fact]
    public void GenerateSql_RenameIndexIncludesPartitionedIndexes_AndVirtualComputedPreservesNotNull()
    {
        var sql = _generator.GenerateSql([
            new RenameIndexOp("public", "orders", "ix_orders_old", "ix_orders_new"),
            new AddColumnOp("public", "orders", new ColumnSchema
            {
                ColumnName = "total_cents",
                SqlType = "bigint",
                IsNullable = false,
                ComputedColumnSql = "qty * price",
                IsComputedStored = false
            })
        ]);

        Assert.Contains("i.relkind IN ('i', 'I')", sql);
        Assert.Contains("GENERATED ALWAYS AS (qty * price) VIRTUAL NOT NULL", sql);
    }

    [Fact]
    public void GenerateSql_ConcurrentIndex_EmitsOutsideTransaction_AndSplitsForExecution()
    {
        var tableOp = new CreateTableOp(new TableSchema
        {
            EntityName = "Order",
            TableName = "orders",
            Schema = "public",
            Columns = [new ColumnSchema { PropertyName = "Id", ColumnName = "id", SqlType = "bigint", IsNullable = false }]
        });
        var concurrentIxOp = new CreateIndexOp("public", "orders", new IndexSchema
        {
            Name = "ix_orders_created_at",
            Keys = [new IndexKeySchema { ColumnName = "created_at" }],
            IsCreatedConcurrently = true
        });

        // Mixed transactional + concurrent index
        var mixedSql = _generator.GenerateSql([tableOp, concurrentIxOp]);
        var commitIdx = mixedSql.IndexOf("COMMIT;", StringComparison.Ordinal);
        var concurrentIdx = mixedSql.IndexOf("CREATE INDEX CONCURRENTLY IF NOT EXISTS \"ix_orders_created_at\"", StringComparison.Ordinal);
        Assert.True(commitIdx > 0, "Expected transactional block to close with COMMIT;");
        Assert.True(concurrentIdx > commitIdx, "Expected CREATE INDEX CONCURRENTLY after COMMIT;");

        // Concurrent-only migration has no BEGIN/COMMIT wrapper
        var concurrentOnlySql = _generator.GenerateSql([concurrentIxOp]);
        Assert.DoesNotContain("BEGIN;", concurrentOnlySql);
        Assert.DoesNotContain("COMMIT;", concurrentOnlySql);
        Assert.Contains("CREATE INDEX CONCURRENTLY IF NOT EXISTS \"ix_orders_created_at\"", concurrentOnlySql);

        // SplitScriptStatements splits mixed scripts while preserving DO $$ blocks intact
        var scriptWithDo = mixedSql + "\nDO $$\nBEGIN\n    PERFORM 1;\nEND $$;";
        var dialect = new PostgresMigrationDialect();
        var statements = dialect.SplitScriptStatements(scriptWithDo).ToList();
        Assert.Contains(statements, s => s.StartsWith("CREATE INDEX CONCURRENTLY", StringComparison.Ordinal));
        Assert.Contains(statements, s => s.StartsWith("DO $$", StringComparison.Ordinal) && s.Contains("PERFORM 1;"));
    }

    [Fact]
    public async Task PendingModelChanges_DryRun_DetectsChangesBeforeSnapshot_AndReportsCleanAfterSnapshot()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sp_pending_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var options = new DbMigratorOptionsBuilder()
                .UsePostgreSql()
                .UseRootPath(tempDir)
                .AddRegistry<PendingModelCheckRegistry>()
                .Build();

            var migrator = new DbMigrator(options, null!);

            // Before any snapshot exists, dry-run must report pending changes and write no files
            var pendingBefore = await migrator.GenerateAsync(
                "pending_check",
                allowEmpty: false,
                interactiveRenamePrompt: false,
                dryRun: true,
                ct: TestContext.Current.CancellationToken);
            Assert.Contains(pendingBefore, i => !string.IsNullOrWhiteSpace(i.SqlScript));
            Assert.False(Directory.Exists(Path.Combine(tempDir, "DbMigrator")));

            // Generate the actual migration + snapshot
            var generated = await migrator.GenerateAsync(
                "init",
                allowEmpty: false,
                interactiveRenamePrompt: false,
                dryRun: false,
                ct: TestContext.Current.CancellationToken);
            Assert.NotEmpty(generated);

            // After snapshot is written, dry-run must report zero pending model changes
            var pendingAfter = await migrator.GenerateAsync(
                "pending_check",
                allowEmpty: false,
                interactiveRenamePrompt: false,
                dryRun: true,
                ct: TestContext.Current.CancellationToken);
            Assert.DoesNotContain(pendingAfter, i =>
                !string.IsNullOrWhiteSpace(i.SqlScript) ||
                !string.IsNullOrWhiteSpace(i.DeferredSqlScript) ||
                i.RenamedSnapshotFrom is not null);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private sealed class PendingModelCheckEntity
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    private sealed class PendingModelCheckRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Map<PendingModelCheckEntity>();
        }
    }

    [Fact]
    public void GenerateSql_OnAlterCastDirectlyAndUsing_EmitsUsingClauseOnAlterOnly()
    {
        var options = new DbMigratorOptionsBuilder()
            .UsePostgreSql()
            .AddRegistry<TypeConversionTestRegistry>()
            .Build();

        var schema = SchemaScanner.ScanRegistry(options.Registries[0], options);
        var table = Assert.Single(schema.Tables);

        // CREATE TABLE must completely ignore OnAlterCastDirectly / OnAlterCastUsing
        var createSql = _generator.GenerateSql([new CreateTableOp(table)]);
        Assert.DoesNotContain("USING", createSql);

        // ALTER COLUMN TYPE must emit the configured USING clauses
        var payloadNew = table.Columns.Single(c => c.ColumnName == "payload");
        var statusNew = table.Columns.Single(c => c.ColumnName == "status");
        var createdAtNew = table.Columns.Single(c => c.ColumnName == "created_at");
        var flagNew = table.Columns.Single(c => c.ColumnName == "is_active");

        var alterSql = _generator.GenerateSql([
            new AlterColumnOp("public", table.TableName, new ColumnSchema { ColumnName = "payload", SqlType = "text", IsNullable = false }, payloadNew),
            new AlterColumnOp("public", table.TableName, new ColumnSchema { ColumnName = "status", SqlType = "text", IsNullable = false }, statusNew),
            new AlterColumnOp("public", table.TableName, new ColumnSchema { ColumnName = "created_at", SqlType = "bigint", IsNullable = false }, createdAtNew),
            new AlterColumnOp("public", table.TableName, new ColumnSchema { ColumnName = "is_active", SqlType = "text", IsNullable = false }, flagNew)
        ]);

        Assert.Contains("ALTER COLUMN \"payload\" TYPE jsonb USING \"payload\"::jsonb;", alterSql);
        Assert.Contains("ALTER COLUMN \"status\" TYPE integer USING COALESCE(NULLIF(TRIM(\"status\"), ''), '0')::integer;", alterSql);
        Assert.Contains("ALTER COLUMN \"created_at\" TYPE timestamp with time zone USING to_timestamp(\"created_at\");", alterSql);
        Assert.Contains("ALTER COLUMN \"is_active\" TYPE boolean USING CASE WHEN \"is_active\" = 'Y' THEN TRUE ELSE FALSE END;", alterSql);
    }

    private sealed class TypeConversionTestEntity
    {
        public int Id { get; set; }
        public string Payload { get; set; } = "{}";
        public int Status { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public bool IsActive { get; set; }
    }

    private sealed class TypeConversionTestConfig : IEntityConfiguration<TypeConversionTestEntity>
    {
        public void Configure(EntityBuilder<TypeConversionTestEntity> e)
        {
            e.Property(x => x.Payload).HasColumnType("jsonb").OnAlterCastDirectly();
            e.Property(x => x.Status).OnAlterCastUsing(c => c.Trim().NullIfEmpty().Coalesce("0"));
            e.Property(x => x.CreatedAt).OnAlterCastUsing(c => c.FromUnixEpoch());
            e.Property(x => x.IsActive).OnAlterCastUsing(c => c.Expression(col => $"CASE WHEN {col} = 'Y' THEN TRUE ELSE FALSE END"));
        }
    }

    private sealed class TypeConversionTestRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Map<TypeConversionTestEntity, TypeConversionTestConfig>();
        }
    }

    [Fact]
    public void GenerateSql_AreNullsDistinctFalse_EmitsNullsNotDistinct_AndTriggersDiff()
    {
        var uniqueNullsNotDistinct = new CreateIndexOp("public", "users", new IndexSchema
        {
            Name = "ix_users_tenant_deleted",
            Keys = [new IndexKeySchema { ColumnName = "tenant_id" }, new IndexKeySchema { ColumnName = "deleted_at" }],
            IsUnique = true,
            AreNullsDistinct = false
        });

        var sql = _generator.GenerateSql([uniqueNullsNotDistinct]);
        Assert.Contains("CREATE UNIQUE INDEX IF NOT EXISTS \"ix_users_tenant_deleted\" ON \"public\".\"users\" (\"tenant_id\", \"deleted_at\") NULLS NOT DISTINCT;", sql);

        // Non-unique index with AreNullsDistinct(false) must fail fast
        var nonUnique = new CreateIndexOp("public", "users", new IndexSchema
        {
            Name = "ix_users_bad",
            Keys = [new IndexKeySchema { ColumnName = "deleted_at" }],
            IsUnique = false,
            AreNullsDistinct = false
        });
        Assert.Throws<InvalidOperationException>(() => _generator.GenerateSql([nonUnique]));
    }

    [Fact]
    public void GenerateSql_ValidateExistingRowsFalseAndThenTrue_EmitsNotValidAndValidateConstraint()
    {
        var addCheck = new AddCheckConstraintOp("public", "orders", new CheckConstraintSchema
        {
            Name = "ck_orders_amount",
            Sql = "\"amount\" > 0",
            IsNotValid = true
        });
        var addFk = new AddForeignKeyOp("public", "orders", new ForeignKeySchema
        {
            Name = "fk_orders_customer",
            DependentColumns = ["customer_id"],
            PrincipalSchema = "public",
            PrincipalTable = "customers",
            PrincipalColumns = ["id"],
            IsNotValid = true
        });
        var addNotNull = new AlterColumnOp(
            "public",
            "orders",
            new ColumnSchema { ColumnName = "region", SqlType = "text", IsNullable = true },
            new ColumnSchema { ColumnName = "region", SqlType = "text", IsNullable = false, IsNotValid = true });

        var phase1Sql = _generator.GenerateSql([addCheck, addFk, addNotNull]);
        Assert.Contains("CHECK (\"amount\" > 0) NOT VALID;", phase1Sql);
        Assert.Contains("REFERENCES \"public\".\"customers\" (\"id\") NOT VALID;", phase1Sql);
        Assert.Contains("ADD CONSTRAINT \"nn_orders_region\" NOT NULL \"region\" NOT VALID;", phase1Sql);

        var validateCheck = new ValidateConstraintOp("public", "orders", "ck_orders_amount");
        var validateNotNull = new AlterColumnOp(
            "public",
            "orders",
            new ColumnSchema { ColumnName = "region", SqlType = "text", IsNullable = false, IsNotValid = true },
            new ColumnSchema { ColumnName = "region", SqlType = "text", IsNullable = false, IsNotValid = false });

        var phase2Sql = _generator.GenerateSql([validateCheck, validateNotNull]);
        Assert.Contains("VALIDATE CONSTRAINT \"ck_orders_amount\";", phase2Sql);
        Assert.Contains("VALIDATE CONSTRAINT \"nn_orders_region\";", phase2Sql);
    }

    [Fact]
    public void PostgresMigrationDialect_CheckServerFeatureCompatibility_FlagsPg17ForNotNullNotValidAndPg14ForNullsNotDistinct()
    {
        var model = new DbMigratorModel
        {
            Tables =
            [
                new TableSchema
                {
                    EntityName = "Order",
                    TableName = "orders",
                    Schema = "public",
                    Columns =
                    [
                        new ColumnSchema { ColumnName = "region", SqlType = "text", IsNullable = false, IsNotValid = true }
                    ],
                    Indexes =
                    [
                        new IndexSchema { Name = "ix_orders_code", Keys = [new IndexKeySchema { ColumnName = "code" }], IsUnique = true, AreNullsDistinct = false }
                    ]
                }
            ]
        };

        var dialect = new PostgresMigrationDialect();
        var reg = new PendingModelCheckRegistry();

        var pg14Issues = dialect.CheckServerFeatureCompatibility("14.11", [(reg, model)]);
        Assert.Equal(2, pg14Issues.Count);
        Assert.All(pg14Issues, i => Assert.Equal(DoctorSeverity.Error, i.Severity));

        var pg17Issues = dialect.CheckServerFeatureCompatibility("17.2", [(reg, model)]);
        Assert.Single(pg17Issues);
        Assert.Contains("PostgreSQL 18+", pg17Issues[0].Message);

        var pg18Issues = dialect.CheckServerFeatureCompatibility("18.0", [(reg, model)]);
        Assert.Empty(pg18Issues);
    }

    [Fact]
    public void DropIndexConcurrently_EmitsBeforeTransactionAndSeparatesConcurrentCreateAfterCommit()
    {
        var nonConcurrentDrop = new DropIndexOp("sales", "orders", "ix_orders_old_code");
        var concurrentDrop = new DropIndexOp("sales", "orders", "ix_orders_old_code", IsConcurrent: true);
        var addColOp = new AddColumnOp("sales", "orders", new ColumnSchema
        {
            ColumnName = "notes",
            SqlType = "text",
            IsNullable = true
        });
        var createOp = new CreateIndexOp("sales", "orders", new IndexSchema
        {
            Name = "ix_orders_new_code",
            Keys = [new IndexKeySchema { ColumnName = "code" }],
            IsCreatedConcurrently = true
        });

        var defaultSql = _generator.GenerateSql([nonConcurrentDrop, addColOp, createOp]);
        Assert.Contains("""DROP INDEX IF EXISTS "sales"."ix_orders_old_code";""", defaultSql);
        Assert.DoesNotContain("DROP INDEX CONCURRENTLY", defaultSql);

        var concurrentSql = _generator.GenerateSql([concurrentDrop, addColOp, createOp]);
        var dropPos = concurrentSql.IndexOf("""DROP INDEX CONCURRENTLY IF EXISTS "sales"."ix_orders_old_code";""", StringComparison.Ordinal);
        var beginPos = concurrentSql.IndexOf("BEGIN;", StringComparison.Ordinal);
        var commitPos = concurrentSql.IndexOf("COMMIT;", StringComparison.Ordinal);
        var createPos = concurrentSql.IndexOf("CREATE INDEX CONCURRENTLY IF NOT EXISTS", StringComparison.Ordinal);

        Assert.True(dropPos >= 0, "Expected DROP INDEX CONCURRENTLY");
        Assert.True(beginPos > dropPos, "DROP INDEX CONCURRENTLY must appear before BEGIN;");
        Assert.True(commitPos > beginPos, "COMMIT; must follow BEGIN;");
        Assert.True(createPos > commitPos, "CREATE INDEX CONCURRENTLY must appear after COMMIT;");

        var concurrentOnlySql = _generator.GenerateSql([concurrentDrop, createOp]);
        Assert.DoesNotContain("BEGIN;", concurrentOnlySql);
        Assert.DoesNotContain("COMMIT;", concurrentOnlySql);
        Assert.Contains("""DROP INDEX CONCURRENTLY IF EXISTS "sales"."ix_orders_old_code";""", concurrentOnlySql);
        Assert.Contains("CREATE INDEX CONCURRENTLY IF NOT EXISTS", concurrentOnlySql);

        Assert.Throws<NotSupportedException>(() => new OracleDialectGenerator().GenerateSql([concurrentDrop]));
    }

    [Fact]
    public void EntityUseConcurrentIndexDropStrategy_AndPerIndexIsDroppedConcurrently_EmitDropIndexConcurrently()
    {
        // Case 1: Entity-level UseConcurrentIndexDropStrategy drops an old unmarked index concurrently
        var oldModel = new DbMigratorModel
        {
            Tables =
            [
                new TableSchema
                {
                    EntityName = "Order",
                    TableName = "orders",
                    Schema = "sales",
                    Columns = [new ColumnSchema { ColumnName = "code", SqlType = "text" }],
                    Indexes = [new IndexSchema { Name = "ix_orders_legacy", Keys = [new IndexKeySchema { ColumnName = "code" }] }]
                }
            ]
        };
        var initialDiff = StandaloneSchemaDiffer.GenerateDiff(oldModel, null, SqlDialect.PostgreSql, interactiveRenamePrompt: false);

        var newModelWithStrategy = new DbMigratorModel
        {
            Tables =
            [
                new TableSchema
                {
                    EntityName = "Order",
                    TableName = "orders",
                    Schema = "sales",
                    UseConcurrentIndexDropStrategy = true,
                    Columns = [new ColumnSchema { ColumnName = "code", SqlType = "text" }],
                    Indexes = []
                }
            ]
        };
        var strategyDropDiff = StandaloneSchemaDiffer.GenerateDiff(newModelWithStrategy, initialDiff.UpdatedSnapshotJson, SqlDialect.PostgreSql, interactiveRenamePrompt: false);
        Assert.Contains("""DROP INDEX CONCURRENTLY IF EXISTS "sales"."ix_orders_legacy";""", strategyDropDiff.SqlScript);

        // Case 2: Index-level IsDroppedConcurrently persisted in snapshot emits DROP INDEX CONCURRENTLY when removed
        var markedModel = new DbMigratorModel
        {
            Tables =
            [
                new TableSchema
                {
                    EntityName = "Order",
                    TableName = "orders",
                    Schema = "sales",
                    Columns = [new ColumnSchema { ColumnName = "code", SqlType = "text" }],
                    Indexes = [new IndexSchema { Name = "ix_orders_hot", Keys = [new IndexKeySchema { ColumnName = "code" }], IsDroppedConcurrently = true }]
                }
            ]
        };
        var markedInit = StandaloneSchemaDiffer.GenerateDiff(markedModel, null, SqlDialect.PostgreSql, interactiveRenamePrompt: false);
        Assert.Contains("isDroppedConcurrently", markedInit.UpdatedSnapshotJson);

        var removedMarkedModel = new DbMigratorModel
        {
            Tables =
            [
                new TableSchema
                {
                    EntityName = "Order",
                    TableName = "orders",
                    Schema = "sales",
                    Columns = [new ColumnSchema { ColumnName = "code", SqlType = "text" }],
                    Indexes = []
                }
            ]
        };
        var indexDropDiff = StandaloneSchemaDiffer.GenerateDiff(removedMarkedModel, markedInit.UpdatedSnapshotJson, SqlDialect.PostgreSql, interactiveRenamePrompt: false);
        Assert.Contains("""DROP INDEX CONCURRENTLY IF EXISTS "sales"."ix_orders_hot";""", indexDropDiff.SqlScript);
    }

    [Fact]
    public void ConcurrentIndexDrop_DuringTableSchemaMove_TargetsOldSchemaBeforeBegin()
    {
        var initialModel = new DbMigratorModel
        {
            Tables =
            [
                new TableSchema
                {
                    EntityName = "Order",
                    TableName = "orders",
                    Schema = "public",
                    Columns = [new ColumnSchema { ColumnName = "code", SqlType = "text" }],
                    Indexes = [new IndexSchema { Name = "ix_orders_hot", Keys = [new IndexKeySchema { ColumnName = "code" }], IsDroppedConcurrently = true }]
                }
            ]
        };
        var init = StandaloneSchemaDiffer.GenerateDiff(initialModel, null, SqlDialect.PostgreSql, interactiveRenamePrompt: false);

        var movedModel = new DbMigratorModel
        {
            Tables =
            [
                new TableSchema
                {
                    EntityName = "Order",
                    TableName = "orders",
                    Schema = "sales",
                    Columns = [new ColumnSchema { ColumnName = "code", SqlType = "text" }],
                    Indexes = []
                }
            ]
        };

        var diff = StandaloneSchemaDiffer.GenerateDiff(movedModel, init.UpdatedSnapshotJson, SqlDialect.PostgreSql, interactiveRenamePrompt: false);
        var dropPos = diff.SqlScript.IndexOf("""DROP INDEX CONCURRENTLY IF EXISTS "public"."ix_orders_hot";""", StringComparison.Ordinal);
        var beginPos = diff.SqlScript.IndexOf("BEGIN;", StringComparison.Ordinal);
        Assert.True(dropPos >= 0, $"Expected concurrent drop in old schema 'public', got:\n{diff.SqlScript}");
        Assert.True(beginPos > dropPos, $"Expected concurrent drop before BEGIN;, got:\n{diff.SqlScript}");
        Assert.DoesNotContain("""DROP INDEX CONCURRENTLY IF EXISTS "sales"."ix_orders_hot";""", diff.SqlScript);
    }

    [Fact]
    public void GenerateSql_AlterColumnSetDefault_IsGuardedByPgAttributeExistence()
    {
        var generator = new PostgresDialectGenerator();
        var sql = generator.GenerateSql([
            new AlterColumnOp(
                "public",
                "orders",
                new ColumnSchema { ColumnName = "status", SqlType = "character varying(50)", IsNullable = false, DefaultValueSql = null },
                new ColumnSchema { ColumnName = "status", SqlType = "character varying(50)", IsNullable = false, DefaultValueSql = "'PENDING'" })
        ]);

        Assert.Contains("FROM pg_catalog.pg_attribute a", sql);
        Assert.Contains("WHERE n.nspname = 'public' AND t.relname = 'orders' AND a.attname = 'status'", sql);
        Assert.Contains("ALTER TABLE \"public\".\"orders\" ALTER COLUMN \"status\" SET DEFAULT ('PENDING');", sql);
    }

    [Fact]
    public async Task PostgresLiveSchemaReader_ParameterizesTablesArrayForLargeTableSets_AndSkipsWhenEmpty()
    {
        var expected = Enumerable.Range(1, 1200)
            .Select(i => ("AppRegistry", new TableSchema
            {
                EntityName = $"Entity{i}",
                Schema = "public",
                TableName = $"tbl_{i}"
            }))
            .ToList();

        var queries = new List<(string Sql, List<(string Name, object? Value)> Params)>();
        await using var conn = new RecordingPgConnection(sql =>
        {
            if (sql.Contains("con.contype = 'p'", StringComparison.Ordinal))
                return [["public", "tbl_1", "pk_tbl_1", "id"]];
            if (sql.Contains("con.contype = 'f'", StringComparison.Ordinal))
                return [["public", "tbl_1", "fk_tbl_1_user", "user_id", "public", "tbl_2", "id", "c", true]];
            if (sql.Contains("FROM pg_catalog.pg_index", StringComparison.Ordinal))
                return [["public", "tbl_1", "ix_tbl_1_code", true, "code", false], ["public", "tbl_1", "ix_tbl_1_lower_email", true, "", true]];
            if (sql.Contains("con.contype = 'c'", StringComparison.Ordinal))
                return [["public", "tbl_1", "ck_tbl_1_ok", true]];
            if (sql.Contains("FROM pg_catalog.pg_attribute a", StringComparison.Ordinal))
                return [["public", "tbl_1", "id", false, "bigint"]];
            return [];
        }, queries);

        var objs = await PostgresLiveSchemaReader.ReadLiveTableObjectsAsync(conn, expected, CancellationToken.None);
        var cols = await PostgresLiveSchemaReader.ReadLiveColumnsAsync(conn, expected, CancellationToken.None);

        Assert.Equal(5, queries.Count);
        foreach (var (sql, parameters) in queries)
        {
            Assert.Contains("= ANY(@tables)", sql);
            var param = Assert.Single(parameters, p => p.Name == "@tables");
            var arr = Assert.IsType<string[]>(param.Value);
            Assert.Equal(1200, arr.Length);
        }

        Assert.True(objs.TryGetValue(("public", "tbl_1"), out var t1Objs));
        Assert.Equal("pk_tbl_1", t1Objs.PrimaryKey?.Name);
        Assert.True(t1Objs.ForeignKeys.ContainsKey("fk_tbl_1_user"));
        Assert.True(t1Objs.Indexes.ContainsKey("ix_tbl_1_code"));
        Assert.False(t1Objs.Indexes["ix_tbl_1_code"].HasExpressionKey);
        Assert.True(t1Objs.Indexes["ix_tbl_1_lower_email"].HasExpressionKey);
        Assert.True(t1Objs.CheckConstraints.ContainsKey("ck_tbl_1_ok"));
        Assert.Equal("bigint", cols[("public", "tbl_1")]["id"].SqlType);

        var pgDialect = new PostgresMigrationDialect();
        var splitVacuum = pgDialect.SplitScriptStatements("CREATE TABLE \"a\" (\"id\" int);\nVACUUM ANALYZE \"a\";").ToList();
        Assert.Equal(2, splitVacuum.Count);
        var splitAtomic = pgDialect.SplitScriptStatements("CREATE FUNCTION f() RETURNS int LANGUAGE SQL BEGIN ATOMIC RETURN 1; END;\nVACUUM;").ToList();
        Assert.Equal(2, splitAtomic.Count);

        queries.Clear();
        await PostgresLiveSchemaReader.ReadLiveTableObjectsAsync(conn, [], CancellationToken.None);
        await PostgresLiveSchemaReader.ReadLiveColumnsAsync(conn, [], CancellationToken.None);

        Assert.Equal(5, queries.Count);
        foreach (var (sql, parameters) in queries)
        {
            Assert.DoesNotContain("@tables", sql);
            Assert.Empty(parameters);
        }
    }

    private sealed class RecordingPgConnection(
        Func<string, List<object[]>> queryHandler,
        List<(string Sql, List<(string Name, object? Value)> Params)> recorded) : DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "pg";
        public override string DataSource => "fake";
        public override string ServerVersion => "17.0";
        public override ConnectionState State => ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => new RecordingPgCommand(queryHandler, recorded);
    }

    private sealed class RecordingPgCommand(
        Func<string, List<object[]>> queryHandler,
        List<(string Sql, List<(string Name, object? Value)> Params)> recorded) : DbCommand
    {
        private readonly RecordingParamCollection _params = new();
        [AllowNull]
        public override string CommandText { get; set; } = string.Empty;
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; }
        protected override DbParameterCollection DbParameterCollection => _params;
        protected override DbTransaction? DbTransaction { get; set; }
        public override void Cancel() { }
        public override int ExecuteNonQuery() => 0;
        public override object? ExecuteScalar() => null;
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => new RecordingParam();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        {
            recorded.Add((CommandText, _params.Items.Select(p => (p.ParameterName, p.Value)).ToList()));
            return new RecordingReader(queryHandler(CommandText));
        }
    }

    private sealed class RecordingParam : DbParameter
    {
        public override DbType DbType { get; set; }
        public override ParameterDirection Direction { get; set; }
        public override bool IsNullable { get; set; }
        [AllowNull]
        public override string ParameterName { get; set; } = string.Empty;
        public override int Size { get; set; }
        [AllowNull]
        public override string SourceColumn { get; set; } = string.Empty;
        public override bool SourceColumnNullMapping { get; set; }
        public override object? Value { get; set; }
        public override void ResetDbType() { }
    }

    private sealed class RecordingParamCollection : DbParameterCollection
    {
        public List<DbParameter> Items { get; } = [];
        public override int Count => Items.Count;
        public override object SyncRoot => Items;
        public override int Add(object value) { Items.Add((DbParameter)value); return Items.Count - 1; }
        public override void AddRange(Array values) { foreach (var v in values) Items.Add((DbParameter)v!); }
        public override void Clear() => Items.Clear();
        public override bool Contains(object value) => value is DbParameter p && Items.Contains(p);
        public override bool Contains(string value) => false;
        public override void CopyTo(Array array, int index) => ((ICollection)Items).CopyTo(array, index);
        public override IEnumerator GetEnumerator() => Items.GetEnumerator();
        public override int IndexOf(object value) => value is DbParameter p ? Items.IndexOf(p) : -1;
        public override int IndexOf(string parameterName) => -1;
        public override void Insert(int index, object value) => Items.Insert(index, (DbParameter)value);
        public override void Remove(object value) { if (value is DbParameter p) Items.Remove(p); }
        public override void RemoveAt(int index) => Items.RemoveAt(index);
        public override void RemoveAt(string parameterName) { }
        protected override DbParameter GetParameter(int index) => Items[index];
        protected override DbParameter GetParameter(string parameterName) => throw new NotSupportedException();
        protected override void SetParameter(int index, DbParameter value) => Items[index] = value;
        protected override void SetParameter(string parameterName, DbParameter value) { }
    }

    private sealed class RecordingReader(List<object[]> rows) : DbDataReader
    {
        private int _index = -1;
        public override int FieldCount => rows.Count > 0 ? rows[0].Length : 0;
        public override bool HasRows => rows.Count > 0;
        public override bool IsClosed => false;
        public override int RecordsAffected => 0;
        public override int Depth => 0;
        public override object this[int ordinal] => rows[_index][ordinal];
        public override object this[string name] => throw new NotSupportedException();
        public override bool Read() => ++_index < rows.Count;
        public override string GetString(int ordinal) => (string)rows[_index][ordinal];
        public override object GetValue(int ordinal) => rows[_index][ordinal];
        public override bool IsDBNull(int ordinal) => rows[_index][ordinal] is null or DBNull;
        public override bool GetBoolean(int ordinal) => (bool)rows[_index][ordinal];
        public override byte GetByte(int ordinal) => Convert.ToByte(rows[_index][ordinal]);
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => 0;
        public override char GetChar(int ordinal) => Convert.ToChar(rows[_index][ordinal]);
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => 0;
        public override string GetDataTypeName(int ordinal) => string.Empty;
        public override DateTime GetDateTime(int ordinal) => (DateTime)rows[_index][ordinal];
        public override decimal GetDecimal(int ordinal) => Convert.ToDecimal(rows[_index][ordinal]);
        public override double GetDouble(int ordinal) => Convert.ToDouble(rows[_index][ordinal]);
        public override IEnumerator GetEnumerator() => rows.GetEnumerator();
        public override Type GetFieldType(int ordinal) => rows[_index][ordinal].GetType();
        public override float GetFloat(int ordinal) => Convert.ToSingle(rows[_index][ordinal]);
        public override Guid GetGuid(int ordinal) => (Guid)rows[_index][ordinal];
        public override short GetInt16(int ordinal) => Convert.ToInt16(rows[_index][ordinal]);
        public override int GetInt32(int ordinal) => Convert.ToInt32(rows[_index][ordinal]);
        public override long GetInt64(int ordinal) => Convert.ToInt64(rows[_index][ordinal]);
        public override string GetName(int ordinal) => string.Empty;
        public override int GetOrdinal(string name) => -1;
        public override int GetValues(object[] values) => 0;
        public override bool NextResult() => false;
    }
}