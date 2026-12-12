using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.PostgreSql;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Tests;

public sealed class EntityConventionTests
{
    private interface ICreateTracking
    {
        long CreatedByUserId { get; set; }
    }

    private interface IUpdateTracking
    {
        long? UpdatedByUserId { get; set; }
    }

    private interface ILookupEntity
    {
        int Id { get; set; }
        string Title { get; set; }
    }

    private sealed class User
    {
        public long Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    private sealed class Invoice : ICreateTracking, IUpdateTracking
    {
        public long Id { get; set; }
        public long CreatedByUserId { get; set; }
        public long? UpdatedByUserId { get; set; }
    }

    private sealed class AuditLog : ICreateTracking
    {
        public long Id { get; set; }
        public long CreatedByUserId { get; set; }
    }

    private sealed class Currency : ILookupEntity
    {
        public int Id { get; set; }
        public string Title { get; set; } = string.Empty;
    }

    private sealed class ExcludedView
    {
        public string Code { get; set; } = string.Empty;
    }

    private sealed class BrokenComputedEntity
    {
        public int Id { get; set; }
        public decimal Total { get; set; }
    }

    private enum PaymentMethod
    {
        CashOnDelivery = 1,
        BankTransfer = 2
    }

    private sealed class AuditLogConfig : IEntityConfiguration<AuditLog>
    {
        public void Configure(Builders.EntityBuilder<AuditLog> builder)
        {
            // Override global ICreateTracking Restrict convention for AuditLog only
            builder.HasForeignKey(x => x.CreatedByUserId)
                .References<User>(u => u.Id)
                .OnDelete(DbReferentialAction.NoAction);
        }
    }

    private sealed class CurrencyConfig : IEntityConfiguration<Currency>
    {
        public void Configure(Builders.EntityBuilder<Currency> builder)
        {
            // Customize conventional index name without creating a duplicate index
            builder.HasIndex(x => x.Title).HasDatabaseName("uq_custom_currency_title");
        }
    }

    private sealed class IdentityRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Map<User>();
        }
    }

    private sealed class BillingRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Map<Invoice>();
            registry.Map<AuditLog, AuditLogConfig>();
            registry.Map<Currency, CurrencyConfig>();
        }
    }

    [Fact]
    public void ConfigureEntities_AppliesInterfaceFks_AllowsEntityOverride_AndSortsRegistries()
    {
        var optionsBuilder = new DbMigratorOptionsBuilder();
        optionsBuilder
            .UsePostgreSql()
            .UseNamingConvention(SqlIdentifierCase.LowerSnakeCase)
            .PluralizeTableNames()
            .MapTableNames(ctx =>
                ctx.SatisfiesType<ILookupEntity>()
                    ? $"{ctx.NamingConvention.Transform("lk_")}{ctx.CurrentTableName}"
                    : ctx.CurrentTableName)
            .ConfigureEntities(ModelCreationPhase.BeforeEntityConfigClass, m =>
            {
                m.Entity<ICreateTracking>(e =>
                    e.HasForeignKey(x => x.CreatedByUserId)
                        .References<User>(u => u.Id)
                        .OnDelete(DbReferentialAction.Restrict));

                m.Entity<IUpdateTracking>(e =>
                    e.HasForeignKey(x => x.UpdatedByUserId)
                        .References<User>(u => u.Id)
                        .OnDelete(DbReferentialAction.SetNull));

                m.Entity<ILookupEntity>(e =>
                {
                    e.HasSchema("lookup");
                    e.Property(x => x.Id).ValueGeneratedNever();
                    e.HasIndex(x => x.Title).IsUnique();
                });
            })
            .AddRegistry<BillingRegistry>()
            .AddRegistry<IdentityRegistry>();

        var options = optionsBuilder.Build();

        // Topological sort must place IdentityRegistry before BillingRegistry due to conventional FKs
        var sorted = RegistryDependencyResolver.SortTopologically(
            options.Registries,
            options.Dialect,
            options.IdentifierCase,
            options.PropertyConventions,
            options.PluralizeTableNames,
            options.EntityConventions,
            options.TableNameConventions);

        Assert.Equal([nameof(IdentityRegistry), nameof(BillingRegistry)], sorted.Select(r => r.GetType().Name).ToArray());

        var schema = SchemaScanner.ScanRegistries(
            options.Dialect,
            options.IdentifierCase,
            options.PropertyConventions,
            options.PostgreSql.Enums,
            options.SqlExpressionOptions,
            options.PluralizeTableNames,
            options.EntityConventions,
            options.TableNameConventions,
            options.EntityReplacements,
            [.. options.Registries]);

        var invoice = schema.Tables.Single(t => t.TableName == "invoices");
        Assert.Equal(2, invoice.ForeignKeys.Count);
        var createdFk = invoice.ForeignKeys.Single(fk => fk.DependentProperties.SequenceEqual([nameof(Invoice.CreatedByUserId)]));
        Assert.Equal(DbReferentialAction.Restrict, createdFk.OnDelete);
        Assert.Equal("users", createdFk.PrincipalTable);

        var updatedFk = invoice.ForeignKeys.Single(fk => fk.DependentProperties.SequenceEqual([nameof(Invoice.UpdatedByUserId)]));
        Assert.Equal(DbReferentialAction.SetNull, updatedFk.OnDelete);

        // AuditLog overrode ICreateTracking to NoAction with no duplicate FK
        var auditLog = schema.Tables.Single(t => t.TableName == "audit_logs");
        var auditFk = Assert.Single(auditLog.ForeignKeys);
        Assert.Equal(DbReferentialAction.NoAction, auditFk.OnDelete);

        // Currency got lk_ prefix, lookup schema, and single customized unique index
        var currency = schema.Tables.Single(t => t.TableName == "lk_currencies");
        Assert.Equal("lookup", currency.Schema);
        var titleIx = Assert.Single(currency.Indexes);
        Assert.True(titleIx.IsUnique);
        Assert.Equal("uq_custom_currency_title", titleIx.Name);
    }

    [Fact]
    public void PostgresEnum_UsesConfiguredNamingConvention()
    {
        var optionsBuilder = new DbMigratorOptionsBuilder();
        optionsBuilder
            .UsePostgreSql()
            .HasPostgresEnum<PaymentMethod>();
        optionsBuilder.UseNamingConvention(SqlIdentifierCase.PascalCase);

        var options = optionsBuilder.Build();
        var pgEnum = Assert.Single(options.PostgreSql.Enums);

        Assert.Equal("PaymentMethod", pgEnum.Name);
        Assert.Equal(["CashOnDelivery", "BankTransfer"], pgEnum.Labels);
    }

    private sealed class ExcludedViewConfig : IEntityConfiguration<ExcludedView>
    {
        public void Configure(Builders.EntityBuilder<ExcludedView> builder) => builder.ExcludeFromMigrations();
    }

    private sealed class BrokenComputedEntityConfig : IEntityConfiguration<BrokenComputedEntity>
    {
        public void Configure(Builders.EntityBuilder<BrokenComputedEntity> builder)
        {
            builder.Property(x => x.Total)
                .HasComputedColumnSql(_ => throw new InvalidOperationException("broken computed expr"));
        }
    }

    private sealed class DoctorTestRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Map<ExcludedView, ExcludedViewConfig>();
            registry.Map<BrokenComputedEntity, BrokenComputedEntityConfig>();
        }
    }

    [Fact]
    public void DoctorEntityValidator_SkipsPkWarningForExcluded_AndCatchesBrokenComputedColumn()
    {
        var optionsBuilder = new DbMigratorOptionsBuilder();
        optionsBuilder
            .UsePostgreSql()
            .AddRegistry<DoctorTestRegistry>();

        var options = optionsBuilder.Build();
        var dialect = MigrationDialectRegistry.Get(options);
        var validator = new DoctorEntityValidator(options, dialect);

        var excludedDef = SchemaScanner.BuildSingleTableDefinition(
            typeof(ExcludedView),
            Builders.MappedEntityRegistration.Create<ExcludedView>(new ExcludedViewConfig()),
            null,
            options.Dialect,
            options.IdentifierCase,
            options.PropertyConventions,
            options.SqlExpressionOptions);

        var brokenDef = SchemaScanner.BuildSingleTableDefinition(
            typeof(BrokenComputedEntity),
            Builders.MappedEntityRegistration.Create<BrokenComputedEntity>(new BrokenComputedEntityConfig()),
            null,
            options.Dialect,
            options.IdentifierCase,
            options.PropertyConventions,
            options.SqlExpressionOptions);

        var allTables = new Dictionary<Type, (string, Builders.TableDefinition)>
        {
            [typeof(ExcludedView)] = (nameof(DoctorTestRegistry), excludedDef),
            [typeof(BrokenComputedEntity)] = (nameof(DoctorTestRegistry), brokenDef)
        };
        var enumLookup = new Dictionary<string, PostgresEnumSchema>();

        var excludedItems = new List<DoctorCheckItem>();
        validator.ValidateTable(excludedDef, allTables, enumLookup, excludedItems);
        Assert.Empty(excludedItems);

        var brokenItems = new List<DoctorCheckItem>();
        validator.ValidateTable(brokenDef, allTables, enumLookup, brokenItems);
        Assert.Contains(brokenItems, i => i.Severity == DoctorSeverity.Error && i.Message.Contains("broken computed expr"));
    }

    private interface IOptionalCode
    {
        string? Code { get; set; }
    }

    private sealed class ProductWithAutoCodeIndex : IOptionalCode
    {
        public long Id { get; set; }
        public string? Code { get; set; }
    }

    private sealed class ProductSkippingCodeIndex : IOptionalCode
    {
        public long Id { get; set; }
        public string? Code { get; set; }
    }

    private sealed class ProductSkippingCodeIndexConfig : IEntityConfiguration<ProductSkippingCodeIndex>
    {
        public void Configure(Builders.EntityBuilder<ProductSkippingCodeIndex> builder)
        {
            builder.Property(x => x.Code).SetAnnotation("SkipAutomatedIndexCreation", true);
        }
    }

    private sealed class CodeAnnotationRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.ConfigureProperties<string>(ModelCreationPhase.BeforeEntityConfigClass, c => c.HasMaxLength(75));
            registry.Map<ProductWithAutoCodeIndex>();
            registry.Map<ProductSkippingCodeIndex, ProductSkippingCodeIndexConfig>();
        }
    }

    [Fact]
    public void ConfigureEntities_AfterEntityConfig_AndRegistryConventions_ReadsAnnotationsAndOverridesProperties()
    {
        var optionsBuilder = new DbMigratorOptionsBuilder();
        optionsBuilder
            .UsePostgreSql()
            .UseNamingConvention(SqlIdentifierCase.LowerSnakeCase)
            .ConfigureProperties<string>(ModelCreationPhase.BeforeEntityConfigClass, c => c.HasMaxLength(200))
            .ConfigureEntities(ModelCreationPhase.AfterEntityConfigClass, m =>
            {
                m.Entity<IOptionalCode>(e =>
                {
                    if (!e.Property(x => x.Code).GetAnnotation<bool>("SkipAutomatedIndexCreation"))
                    {
                        e.HasIndex(x => x.Code)
                            .IsUnique()
                            .HasOperator("varchar_pattern_ops");
                    }
                });
            })
            .AddRegistry<CodeAnnotationRegistry>()
            .AddRegistry<IdentityRegistry>();

        var options = optionsBuilder.Build();
        var schema = SchemaScanner.ScanRegistries(
            options.Dialect,
            options.IdentifierCase,
            options.PropertyConventions,
            options.PostgreSql.Enums,
            options.SqlExpressionOptions,
            options.PluralizeTableNames,
            options.EntityConventions,
            options.TableNameConventions,
            options.EntityReplacements,
            [.. options.Registries]);

        // Registry ConfigureProperties<string>(ModelCreationPhase.BeforeEntityConfigClass, 75) overrides global 200 for CodeAnnotationRegistry only
        var autoTable = schema.Tables.Single(t => t.TableName == "product_with_auto_code_index");
        Assert.Equal(75, autoTable.Columns.Single(c => c.PropertyName == nameof(IOptionalCode.Code)).MaxLength);
        var autoIdx = Assert.Single(autoTable.Indexes);
        Assert.True(autoIdx.IsUnique);
        Assert.Equal("varchar_pattern_ops", autoIdx.Keys.Single(k => k.ColumnName == "code").OperatorClass);

        var skippedTable = schema.Tables.Single(t => t.TableName == "product_skipping_code_index");
        Assert.Equal(75, skippedTable.Columns.Single(c => c.PropertyName == nameof(IOptionalCode.Code)).MaxLength);
        Assert.Empty(skippedTable.Indexes);

        // IdentityRegistry keeps global 200
        var userTable = schema.Tables.Single(t => t.TableName == "user");
        Assert.Equal(200, userTable.Columns.Single(c => c.PropertyName == nameof(User.Name)).MaxLength);
    }

    private interface IGenericLookup<TKey, TTitle>
    {
        TKey Id { get; }
        TTitle Title { get; }
    }

    private abstract class GenericBaseEntity<TKey>
    {
        public TKey Id { get; set; } = default!;
    }

    private sealed class CurrencyLookup : GenericBaseEntity<short>, IGenericLookup<short, string>
    {
        public string Title { get; set; } = string.Empty;
    }

    private sealed class PlainNote : GenericBaseEntity<long>
    {
        public string Body { get; set; } = string.Empty;
    }

    private sealed class TableNameContextRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.HasDefaultSchema("catalog");
            registry.Map<CurrencyLookup>();
            registry.Map<PlainNote>();
        }
    }

    [Fact]
    public void MapTableNames_TableNameContext_SupportsOpenGenerics_NamingConventionTransform_SchemaName_AndChaining()
    {
        var optionsBuilder = new DbMigratorOptionsBuilder();
        optionsBuilder
            .UseOracle()
            .UseNamingConvention(SqlIdentifierCase.UpperSnakeCase)
            .PluralizeTableNames()
            .MapTableNames(ctx =>
                ctx.SatisfiesType(typeof(IGenericLookup<,>))
                    ? $"{ctx.NamingConvention.Transform("lk_")}{ctx.CurrentTableName}"
                    : ctx.CurrentTableName)
            .MapTableNames(ctx =>
                ctx.SatisfiesType(typeof(GenericBaseEntity<>)) &&
                string.Equals(ctx.SchemaName, "catalog", StringComparison.OrdinalIgnoreCase) &&
                ctx.NamingConvention == SqlIdentifierCase.UpperSnakeCase
                    ? $"{ctx.CurrentTableName}{ctx.NamingConvention.Transform("_v2")}"
                    : ctx.CurrentTableName)
            .AddRegistry<TableNameContextRegistry>();

        var options = optionsBuilder.Build();
        var schema = SchemaScanner.ScanRegistries(
            options.Dialect,
            options.IdentifierCase,
            options.PropertyConventions,
            options.PostgreSql.Enums,
            options.SqlExpressionOptions,
            options.PluralizeTableNames,
            options.EntityConventions,
            options.TableNameConventions,
            options.EntityReplacements,
            [.. options.Registries]);

        Assert.Contains(schema.Tables, t => t.TableName == "LK_CURRENCY_LOOKUPS_V2");
        Assert.Contains(schema.Tables, t => t.TableName == "PLAIN_NOTES_V2");
    }

    [Fact]
    public void EntityBuilder_ExposesNamingConvention_Transform_AndSatisfiesType()
    {
        var optionsBuilder = new DbMigratorOptionsBuilder();
        optionsBuilder
            .UseOracle()
            .UseNamingConvention(SqlIdentifierCase.UpperSnakeCase)
            .ConfigureEntities(ModelCreationPhase.BeforeEntityConfigClass, m =>
            {
                m.Entity<CurrencyLookup>(e =>
                {
                    Assert.Equal(SqlIdentifierCase.UpperSnakeCase, e.NamingConvention);
                    Assert.True(e.SatisfiesType<CurrencyLookup>());
                    Assert.True(e.SatisfiesType(typeof(IGenericLookup<,>)));
                    Assert.True(e.SatisfiesType(typeof(GenericBaseEntity<>)));
                    Assert.False(e.SatisfiesType<ILookupEntity>());

                    e.ToTable(e.NamingConvention.Transform("RefDataD"));
                    e.HasKey(x => x.Id).HasName(e.NamingConvention.Transform("PkRefDataD"));
                    e.Property(x => x.Title).HasColumnName(e.NamingConvention.Transform(nameof(CurrencyLookup.Title)));
                });

                if (m.SatisfiesType(typeof(GenericBaseEntity<>)) && !m.SatisfiesType(typeof(IGenericLookup<,>)))
                {
                    Assert.Equal(SqlIdentifierCase.UpperSnakeCase, m.NamingConvention);
                    m.ToTable(m.NamingConvention.Transform("PlainNoteCustom"));
                }
            })
            .AddRegistry<TableNameContextRegistry>();

        var options = optionsBuilder.Build();
        var schema = SchemaScanner.ScanRegistries(
            options.Dialect,
            options.IdentifierCase,
            options.PropertyConventions,
            options.PostgreSql.Enums,
            options.SqlExpressionOptions,
            options.PluralizeTableNames,
            options.EntityConventions,
            options.TableNameConventions,
            options.EntityReplacements,
            [.. options.Registries]);

        var lookup = Assert.Single(schema.Tables, t => t.EntityName.EndsWith("CurrencyLookup", StringComparison.Ordinal));
        Assert.Equal("REF_DATA_D", lookup.TableName);
        Assert.Equal("PK_REF_DATA_D", lookup.PrimaryKey?.Name);
        Assert.Contains(lookup.Columns, c => c.PropertyName == "Title" && c.ColumnName == "TITLE");

        var note = Assert.Single(schema.Tables, t => t.EntityName.EndsWith("PlainNote", StringComparison.Ordinal));
        Assert.Equal("PLAIN_NOTE_CUSTOM", note.TableName);
    }

    private interface IExcludedTestTrackable
    {
        DateTime CreatedAtUtc { get; set; }
    }

    private sealed class ExcludedTrackable : IExcludedTestTrackable
    {
        public long Id { get; set; }
        public DateTime CreatedAtUtc { get; set; }
    }

    private sealed class RegularTrackable : IExcludedTestTrackable
    {
        public long Id { get; set; }
        public DateTime CreatedAtUtc { get; set; }
    }

    private sealed class ExcludedTrackableRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Entity<ExcludedTrackable>(e => e.ExcludeFromMigrations());
            registry.Entity<RegularTrackable>(_ => { });
        }
    }

    [Fact]
    public void ConfigureEntities_ExposesIsExcludedFromMigrations_AndThrowsOnSamePhaseDuplicateCheckConstraint()
    {
        var seenExcluded = new Dictionary<string, bool>(StringComparer.Ordinal);
        var optionsBuilder = new DbMigratorOptionsBuilder()
            .UsePostgreSql(static () => throw new NotSupportedException())
            .ConfigureEntities(ModelCreationPhase.AfterEntityConfigClass, m =>
            {
                seenExcluded[m.ClrType.Name] = m.IsExcludedFromMigrations;
                if (m.IsExcludedFromMigrations)
                {
                    return;
                }

                m.Entity<IExcludedTestTrackable>(e =>
                    e.HasCheckConstraint($"CK_{m.TableName}_TRACK", cc => cc.Column(x => x.CreatedAtUtc).IsNotNull()));
            })
            .AddRegistry<ExcludedTrackableRegistry>();

        var opts = optionsBuilder.Build();
        var schema = SchemaScanner.ScanRegistries(
            opts.Dialect,
            opts.IdentifierCase,
            opts.PropertyConventions,
            opts.PostgreSql.Enums,
            opts.SqlExpressionOptions,
            opts.PluralizeTableNames,
            opts.EntityConventions,
            opts.TableNameConventions,
            opts.EntityReplacements,
            [.. opts.Registries]);

        Assert.True(seenExcluded[nameof(ExcludedTrackable)]);
        Assert.False(seenExcluded[nameof(RegularTrackable)]);
        Assert.Empty(Assert.Single(schema.Tables, t => t.EntityName.EndsWith(nameof(ExcludedTrackable))).CheckConstraints);
        Assert.Single(Assert.Single(schema.Tables, t => t.EntityName.EndsWith(nameof(RegularTrackable))).CheckConstraints);

        // Same-phase duplicate HasCheckConstraint must throw
        var dupBuilder = new DbMigratorOptionsBuilder()
            .UsePostgreSql(static () => throw new NotSupportedException())
            .ConfigureEntities(ModelCreationPhase.AfterEntityConfigClass, m =>
            {
                m.Entity<RegularTrackable>(e =>
                {
                    e.HasCheckConstraint("CK_DUP_SAME_PHASE", "1 = 1");
                    e.HasCheckConstraint("CK_DUP_SAME_PHASE", "2 = 2");
                });
            })
            .AddRegistry<ExcludedTrackableRegistry>();

        var dupOpts = dupBuilder.Build();
        var ex = Assert.Throws<InvalidOperationException>(() => SchemaScanner.ScanRegistries(
            dupOpts.Dialect,
            dupOpts.IdentifierCase,
            dupOpts.PropertyConventions,
            dupOpts.PostgreSql.Enums,
            dupOpts.SqlExpressionOptions,
            dupOpts.PluralizeTableNames,
            dupOpts.EntityConventions,
            dupOpts.TableNameConventions,
            dupOpts.EntityReplacements,
            [.. dupOpts.Registries]));
        Assert.Contains("CK_DUP_SAME_PHASE", ex.Message);

        // Cross-phase override (Before -> After) must still succeed
        var crossBuilder = new DbMigratorOptionsBuilder()
            .UsePostgreSql(static () => throw new NotSupportedException())
            .ConfigureEntities(ModelCreationPhase.BeforeEntityConfigClass, m =>
                m.Entity<RegularTrackable>(e => e.HasCheckConstraint("CK_OVERRIDE_OK", "1 = 1")))
            .ConfigureEntities(ModelCreationPhase.AfterEntityConfigClass, m =>
                m.Entity<RegularTrackable>(e => e.HasCheckConstraint("CK_OVERRIDE_OK", "2 = 2")))
            .AddRegistry<ExcludedTrackableRegistry>();

        var crossOpts = crossBuilder.Build();
        var crossSchema = SchemaScanner.ScanRegistries(
            crossOpts.Dialect,
            crossOpts.IdentifierCase,
            crossOpts.PropertyConventions,
            crossOpts.PostgreSql.Enums,
            crossOpts.SqlExpressionOptions,
            crossOpts.PluralizeTableNames,
            crossOpts.EntityConventions,
            crossOpts.TableNameConventions,
            crossOpts.EntityReplacements,
            [.. crossOpts.Registries]);
        var orderTable = Assert.Single(crossSchema.Tables, t => t.EntityName.EndsWith(nameof(RegularTrackable)));
        Assert.Equal("2 = 2", Assert.Single(orderTable.CheckConstraints).Sql);
    }

    private sealed class OverrideCheckConstraintRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder builder)
        {
            builder.Entity<RegularTrackable>(_ => { });
            builder.ConfigureEntities(ModelCreationPhase.AfterEntityConfigClass, m =>
                m.Entity<RegularTrackable>(e => e.HasCheckConstraint("CK_GLOBAL_VS_REGISTRY", "2 = 2")));
        }
    }

    [Fact]
    public void ConfigureEntities_SeparateRuleInSamePhase_CanOverrideGlobalCheckConstraint()
    {
        var optionsBuilder = new DbMigratorOptionsBuilder()
            .UsePostgreSql(static () => throw new NotSupportedException())
            .ConfigureEntities(ModelCreationPhase.AfterEntityConfigClass, m =>
                m.Entity<RegularTrackable>(e => e.HasCheckConstraint("CK_GLOBAL_VS_REGISTRY", "1 = 1")))
            .AddRegistry<OverrideCheckConstraintRegistry>();

        var opts = optionsBuilder.Build();
        var schema = SchemaScanner.ScanRegistries(
            opts.Dialect,
            opts.IdentifierCase,
            opts.PropertyConventions,
            opts.PostgreSql.Enums,
            opts.SqlExpressionOptions,
            opts.PluralizeTableNames,
            opts.EntityConventions,
            opts.TableNameConventions,
            opts.EntityReplacements,
            [.. opts.Registries]);

        var table = Assert.Single(schema.Tables, t => t.EntityName.EndsWith(nameof(RegularTrackable)));
        Assert.Equal("2 = 2", Assert.Single(table.CheckConstraints).Sql);
    }

    private sealed class DirectMappedEntity { public int Id { get; set; } }

    private sealed class DirectMappedEntityConfig : IEntityConfiguration<DirectMappedEntity>
    {
        public void Configure(Builders.EntityBuilder<DirectMappedEntity> builder) => builder.ToTable("direct_mapped");
    }

    [SharpPersistence.Abstractions.Attributes.Entity(ReadOnly = true)]
    private sealed class HandWrittenReadOnlyEntity { public int Id { get; set; } }

    private sealed class DirectMapRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Map<DirectMappedEntity>(configClass: new DirectMappedEntityConfig(), isReadOnly: false);
            registry.Map<HandWrittenReadOnlyEntity>();
        }
    }

    private sealed class ExplicitReadOnlyOverrideRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Map<DirectMappedEntity>(isReadOnly: true);
            registry.Map<DirectMappedEntity>(configClass: new DirectMappedEntityConfig());
        }
    }

    [Fact]
    public void Map_DirectConfigClassAndReadOnlySemantics_WorkForGeneratedAndHandWrittenRegistries()
    {
        var opts = new DbMigratorOptionsBuilder()
            .UsePostgreSql(static () => throw new NotSupportedException())
            .AddRegistry<DirectMapRegistry>()
            .Build();

        var schema = SchemaScanner.ScanRegistries(
            opts.Dialect, opts.IdentifierCase, opts.PropertyConventions, opts.PostgreSql.Enums,
            opts.SqlExpressionOptions, opts.PluralizeTableNames, opts.EntityConventions,
            opts.TableNameConventions, opts.EntityReplacements, [.. opts.Registries]);

        var directTable = Assert.Single(schema.Tables, t => t.EntityName.EndsWith(nameof(DirectMappedEntity)));
        Assert.Equal("direct_mapped", directTable.TableName);
        Assert.False(directTable.ExcludeFromMigrations);

        var roTable = Assert.Single(schema.Tables, t => t.EntityName.EndsWith(nameof(HandWrittenReadOnlyEntity)));
        Assert.True(roTable.ExcludeFromMigrations);
    }

    [Fact]
    public void Map_ExplicitIsReadOnlyTrue_IsPreservedAcrossSubsequentConfigMappingAndNullConfigThrows()
    {
        var builder = new Builders.EntityRegistryBuilder();
        Assert.Throws<ArgumentNullException>(() => builder.Map<DirectMappedEntity>(configClass: null!));
        builder.Map<DirectMappedEntity>(configClass: new DirectMappedEntityConfig(), isReadOnly: false);
        builder.Map<DirectMappedEntity>(isReadOnly: true);
        builder.Map<DirectMappedEntity>();
        var reg = builder.Mappings[typeof(DirectMappedEntity)];
        Assert.True(reg.IsReadOnly);
        Assert.Equal(typeof(DirectMappedEntityConfig), reg.ConfigType);

        var opts = new DbMigratorOptionsBuilder()
            .UsePostgreSql(static () => throw new NotSupportedException())
            .AddRegistry<ExplicitReadOnlyOverrideRegistry>()
            .Build();

        var schema = SchemaScanner.ScanRegistries(
            opts.Dialect, opts.IdentifierCase, opts.PropertyConventions, opts.PostgreSql.Enums,
            opts.SqlExpressionOptions, opts.PluralizeTableNames, opts.EntityConventions,
            opts.TableNameConventions, opts.EntityReplacements, [.. opts.Registries]);

        var table = Assert.Single(schema.Tables);
        Assert.Equal("direct_mapped", table.TableName);
        Assert.True(table.ExcludeFromMigrations);
    }
}
