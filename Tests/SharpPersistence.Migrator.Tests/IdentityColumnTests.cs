using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;
#if NET10_0
using Oracle.EntityFrameworkCore.Metadata;
using SharpPersistence.Migrator.EfCore.Oracle;
#endif
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Cli.Translators;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Diffing;
using SharpPersistence.Migrator.EfCore.PostgreSql;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Tests;

public sealed class IdentityColumnTests
{
    private sealed class GetOnlyIdEntity
    {
        public long Id { get; }
        public string Name { get; set; } = string.Empty;
        public string DisplayName => $"{Id}:{Name}";
    }

    private sealed class GetOnlyIdExplicitConfig : IEntityConfiguration<GetOnlyIdEntity>
    {
        public void Configure(EntityBuilder<GetOnlyIdEntity> builder)
        {
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Id)
                .UseIdentityAlwaysColumn()
                .HasIdentityOptions(new IdentityColumnOptions
                {
                    StartValue = 1000,
                    IncrementBy = 2,
                    MinValue = 1,
                    MaxValue = 9_999_999,
                    Cyclic = false,
                    NumbersToCache = 20
                });
        }
    }

    private sealed class GetOnlyIdUnconfiguredRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Map<GetOnlyIdEntity>();
        }
    }

    private sealed class GetOnlyIdConfiguredRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Map<GetOnlyIdEntity, GetOnlyIdExplicitConfig>();
        }
    }

    [Fact]
    public void SchemaScanner_GetOnlyProperty_IgnoredByConvention_MappedWhenExplicitlyConfigured()
    {
        var options = new DbMigratorOptions
        {
            Dialect = SqlDialect.PostgreSql,
            IdentifierCase = SqlIdentifierCase.LowerSnakeCase
        };

        var unconfiguredSchema = SchemaScanner.ScanRegistry(
            new GetOnlyIdUnconfiguredRegistry(),
            options,
            [new GetOnlyIdUnconfiguredRegistry()]);
        var unconfiguredTable = Assert.Single(unconfiguredSchema.Tables);
        Assert.DoesNotContain(unconfiguredTable.Columns, c => c.PropertyName == nameof(GetOnlyIdEntity.Id));
        Assert.DoesNotContain(unconfiguredTable.Columns, c => c.PropertyName == nameof(GetOnlyIdEntity.DisplayName));

        var configuredSchema = SchemaScanner.ScanRegistry(
            new GetOnlyIdConfiguredRegistry(),
            options,
            [new GetOnlyIdConfiguredRegistry()]);
        var configuredTable = Assert.Single(configuredSchema.Tables);
        var idCol = Assert.Single(configuredTable.Columns, c => c.PropertyName == nameof(GetOnlyIdEntity.Id));
        Assert.Equal("id", idCol.ColumnName);
        Assert.True(idCol.IsIdentity);
        Assert.Equal(IdentityGenerationStrategy.Always, idCol.IdentityStrategy);
        Assert.NotNull(idCol.IdentityOptions);
        Assert.Equal(1000, idCol.IdentityOptions.StartValue);
        Assert.Equal(2, idCol.IdentityOptions.IncrementBy);
        Assert.NotNull(configuredTable.PrimaryKey);
        Assert.Equal(["id"], configuredTable.PrimaryKey.ColumnNames);
        Assert.DoesNotContain(configuredTable.Columns, c => c.PropertyName == nameof(GetOnlyIdEntity.DisplayName));
    }

    [Fact]
    public void PostgresDialect_CreateAndAlterTable_EmitsIdentityStrategyAndOptions()
    {
        var generator = new PostgresDialectGenerator();

        var oldCol = new ColumnSchema
        {
            PropertyName = "Id",
            ColumnName = "id",
            SqlType = "bigint",
            IsNullable = false,
            IdentityStrategy = IdentityGenerationStrategy.ByDefault,
            IdentityOptions = new IdentityColumnOptions
            {
                StartValue = 1,
                IncrementBy = 1
            }
        };

        var newCol = new ColumnSchema
        {
            PropertyName = "Id",
            ColumnName = "id",
            SqlType = "bigint",
            IsNullable = false,
            IdentityStrategy = IdentityGenerationStrategy.Always,
            IdentityOptions = new IdentityColumnOptions
            {
                StartValue = 1000,
                IncrementBy = 2,
                MinValue = 1,
                MaxValue = 9_999_999,
                Cyclic = false,
                NumbersToCache = 20
            }
        };

        var createSql = generator.GenerateSql([
            new CreateTableOp(new TableSchema
            {
                EntityName = "Order",
                TableName = "orders",
                Schema = "public",
                Columns = [newCol]
            })
        ]);

        Assert.Contains(
            """
            "id" bigint NOT NULL GENERATED ALWAYS AS IDENTITY (START WITH 1000 INCREMENT BY 2 MINVALUE 1 MAXVALUE 9999999 CACHE 20 NO CYCLE)
            """,
            createSql);

        var alterSql = generator.GenerateSql([new AlterColumnOp("public", "orders", oldCol, newCol)]);
        Assert.Contains("""ALTER TABLE "public"."orders" ALTER COLUMN "id" SET GENERATED ALWAYS;""", alterSql);
        Assert.Contains(
            """SET MINVALUE 1 SET MAXVALUE 9999999 SET START WITH 1000 SET INCREMENT BY 2 SET CACHE 20 SET NO CYCLE;""",
            alterSql);
    }

    [Fact]
    public void OracleDialect_CreateAndAlterTable_EmitsIdentityStrategyAndOptions()
    {
        var generator = new OracleDialectGenerator();

        var col = new ColumnSchema
        {
            PropertyName = "Id",
            ColumnName = "ID",
            SqlType = "NUMBER(19)",
            IsNullable = false,
            IdentityStrategy = IdentityGenerationStrategy.Always,
            IdentityOptions = new IdentityColumnOptions
            {
                StartValue = 100,
                IncrementBy = 5,
                Cyclic = false,
                NumbersToCache = 10
            }
        };

        var createSql = generator.GenerateSql([
            new CreateTableOp(new TableSchema
            {
                EntityName = "Order",
                TableName = "ORDERS",
                Columns = [col]
            })
        ]);

        Assert.Contains(
            """
            "ID" NUMBER(19) GENERATED ALWAYS AS IDENTITY (START WITH 100 INCREMENT BY 5 CACHE 10 NOCYCLE) NOT NULL
            """,
            createSql);

        var oldCol = new ColumnSchema
        {
            PropertyName = "Id",
            ColumnName = "ID",
            SqlType = "NUMBER(19)",
            IsNullable = false,
            IdentityStrategy = IdentityGenerationStrategy.ByDefault
        };

        var alterSql = generator.GenerateSql([new AlterColumnOp(null, "ORDERS", oldCol, col)]);
        Assert.Contains("USER_TAB_IDENTITY_COLS", alterSql);
        Assert.Contains(
            """ALTER TABLE "ORDERS" MODIFY ("ID" GENERATED ALWAYS AS IDENTITY (START WITH 100 INCREMENT BY 5 CACHE 10 NOCYCLE))""",
            alterSql);
    }

    [Fact]
    public void StandaloneSchemaDiffer_DetectsIdentityStrategyAndOptionChanges_AndReadsLegacySnapshot()
    {
        const string legacySnapshot = """
            {
              "snapshotVersion": 1,
              "dialect": "PostgreSql",
              "tables": [
                {
                  "entityName": "Order",
                  "tableName": "orders",
                  "schema": "public",
                  "columns": [
                    {
                      "propertyName": "Id",
                      "columnName": "id",
                      "sqlType": "bigint",
                      "isNullable": false,
                      "isIdentity": true
                    }
                  ],
                  "indexes": [],
                  "checkConstraints": [],
                  "foreignKeys": []
                }
              ]
            }
            """;

        var parsed = StandaloneSchemaDiffer.DeserializeSnapshot(legacySnapshot, SqlDialect.PostgreSql);
        Assert.NotNull(parsed);
        var legacyCol = Assert.Single(Assert.Single(parsed.Tables).Columns);
        Assert.True(legacyCol.IsIdentity);
        Assert.Equal(IdentityGenerationStrategy.ByDefault, legacyCol.IdentityStrategy);

        var updatedModel = new DbMigratorModel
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
                        new ColumnSchema
                        {
                            PropertyName = "Id",
                            ColumnName = "id",
                            SqlType = "bigint",
                            IsNullable = false,
                            IdentityStrategy = IdentityGenerationStrategy.Always,
                            IdentityOptions = new IdentityColumnOptions
                            {
                                StartValue = 10,
                                IncrementBy = 1
                            }
                        }
                    ]
                }
            ]
        };

        var diff = StandaloneSchemaDiffer.GenerateDiff(updatedModel, legacySnapshot, SqlDialect.PostgreSql);
        Assert.True(diff.HasChanges);
        Assert.Contains("SET GENERATED ALWAYS", diff.SqlScript);
        Assert.Contains("SET START WITH 10 SET INCREMENT BY 1", diff.SqlScript);
    }

    [Fact]
    public void SchemaFinalizer_RejectsInvalidIdentityOptions()
    {
        var options = new DbMigratorOptions { Dialect = SqlDialect.PostgreSql };

        var invalidZeroIncrement = new InvalidIdentityRegistry(new IdentityColumnOptions
        {
            StartValue = 1,
            IncrementBy = 0
        });
        Assert.Throws<InvalidOperationException>(() =>
            SchemaScanner.ScanRegistry(invalidZeroIncrement, options, [invalidZeroIncrement]));

        var invalidCache = new InvalidIdentityRegistry(new IdentityColumnOptions
        {
            StartValue = 1,
            IncrementBy = 1,
            NumbersToCache = 0
        });
        Assert.Throws<InvalidOperationException>(() =>
            SchemaScanner.ScanRegistry(invalidCache, options, [invalidCache]));

        var invalidBounds = new InvalidIdentityRegistry(new IdentityColumnOptions
        {
            StartValue = 5,
            IncrementBy = 1,
            MinValue = 10,
            MaxValue = 100
        });
        Assert.Throws<InvalidOperationException>(() =>
            SchemaScanner.ScanRegistry(invalidBounds, options, [invalidBounds]));
    }

    private sealed class InvalidIdentityRegistry(IdentityColumnOptions identityOptions) : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Entity<GetOnlyIdEntity>(e =>
            {
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).UseIdentityAlwaysColumn().HasIdentityOptions(identityOptions);
            });
        }
    }

    [Fact]
    public void EfCoreConfigTranslator_RewritesHasIdentityOptionsToRecordDto()
    {
        const string source = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            namespace Sample.Persistence;

            public sealed class OrderConfig : IEntityTypeConfiguration<Order>
            {
                public void Configure(EntityTypeBuilder<Order> builder)
                {
                    builder.Property(x => x.Id)
                        .UseIdentityAlwaysColumn()
                        .HasIdentityOptions(startValue: 100, numbersToCache: 10);
                }
            }
            """;

        var translated = EfCoreConfigTranslator.TranslateSource(source);
        Assert.NotNull(translated);
        Assert.Contains(
            ".HasIdentityOptions(new IdentityColumnOptions { StartValue = 100, IncrementBy = 1, NumbersToCache = 10 })",
            translated.TranslatedSource);
    }

    [Fact]
    public void SchemaFinalizer_RejectsIdentityOptionsWithValueGeneratedNever_InEitherOrder()
    {
        var options = new DbMigratorOptions { Dialect = SqlDialect.PostgreSql };
        var identityOptions = new IdentityColumnOptions { StartValue = 1, IncrementBy = 1 };

        var optionsFirst = new ConflictingIdentityOrderRegistry(identityOptions, valueGeneratedNeverFirst: false);
        Assert.Throws<InvalidOperationException>(() =>
            SchemaScanner.ScanRegistry(optionsFirst, options, [optionsFirst]));

        var neverFirst = new ConflictingIdentityOrderRegistry(identityOptions, valueGeneratedNeverFirst: true);
        Assert.Throws<InvalidOperationException>(() =>
            SchemaScanner.ScanRegistry(neverFirst, options, [neverFirst]));
    }

    private sealed class ConflictingIdentityOrderRegistry(
        IdentityColumnOptions identityOptions,
        bool valueGeneratedNeverFirst) : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Entity<GetOnlyIdEntity>(e =>
            {
                e.HasKey(x => x.Id);
                var prop = e.Property(x => x.Id);
                if (valueGeneratedNeverFirst)
                {
                    prop.ValueGeneratedNever().HasIdentityOptions(identityOptions);
                }
                else
                {
                    prop.HasIdentityOptions(identityOptions).ValueGeneratedNever();
                }
            });
        }
    }

    [Fact]
    public void SchemaDriftVerifier_GetShortEntityName_HandlesRegularAndNestedTypes()
    {
        Assert.Equal("User", SchemaDriftVerifier.GetShortEntityName("AccessControl.Domain.Entities.User"));
        Assert.Equal("Inner", SchemaDriftVerifier.GetShortEntityName("AccessControl.Domain.Outer+Inner"));
        Assert.Equal("Plain", SchemaDriftVerifier.GetShortEntityName("Plain"));
    }

    [Fact]
    public void DoctorCheckItem_PreservesStructuredDriftMetadata()
    {
        var item = new DoctorCheckItem(
            DoctorSeverity.Error,
            "[AccessControlModuleRegistry] access_control_module.users.email: Expected SQL type 'character varying(200)', found 'text' in database.",
            EntityName: "User",
            RegistryName: "AccessControlModuleRegistry",
            TableName: "access_control_module.users",
            ColumnName: "email",
            Expected: "character varying(200)",
            Actual: "text");

        Assert.Equal("AccessControlModuleRegistry", item.RegistryName);
        Assert.Equal("User", item.EntityName);
        Assert.Equal("access_control_module.users", item.TableName);
        Assert.Equal("email", item.ColumnName);
        Assert.Equal("character varying(200)", item.Expected);
        Assert.Equal("text", item.Actual);
        Assert.Contains("access_control_module.users.email", item.Message);
    }

    [Fact]
    public async Task MigrationDoctor_ReportsInvalidIdentityOptionsAsError_WithoutThrowing()
    {
        var options = new DbMigratorOptions
        {
            Dialect = SqlDialect.PostgreSql,
            IdentifierCase = SqlIdentifierCase.LowerSnakeCase,
            Registries =
            [
                new InvalidIdentityRegistry(new IdentityColumnOptions
                {
                    StartValue = 1,
                    IncrementBy = 0
                })
            ]
        };

        var migrator = new DbMigrator(options, serviceProvider: null!);
        var report = await migrator.DiagnoseAsync(checkDatabase: false, ct: TestContext.Current.CancellationToken);

        Assert.True(report.HasErrors);
        var regReport = Assert.Single(report.RegistryReports);
        var error = Assert.Single(regReport.Items, i => i.Severity == DoctorSeverity.Error);
        Assert.Equal(nameof(GetOnlyIdEntity), error.EntityName);
        Assert.Equal("id", error.ColumnName);
        Assert.Contains("IncrementBy", error.Message);
    }

    private sealed class PostgresIdentityBridgeDbContext(
        DbContextOptions<PostgresIdentityBridgeDbContext> options,
        DbMigratorModel model) : DbContext(options)
    {
        public DbSet<GetOnlyIdEntity> Entities => Set<GetOnlyIdEntity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ApplyDatabaseModelForPostgreSql(model);
        }
    }

    [Fact]
    public void ApplyDatabaseModelForPostgreSql_ConfiguresNpgsqlIdentityStrategyAndOptions()
    {
        var registry = new GetOnlyIdConfiguredRegistry();
        var model = SchemaScanner.ScanRegistries(
            SqlDialect.PostgreSql,
            SqlIdentifierCase.LowerSnakeCase,
            null,
            null,
            null,
            registry);

        var dbOptions = new DbContextOptionsBuilder<PostgresIdentityBridgeDbContext>()
            .UseNpgsql("Host=localhost;Database=test")
            .Options;

        using var db = new PostgresIdentityBridgeDbContext(dbOptions, model);
        var runtimeEntity = db.Model.FindEntityType(typeof(GetOnlyIdEntity));
        Assert.NotNull(runtimeEntity);

        var runtimeIdProp = runtimeEntity.FindProperty(nameof(GetOnlyIdEntity.Id));
        Assert.NotNull(runtimeIdProp);
        Assert.Equal(NpgsqlValueGenerationStrategy.IdentityAlwaysColumn, NpgsqlPropertyExtensions.GetValueGenerationStrategy(runtimeIdProp));

        var designTimeEntity = db.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(GetOnlyIdEntity));
        Assert.NotNull(designTimeEntity);

        var designTimeIdProp = designTimeEntity.FindProperty(nameof(GetOnlyIdEntity.Id));
        Assert.NotNull(designTimeIdProp);
        Assert.Equal(1000L, designTimeIdProp.GetIdentityStartValue());
        Assert.Equal(2L, designTimeIdProp.GetIdentityIncrementBy());
        Assert.Equal(1L, designTimeIdProp.GetIdentityMinValue());
        Assert.Equal(9_999_999L, designTimeIdProp.GetIdentityMaxValue());
    }
#if NET10_0

    private sealed class OracleIdentityBridgeDbContext(
        DbContextOptions<OracleIdentityBridgeDbContext> options,
        DbMigratorModel model) : DbContext(options)
    {
        public DbSet<GetOnlyIdEntity> Entities => Set<GetOnlyIdEntity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ApplyDatabaseModelForOracle(model);
        }
    }

    [Fact]
    public void ApplyDatabaseModelForOracle_ConfiguresOracleIdentityStrategy()
    {
        var registry = new GetOnlyIdConfiguredRegistry();
        var model = SchemaScanner.ScanRegistries(
            SqlDialect.Oracle,
            SqlIdentifierCase.UpperSnakeCase,
            null,
            null,
            null,
            registry);

        var dbOptions = new DbContextOptionsBuilder<OracleIdentityBridgeDbContext>()
            .UseOracle("Data Source=localhost:1521/ORCL;User Id=test;Password=test")
            .Options;

        using var db = new OracleIdentityBridgeDbContext(dbOptions, model);
        var runtimeEntity = db.Model.FindEntityType(typeof(GetOnlyIdEntity));
        Assert.NotNull(runtimeEntity);

        var runtimeIdProp = runtimeEntity.FindProperty(nameof(GetOnlyIdEntity.Id));
        Assert.NotNull(runtimeIdProp);
        Assert.Equal(OracleValueGenerationStrategy.IdentityColumn, OraclePropertyExtensions.GetValueGenerationStrategy(runtimeIdProp));
    }
#endif
}
