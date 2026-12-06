using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.PostgreSql;
using SharpPersistence.Migrator.Services;
using Shouldly;

namespace SharpPersistence.Migrator.Tests;

public sealed class MigrationDoctorTests
{
    private sealed class DoctorUser
    {
        public Guid Id { get; set; }
        public string Email { get; set; } = string.Empty;
    }

    private sealed class DoctorOrder
    {
        public long Id { get; set; }
        public Guid UserId { get; set; }
    }

    private sealed class DoctorBrokenOrder
    {
        public long Id { get; set; }
        public long UserId { get; set; } // Mismatched type vs DoctorUser.Id (Guid)
    }

    private sealed class DoctorGhostRef
    {
        public long Id { get; set; }
        public long MissingId { get; set; }
    }

    private sealed class DoctorMissingPrincipal
    {
        public long Id { get; set; }
    }

    private sealed class DoctorCollisionEntity
    {
        public long Id { get; set; }
    }

    private sealed class HealthyCoreRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Entity<DoctorUser>(e => e.ToTable("doctor_users"));
            registry.Entity<DoctorOrder>(e =>
            {
                e.ToTable("doctor_orders");
                e.HasForeignKey(x => x.UserId)
                    .References<DoctorUser>(u => u.Id)
                    .HasConstraintName("fk_doctor_orders_user_id");
            });
        }
    }

    private sealed class BrokenFkRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Entity<DoctorUser>(e => e.ToTable("doctor_users"));
            registry.Entity<DoctorBrokenOrder>(e =>
            {
                e.ToTable("doctor_broken_orders");
                e.HasForeignKey(x => x.UserId)
                    .References<DoctorUser>(u => u.Id)
                    .HasConstraintName("fk_broken_user_id");
            });
            registry.Entity<DoctorGhostRef>(e =>
            {
                e.ToTable("doctor_ghost_refs");
                e.HasForeignKey(x => x.MissingId)
                    .References<DoctorMissingPrincipal>(m => m.Id)
                    .HasConstraintName("fk_missing_principal");
            });
        }
    }

    private sealed class CollidingRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Entity<DoctorCollisionEntity>(e => e.ToTable("doctor_users"));
        }
    }

    private sealed class OracleExclusionRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Entity<DoctorOrder>(e =>
            {
                e.ToTable("doctor_orders");
                e.HasExclusionConstraint("excl_order_user")
                    .WithElement(x => x.UserId, PostgresExclusionOperator.Equals);
            });
        }
    }

    private sealed class ExplicitPublicSchemaCollidingRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Entity<DoctorCollisionEntity>(e => e.ToTable("doctor_users", "public"));
        }
    }

    private sealed class SerialPrincipal
    {
        public int Id { get; set; }
        public TimeSpan Duration { get; set; }
    }

    private sealed class IntegerDependent
    {
        public int Id { get; set; }
        public int PrincipalId { get; set; }
    }

    private sealed class PostgresAliasFkRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Entity<SerialPrincipal>(e =>
            {
                e.ToTable("serial_principals");
                e.Property(x => x.Id).HasColumnType("serial");
            });
            registry.Entity<IntegerDependent>(e =>
            {
                e.ToTable("integer_dependents");
                e.HasForeignKey(x => x.PrincipalId)
                    .References<SerialPrincipal>(p => p.Id)
                    .HasConstraintName("fk_integer_dependents_serial");
            });
        }
    }

    private sealed class DuplicateIndexRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Entity<DoctorUser>(e =>
            {
                e.ToTable("doctor_users");
                e.HasIndex(x => x.Email).HasDatabaseName("ix_shared_name");
            });
            registry.Entity<DoctorOrder>(e =>
            {
                e.ToTable("doctor_orders");
                e.HasIndex(x => x.UserId).HasDatabaseName("ix_shared_name");
            });
        }
    }

    private static DbMigrator BuildManager(Action<DbMigratorOptionsBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddDbMigrator(configure);
        var provider = services.BuildServiceProvider();
        return (DbMigrator)provider.GetRequiredService<IDbMigrator>();
    }

    private static DbConnection ThrowOnCall(IServiceProvider _) =>
        throw new InvalidOperationException("Offline doctor should not open a DB connection.");

    [Fact]
    public void DbMigratorConsts_ExposesExpectedDefaults()
    {
        DbMigratorConsts.HistoryTableName.ShouldBe("__db_migrator_logs");
        DbMigratorConsts.BaseDirectory.ShouldBe("DbMigrator");
        DbMigratorConsts.ScriptsDirectoryName.ShouldBe("Scripts");
        DbMigratorConsts.SnapshotsDirectoryName.ShouldBe("Snapshots");
        DbMigratorConsts.RunlistFileName.ShouldBe("db-migrator-runlist.jsonc");
        DbMigratorConsts.RunlistOverridesFileName.ShouldBe("db-migrator-runlist.overrides.jsonc");
        DbMigratorConsts.ScriptsDirectory.ShouldBe(Path.Combine("DbMigrator", "Scripts"));
        DbMigratorConsts.SnapshotsDirectory.ShouldBe(Path.Combine("DbMigrator", "Snapshots"));
    }

    [Fact]
    public async Task DiagnoseAsync_HealthyRegistry_PassesAndReportsCoverage()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sp_doctor_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var manager = BuildManager(opt => opt
                .UsePostgreSql(ThrowOnCall)
                .UseRootPath(tempRoot)
                .AddRegistry<HealthyCoreRegistry>());

            // Before generating any migration script -> warns about unmigrated entity changes
            var beforeReport = await manager.DiagnoseAsync(checkDatabase: false, ct: TestContext.Current.CancellationToken);
            beforeReport.HasErrors.ShouldBeFalse();
            beforeReport.RegistryReports.Count.ShouldBe(1);
            beforeReport.RegistryReports[0].RegistryName.ShouldBe(nameof(HealthyCoreRegistry));
            beforeReport.RegistryReports[0].HasErrors.ShouldBeFalse();
            beforeReport.MigrationCoverageChecks.ShouldContain(c =>
                c.Severity == DoctorSeverity.Warning &&
                c.Message.Contains("not in a migration script yet", StringComparison.Ordinal));

            // Generate migration script & snapshot -> all entity changes covered
            await manager.GenerateAsync("Initial", interactiveRenamePrompt: false, ct: TestContext.Current.CancellationToken);

            var afterReport = await manager.DiagnoseAsync(checkDatabase: false, ct: TestContext.Current.CancellationToken);
            afterReport.HasErrors.ShouldBeFalse();
            afterReport.MigrationCoverageChecks.ShouldContain(c =>
                c.Severity == DoctorSeverity.Pass &&
                c.Message == "All entity changes are covered by migration scripts");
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
    public async Task DiagnoseAsync_CollectsMultipleFkErrorsInSinglePass()
    {
        var manager = BuildManager(opt => opt
            .UsePostgreSql(ThrowOnCall)
            .AddRegistry<BrokenFkRegistry>());

        var report = await manager.DiagnoseAsync(checkDatabase: false, ct: TestContext.Current.CancellationToken);

        report.HasErrors.ShouldBeTrue();
        var reg = report.RegistryReports.ShouldHaveSingleItem();
        reg.Items.ShouldContain(i =>
            i.Severity == DoctorSeverity.Error &&
            i.EntityName == nameof(DoctorBrokenOrder) &&
            i.Message.Contains("fk_broken_user_id", StringComparison.Ordinal));
        reg.Items.ShouldContain(i =>
            i.Severity == DoctorSeverity.Error &&
            i.EntityName == nameof(DoctorGhostRef) &&
            i.Message.Contains("fk_missing_principal", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DiagnoseAsync_DetectsCrossRegistryTableCollision()
    {
        var manager = BuildManager(opt => opt
            .UsePostgreSql(ThrowOnCall)
            .AddRegistry<HealthyCoreRegistry>()
            .AddRegistry<CollidingRegistry>());

        var report = await manager.DiagnoseAsync(checkDatabase: false, ct: TestContext.Current.CancellationToken);

        report.HasErrors.ShouldBeTrue();
        report.CrossRegistryChecks.ShouldContain(c =>
            c.Severity == DoctorSeverity.Error &&
            c.Message.Contains("Table ownership collision", StringComparison.Ordinal) &&
            c.Message.Contains("doctor_users", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DiagnoseAsync_DetectsOracleExclusionConstraintError()
    {
        var manager = BuildManager(opt => opt
            .UseOracle(ThrowOnCall)
            .AddRegistry<OracleExclusionRegistry>());

        var report = await manager.DiagnoseAsync(checkDatabase: false, ct: TestContext.Current.CancellationToken);

        report.HasErrors.ShouldBeTrue();
        report.RegistryReports.ShouldHaveSingleItem().Items.ShouldContain(i =>
            i.Severity == DoctorSeverity.Error &&
            i.Message.Contains("only supported on PostgreSQL", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DiagnoseAsync_DetectsImplicitVsExplicitPublicSchemaCollisionOnPostgres()
    {
        var manager = BuildManager(opt => opt
            .UsePostgreSql(ThrowOnCall)
            .AddRegistry<HealthyCoreRegistry>()
            .AddRegistry<ExplicitPublicSchemaCollidingRegistry>());

        var report = await manager.DiagnoseAsync(checkDatabase: false, ct: TestContext.Current.CancellationToken);

        report.HasErrors.ShouldBeTrue();
        report.CrossRegistryChecks.ShouldContain(c =>
            c.Severity == DoctorSeverity.Error &&
            c.Message.Contains("public.doctor_users", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DiagnoseAsync_AllowsCompatiblePostgresTypeAliasesAndScansTimeSpan()
    {
        var manager = BuildManager(opt => opt
            .UsePostgreSql(ThrowOnCall)
            .AddRegistry<PostgresAliasFkRegistry>());

        var report = await manager.DiagnoseAsync(checkDatabase: false, ct: TestContext.Current.CancellationToken);

        report.HasErrors.ShouldBeFalse();
        // SerialPrincipal has Id + Duration (TimeSpan), IntegerDependent has Id + PrincipalId => 4 columns
        report.RegistryReports.ShouldHaveSingleItem().ColumnCount.ShouldBe(4);
    }

    [Fact]
    public async Task DiagnoseAsync_DetectsDuplicateIndexNameInSameSchema()
    {
        var manager = BuildManager(opt => opt
            .UsePostgreSql(ThrowOnCall)
            .AddRegistry<DuplicateIndexRegistry>());

        var report = await manager.DiagnoseAsync(checkDatabase: false, ct: TestContext.Current.CancellationToken);

        report.HasErrors.ShouldBeTrue();
        report.CrossRegistryChecks.ShouldContain(c =>
            c.Severity == DoctorSeverity.Error &&
            c.Message.Contains("Duplicate index name 'ix_shared_name'", StringComparison.Ordinal));
    }

    private sealed class RefDoctorUser
    {
        public Guid Id { get; set; }
    }

    private sealed class MismatchedRefDoctorUser
    {
        public long Id { get; set; } // long instead of Guid
    }

    private sealed class ValidExcludedRefRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Entity<RefDoctorUser>(e => e.ToTable("doctor_users").ExcludeFromMigrations());
        }
    }

    private sealed class MismatchedExcludedRefRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Entity<MismatchedRefDoctorUser>(e => e.ToTable("doctor_users").ExcludeFromMigrations());
        }
    }

    [Fact]
    public async Task DiagnoseAsync_AllowsExcludedRefStubAndValidatesMatchingColumnTypes()
    {
        var validManager = BuildManager(opt => opt
            .UsePostgreSql(ThrowOnCall)
            .AddRegistry<HealthyCoreRegistry>()
            .AddRegistry<ValidExcludedRefRegistry>());

        var validReport = await validManager.DiagnoseAsync(checkDatabase: false, ct: TestContext.Current.CancellationToken);
        validReport.HasErrors.ShouldBeFalse();
        validReport.RegistryReports.Single(r => r.RegistryName == nameof(HealthyCoreRegistry)).ExcludedEntityCount.ShouldBe(0);
        validReport.RegistryReports.Single(r => r.RegistryName == nameof(ValidExcludedRefRegistry)).ExcludedEntityCount.ShouldBe(1);

        var badManager = BuildManager(opt => opt
            .UsePostgreSql(ThrowOnCall)
            .AddRegistry<HealthyCoreRegistry>()
            .AddRegistry<MismatchedExcludedRefRegistry>());

        var badReport = await badManager.DiagnoseAsync(checkDatabase: false, ct: TestContext.Current.CancellationToken);
        badReport.HasErrors.ShouldBeTrue();
        badReport.CrossRegistryChecks.ShouldContain(c =>
            c.Severity == DoctorSeverity.Error &&
            c.Message.Contains("External ref mismatch", StringComparison.Ordinal));
    }

    private sealed class DupIndexColEntity
    {
        public long Id { get; set; }
        public string Code { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public bool IsDeleted { get; set; }
    }

    private sealed class DuplicateSameColDifferentNameConfig : IEntityConfiguration<DupIndexColEntity>
    {
        public void Configure(Builders.EntityBuilder<DupIndexColEntity> e)
        {
            e.ToTable("dup_idx_items");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Code).IsUnique().HasDatabaseName("uk_dup_code");
            e.HasIndex(x => x.Code).IsUnique().HasDatabaseName("uq_dup_code");
        }
    }

    private sealed class DuplicateSameColDifferentNameRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry) =>
            registry.Map<DupIndexColEntity, DuplicateSameColDifferentNameConfig>();
    }

    private sealed class DuplicatePartialSameFilterConfig : IEntityConfiguration<DupIndexColEntity>
    {
        public void Configure(Builders.EntityBuilder<DupIndexColEntity> e)
        {
            e.ToTable("dup_partial_items");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Code).HasFilter("is_deleted = FALSE").HasDatabaseName("ix_p1");
            e.HasIndex(x => x.Code).HasFilter("  IS_DELETED  =  false ").HasDatabaseName("ix_p2");
        }
    }

    private sealed class DuplicatePartialSameFilterRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry) =>
            registry.Map<DupIndexColEntity, DuplicatePartialSameFilterConfig>();
    }

    private sealed class DuplicatePkIndexConfig : IEntityConfiguration<DupIndexColEntity>
    {
        public void Configure(Builders.EntityBuilder<DupIndexColEntity> e)
        {
            e.ToTable("dup_pk_items");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Id).HasDatabaseName("ix_redundant_pk");
        }
    }

    private sealed class DuplicatePkIndexRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry) =>
            registry.Map<DupIndexColEntity, DuplicatePkIndexConfig>();
    }

    private sealed class ValidDistinctIndexesSameColConfig : IEntityConfiguration<DupIndexColEntity>
    {
        public void Configure(Builders.EntityBuilder<DupIndexColEntity> e)
        {
            e.ToTable("valid_distinct_idx_items");
            e.HasKey(x => x.Id);
            // Regular + partial on same column -> allowed
            e.HasIndex(x => x.Code).HasDatabaseName("ix_code_full");
            e.HasIndex(x => x.Code).IsUnique().HasFilter("is_deleted = false").HasDatabaseName("uq_code_active");
            // Second partial with different filter -> allowed
            e.HasIndex(x => x.Code).HasFilter("is_deleted = true").HasDatabaseName("ix_code_deleted");
            // Different method on same column -> allowed
            e.HasIndex(x => x.Code).HasMethod("hash").HasDatabaseName("ix_code_hash");
            // Different sort direction -> allowed
            e.HasIndex(x => x.Code).IsDescending().HasDatabaseName("ix_code_desc");
            // Different composite column order -> allowed
            e.HasIndex(x => new { x.Code, x.Name }).HasDatabaseName("ix_code_name");
            e.HasIndex(x => new { x.Name, x.Code }).HasDatabaseName("ix_name_code");
        }
    }

    private sealed class ValidDistinctIndexesSameColRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry) =>
            registry.Map<DupIndexColEntity, ValidDistinctIndexesSameColConfig>();
    }

    [Theory]
    [InlineData(SqlDialect.PostgreSql)]
    [InlineData(SqlDialect.Oracle)]
    public async Task DuplicateColumnListIndexWithDifferentName_BlockedInDoctorAndFinalizer(SqlDialect dialect)
    {
        var manager = BuildManager(opt =>
        {
            if (dialect == SqlDialect.Oracle)
                opt.UseOracle(ThrowOnCall);
            else
                opt.UsePostgreSql(ThrowOnCall);

            opt.AddRegistry<DuplicateSameColDifferentNameRegistry>();
        });

        var report = await manager.DiagnoseAsync(checkDatabase: false, ct: TestContext.Current.CancellationToken);

        report.HasErrors.ShouldBeTrue();
        report.RegistryReports.ShouldHaveSingleItem().Items.ShouldContain(c =>
            c.Severity == DoctorSeverity.Error &&
            c.Message.Contains("Duplicate index definition", StringComparison.Ordinal) &&
            c.Message.Contains("uk_dup_code", StringComparison.Ordinal) &&
            c.Message.Contains("uq_dup_code", StringComparison.Ordinal));

        Should.Throw<InvalidOperationException>(() =>
            SchemaScanner.ScanRegistries(
                dialect,
                dialect == SqlDialect.Oracle ? SqlIdentifierCase.UpperSnakeCase : SqlIdentifierCase.LowerSnakeCase,
                registries: new DuplicateSameColDifferentNameRegistry()));
    }

    [Fact]
    public async Task DuplicatePartialIndexWithSameFilter_BlockedInDoctorAndFinalizer()
    {
        var manager = BuildManager(opt => opt
            .UsePostgreSql(ThrowOnCall)
            .AddRegistry<DuplicatePartialSameFilterRegistry>());

        var report = await manager.DiagnoseAsync(checkDatabase: false, ct: TestContext.Current.CancellationToken);

        report.HasErrors.ShouldBeTrue();
        report.RegistryReports.ShouldHaveSingleItem().Items.ShouldContain(c =>
            c.Severity == DoctorSeverity.Error &&
            c.Message.Contains("ix_p1", StringComparison.Ordinal) &&
            c.Message.Contains("ix_p2", StringComparison.Ordinal));

        Should.Throw<InvalidOperationException>(() =>
            SchemaScanner.ScanRegistries(
                SqlDialect.PostgreSql,
                SqlIdentifierCase.LowerSnakeCase,
                registries: new DuplicatePartialSameFilterRegistry()));
    }

    [Fact]
    public async Task RedundantIndexOnPrimaryKeyColumns_BlockedInDoctorAndFinalizer()
    {
        var manager = BuildManager(opt => opt
            .UsePostgreSql(ThrowOnCall)
            .AddRegistry<DuplicatePkIndexRegistry>());

        var report = await manager.DiagnoseAsync(checkDatabase: false, ct: TestContext.Current.CancellationToken);

        report.HasErrors.ShouldBeTrue();
        report.RegistryReports.ShouldHaveSingleItem().Items.ShouldContain(c =>
            c.Severity == DoctorSeverity.Error &&
            c.Message.Contains("duplicates primary key", StringComparison.Ordinal) &&
            c.Message.Contains("ix_redundant_pk", StringComparison.Ordinal));

        Should.Throw<InvalidOperationException>(() =>
            SchemaScanner.ScanRegistries(
                SqlDialect.PostgreSql,
                SqlIdentifierCase.LowerSnakeCase,
                registries: new DuplicatePkIndexRegistry()));
    }

    [Fact]
    public async Task DistinctIndexesOnSameColumn_RegularPartialMethodOrderDirection_AreAllowed()
    {
        var manager = BuildManager(opt => opt
            .UsePostgreSql(ThrowOnCall)
            .AddRegistry<ValidDistinctIndexesSameColRegistry>());

        var report = await manager.DiagnoseAsync(checkDatabase: false, ct: TestContext.Current.CancellationToken);

        report.HasErrors.ShouldBeFalse();
        var model = SchemaScanner.ScanRegistries(
            SqlDialect.PostgreSql,
            SqlIdentifierCase.LowerSnakeCase,
            registries: new ValidDistinctIndexesSameColRegistry());
        model.Tables.ShouldHaveSingleItem().Indexes.Count.ShouldBe(7);
    }

    private sealed class ParentRefEntity
    {
        public long Id { get; set; }
    }

    private sealed class ChildConstraintEntity
    {
        public long Id { get; set; }
        public long ParentId { get; set; }
        public long SecondParentId { get; set; }
        public int Amount { get; set; }
        public string FirstProp { get; set; } = string.Empty;
        public string SecondProp { get; set; } = string.Empty;
    }

    private sealed class ParentRefConfig : IEntityConfiguration<ParentRefEntity>
    {
        public void Configure(Builders.EntityBuilder<ParentRefEntity> e)
        {
            e.ToTable("parent_ref_items");
            e.HasKey(x => x.Id);
        }
    }

    private sealed class DuplicateFkConfig : IEntityConfiguration<ChildConstraintEntity>
    {
        public void Configure(Builders.EntityBuilder<ChildConstraintEntity> e)
        {
            e.ToTable("child_dup_fk");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.ParentId);
            e.HasForeignKey(x => x.ParentId).References<ParentRefEntity>(p => p.Id).HasConstraintName("fk_parent_1");
            e.HasForeignKey(x => x.ParentId).References<ParentRefEntity>(p => p.Id).HasConstraintName("fk_parent_2");
        }
    }

    private sealed class DuplicateFkRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Map<ParentRefEntity, ParentRefConfig>();
            registry.Map<ChildConstraintEntity, DuplicateFkConfig>();
        }
    }

    private sealed class DuplicateCheckSqlConfig : IEntityConfiguration<ChildConstraintEntity>
    {
        public void Configure(Builders.EntityBuilder<ChildConstraintEntity> e)
        {
            e.ToTable("child_dup_ck");
            e.HasKey(x => x.Id);
            e.HasCheckConstraint("ck_amt_1", "amount > 0");
            e.HasCheckConstraint("ck_amt_2", "  AMOUNT  >  0 ");
        }
    }

    private sealed class DuplicateCheckSqlRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry) =>
            registry.Map<ChildConstraintEntity, DuplicateCheckSqlConfig>();
    }

    private sealed class DuplicateColumnNameConfig : IEntityConfiguration<ChildConstraintEntity>
    {
        public void Configure(Builders.EntityBuilder<ChildConstraintEntity> e)
        {
            e.ToTable("child_dup_col");
            e.HasKey(x => x.Id);
            e.Property(x => x.FirstProp).HasColumnName("shared_col");
            e.Property(x => x.SecondProp).HasColumnName("shared_col");
        }
    }

    private sealed class DuplicateColumnNameRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry) =>
            registry.Map<ChildConstraintEntity, DuplicateColumnNameConfig>();
    }

    private sealed class UnindexedAndMultipleCascadeFkConfig : IEntityConfiguration<ChildConstraintEntity>
    {
        public void Configure(Builders.EntityBuilder<ChildConstraintEntity> e)
        {
            e.ToTable("child_unindexed_fk");
            e.HasKey(x => x.Id);
            e.HasForeignKey(x => x.ParentId)
                .References<ParentRefEntity>(p => p.Id)
                .HasConstraintName("fk_unindexed_parent")
                .OnDelete(Enums.DbReferentialAction.Cascade);
            e.HasForeignKey(x => x.SecondParentId)
                .References<ParentRefEntity>(p => p.Id)
                .HasConstraintName("fk_indexed_second_parent")
                .OnDelete(Enums.DbReferentialAction.Cascade);
            e.HasIndex(x => x.SecondParentId);
        }
    }

    private sealed class UnindexedAndMultipleCascadeFkRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Map<ParentRefEntity, ParentRefConfig>();
            registry.Map<ChildConstraintEntity, UnindexedAndMultipleCascadeFkConfig>();
        }
    }

    [Fact]
    public async Task DuplicateForeignKeyWithDifferentName_BlockedInDoctorAndFinalizer()
    {
        var manager = BuildManager(opt => opt
            .UsePostgreSql(ThrowOnCall)
            .AddRegistry<DuplicateFkRegistry>());

        var report = await manager.DiagnoseAsync(checkDatabase: false, ct: TestContext.Current.CancellationToken);

        report.HasErrors.ShouldBeTrue();
        report.RegistryReports.ShouldHaveSingleItem().Items.ShouldContain(c =>
            c.Severity == DoctorSeverity.Error &&
            c.Message.Contains("Duplicate foreign key definition", StringComparison.Ordinal) &&
            c.Message.Contains("fk_parent_1", StringComparison.Ordinal) &&
            c.Message.Contains("fk_parent_2", StringComparison.Ordinal));

        Should.Throw<InvalidOperationException>(() =>
            SchemaScanner.ScanRegistries(
                SqlDialect.PostgreSql,
                SqlIdentifierCase.LowerSnakeCase,
                registries: new DuplicateFkRegistry()));
    }

    [Fact]
    public async Task DuplicateCheckConstraintSqlWithDifferentName_BlockedInDoctorAndFinalizer()
    {
        var manager = BuildManager(opt => opt
            .UsePostgreSql(ThrowOnCall)
            .AddRegistry<DuplicateCheckSqlRegistry>());

        var report = await manager.DiagnoseAsync(checkDatabase: false, ct: TestContext.Current.CancellationToken);

        report.HasErrors.ShouldBeTrue();
        report.RegistryReports.ShouldHaveSingleItem().Items.ShouldContain(c =>
            c.Severity == DoctorSeverity.Error &&
            c.Message.Contains("Duplicate check constraint definition", StringComparison.Ordinal) &&
            c.Message.Contains("ck_amt_1", StringComparison.Ordinal) &&
            c.Message.Contains("ck_amt_2", StringComparison.Ordinal));

        Should.Throw<InvalidOperationException>(() =>
            SchemaScanner.ScanRegistries(
                SqlDialect.PostgreSql,
                SqlIdentifierCase.LowerSnakeCase,
                registries: new DuplicateCheckSqlRegistry()));
    }

    [Fact]
    public async Task DuplicateColumnName_BlockedInDoctorAndFinalizer()
    {
        var manager = BuildManager(opt => opt
            .UsePostgreSql(ThrowOnCall)
            .AddRegistry<DuplicateColumnNameRegistry>());

        var report = await manager.DiagnoseAsync(checkDatabase: false, ct: TestContext.Current.CancellationToken);

        report.HasErrors.ShouldBeTrue();
        report.RegistryReports.ShouldHaveSingleItem().Items.ShouldContain(c =>
            c.Severity == DoctorSeverity.Error &&
            c.Message.Contains("Duplicate column name 'shared_col'", StringComparison.Ordinal));

        Should.Throw<InvalidOperationException>(() =>
            SchemaScanner.ScanRegistries(
                SqlDialect.PostgreSql,
                SqlIdentifierCase.LowerSnakeCase,
                registries: new DuplicateColumnNameRegistry()));
    }

    [Fact]
    public async Task UnindexedForeignKey_ReportedAsInfo_AndMultipleCascadeSamePrincipal_ReportedAsWarning()
    {
        var manager = BuildManager(opt => opt
            .UsePostgreSql(ThrowOnCall)
            .AddRegistry<UnindexedAndMultipleCascadeFkRegistry>());

        var report = await manager.DiagnoseAsync(checkDatabase: false, ct: TestContext.Current.CancellationToken);

        report.HasErrors.ShouldBeFalse();
        var regItems = report.RegistryReports.ShouldHaveSingleItem().Items;

        regItems.ShouldContain(c =>
            c.Severity == DoctorSeverity.Info &&
            c.Message.Contains("fk_unindexed_parent", StringComparison.Ordinal) &&
            c.Message.Contains("has no covering index", StringComparison.Ordinal));
        report.InfoCount.ShouldBe(1);

        regItems.ShouldNotContain(c =>
            c.Message.Contains("fk_indexed_second_parent", StringComparison.Ordinal));

        regItems.ShouldContain(c =>
            c.Severity == DoctorSeverity.Warning &&
            c.Message.Contains("2 ON DELETE CASCADE foreign keys referencing 'ParentRefEntity'", StringComparison.Ordinal));
    }

    private sealed class DuplicateExclusionConfig : IEntityConfiguration<ChildConstraintEntity>
    {
        public void Configure(Builders.EntityBuilder<ChildConstraintEntity> e)
        {
            e.ToTable("child_dup_excl");
            e.HasKey(x => x.Id);
            e.HasExclusionConstraint("ex_amt_1").WithElement(x => x.Amount, PostgresExclusionOperator.Equals);
            e.HasExclusionConstraint("ex_amt_2").WithElement(x => x.Amount, PostgresExclusionOperator.Equals);
        }
    }

    private sealed class DuplicateExclusionRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry) =>
            registry.Map<ChildConstraintEntity, DuplicateExclusionConfig>();
    }

    [Fact]
    public async Task DuplicateExclusionConstraint_BlockedInDoctorAndFinalizer()
    {
        var manager = BuildManager(opt => opt
            .UsePostgreSql(ThrowOnCall)
            .HasPostgresExtension("btree_gist")
            .AddRegistry<DuplicateExclusionRegistry>());

        var report = await manager.DiagnoseAsync(checkDatabase: false, ct: TestContext.Current.CancellationToken);

        report.HasErrors.ShouldBeTrue();
        report.RegistryReports.ShouldHaveSingleItem().Items.ShouldContain(c =>
            c.Severity == DoctorSeverity.Error &&
            c.Message.Contains("Duplicate exclusion constraint definition", StringComparison.Ordinal) &&
            c.Message.Contains("ex_amt_1", StringComparison.Ordinal) &&
            c.Message.Contains("ex_amt_2", StringComparison.Ordinal));

        Should.Throw<InvalidOperationException>(() =>
            SchemaScanner.ScanRegistries(
                SqlDialect.PostgreSql,
                SqlIdentifierCase.LowerSnakeCase,
                registries: new DuplicateExclusionRegistry()));
    }

    private sealed class LobIndexEntity
    {
        public Guid Id { get; set; }
        public string Code { get; set; } = string.Empty;
        public byte[] Payload { get; set; } = [];
        public string JsonText { get; set; } = "{}";
        public string XmlText { get; set; } = "<a/>";
        public string JsonbText { get; set; } = "{}";
    }

    private sealed class OracleClobIndexConfig : IEntityConfiguration<LobIndexEntity>
    {
        public void Configure(Builders.EntityBuilder<LobIndexEntity> e)
        {
            e.ToTable("WORKFLOW_ACTIONS");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Code).HasDatabaseName("unique_workflow_action").IsUnique();
        }
    }

    private sealed class OracleClobIndexRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry) =>
            registry.Map<LobIndexEntity, OracleClobIndexConfig>();
    }

    private sealed class OracleBlobPkAndIndexConfig : IEntityConfiguration<LobIndexEntity>
    {
        public void Configure(Builders.EntityBuilder<LobIndexEntity> e)
        {
            e.ToTable("BLOB_ENTITY");
            e.HasKey(x => x.Payload);
            e.HasIndex(x => x.Payload).HasDatabaseName("ix_blob_payload");
        }
    }

    private sealed class OracleBlobPkAndIndexRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry) =>
            registry.Map<LobIndexEntity, OracleBlobPkAndIndexConfig>();
    }

    private sealed class PgTextAndByteaIndexConfig : IEntityConfiguration<LobIndexEntity>
    {
        public void Configure(Builders.EntityBuilder<LobIndexEntity> e)
        {
            e.ToTable("pg_text_bytea");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Code).IsUnique();
            e.HasIndex(x => x.Payload);
            e.Property(x => x.JsonbText).HasColumnType("jsonb");
            e.HasIndex(x => x.JsonbText);
        }
    }

    private sealed class PgTextAndByteaIndexRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry) =>
            registry.Map<LobIndexEntity, PgTextAndByteaIndexConfig>();
    }

    private sealed class PgJsonAndXmlBtreeConfig : IEntityConfiguration<LobIndexEntity>
    {
        public void Configure(Builders.EntityBuilder<LobIndexEntity> e)
        {
            e.ToTable("pg_json_xml");
            e.HasKey(x => x.Id);
            e.Property(x => x.JsonText).HasColumnType("json");
            e.Property(x => x.XmlText).HasColumnType("xml");
            e.HasIndex(x => x.JsonText).HasDatabaseName("ix_pg_json");
            e.HasIndex(x => x.XmlText).HasDatabaseName("ix_pg_xml");
        }
    }

    private sealed class PgJsonAndXmlBtreeRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry) =>
            registry.Map<LobIndexEntity, PgJsonAndXmlBtreeConfig>();
    }

    [Fact]
    public async Task Oracle_IndexedUnboundedString_BlockedInDoctorAndFinalizer()
    {
        var manager = BuildManager(opt => opt
            .UseOracle(ThrowOnCall)
            .UseNamingConvention(SqlIdentifierCase.UpperSnakeCase)
            .AddRegistry<OracleClobIndexRegistry>());

        var report = await manager.DiagnoseAsync(checkDatabase: false, ct: TestContext.Current.CancellationToken);

        report.HasErrors.ShouldBeTrue();
        report.RegistryReports.ShouldHaveSingleItem().Items.ShouldContain(c =>
            c.Severity == DoctorSeverity.Error &&
            c.Message.Contains("unique_workflow_action", StringComparison.Ordinal) &&
            c.Message.Contains("NCLOB", StringComparison.Ordinal));

        Should.Throw<InvalidOperationException>(() =>
            SchemaScanner.ScanRegistries(
                SqlDialect.Oracle,
                SqlIdentifierCase.UpperSnakeCase,
                registries: new OracleClobIndexRegistry()));
    }

    [Fact]
    public async Task Oracle_BlobPrimaryKeyAndIndex_BlockedInDoctorAndFinalizer()
    {
        var manager = BuildManager(opt => opt
            .UseOracle(ThrowOnCall)
            .UseNamingConvention(SqlIdentifierCase.UpperSnakeCase)
            .AddRegistry<OracleBlobPkAndIndexRegistry>());

        var report = await manager.DiagnoseAsync(checkDatabase: false, ct: TestContext.Current.CancellationToken);

        report.HasErrors.ShouldBeTrue();
        var items = report.RegistryReports.ShouldHaveSingleItem().Items;
        items.ShouldContain(c =>
            c.Severity == DoctorSeverity.Error &&
            c.Message.Contains("Primary key", StringComparison.Ordinal) &&
            c.Message.Contains("BLOB", StringComparison.Ordinal));
        items.ShouldContain(c =>
            c.Severity == DoctorSeverity.Error &&
            c.Message.Contains("ix_blob_payload", StringComparison.Ordinal) &&
            c.Message.Contains("BLOB", StringComparison.Ordinal));

        Should.Throw<InvalidOperationException>(() =>
            SchemaScanner.ScanRegistries(
                SqlDialect.Oracle,
                SqlIdentifierCase.UpperSnakeCase,
                registries: new OracleBlobPkAndIndexRegistry()));
    }

    [Fact]
    public async Task PostgreSql_UnboundedStringByteaAndJsonb_Allowed_WhileJsonAndXmlBtreeBlocked()
    {
        var allowedManager = BuildManager(opt => opt
            .UsePostgreSql(ThrowOnCall)
            .AddRegistry<PgTextAndByteaIndexRegistry>());

        var allowedReport = await allowedManager.DiagnoseAsync(checkDatabase: false, ct: TestContext.Current.CancellationToken);
        allowedReport.HasErrors.ShouldBeFalse();

        var blockedManager = BuildManager(opt => opt
            .UsePostgreSql(ThrowOnCall)
            .AddRegistry<PgJsonAndXmlBtreeRegistry>());

        var blockedReport = await blockedManager.DiagnoseAsync(checkDatabase: false, ct: TestContext.Current.CancellationToken);
        blockedReport.HasErrors.ShouldBeTrue();
        var items = blockedReport.RegistryReports.ShouldHaveSingleItem().Items;
        items.ShouldContain(c =>
            c.Severity == DoctorSeverity.Error &&
            c.Message.Contains("ix_pg_json", StringComparison.Ordinal));
        items.ShouldContain(c =>
            c.Severity == DoctorSeverity.Error &&
            c.Message.Contains("ix_pg_xml", StringComparison.Ordinal));

        Should.Throw<InvalidOperationException>(() =>
            SchemaScanner.ScanRegistries(
                SqlDialect.PostgreSql,
                SqlIdentifierCase.LowerSnakeCase,
                registries: new PgJsonAndXmlBtreeRegistry()));
    }
}
