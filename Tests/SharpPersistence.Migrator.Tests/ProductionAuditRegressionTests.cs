using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Diffing;
using SharpPersistence.Migrator.EfCore;
using SharpPersistence.Migrator.EfCore.PostgreSql;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.PostgreSql;
using SharpPersistence.Migrator.Services;

namespace DuplicateRegNsA
{
    public sealed class EntityA
    {
        public int Id { get; set; }
    }

    public sealed class SharedSimpleRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Map<EntityA>();
        }
    }
}

namespace DuplicateRegNsB
{
    public sealed class EntityB
    {
        public int Id { get; set; }
    }

    public sealed class SharedSimpleRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Map<EntityB>();
        }
    }
}

namespace SharpPersistence.Migrator.Tests
{
public sealed class ProductionAuditRegressionTests
{
    private interface ISoftDeletableEntity
    {
        bool IsDeleted { get; set; }
    }

    private sealed class OwnedAddress
    {
        public string City { get; set; } = string.Empty;
    }

    private sealed class CustomerWithOwnedShadow : ISoftDeletableEntity
    {
        public int Id { get; set; }
        public string Code { get; set; } = string.Empty;
        public OwnedAddress Address { get; set; } = new();
        public bool IsDeleted { get; set; }
    }

    private sealed class RefCustomerStub : ISoftDeletableEntity
    {
        public int Id { get; set; }
        public bool IsDeleted { get; set; }
    }

    private sealed class OwnedShadowConfig : IEntityConfiguration<CustomerWithOwnedShadow>
    {
        public void Configure(EntityBuilder<CustomerWithOwnedShadow> builder)
        {
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Code).HasMaxLength(32);
            builder.OwnsOne(x => x.Address, a =>
            {
                a.Property(x => x.City).HasMaxLength(64);
            });
            var ownedNav = builder.Definition.OwnedNavigations.Single(n => n.PropertyPathPrefix == "Address");
            var shadowCol = builder.Definition.GetOrAddOwnedColumn(ownedNav, "AuditTag", typeof(string));
            shadowCol.MaxLength = 32;
            var idx = builder.Definition.AddIndex(["Code"]);
            idx.IncludedPropertyNames = ["Id", "Address.City"];
            builder.Ef.HasQueryFilter(e => !((ISoftDeletableEntity)e).IsDeleted);
        }
    }

    private sealed class OwnedShadowRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Map<CustomerWithOwnedShadow, OwnedShadowConfig>();
        }
    }

    private sealed class RefCustomerRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Map<RefCustomerStub>();
        }
    }

    private sealed class OwnerBridgeTestDbContext(DbContextOptions<OwnerBridgeTestDbContext> options, DbMigratorModel model)
        : DbContext(options)
    {
        public DbSet<CustomerWithOwnedShadow> Customers => Set<CustomerWithOwnedShadow>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ApplyDatabaseModelForPostgreSql(model, [typeof(CustomerWithOwnedShadow)]);
        }
    }

    private sealed class ConsumerBridgeTestDbContext(DbContextOptions<ConsumerBridgeTestDbContext> options, DbMigratorModel model)
        : DbContext(options)
    {
        public IQueryable<RefCustomerStub> RefCustomers => Set<RefCustomerStub>().AsNoTracking();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ApplyDatabaseModelForPostgreSql(model, [typeof(RefCustomerStub)]);
        }
    }

    [Fact]
    public void EfCoreModelBridge_OwnedShadowProperty_OwnedIncludedIndex_AndInterfaceCastFilter_BuildCleanly()
    {
        var model = DbMigratorModel.Build(opt => opt
            .UsePostgreSql(() => throw new NotSupportedException())
            .AddRegistry<OwnedShadowRegistry>()
            .AddRegistry<RefCustomerRegistry>()
            .ReplaceEntityTypes(r => r.Replace<RefCustomerStub, CustomerWithOwnedShadow>()));

        var ownerOptions = new DbContextOptionsBuilder<OwnerBridgeTestDbContext>()
            .UseNpgsql("Host=localhost;Database=test")
            .Options;

        using var ownerDb = new OwnerBridgeTestDbContext(ownerOptions, model);
        var ownerModel = ownerDb.Model;

        var customerType = ownerModel.FindEntityType(typeof(CustomerWithOwnedShadow));
        Assert.NotNull(customerType);

        var ownedNav = customerType!.FindNavigation(nameof(CustomerWithOwnedShadow.Address));
        Assert.NotNull(ownedNav);
        var shadowProp = ownedNav!.TargetEntityType.FindProperty("AuditTag");
        Assert.NotNull(shadowProp);
        Assert.Equal(typeof(string), shadowProp!.ClrType);

        var consumerOptions = new DbContextOptionsBuilder<ConsumerBridgeTestDbContext>()
            .UseNpgsql("Host=localhost;Database=test")
            .Options;

        using var consumerDb = new ConsumerBridgeTestDbContext(consumerOptions, model);
        var refType = consumerDb.Model.FindEntityType(typeof(RefCustomerStub));
        Assert.NotNull(refType);
        Assert.NotEmpty(refType!.GetDeclaredQueryFilters());
    }

    [Fact]
    public async Task MigrationDoctor_DuplicateSimpleRegistryNames_TracksSnapshotsSeparately()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), $"sp_dup_reg_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var services = new ServiceCollection();
            services.AddDbMigrator(opt => opt
                .UsePostgreSql((IServiceProvider _) => throw new NotSupportedException())
                .UseRootPath(tempDir)
                .AddRegistry<DuplicateRegNsA.SharedSimpleRegistry>()
                .AddRegistry<DuplicateRegNsB.SharedSimpleRegistry>());
            using var provider = services.BuildServiceProvider();
            var migrator = (DbMigrator)provider.GetRequiredService<IDbMigrator>();

            await migrator.GenerateAsync("Initial", interactiveRenamePrompt: false, ct: ct);

            var report = await migrator.DiagnoseAsync(registryFilter: null, checkDatabase: false, ct: ct);

            Assert.Equal(2, report.RegistryReports.Count);
            Assert.Contains(report.RegistryReports, r => r.RegistryName.Contains("DuplicateRegNsA", StringComparison.Ordinal));
            Assert.Contains(report.RegistryReports, r => r.RegistryName.Contains("DuplicateRegNsB", StringComparison.Ordinal));
            Assert.Contains(report.MigrationCoverageChecks, c =>
                c.Severity == DoctorSeverity.Pass &&
                c.Message.Contains("All entity changes are covered", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void PostgresLiveSchemaReader_SingleExpressionIndexWithComma_DoesNotSplitOnComma()
    {
        var live = new LiveTableObjects();
        var rawExpr = "coalesce(email, ''::character varying)";
        // Verify that a single expression key without \x1f is preserved intact when hasExpr is true.
        var method = typeof(PostgresLiveSchemaReader)
            .GetMethods(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            .FirstOrDefault(m => m.Name.Contains("SplitAggregatedColumnNames", StringComparison.Ordinal));

        Assert.NotNull(method);
        var result = (string[])method!.Invoke(null, [rawExpr, true])!;
        Assert.Single(result);
        Assert.Equal(rawExpr, result[0]);
    }

    [Fact]
    public void PostgresDialectGenerator_AddEnumValueOp_HoistedBeforeBegin()
    {
        var generator = new PostgresDialectGenerator();
        var ops = new List<SchemaOperation>
        {
            new AddEnumValueOp("public", "order_status", "cancelled"),
            new AddColumnOp("public", "orders", new ColumnSchema
            {
                PropertyName = "Note",
                ColumnName = "note",
                SqlType = "text",
                IsNullable = true
            })
        };

        var sql = generator.GenerateSql(ops);
        var addValueIdx = sql.IndexOf("ADD VALUE", StringComparison.OrdinalIgnoreCase);
        var beginIdx = sql.IndexOf("BEGIN;", StringComparison.OrdinalIgnoreCase);

        Assert.True(addValueIdx >= 0, sql);
        Assert.True(beginIdx > addValueIdx, sql);
    }

    [Fact]
    public void PostgresDialectGenerator_InvalidExclusionOperator_ThrowsArgumentException()
    {
        var generator = new PostgresDialectGenerator();
        var op = new AddExclusionConstraintOp("public", "bookings", new ExclusionConstraintSchema
        {
            Name = "excl_bookings_range",
            Method = "gist",
            Elements =
            [
                new ExclusionConstraintElementSchema { ColumnName = "room_id", Operator = "=; DROP TABLE bookings" }
            ]
        });

        Assert.Throws<ArgumentException>(() => generator.GenerateSql([op]));
    }

    [Fact]
    public void OracleMigrationDialect_SplitStatements_HandlesSemicolonAndSlashOnSameLine()
    {
        var stmts = OracleMigrationDialect.SplitStatements("SELECT 1 FROM DUAL; /\nSELECT 2 FROM DUAL;").ToList();
        Assert.Equal(2, stmts.Count);
        Assert.Equal("SELECT 1 FROM DUAL", stmts[0]);
        Assert.Equal("SELECT 2 FROM DUAL", stmts[1]);
    }

    private sealed class RefAddressDto
    {
        public string City { get; set; } = string.Empty;
    }

    private sealed class RefCustomerNestedAndExplicit : ISoftDeletableEntity
    {
        public int Id { get; set; }
        public RefAddressDto? Address { get; set; } = new();
        bool ISoftDeletableEntity.IsDeleted { get; set; }
    }

    [Fact]
    public void QueryFilterRebinder_NestedProjectionDto_AndExplicitInterfaceImplementation_RebindCleanly()
    {
        System.Linq.Expressions.Expression<Func<CustomerWithOwnedShadow, bool>> nestedFilter =
            e => e.Address.City == "Dhaka";
        var reboundNested = (Func<RefCustomerNestedAndExplicit, bool>)QueryFilterRebinder
            .Rebind(nestedFilter, typeof(RefCustomerNestedAndExplicit), nameof(CustomerWithOwnedShadow))
            .Compile();

        Assert.True(reboundNested(new RefCustomerNestedAndExplicit { Address = new RefAddressDto { City = "Dhaka" } }));
        Assert.False(reboundNested(new RefCustomerNestedAndExplicit { Address = new RefAddressDto { City = "London" } }));

        System.Linq.Expressions.Expression<Func<CustomerWithOwnedShadow, bool>> nullCheckFilter =
            e => e.Address != null && e.Address.City == "Dhaka";
        var reboundNullCheck = (Func<RefCustomerNestedAndExplicit, bool>)QueryFilterRebinder
            .Rebind(nullCheckFilter, typeof(RefCustomerNestedAndExplicit), nameof(CustomerWithOwnedShadow))
            .Compile();

        Assert.False(reboundNullCheck(new RefCustomerNestedAndExplicit { Address = null }));
        Assert.True(reboundNullCheck(new RefCustomerNestedAndExplicit { Address = new RefAddressDto { City = "Dhaka" } }));
        Assert.False(reboundNullCheck(new RefCustomerNestedAndExplicit { Address = new RefAddressDto { City = "London" } }));

        System.Linq.Expressions.Expression<Func<CustomerWithOwnedShadow, bool>> implicitInterfaceFilter =
            e => !e.IsDeleted;
        var reboundExplicit = (Func<RefCustomerNestedAndExplicit, bool>)QueryFilterRebinder
            .Rebind(implicitInterfaceFilter, typeof(RefCustomerNestedAndExplicit), nameof(CustomerWithOwnedShadow))
            .Compile();

        var active = new RefCustomerNestedAndExplicit();
        ((ISoftDeletableEntity)active).IsDeleted = false;
        var deleted = new RefCustomerNestedAndExplicit();
        ((ISoftDeletableEntity)deleted).IsDeleted = true;

        Assert.True(reboundExplicit(active));
        Assert.False(reboundExplicit(deleted));
    }

    [Fact]
    public void PostgresDialectGenerator_EnsureSchemaWithAddEnumValue_AndCreatedEnumAddValue_OrderCorrectly()
    {
        var generator = new PostgresDialectGenerator();
        var ops = new List<SchemaOperation>
        {
            new EnsureSchemaOp("billing"),
            new AddEnumValueOp("billing", "invoice_status", "voided"),
            new CreateEnumOp(new PostgresEnumSchema { Schema = "billing", Name = "new_enum", Labels = ["open"] }),
            new AddEnumValueOp("billing", "new_enum", "closed")
        };

        var sql = generator.GenerateSql(ops);
        var createSchemaIdx = sql.IndexOf("CREATE SCHEMA IF NOT EXISTS \"billing\"", StringComparison.Ordinal);
        var existingEnumAddIdx = sql.IndexOf("ALTER TYPE \"billing\".\"invoice_status\" ADD VALUE", StringComparison.Ordinal);
        var beginIdx = sql.IndexOf("BEGIN;", StringComparison.Ordinal);
        var commitIdx = sql.IndexOf("COMMIT;", StringComparison.Ordinal);
        var createdEnumAddIdx = sql.IndexOf("ALTER TYPE \"billing\".\"new_enum\" ADD VALUE", StringComparison.Ordinal);

        Assert.True(createSchemaIdx >= 0, sql);
        Assert.True(existingEnumAddIdx > createSchemaIdx, sql);
        Assert.True(beginIdx > existingEnumAddIdx, sql);
        Assert.True(commitIdx > beginIdx, sql);
        Assert.True(createdEnumAddIdx > commitIdx, sql);
    }

    [Fact]
    public void ScriptRepairService_WrappedDdl_RewritesPlSqlBlock_WithoutHijackingCreateTableDefaultLiteral()
    {
        var rewriteMethod = typeof(SharpPersistence.Migrator.Cli.ScriptRepairService)
            .GetMethod("RewriteRenamedIdentifierInSql", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(rewriteMethod);

        const string createTableWithLiteral = """CREATE TABLE "OLD_T" ("NOTE" VARCHAR2(50) DEFAULT 'EXECUTE IMMEDIATE ''x''')""";
        var createTableResult = (string)rewriteMethod!.Invoke(null, [createTableWithLiteral, "OLD_T", "NEW_T", "Table"])!;
        Assert.Contains("""CREATE TABLE "NEW_T" """, createTableResult, StringComparison.Ordinal);
        Assert.Contains("DEFAULT 'EXECUTE IMMEDIATE ''x'''", createTableResult, StringComparison.Ordinal);

        const string wrappedOracle = """BEGIN EXECUTE IMMEDIATE 'ALTER TABLE "OLD_T" ADD ("COL" NUMBER)'; END;""";
        var wrappedResult = (string)rewriteMethod.Invoke(null, [wrappedOracle, "OLD_T", "NEW_T", "Table"])!;
        Assert.Contains("""ALTER TABLE "NEW_T" """, wrappedResult, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DbMigrator_DryRun_RejectsWhenUndoLockFileExists()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), $"sp_dryrun_lock_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var runtimeStateDir = Path.Combine(tempDir, "DbMigrator", ".db-migrator-runtime-state");
            Directory.CreateDirectory(runtimeStateDir);
            await File.WriteAllTextAsync(Path.Combine(runtimeStateDir, ".undo.lock"), "locked", ct);
            var services = new ServiceCollection();
            services.AddDbMigrator(opt => opt
                .UsePostgreSql((IServiceProvider _) => throw new NotSupportedException())
                .UseRootPath(tempDir)
                .AddRegistry<DuplicateRegNsA.SharedSimpleRegistry>());
            using var provider = services.BuildServiceProvider();
            var migrator = (DbMigrator)provider.GetRequiredService<IDbMigrator>();

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => migrator.MigrateAsync(dryRun: true, cancellationToken: ct));
            Assert.Contains("undo", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void StandaloneSchemaDiffer_RecreatedComputedPrimaryKeyColumn_DropsAndRecreatesPkAndChildFk()
    {
        var oldTable = new TableSchema
        {
            EntityName = "Item",
            TableName = "items",
            Schema = "public",
            Columns =
            [
                new ColumnSchema { PropertyName = "Code", ColumnName = "code", SqlType = "text", IsNullable = false },
                new ColumnSchema
                {
                    PropertyName = "Key",
                    ColumnName = "key_col",
                    SqlType = "text",
                    IsNullable = false,
                    ComputedColumnSql = "lower(code)",
                    IsComputedStored = true
                }
            ],
            PrimaryKey = new PrimaryKeySchema { Name = "pk_items", ColumnNames = ["key_col"] }
        };

        var newTable = new TableSchema
        {
            EntityName = "Item",
            TableName = "items",
            Schema = "public",
            Columns =
            [
                new ColumnSchema { PropertyName = "Code", ColumnName = "code", SqlType = "text", IsNullable = false },
                new ColumnSchema
                {
                    PropertyName = "Key",
                    ColumnName = "key_col",
                    SqlType = "text",
                    IsNullable = false,
                    ComputedColumnSql = "upper(code)",
                    IsComputedStored = true
                }
            ],
            PrimaryKey = new PrimaryKeySchema { Name = "pk_items", ColumnNames = ["key_col"] }
        };

        TableSchema MakeChild() => new()
        {
            EntityName = "ItemNote",
            TableName = "item_notes",
            Schema = "public",
            Columns =
            [
                new ColumnSchema { PropertyName = "Id", ColumnName = "id", SqlType = "integer", IsNullable = false },
                new ColumnSchema { PropertyName = "ItemKey", ColumnName = "item_key", SqlType = "text", IsNullable = false }
            ],
            PrimaryKey = new PrimaryKeySchema { Name = "pk_item_notes", ColumnNames = ["id"] },
            ForeignKeys =
            [
                new ForeignKeySchema
                {
                    Name = "fk_item_notes_items",
                    DependentColumns = ["item_key"],
                    PrincipalSchema = "public",
                    PrincipalTable = "items",
                    PrincipalColumns = ["key_col"]
                }
            ]
        };

        var oldModel = new DbMigratorModel { Tables = [oldTable, MakeChild()] };
        var newModel = new DbMigratorModel { Tables = [newTable, MakeChild()] };

        var ops = StandaloneSchemaDiffer.GenerateDiff(newModel, null, sqlDialect: SqlDialect.PostgreSql, interactiveRenamePrompt: false, preloadedPreviousSchema: oldModel).Operations!.ToList();

        var dropFkIdx = ops.FindIndex(static op => op is DropForeignKeyOp);
        var dropPkIdx = ops.FindIndex(static op => op is DropPrimaryKeyOp);
        var addPkIdx = ops.FindIndex(static op => op is AddPrimaryKeyOp);
        var addFkIdx = ops.FindIndex(static op => op is AddForeignKeyOp);

        Assert.True(dropFkIdx >= 0);
        Assert.True(dropPkIdx > dropFkIdx);
        Assert.True(addPkIdx > dropPkIdx);
        Assert.True(addFkIdx > addPkIdx);
    }

    [Fact]
    public void StandaloneSchemaDiffer_OracleCaseChange_DoesNotEmitSpuriousDropOrRenameOps()
    {
        var oldModel = new DbMigratorModel
        {
            Tables =
            [
                new TableSchema
                {
                    EntityName = "Customer",
                    TableName = "CUSTOMERS",
                    Schema = "SALES",
                    Columns =
                    [
                        new ColumnSchema { PropertyName = "Id", ColumnName = "ID", SqlType = "NUMBER(19)", IsNullable = false }
                    ],
                    PrimaryKey = new PrimaryKeySchema { Name = "PK_CUSTOMERS", ColumnNames = ["ID"] }
                },
                new TableSchema
                {
                    EntityName = "Order",
                    TableName = "ORDERS",
                    Schema = "SALES",
                    Columns =
                    [
                        new ColumnSchema { PropertyName = "Id", ColumnName = "ID", SqlType = "NUMBER(19)", IsNullable = false },
                        new ColumnSchema { PropertyName = "CustomerId", ColumnName = "CUSTOMER_ID", SqlType = "NUMBER(19)", IsNullable = false },
                        new ColumnSchema { PropertyName = string.Empty, ColumnName = "CODE", SqlType = "VARCHAR2(32)", IsNullable = true }
                    ],
                    PrimaryKey = new PrimaryKeySchema { Name = "PK_ORDERS", ColumnNames = ["ID"] },
                    Indexes =
                    [
                        new IndexSchema { Name = "IX_ORDERS_CODE", Keys = [new IndexKeySchema { ColumnName = "CODE" }], IsUnique = true }
                    ],
                    CheckConstraints =
                    [
                        new CheckConstraintSchema { Name = "CK_ORDERS_CODE", Sql = "LENGTH(CODE) > 0" }
                    ],
                    ForeignKeys =
                    [
                        new ForeignKeySchema
                        {
                            Name = "FK_ORDERS_CUSTOMERS",
                            DependentColumns = ["CUSTOMER_ID"],
                            PrincipalSchema = "SALES",
                            PrincipalTable = "CUSTOMERS",
                            PrincipalColumns = ["ID"]
                        }
                    ]
                }
            ]
        };

        var newModel = new DbMigratorModel
        {
            Tables =
            [
                new TableSchema
                {
                    EntityName = "Customer",
                    TableName = "customers",
                    Schema = "sales",
                    Columns =
                    [
                        new ColumnSchema { PropertyName = "Id", ColumnName = "id", SqlType = "NUMBER(19)", IsNullable = false }
                    ],
                    PrimaryKey = new PrimaryKeySchema { Name = "pk_customers", ColumnNames = ["id"] }
                },
                new TableSchema
                {
                    EntityName = "Order",
                    TableName = "orders",
                    Schema = "sales",
                    Columns =
                    [
                        new ColumnSchema { PropertyName = "Id", ColumnName = "id", SqlType = "NUMBER(19)", IsNullable = false },
                        new ColumnSchema { PropertyName = "CustomerId", ColumnName = "customer_id", SqlType = "NUMBER(19)", IsNullable = false },
                        new ColumnSchema { PropertyName = string.Empty, ColumnName = "code", SqlType = "VARCHAR2(32)", IsNullable = true }
                    ],
                    PrimaryKey = new PrimaryKeySchema { Name = "pk_orders", ColumnNames = ["id"] },
                    Indexes =
                    [
                        new IndexSchema { Name = "ix_orders_code", Keys = [new IndexKeySchema { ColumnName = "code" }], IsUnique = true }
                    ],
                    CheckConstraints =
                    [
                        new CheckConstraintSchema { Name = "ck_orders_code", Sql = "LENGTH(CODE) > 0" }
                    ],
                    ForeignKeys =
                    [
                        new ForeignKeySchema
                        {
                            Name = "fk_orders_customers",
                            DependentColumns = ["customer_id"],
                            PrincipalSchema = "sales",
                            PrincipalTable = "customers",
                            PrincipalColumns = ["id"]
                        }
                    ]
                }
            ]
        };

        var ops = StandaloneSchemaDiffer.GenerateDiff(newModel, null, sqlDialect: SqlDialect.Oracle, interactiveRenamePrompt: false, preloadedPreviousSchema: oldModel).Operations!;

        Assert.Empty(ops);
    }
}
}
