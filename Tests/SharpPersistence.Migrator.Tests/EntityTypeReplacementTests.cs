using Microsoft.EntityFrameworkCore;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Dialects;
using SharpPersistence.Migrator.EfCore;
using SharpPersistence.Migrator.EfCore.PostgreSql;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Tests;

public sealed class EntityTypeReplacementTests
{
    private interface ICreateTracking
    {
        long CreatedByUserId { get; set; }
    }

    private sealed class RefUser
    {
        public long Id { get; set; }
    }

    private sealed class RefUserAlias
    {
        public long Id { get; set; }
    }

    private sealed class UnregisteredOwner
    {
        public long Id { get; set; }
    }

    private sealed class User
    {
        public long Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    private sealed class Role : ICreateTracking
    {
        public long Id { get; set; }
        public long CreatedByUserId { get; set; }
    }

    private sealed class Invoice : ICreateTracking
    {
        public long Id { get; set; }
        public long CreatedByUserId { get; set; }
    }

    private sealed class RefUserConfig : IEntityConfiguration<RefUser>
    {
        public void Configure(EntityBuilder<RefUser> builder)
        {
            builder.ToTable("users", "access_control");
            builder.ExcludeFromMigrations();
        }
    }

    private sealed class AccessControlRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.HasDefaultSchema("access_control");
            registry.Map<User>();
            registry.Map<Role>();
        }
    }

    private sealed class BillingRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.HasDefaultSchema("billing");
            registry.Map<Invoice>();
        }
    }

    private sealed class CommonStubRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Map<RefUser, RefUserConfig>();
        }
    }

    [Fact]
    public void ReplaceEntityTypes_ResolvesCrossAndOwningModuleFks_AndSortsRegistries()
    {
        var optionsBuilder = new DbMigratorOptionsBuilder();
        optionsBuilder
            .UsePostgreSql()
            .UseNamingConvention(SqlIdentifierCase.LowerSnakeCase)
            .PluralizeTableNames()
            .ConfigureEntities(ModelCreationPhase.BeforeEntityConfigClass, m =>
                m.Entity<ICreateTracking>(e =>
                    e.HasForeignKey(x => x.CreatedByUserId)
                        .References<RefUser>(u => u.Id)
                        .OnDelete(DbReferentialAction.Restrict)))
            .ReplaceEntityTypes(r => r.Replace<RefUser, User>())
            .AddRegistry<BillingRegistry>()
            .AddRegistry<AccessControlRegistry>();

        var options = optionsBuilder.Build();

        var sorted = RegistryDependencyResolver.SortTopologically(
            options.Registries,
            options.Dialect,
            options.IdentifierCase,
            options.PropertyConventions,
            options.PluralizeTableNames,
            options.EntityConventions,
            options.TableNameConventions,
            options.EntityReplacements);

        Assert.Equal(
            [nameof(AccessControlRegistry), nameof(BillingRegistry)],
            sorted.Select(r => r.GetType().Name).ToArray());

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
        var invoiceFk = Assert.Single(invoice.ForeignKeys);
        Assert.Equal("fk_invoices_users_created_by_user_id", invoiceFk.Name);
        Assert.Equal("access_control", invoiceFk.PrincipalSchema);
        Assert.Equal("users", invoiceFk.PrincipalTable);
        Assert.Equal(typeof(User).FullName, invoiceFk.PrincipalEntityName);

        var role = schema.Tables.Single(t => t.TableName == "roles");
        var roleFk = Assert.Single(role.ForeignKeys);
        Assert.Equal("access_control", roleFk.PrincipalSchema);
        Assert.Equal("users", roleFk.PrincipalTable);
        Assert.Equal(typeof(User).FullName, roleFk.PrincipalEntityName);
    }

    [Fact]
    public void ExcludedExternalEntityFallback_OrdersOwningRegistryBeforeDependent_WithoutReplaceEntityTypes()
    {
        var optionsBuilder = new DbMigratorOptionsBuilder();
        optionsBuilder
            .UsePostgreSql()
            .UseNamingConvention(SqlIdentifierCase.LowerSnakeCase)
            .PluralizeTableNames()
            .ConfigureEntities(ModelCreationPhase.BeforeEntityConfigClass, m =>
                m.Entity<ICreateTracking>(e =>
                    e.HasForeignKey(x => x.CreatedByUserId)
                        .References<RefUser>(u => u.Id)
                        .OnDelete(DbReferentialAction.Restrict)))
            .AddRegistry<BillingRegistry>()
            .AddRegistry<CommonStubRegistry>()
            .AddRegistry<AccessControlRegistry>();

        var options = optionsBuilder.Build();

        var sorted = RegistryDependencyResolver.SortTopologically(
            options.Registries,
            options.Dialect,
            options.IdentifierCase,
            options.PropertyConventions,
            options.PluralizeTableNames,
            options.EntityConventions,
            options.TableNameConventions,
            options.EntityReplacements);

        var names = sorted.Select(r => r.GetType().Name).ToList();
        Assert.True(names.IndexOf(nameof(AccessControlRegistry)) < names.IndexOf(nameof(BillingRegistry)));
    }

    [Fact]
    public void EntityTypeReplacementBuilder_ThrowsWhenReplacingTypeWithItself()
    {
        var optionsBuilder = new DbMigratorOptionsBuilder();
        Assert.Throws<ArgumentException>(() =>
            optionsBuilder.ReplaceEntityTypes(r => r.Replace<User, User>()));
    }

    [Fact]
    public void DoctorCrossRegistryValidator_FlagsChainedUnregisteredAndExcludedReplacementTargets()
    {
        var optionsBuilder = new DbMigratorOptionsBuilder();
        optionsBuilder
            .UsePostgreSql()
            .ReplaceEntityTypes(r =>
            {
                r.Replace<RefUserAlias, RefUser>();
                r.Replace<RefUser, UnregisteredOwner>();
            })
            .AddRegistry<AccessControlRegistry>()
            .AddRegistry<CommonStubRegistry>();

        var options = optionsBuilder.Build();
        var dialect = MigrationDialectRegistry.Get(options);
        var validator = new DoctorCrossRegistryValidator(options, dialect);

        var userDef = SchemaScanner.BuildSingleTableDefinition(
            typeof(User), default, "access_control",
            options.Dialect, options.IdentifierCase, options.PropertyConventions, options.SqlExpressionOptions);
        var refUserDef = SchemaScanner.BuildSingleTableDefinition(
            typeof(RefUser), MappedEntityRegistration.Create<RefUser>(new RefUserConfig()), null,
            options.Dialect, options.IdentifierCase, options.PropertyConventions, options.SqlExpressionOptions);

        var allTables = new Dictionary<Type, (string, TableDefinition)>
        {
            [typeof(User)] = (nameof(AccessControlRegistry), userDef),
            [typeof(RefUser)] = (nameof(CommonStubRegistry), refUserDef)
        };

        var checks = new List<DoctorCheckItem>();
        validator.Validate(allTables, checks, hasRegistryErrors: true);

        Assert.Contains(checks, c => c.Severity == DoctorSeverity.Error && c.Message.Contains("itself registered as a replaced entity"));
        Assert.Contains(checks, c => c.Severity == DoctorSeverity.Error && c.Message.Contains("UnregisteredOwner"));
    }

    [Fact]
    public async Task MigrationScriptStore_DiscoverScripts_RespectsEntityReplacementsAndConventionsOrder()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sp_stub_scripts_{Guid.NewGuid():N}");
        try
        {
            var accessDir = Path.Combine(tempRoot, DbMigratorConsts.ScriptsDirectory, nameof(AccessControlRegistry));
            var billingDir = Path.Combine(tempRoot, DbMigratorConsts.ScriptsDirectory, nameof(BillingRegistry));
            Directory.CreateDirectory(accessDir);
            Directory.CreateDirectory(billingDir);

            File.WriteAllText(Path.Combine(accessDir, "20261124000001_Initial.sql"), "BEGIN;\nCOMMIT;\n");
            File.WriteAllText(Path.Combine(billingDir, "20261124000001_Initial.sql"), "BEGIN;\nCOMMIT;\n");

            var optionsBuilder = new DbMigratorOptionsBuilder();
            optionsBuilder
                .UsePostgreSql()
                .UseRootPath(tempRoot)
                .UseNamingConvention(SqlIdentifierCase.LowerSnakeCase)
                .PluralizeTableNames()
                .ConfigureEntities(ModelCreationPhase.BeforeEntityConfigClass, m =>
                    m.Entity<ICreateTracking>(e =>
                        e.HasForeignKey(x => x.CreatedByUserId)
                            .References<RefUser>(u => u.Id)
                            .OnDelete(DbReferentialAction.Restrict)))
                .ReplaceEntityTypes(r => r.Replace<RefUser, User>())
                .AddRegistry<BillingRegistry>()
                .AddRegistry<AccessControlRegistry>();

            var options = optionsBuilder.Build();
            var store = new MigrationScriptStore(options);
            await new MigrationRunlistManager(options, store).SyncAsync(ct: TestContext.Current.CancellationToken);
            var discovered = store.DiscoverScripts();

            Assert.Equal(
                [nameof(AccessControlRegistry), nameof(BillingRegistry)],
                discovered.Select(d => d.RegistryName).ToArray());
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private sealed class KeylessRefUser
    {
        public string? Email { get; set; }
    }

    private sealed class RichUser
    {
        public long Id { get; set; }
        public string Email { get; set; } = "";
        public string SecretHash { get; set; } = "";
        public RichUserStatus Status { get; set; }
    }

    private enum RichUserStatus
    {
        Active = 1,
        Suspended = 2
    }

    private sealed class RefUserWithPrimitiveStatus
    {
        public long Id { get; set; }
        public string Status { get; set; } = "";
    }

    private sealed class InvoiceWithNav
    {
        public long Id { get; set; }
        public long CreatedById { get; set; }
        public RefUser? CreatedBy { get; set; }
    }

    private sealed class InvoiceWithNavConfig : IEntityConfiguration<InvoiceWithNav>
    {
        public void Configure(EntityBuilder<InvoiceWithNav> builder)
        {
            builder.HasForeignKey(x => x.CreatedById).References<RefUser>(u => u.Id);
        }
    }

    private sealed class InvoiceWithNavRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Map<InvoiceWithNav, InvoiceWithNavConfig>();
        }
    }

    private sealed class RichUserConfig : IEntityConfiguration<RichUser>
    {
        public void Configure(EntityBuilder<RichUser> builder)
        {
            builder.ToTable("acm_users").HasSchema("acm");
            builder.Property(x => x.Email).HasColumnName("user_email").HasMaxLength(200);
            builder.Property(x => x.Status).HasConversion(
                new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<RichUserStatus, string>(
                    v => v.ToString(),
                    v => Enum.Parse<RichUserStatus>(v)));
        }
    }

    private sealed class RichAccessControlRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Map<RichUser, RichUserConfig>();
        }
    }

    [Fact]
    public void EfCoreModelBridge_MapsReplacedProjectionToOwningTableAndSubsetColumns()
    {
        var migratorOptions = new DbMigratorOptionsBuilder()
            .UsePostgreSql()
            .UseNamingConvention(SqlIdentifierCase.LowerSnakeCase)
            .PluralizeTableNames()
            .ReplaceEntityTypes(r =>
            {
                r.Replace<RefUser, RichUser>();
                r.Replace<KeylessRefUser, RichUser>();
            })
            .AddRegistry<RichAccessControlRegistry>()
            .AddRegistry<BillingRegistry>()
            .Build();

        var schema = SchemaScanner.ScanRegistries(
            migratorOptions.Dialect,
            migratorOptions.IdentifierCase,
            migratorOptions.PropertyConventions,
            migratorOptions.PostgreSql.Enums,
            migratorOptions.SqlExpressionOptions,
            migratorOptions.PluralizeTableNames,
            migratorOptions.EntityConventions,
            migratorOptions.TableNameConventions,
            migratorOptions.EntityReplacements,
            [.. migratorOptions.Registries]);

        var optionsBuilder = new DbContextOptionsBuilder();
        optionsBuilder.UseNpgsql("Host=localhost;Database=dummy;Username=u;Password=p");
        var modelBuilder = new ModelBuilder();

        modelBuilder.ApplyDatabaseModelForPostgreSql(
            schema,
            [typeof(Invoice), typeof(RefUser), typeof(KeylessRefUser)]);

        var efModel = modelBuilder.FinalizeModel();

        var refUserEntity = efModel.FindEntityType(typeof(RefUser));
        Assert.NotNull(refUserEntity);
        Assert.Equal("acm_users", refUserEntity.GetTableName());
        Assert.Equal("acm", refUserEntity.GetSchema());
        Assert.True(refUserEntity.IsTableExcludedFromMigrations());
        Assert.NotNull(refUserEntity.FindPrimaryKey());
        Assert.Single(refUserEntity.GetProperties());

        var keylessEntity = efModel.FindEntityType(typeof(KeylessRefUser));
        Assert.NotNull(keylessEntity);
        Assert.Equal("acm_users", keylessEntity.GetTableName());
        Assert.Equal("acm", keylessEntity.GetSchema());
        Assert.True(keylessEntity.IsTableExcludedFromMigrations());
        Assert.Null(keylessEntity.FindPrimaryKey());
        var emailProp = keylessEntity.FindProperty(nameof(KeylessRefUser.Email));
        Assert.NotNull(emailProp);
        Assert.Equal("user_email", emailProp.GetColumnName());
    }

    [Fact]
    public void EfCoreModelBridge_SkipsIncompatibleValueConverterOnTwin_AndIgnoresUnboundReplacedNavigation()
    {
        var migratorOptions = new DbMigratorOptionsBuilder()
            .UsePostgreSql()
            .UseNamingConvention(SqlIdentifierCase.LowerSnakeCase)
            .PluralizeTableNames()
            .ReplaceEntityTypes(r =>
            {
                r.Replace<RefUser, RichUser>();
                r.Replace<RefUserWithPrimitiveStatus, RichUser>();
            })
            .AddRegistry<RichAccessControlRegistry>()
            .AddRegistry<InvoiceWithNavRegistry>()
            .Build();

        var schema = SchemaScanner.ScanRegistries(
            migratorOptions.Dialect,
            migratorOptions.IdentifierCase,
            migratorOptions.PropertyConventions,
            migratorOptions.PostgreSql.Enums,
            migratorOptions.SqlExpressionOptions,
            migratorOptions.PluralizeTableNames,
            migratorOptions.EntityConventions,
            migratorOptions.TableNameConventions,
            migratorOptions.EntityReplacements,
            [.. migratorOptions.Registries]);

        var modelBuilder = new ModelBuilder();
        modelBuilder.ApplyDatabaseModelForPostgreSql(
            schema,
            [typeof(InvoiceWithNav), typeof(RefUserWithPrimitiveStatus)]);

        var efModel = modelBuilder.FinalizeModel();

        // Twin exposing primitive string Status does not crash on RichUser's ValueConverter<RichUserStatus, string>
        var twinEntity = efModel.FindEntityType(typeof(RefUserWithPrimitiveStatus));
        Assert.NotNull(twinEntity);
        var statusProp = twinEntity.FindProperty(nameof(RefUserWithPrimitiveStatus.Status));
        Assert.NotNull(statusProp);
        Assert.Null(statusProp.GetValueConverter());

        // InvoiceWithNav.CreatedBy points to RefUser (replaced, not in includedEntityTypes) -> must be ignored
        Assert.Null(efModel.FindEntityType(typeof(RefUser)));
        var invoiceEntity = efModel.FindEntityType(typeof(InvoiceWithNav));
        Assert.NotNull(invoiceEntity);
        Assert.Null(invoiceEntity.FindNavigation(nameof(InvoiceWithNav.CreatedBy)));
    }

    [Fact]
    public void SchemaFinalizer_ResolveEntityReplacement_FollowsChainedReplacements()
    {
        var replacements = new Dictionary<Type, Type>
        {
            [typeof(KeylessRefUser)] = typeof(RefUser),
            [typeof(RefUser)] = typeof(RichUser)
        };

        Assert.Equal(typeof(RichUser), SchemaFinalizer.ResolveEntityReplacement(typeof(KeylessRefUser), replacements));
    }

    [Fact]
    public void EfCoreModelBridge_ThrowsClearError_WhenOwningEntityAndReplacedTwinOrTwoKeyedTwinsShareDbContext()
    {
        var migratorOptions = new DbMigratorOptionsBuilder()
            .UsePostgreSql()
            .UseNamingConvention(SqlIdentifierCase.LowerSnakeCase)
            .PluralizeTableNames()
            .ReplaceEntityTypes(r =>
            {
                r.Replace<KeylessRefUser, RichUser>();
                r.Replace<RefUser, RichUser>();
                r.Replace<RefUserWithPrimitiveStatus, RichUser>();
            })
            .AddRegistry<RichAccessControlRegistry>()
            .Build();

        var schema = SchemaScanner.ScanRegistries(
            migratorOptions.Dialect,
            migratorOptions.IdentifierCase,
            migratorOptions.PropertyConventions,
            migratorOptions.PostgreSql.Enums,
            migratorOptions.SqlExpressionOptions,
            migratorOptions.PluralizeTableNames,
            migratorOptions.EntityConventions,
            migratorOptions.TableNameConventions,
            migratorOptions.EntityReplacements,
            [.. migratorOptions.Registries]);

        var owningAndTwinEx = Assert.Throws<InvalidOperationException>(() =>
            new ModelBuilder().ApplyDatabaseModelForPostgreSql(schema, [typeof(RichUser), typeof(RefUser)]));
        Assert.Contains("RefUser", owningAndTwinEx.Message);
        Assert.Contains("RichUser", owningAndTwinEx.Message);
        Assert.Contains("acm.acm_users", owningAndTwinEx.Message);

        var twoKeyedTwinsEx = Assert.Throws<InvalidOperationException>(() =>
            new ModelBuilder().ApplyDatabaseModelForPostgreSql(schema, [typeof(KeylessRefUser), typeof(RefUser), typeof(RefUserWithPrimitiveStatus)]));
        Assert.Contains("RefUser", twoKeyedTwinsEx.Message);
        Assert.Contains("RefUserWithPrimitiveStatus", twoKeyedTwinsEx.Message);
        Assert.Contains("acm.acm_users", twoKeyedTwinsEx.Message);
    }

    private sealed class InvoiceWithCustomFkNav
    {
        public long Id { get; set; }
        public long AuthorUserId { get; set; }
        public RefUser? CreatedBy { get; set; }
    }

    private sealed class InvoiceWithCustomFkNavConfig : IEntityConfiguration<InvoiceWithCustomFkNav>
    {
        public void Configure(EntityBuilder<InvoiceWithCustomFkNav> builder)
        {
            builder.HasForeignKey(x => x.AuthorUserId)
                .References<RefUser>(u => u.Id)
                .HasConstraintName("fk_invoice_author_user");
        }
    }

    private sealed class InvoiceWithCustomFkNavRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Map<InvoiceWithCustomFkNav, InvoiceWithCustomFkNavConfig>();
        }
    }

    [Fact]
    public void EfCoreModelBridge_ConfiguresForeignKeyToIncludedReplacedTwin_WithoutShadowFkProperty()
    {
        var migratorOptions = new DbMigratorOptionsBuilder()
            .UsePostgreSql()
            .UseNamingConvention(SqlIdentifierCase.LowerSnakeCase)
            .PluralizeTableNames()
            .ReplaceEntityTypes(r => r.Replace<RefUser, RichUser>())
            .AddRegistry<RichAccessControlRegistry>()
            .AddRegistry<InvoiceWithCustomFkNavRegistry>()
            .Build();

        var schema = SchemaScanner.ScanRegistries(
            migratorOptions.Dialect,
            migratorOptions.IdentifierCase,
            migratorOptions.PropertyConventions,
            migratorOptions.PostgreSql.Enums,
            migratorOptions.SqlExpressionOptions,
            migratorOptions.PluralizeTableNames,
            migratorOptions.EntityConventions,
            migratorOptions.TableNameConventions,
            migratorOptions.EntityReplacements,
            [.. migratorOptions.Registries]);

        var modelBuilder = new ModelBuilder();
        modelBuilder.ApplyDatabaseModelForPostgreSql(
            schema,
            [typeof(InvoiceWithCustomFkNav), typeof(RefUser)]);

        var efModel = modelBuilder.FinalizeModel();
        var invoiceEntity = efModel.FindEntityType(typeof(InvoiceWithCustomFkNav));
        Assert.NotNull(invoiceEntity);
        Assert.Null(invoiceEntity.FindProperty("CreatedById"));

        var fks = invoiceEntity.GetForeignKeys().ToList();
        var fk = Assert.Single(fks);
        Assert.Equal("fk_invoice_author_user", fk.GetConstraintName());
        Assert.Equal(typeof(RefUser), fk.PrincipalEntityType.ClrType);
        Assert.Equal([nameof(InvoiceWithCustomFkNav.AuthorUserId)], fk.Properties.Select(p => p.Name));
    }
}
