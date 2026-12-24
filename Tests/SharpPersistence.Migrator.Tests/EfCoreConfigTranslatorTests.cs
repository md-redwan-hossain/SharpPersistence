using SharpPersistence.Migrator.Cli.Translators;

namespace SharpPersistence.Migrator.Tests;

public sealed class EfCoreConfigTranslatorTests
{
    [Fact]
    public void TranslateSource_RewritesInterfaceBuilderToTableForeignKeysPostgresMethodAndFlagsEfOnlyCalls()
    {
        const string efSource = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            namespace Demo.Infrastructure.Configurations;

            public class OrderConfiguration : IEntityTypeConfiguration<Order>
            {
                public void Configure(EntityTypeBuilder<Order> builder)
                {
                    builder.ToTable("orders", t =>
                    {
                        t.HasComment("Customer orders");
                        t.HasCheckConstraint("ck_orders_total", "total >= 0");
                    });

                    builder.HasKey(x => x.Id).HasName("pk_orders");
                    builder.Property(x => x.Code).HasMaxLength(32).IsRequired();

                    builder.HasIndex(x => x.Code)
                        .HasDatabaseName("ix_orders_code")
                        .HasMethod("gin");

                    builder.HasOne<User>()
                        .WithMany()
                        .HasForeignKey(x => x.UserId)
                        .HasPrincipalKey(u => u.Id)
                        .HasConstraintName("fk_orders_users_user_id")
                        .OnDelete(DeleteBehavior.Restrict);

                    builder.HasOne<Invoice>()
                        .WithOne()
                        .HasForeignKey<Order>(x => x.InvoiceId)
                        .OnDelete(DeleteBehavior.Cascade);

                    builder.OwnsOne(x => x.ShippingAddress);
                    builder.OwnsMany(x => x.Lines);
                }
            }
            """;

        var result = EfCoreConfigTranslator.TranslateSource(efSource, "OrderConfiguration.cs");

        Assert.NotNull(result);
        Assert.Equal("Order", result.EntityTypeName);

        var code = result.TranslatedSource;
        Assert.DoesNotContain("Microsoft.EntityFrameworkCore", code);
        Assert.Contains("using SharpPersistence.Migrator.Abstractions;", code);
        Assert.Contains("using SharpPersistence.Migrator.Builders;", code);
        Assert.Contains("using SharpPersistence.Migrator.Attributes;", code);
        Assert.Contains("using SharpPersistence.Migrator.Enums;", code);
        Assert.Contains("using SharpPersistence.Migrator.PostgreSql;", code);

        Assert.Contains("[EntityConfiguration<Order>]", code);
        Assert.Contains("public sealed class OrderConfiguration : IEntityConfiguration<Order>", code);
        Assert.Contains("public void Configure(EntityBuilder<Order> builder)", code);

        Assert.Contains("""builder.ToTable("orders");""", code);
        Assert.Contains("""builder.HasComment("Customer orders");""", code);
        Assert.Contains("""builder.HasCheckConstraint("ck_orders_total", "total >= 0");""", code);
        Assert.Contains(".HasMethod(PostgresIndexMethod.Gin)", code);

        Assert.Contains("builder.HasForeignKey(x => x.UserId)", code);
        Assert.Contains(".References<User>(u => u.Id)", code);
        Assert.Contains(""".HasConstraintName("fk_orders_users_user_id")""", code);
        Assert.Contains(".OnDelete(DbReferentialAction.Restrict)", code);

        Assert.Contains("builder.HasForeignKey(x => x.InvoiceId)", code);
        Assert.Contains(".References<Invoice>(p => p.Id)", code);
        Assert.Contains(".OnDelete(DbReferentialAction.Cascade)", code);
        Assert.Contains(".HasUniqueIndex()", code);

        Assert.Contains("builder.OwnsOne(x => x.ShippingAddress);", code);
        Assert.DoesNotContain("EF Core-specific call 'OwnsOne'", code);
        Assert.Contains("// TODO(SharpPersistence.Migrator): EF Core-specific call 'OwnsMany' requires manual review.", code);
        Assert.Single(result.Warnings, w => w.Contains("OwnsMany", StringComparison.Ordinal));
    }

    [Fact]
    public void TranslateSource_NonConfigFile_ReturnsNull()
    {
        const string plainSource = """
            namespace Demo;
            public sealed class Order { public Guid Id { get; set; } }
            """;

        var result = EfCoreConfigTranslator.TranslateSource(plainSource, "Order.cs");
        Assert.Null(result);
    }

    [Fact]
    public void TranslateSource_FlagsEfOnlyCallsInsideToTableCallbackAndAddsEfCoreUsingForGenericHasConversion()
    {
        const string efSource = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            namespace Demo;

            public class InvoiceConfiguration : IEntityTypeConfiguration<Invoice>
            {
                public void Configure(EntityTypeBuilder<Invoice> builder)
                {
                    builder.ToTable("invoices", t =>
                    {
                        t.HasTrigger("tr_invoices_audit");
                    });
                    builder.Property(x => x.Status).HasConversion<string>();
                }
            }
            """;

        var result = EfCoreConfigTranslator.TranslateSource(efSource, "InvoiceConfiguration.cs");

        Assert.NotNull(result);
        Assert.Contains("using SharpPersistence.Migrator.EfCore;", result.TranslatedSource);
        Assert.Contains("// TODO(SharpPersistence.Migrator): EF Core-specific call 'HasTrigger' requires manual review.", result.TranslatedSource);
        Assert.Single(result.Warnings, w => w.Contains("HasTrigger", StringComparison.Ordinal));
    }

    [Fact]
    public void TranslateSource_TranslatesMetadataHasSchema_ToTableWithSchema_AndExcludeFromMigrations()
    {
        const string efSource = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            namespace Demo;

            public class RefProductConfiguration : IEntityTypeConfiguration<RefProduct>
            {
                public void Configure(EntityTypeBuilder<RefProduct> builder)
                {
                    builder.ToTable("products", "inventory", t =>
                    {
                        t.ExcludeFromMigrations();
                    });
                }
            }

            public class LegacyOrderConfiguration : IEntityTypeConfiguration<LegacyOrder>
            {
                public void Configure(EntityTypeBuilder<LegacyOrder> builder)
                {
                    builder.Metadata.HasSchema("sales");
                    builder.ToTable("legacy_orders");
                }
            }
            """;

        var result = EfCoreConfigTranslator.TranslateSource(efSource, "RefProductConfiguration.cs");

        Assert.NotNull(result);
        Assert.Contains("""builder.ToTable("products").HasSchema("inventory");""", result.TranslatedSource);
        Assert.Contains("builder.ExcludeFromMigrations();", result.TranslatedSource);
        Assert.Contains("""builder.HasSchema("sales");""", result.TranslatedSource);
    }

    [Fact]
    public void TranslateSource_TranslatesEntityAndPropertyAnnotations()
    {
        const string efSource = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            namespace Demo;

            public class AuditOrderConfiguration : IEntityTypeConfiguration<Order>
            {
                public void Configure(EntityTypeBuilder<Order> builder)
                {
                    builder.Metadata.SetAnnotation("Audit:TrackChanges", true);
                    builder.Property(x => x.Secret).Metadata.SetAnnotation("Sensitive:Mask", true);
                    builder.Property(x => x.Code).HasAnnotation("Custom:Tag", "v1");
                }
            }
            """;

        var result = EfCoreConfigTranslator.TranslateSource(efSource, "AuditOrderConfiguration.cs");

        Assert.NotNull(result);
        Assert.Contains("""builder.SetAnnotation("Audit:TrackChanges", true);""", result.TranslatedSource);
        Assert.Contains("""builder.Property(x => x.Secret).SetAnnotation("Sensitive:Mask", true);""", result.TranslatedSource);
        Assert.Contains("""builder.Property(x => x.Code).SetAnnotation("Custom:Tag", "v1");""", result.TranslatedSource);
    }

    [Fact]
    public void TranslateDirectory_WithoutOutputPath_WritesToTranslatedEfConfigsAndLeavesOriginalsIntact()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sp_cfg_trans_{Guid.NewGuid():N}");
        var subDir = Path.Combine(tempRoot, "Sales");
        Directory.CreateDirectory(subDir);

        const string originalSource = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            namespace Demo;

            public class OrderConfiguration : IEntityTypeConfiguration<Order>
            {
                public void Configure(EntityTypeBuilder<Order> builder) => builder.ToTable("orders");
            }
            """;

        try
        {
            var sourceFile = Path.Combine(subDir, "OrderConfiguration.cs");
            File.WriteAllText(sourceFile, originalSource);

            var firstRun = EfCoreConfigTranslator.TranslateDirectory(tempRoot, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Single(firstRun);

            Assert.Equal(originalSource, File.ReadAllText(sourceFile));

            var translatedFile = Path.Combine(
                tempRoot,
                EfCoreConfigTranslator.DefaultOutputDirectoryName,
                "Sales",
                "OrderConfiguration.cs");
            Assert.True(File.Exists(translatedFile));
            Assert.Contains("IEntityConfiguration<Order>", File.ReadAllText(translatedFile));

            var secondRun = EfCoreConfigTranslator.TranslateDirectory(tempRoot, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Single(secondRun);
            Assert.False(Directory.Exists(Path.Combine(
                tempRoot,
                EfCoreConfigTranslator.DefaultOutputDirectoryName,
                EfCoreConfigTranslator.DefaultOutputDirectoryName)));

            Assert.Throws<IOException>(() => EfCoreConfigTranslator.TranslateDirectory(sourceFile, cancellationToken: TestContext.Current.CancellationToken));
            Assert.Throws<IOException>(() => EfCoreConfigTranslator.TranslateDirectory(tempRoot, outputDirectory: sourceFile, cancellationToken: TestContext.Current.CancellationToken));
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
    public void TranslateDirectory_RewritesNamespacesForDefaultOutput_SiblingOutput_AndExplicitNamespace()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sp_cfg_ns_{Guid.NewGuid():N}");
        var entityConfigsDir = Path.Combine(tempRoot, "Persistence", "EntityConfigs");
        var billingDir = Path.Combine(entityConfigsDir, "Billing");
        Directory.CreateDirectory(billingDir);

        try
        {
            File.WriteAllText(
                Path.Combine(entityConfigsDir, "UserConfig.cs"),
                """
                using Microsoft.EntityFrameworkCore;
                using Microsoft.EntityFrameworkCore.Metadata.Builders;

                namespace AccessControlModule.Infrastructure.Persistence.EntityConfigs;

                public class UserConfig : IEntityTypeConfiguration<User>
                {
                    public void Configure(EntityTypeBuilder<User> builder) => builder.ToTable("users");
                }
                """);

            File.WriteAllText(
                Path.Combine(billingDir, "InvoiceConfig.cs"),
                """
                using Microsoft.EntityFrameworkCore;
                using Microsoft.EntityFrameworkCore.Metadata.Builders;

                namespace AccessControlModule.Infrastructure.Persistence.EntityConfigs.Billing
                {
                    public class InvoiceConfig : IEntityTypeConfiguration<Invoice>
                    {
                        public void Configure(EntityTypeBuilder<Invoice> builder) => builder.ToTable("invoices");
                    }
                }
                """);

            // 1. Default output (<source>/TranslatedEfConfigs)
            var defaultTranslated = EfCoreConfigTranslator.TranslateDirectory(entityConfigsDir, dryRun: true, cancellationToken: TestContext.Current.CancellationToken);
            var userDefault = defaultTranslated.Single(t => t.EntityTypeName == "User");
            var invDefault = defaultTranslated.Single(t => t.EntityTypeName == "Invoice");

            Assert.Contains(
                "namespace AccessControlModule.Infrastructure.Persistence.EntityConfigs.TranslatedEfConfigs;",
                userDefault.TranslatedSource);
            Assert.Contains(
                "namespace AccessControlModule.Infrastructure.Persistence.EntityConfigs.TranslatedEfConfigs.Billing",
                invDefault.TranslatedSource);

            // 2. Sibling --output-path (../MigratorConfigs)
            var siblingOutput = Path.Combine(tempRoot, "Persistence", "MigratorConfigs");
            var siblingTranslated = EfCoreConfigTranslator.TranslateDirectory(entityConfigsDir, siblingOutput, dryRun: true, cancellationToken: TestContext.Current.CancellationToken);
            var userSibling = siblingTranslated.Single(t => t.EntityTypeName == "User");
            var invSibling = siblingTranslated.Single(t => t.EntityTypeName == "Invoice");

            Assert.Contains(
                "namespace AccessControlModule.Infrastructure.Persistence.MigratorConfigs;",
                userSibling.TranslatedSource);
            Assert.Contains(
                "namespace AccessControlModule.Infrastructure.Persistence.MigratorConfigs.Billing",
                invSibling.TranslatedSource);

            // 3. Explicit --namespace override
            var explicitTranslated = EfCoreConfigTranslator.TranslateDirectory(
                entityConfigsDir,
                siblingOutput,
                dryRun: true,
                targetNamespace: "MyApp.Custom.Configs",
                cancellationToken: TestContext.Current.CancellationToken);
            var userExplicit = explicitTranslated.Single(t => t.EntityTypeName == "User");
            var invExplicit = explicitTranslated.Single(t => t.EntityTypeName == "Invoice");

            Assert.Contains("namespace MyApp.Custom.Configs;", userExplicit.TranslatedSource);
            Assert.Contains("namespace MyApp.Custom.Configs.Billing", invExplicit.TranslatedSource);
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
    public void TranslateSource_RewritesHasOperators_StripsCustomMetadata_AndPreservesHasOneBlankLines()
    {
        const string input = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            namespace Demo.Configs;

            public class UserGroupConfig : IEntityTypeConfiguration<UserGroup>
            {
                public void Configure(EntityTypeBuilder<UserGroup> builder)
                {
                    builder.HasKey(x => new { x.UserGroupHeadId, x.UserId });

                    builder.Property(x => x.NormalizedName).Metadata.SkipAutomatedIndexCreation();

                    builder.HasIndex(x => x.Code)
                        .HasOperators("gin_trgm_ops");

                    builder.HasIndex(x => new { x.NormalizedName, x.UserId })
                        .IsUnique()
                        .HasOperators(CommonInfrastructureConstants.VarcharPgOperator, string.Empty);

                    builder.HasIndex(x => new { x.FirstName, x.LastName })
                        .HasOperators("varchar_pattern_ops", "varchar_pattern_ops");

                    builder.HasOne<UserGroupHead>()
                        .WithMany()
                        .HasForeignKey(x => x.UserGroupHeadId)
                        .HasConstraintName("fk_user_group_head")
                        .OnDelete(DeleteBehavior.Restrict);

                    builder.HasOne<User>()
                        .WithMany()
                        .HasForeignKey(x => x.UserId)
                        .HasConstraintName("fk_user_group_user")
                        .OnDelete(DeleteBehavior.Restrict);
                }
            }
            """;

        var result = EfCoreConfigTranslator.TranslateSource(input);

        Assert.NotNull(result);
        Assert.Contains("using SharpPersistence.Migrator.PostgreSql;", result.TranslatedSource);
        Assert.Contains("builder.Property(x => x.NormalizedName).SkipAutomatedIndexCreation();", result.TranslatedSource);
        Assert.DoesNotContain(".Metadata.SkipAutomatedIndexCreation()", result.TranslatedSource);
        Assert.Single(result.CustomMetadataHints!, h => h.MethodName == "SkipAutomatedIndexCreation" && h.IsColumnTarget && h.ArgumentCount == 0);

        Assert.Contains(""".HasOperator("gin_trgm_ops");""", result.TranslatedSource);
        Assert.Contains(".HasOperator(k => k.NormalizedName, CommonInfrastructureConstants.VarcharPgOperator);", result.TranslatedSource);
        Assert.Contains(""".HasOperator(k => k.FirstName, "varchar_pattern_ops")""", result.TranslatedSource);
        Assert.Contains(""".HasOperator(k => k.LastName, "varchar_pattern_ops")""", result.TranslatedSource);
        Assert.DoesNotContain("HasOperators", result.TranslatedSource);

        // Blank line between consecutive rewritten HasForeignKey statements must be preserved
        var normalized = result.TranslatedSource.Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Contains(".OnDelete(DbReferentialAction.Restrict);\n\n        builder.HasForeignKey(x => x.UserId)", normalized);

        // Blank line between file-scoped namespace and [EntityConfiguration<T>], with class directly below attribute
        Assert.Contains("namespace Demo.Configs;\n\n[EntityConfiguration<UserGroup>]\npublic sealed class UserGroupConfig", normalized);
    }

    [Fact]
    public void TranslateSource_PreservesNonGenericHasOneTodo_AndRenamedAnonymousIndexKeys()
    {
        const string input = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            namespace Demo.Configs;

            public class TransferConfig : IEntityTypeConfiguration<Transfer>
            {
                public void Configure(EntityTypeBuilder<Transfer> builder)
                {
                    builder.HasIndex(x => new { PrimaryEmail = x.Email, x.Code })
                        .HasOperators("varchar_pattern_ops", "btree");

                    builder.HasOne(x => x.Account)
                        .WithMany()
                        .HasForeignKey(x => x.AccountId);
                }
            }
            """;

        var result = EfCoreConfigTranslator.TranslateSource(input);

        Assert.NotNull(result);
        Assert.Contains(""".HasOperator(k => k.PrimaryEmail, "varchar_pattern_ops")""", result.TranslatedSource);
        Assert.Contains("// TODO(SharpPersistence.Migrator): HasOne(...) did not specify an explicit generic type;", result.TranslatedSource);
        Assert.Contains(".References</* TPrincipal */ object>(p => p.Id);", result.TranslatedSource);
    }

    [Fact]
    public void TranslateSource_RewritesInterpolatedHasFilterAndRemovesUnusedNameofLocal()
    {
        const string input = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            namespace Demo.Configs;

            public class AccessControlOutboxMessageConfig : IEntityTypeConfiguration<AccessControlOutboxMessage>
            {
                public void Configure(EntityTypeBuilder<AccessControlOutboxMessage> builder)
                {
                    var processedAtUtc = nameof(AccessControlOutboxMessage.ProcessedAtUtc).Underscore().ToLowerInvariant();

                    builder.HasIndex(x => new { x.NextAttemptAtUtc, x.CreatedAtUtc })
                        .HasFilter($"{processedAtUtc} IS NULL")
                        .HasDatabaseName("ix_access_control_outbox_message_dispatch");
                }
            }
            """;

        var result = EfCoreConfigTranslator.TranslateSource(input);

        Assert.NotNull(result);
        Assert.Contains(".HasFilter(expr => expr.Column(x => x.ProcessedAtUtc).IsNull())", result.TranslatedSource);
        Assert.DoesNotContain("var processedAtUtc", result.TranslatedSource);
    }

    [Fact]
    public void TranslateSource_RewritesCompoundHasFilter_AndRetainsLocalStillReferencedElsewhere()
    {
        const string input = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            namespace Demo.Configs;

            public class OrderConfig : IEntityTypeConfiguration<Order>
            {
                public void Configure(EntityTypeBuilder<Order> builder)
                {
                    var deletedAt = nameof(Order.DeletedAt).Underscore().ToLowerInvariant();
                    var status = nameof(Order.Status).Underscore().ToLowerInvariant();
                    var retryCount = nameof(Order.RetryCount).Underscore().ToLowerInvariant();

                    builder.HasIndex(x => x.Code)
                        .HasFilter($"{deletedAt} IS NULL AND ({status} IN ('Pending', 'Active') OR {retryCount} < 3)");

                    builder.Property(x => x.DeletedAt).HasColumnName(deletedAt);
                }
            }
            """;

        var result = EfCoreConfigTranslator.TranslateSource(input);

        Assert.NotNull(result);
        Assert.Contains(
            """HasFilter(expr => expr.And(expr.Column(x => x.DeletedAt).IsNull(), expr.Or(expr.Column(x => x.Status).In("Pending", "Active"), expr.Column(x => x.RetryCount).LessThan(3))))""",
            result.TranslatedSource);
        Assert.Contains("var deletedAt =", result.TranslatedSource);
        Assert.DoesNotContain("var status =", result.TranslatedSource);
        Assert.DoesNotContain("var retryCount =", result.TranslatedSource);
    }

    [Fact]
    public void TranslateSource_RewritesSqlCheckConstraintGeneratorInToTable_AndRemovesUnusedGeneratorLocal()
    {
        const string input = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            namespace Demo.Configs;

            public class AccountClosingItemConfig : IEntityTypeConfiguration<AccountClosingItem>
            {
                public void Configure(EntityTypeBuilder<AccountClosingItem> builder)
                {
                    var cc = new SqlCheckConstraintGenerator(CommonInfrastructureConstants.DatabaseInUse,
                        SqlNamingConvention.LowerSnakeCase, false);

                    builder.ToTable(x => x.HasCheckConstraint(
                        "valid_acc_closing_item_debit_credit_entry",
                        cc.Or(
                            cc.And(
                                cc.GreaterThanOrEqual(nameof(AccountClosingItem.CreditAmount),
                                    0, SqlDataType.Decimal),
                                cc.EqualTo(nameof(AccountClosingItem.DebitAmount),
                                    0, SqlDataType.Decimal)
                            ),
                            cc.And(
                                cc.GreaterThanOrEqual(nameof(AccountClosingItem.DebitAmount),
                                    0, SqlDataType.Decimal),
                                cc.EqualTo(nameof(AccountClosingItem.CreditAmount),
                                    0, SqlDataType.Decimal)
                            )
                        )
                    ));
                }
            }
            """;

        var result = EfCoreConfigTranslator.TranslateSource(input);

        Assert.NotNull(result);
        Assert.DoesNotContain("new SqlCheckConstraintGenerator", result.TranslatedSource);
        Assert.Contains("""builder.HasCheckConstraint(""", result.TranslatedSource);
        Assert.Contains("expr => expr.Or(", result.TranslatedSource);
        Assert.Contains("expr.Column(x => x.CreditAmount).GreaterThanOrEqual(0)", result.TranslatedSource);
        Assert.Contains("expr.Column(x => x.DebitAmount).EqualTo(0)", result.TranslatedSource);
        Assert.Contains("expr.Column(x => x.DebitAmount).GreaterThanOrEqual(0)", result.TranslatedSource);
        Assert.Contains("expr.Column(x => x.CreditAmount).EqualTo(0)", result.TranslatedSource);
    }

    [Fact]
    public void TranslateSource_RewritesSqlCheckConstraintGenerator_LengthAndColumnComparison()
    {
        const string input = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            namespace Demo.Configs;

            public class VoucherConfig : IEntityTypeConfiguration<Voucher>
            {
                public void Configure(EntityTypeBuilder<Voucher> builder)
                {
                    var cc = new SqlCheckConstraintGenerator(DatabaseType.PostgreSql, SqlNamingConvention.LowerSnakeCase, false);

                    builder.ToTable(t =>
                    {
                        t.HasCheckConstraint("ck_code_len", cc.GreaterThan(nameof(Voucher.Code), 3, SqlDataType.VarChar));
                        t.HasCheckConstraint("ck_dates", cc.GreaterThanOrEqual(nameof(Voucher.EndDate), nameof(Voucher.StartDate), SqlOperandType.Column));
                        t.HasCheckConstraint("ck_discount", cc.Between(nameof(Voucher.DiscountRate), 0, 100));
                    });
                }
            }
            """;

        var result = EfCoreConfigTranslator.TranslateSource(input);

        Assert.NotNull(result);
        Assert.Contains("using SharpPersistence;", result.TranslatedSource);
        Assert.DoesNotContain("using SharpPersistence.Extensions;", result.TranslatedSource);
        Assert.DoesNotContain("new SqlCheckConstraintGenerator", result.TranslatedSource);
        Assert.Contains("""builder.HasCheckConstraint("ck_code_len", expr => expr.Column(x => x.Code).Length().GreaterThan(3));""", result.TranslatedSource);
        Assert.Contains("""builder.HasCheckConstraint("ck_dates", expr => expr.Column(x => x.EndDate).GreaterThanOrEqual(x => x.StartDate));""", result.TranslatedSource);
        Assert.Contains("""builder.HasCheckConstraint("ck_discount", expr => expr.Column(x => x.DiscountRate).Between(0, 100));""", result.TranslatedSource);
    }

    [Fact]
    public void TranslateSource_FallsBackSafely_WhenFilterOrCheckConstraintUsesUnsupportedSyntax()
    {
        const string input = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            namespace Demo.Configs;

            public class AuditLogConfig : IEntityTypeConfiguration<AuditLog>
            {
                public void Configure(EntityTypeBuilder<AuditLog> builder)
                {
                    var payload = nameof(AuditLog.Payload).Underscore().ToLowerInvariant();
                    var cc = new SqlCheckConstraintGenerator(DatabaseType.PostgreSql, SqlNamingConvention.LowerSnakeCase, false);

                    builder.HasIndex(x => x.CreatedAt)
                        .HasFilter($"{payload}->>'kind' = 'login'");

                    builder.ToTable(t => t.HasCheckConstraint("ck_custom", cc.Math([(nameof(AuditLog.Amount), null)], 0, SqlMathComparison.GreaterThan)));
                }
            }
            """;

        var result = EfCoreConfigTranslator.TranslateSource(input);

        Assert.NotNull(result);
        Assert.Contains("var payload =", result.TranslatedSource);
        Assert.Contains(""".HasFilter($"{payload}->>'kind' = 'login'")""", result.TranslatedSource);
        Assert.Contains("var cc = new SqlCheckConstraintGenerator", result.TranslatedSource);
        Assert.Contains("cc.Math(", result.TranslatedSource);
    }

    [Fact]
    public void TranslateSource_RewritesConcatenatedHasFilterAndRemovesUnusedLocal()
    {
        const string input = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            namespace Demo.Configs;

            public class OutboxConfig : IEntityTypeConfiguration<Outbox>
            {
                public void Configure(EntityTypeBuilder<Outbox> builder)
                {
                    var processedAtUtc = nameof(Outbox.ProcessedAtUtc).Underscore().ToLowerInvariant();

                    builder.HasIndex(x => x.CreatedAtUtc)
                        .HasFilter(processedAtUtc + " IS NULL");
                }
            }
            """;

        var result = EfCoreConfigTranslator.TranslateSource(input);

        Assert.NotNull(result);
        Assert.Contains(".HasFilter(expr => expr.Column(x => x.ProcessedAtUtc).IsNull())", result.TranslatedSource);
        Assert.DoesNotContain("var processedAtUtc", result.TranslatedSource);
    }

    [Fact]
    public void TranslateSource_AddsPostgresUsing_ForAreNullsDistinct()
    {
        const string input = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            namespace Demo.Configs;

            public class UserConfig : IEntityTypeConfiguration<User>
            {
                public void Configure(EntityTypeBuilder<User> builder)
                {
                    builder.HasIndex(x => x.Email)
                        .IsUnique()
                        .AreNullsDistinct(false);
                }
            }
            """;

        var result = EfCoreConfigTranslator.TranslateSource(input);

        Assert.NotNull(result);
        Assert.Contains("using SharpPersistence.Migrator.PostgreSql;", result.TranslatedSource);
        Assert.Contains(".AreNullsDistinct(false);", result.TranslatedSource);
    }

    [Fact]
    public void TranslateSource_RewritesCaseWhenEndWithElseTrue_AndRemovesUnusedGeneratorLocal()
    {
        const string input = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;
            using SharpPersistence.Enums;
            using SharpPersistence.Generators;

            namespace Demo.Configs;

            public class VoucherConfig : IEntityTypeConfiguration<Voucher>
            {
                public void Configure(EntityTypeBuilder<Voucher> builder)
                {
                    var cc = new SqlCheckConstraintGenerator(CommonInfrastructureConstants.DatabaseInUse,
                        SqlNamingConvention.LowerSnakeCase, false);

                    builder.Property(x => x.StatusFlag)
                        .HasComment("a -> approved, r -> rejected , b -> bounced");

                    builder.Property(x => x.IsSystemGenerated)
                        .HasDefaultValue(false);

                    builder.ToTable(t =>
                    {
                        t.HasCheckConstraint(
                            "voucher_valid_status_flag",
                            cc.Or(
                                cc.IsNull(nameof(Voucher.StatusFlag)),
                                cc.In(nameof(Voucher.StatusFlag), [Voucher.Approved, Voucher.Rejected, Voucher.Bounced])));

                        t.HasCheckConstraint(
                            "voucher_valid_source_ref",
                            cc.Case()
                                .When(
                                    condition: cc.EqualTo(nameof(Voucher.IsSystemGenerated), true),
                                    then: cc.And(
                                        cc.IsNotNull(nameof(Voucher.VoucherSourceId)),
                                        cc.IsNotNull(nameof(Voucher.SourceRefCode))
                                    )
                                ).EndWithElse(true));
                    });
                }
            }
            """;

        var result = EfCoreConfigTranslator.TranslateSource(input);

        Assert.NotNull(result);
        Assert.DoesNotContain("var cc = new SqlCheckConstraintGenerator", result.TranslatedSource);
        Assert.Contains("expr => expr.If(expr.Column(x => x.IsSystemGenerated).EqualTo(true))", result.TranslatedSource);
        Assert.Contains(".Then(expr.And(", result.TranslatedSource);
        Assert.Contains("expr.Column(x => x.VoucherSourceId).IsNotNull()", result.TranslatedSource);
        Assert.Contains("expr.Column(x => x.SourceRefCode).IsNotNull()", result.TranslatedSource);
    }

    [Fact]
    public void TranslateSource_RewritesMultiBranchCaseCheckConstraints()
    {
        const string input = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;
            using SharpPersistence.Enums;
            using SharpPersistence.Generators;

            namespace Demo.Configs;

            public class VoucherConfig : IEntityTypeConfiguration<Voucher>
            {
                public void Configure(EntityTypeBuilder<Voucher> builder)
                {
                    var cc = new SqlCheckConstraintGenerator(SqlDialect.PostgreSql, SqlNamingConvention.LowerSnakeCase, false);

                    builder.ToTable(t =>
                    {
                        t.HasCheckConstraint(
                            "voucher_status_requirements",
                            cc.Case()
                                .When(cc.EqualTo(nameof(Voucher.StatusFlag), Voucher.Approved), cc.IsNotNull(nameof(Voucher.ApprovedBy)))
                                .When(cc.EqualTo(nameof(Voucher.StatusFlag), Voucher.Rejected), cc.IsNotNull(nameof(Voucher.RejectionReason)))
                                .EndWithElse(true));

                        t.HasCheckConstraint(
                            "voucher_origin_required",
                            cc.Case()
                                .When(cc.EqualTo(nameof(Voucher.IsSystemGenerated), true), cc.IsNotNull(nameof(Voucher.SourceRefCode)))
                                .When(cc.EqualTo(nameof(Voucher.IsSystemGenerated), false), cc.IsNotNull(nameof(Voucher.CreatedBy)))
                                .EndWithElse(false));

                        t.HasCheckConstraint(
                            "voucher_source_ref_exact",
                            cc.Case()
                                .When(cc.EqualTo(nameof(Voucher.IsSystemGenerated), true), cc.IsNotNull(nameof(Voucher.SourceRefCode)))
                                .EndWithElse(cc.IsNull(nameof(Voucher.SourceRefCode))));
                    });
                }
            }
            """;

        var result = EfCoreConfigTranslator.TranslateSource(input);

        Assert.NotNull(result);
        Assert.DoesNotContain("var cc = new SqlCheckConstraintGenerator", result.TranslatedSource);
        Assert.Contains("expr.If(expr.Column(x => x.StatusFlag).EqualTo(Voucher.Approved))", result.TranslatedSource);
        Assert.Contains("expr.If(expr.Column(x => x.StatusFlag).EqualTo(Voucher.Rejected))", result.TranslatedSource);
        Assert.Contains("expr => expr.Or(", result.TranslatedSource);
        Assert.Contains("expr.If((expr.Column(x => x.IsSystemGenerated).EqualTo(true)).Not())", result.TranslatedSource);
    }

    [Fact]
    public void TranslateSource_StripsRedundantToStringOnlyForNonStringProperties()
    {
        const string input = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;
            using SharpPersistence.Enums;
            using SharpPersistence.Generators;

            namespace Demo.Configs;

            public class Budget
            {
                public const char MonthlyBudgetPeriod = 'M';
                public const char QuarterlyBudgetPeriod = 'Q';
                public char BudgetPeriod { get; set; }
                public string StatusName { get; set; } = string.Empty;
            }

            public class BudgetConfig : IEntityTypeConfiguration<Budget>
            {
                public void Configure(EntityTypeBuilder<Budget> builder)
                {
                    var cc = new SqlCheckConstraintGenerator(SqlDialect.PostgreSql, SqlNamingConvention.LowerSnakeCase, false);

                    builder.ToTable(t =>
                    {
                        t.HasCheckConstraint(
                            "budget_valid_period",
                            cc.In(nameof(Budget.BudgetPeriod), [
                                Budget.MonthlyBudgetPeriod.ToString(),
                                Budget.QuarterlyBudgetPeriod.ToString()
                            ]));

                        t.HasCheckConstraint(
                            "budget_valid_status_name",
                            cc.In(nameof(Budget.StatusName), [
                                Budget.MonthlyBudgetPeriod.ToString()
                            ]));
                    });
                }
            }
            """;

        var result = EfCoreConfigTranslator.TranslateSource(input);

        Assert.NotNull(result);
        Assert.DoesNotContain("Budget.MonthlyBudgetPeriod.ToString(),", result.TranslatedSource);
        Assert.Contains("Budget.MonthlyBudgetPeriod,", result.TranslatedSource);
        Assert.Contains("Budget.QuarterlyBudgetPeriod", result.TranslatedSource);
        Assert.DoesNotContain("Budget.QuarterlyBudgetPeriod.ToString()", result.TranslatedSource);
        // Preserved for string property
        Assert.Contains("expr.Column(x => x.StatusName).In([", result.TranslatedSource);
        Assert.Contains("Budget.MonthlyBudgetPeriod.ToString()", result.TranslatedSource);
    }

    [Fact]
    public void TranslateDirectory_ResolvesDeeplyNestedProjectReferencesInheritedAndRecordCharProperties()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sp-translator-{Guid.NewGuid():N}");
        try
        {
            var sharedProjDir = Path.Combine(tempRoot, "src", "SharedKernel");
            var contractsProjDir = Path.Combine(tempRoot, "src", "Analytics.Contracts");
            var domainProjDir = Path.Combine(tempRoot, "src", "Modules", "Budgeting", "Budgeting.Domain");
            var infraProjDir = Path.Combine(tempRoot, "src", "Modules", "Budgeting", "Budgeting.Infrastructure");
            var entitiesDir = Path.Combine(domainProjDir, "Entities");
            var configsDir = Path.Combine(infraProjDir, "Persistence", "EfCore", "Configurations");
            Directory.CreateDirectory(sharedProjDir);
            Directory.CreateDirectory(contractsProjDir);
            Directory.CreateDirectory(entitiesDir);
            Directory.CreateDirectory(configsDir);

            // Multi-hop ProjectReference chain + colliding class name in another namespace.
            File.WriteAllText(Path.Combine(sharedProjDir, "SharedKernel.csproj"), """<Project Sdk="Microsoft.NET.Sdk" />""");
            File.WriteAllText(Path.Combine(contractsProjDir, "Analytics.Contracts.csproj"), """<Project Sdk="Microsoft.NET.Sdk" />""");
            File.WriteAllText(Path.Combine(domainProjDir, "Budgeting.Domain.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <ItemGroup><ProjectReference Include="..\..\..\SharedKernel\SharedKernel.csproj" /></ItemGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(infraProjDir, "Budgeting.Infrastructure.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <ItemGroup>
                    <ProjectReference Include="..\Budgeting.Domain\Budgeting.Domain.csproj" />
                    <ProjectReference Include="..\..\..\Analytics.Contracts\Analytics.Contracts.csproj" />
                  </ItemGroup>
                </Project>
                """);

            File.WriteAllText(Path.Combine(contractsProjDir, "Budget.cs"), "namespace Analytics.Contracts; public class Budget { public string BudgetPeriod { get; set; } = string.Empty; }");
            File.WriteAllText(Path.Combine(sharedProjDir, "BudgetBase.cs"), "namespace SharedKernel; public abstract class BudgetBase { public char BudgetPeriod { get; set; } }");

            File.WriteAllText(Path.Combine(entitiesDir, "Budget.cs"), """
                namespace Budgeting.Domain.Entities;

                public class Budget : BudgetBase
                {
                    public const char MonthlyBudgetPeriod = 'M';
                    public const char YearlyBudgetPeriod = 'Y';
                }
                """);

            File.WriteAllText(Path.Combine(entitiesDir, "LedgerTag.cs"), """
                namespace Budgeting.Domain.Entities;

                public record LedgerTag(char Kind)
                {
                    public const char ActiveKind = 'A';
                }
                """);

            File.WriteAllText(Path.Combine(configsDir, "BudgetConfig.cs"), """
                using Budgeting.Domain.Entities;
                using Microsoft.EntityFrameworkCore;
                using Microsoft.EntityFrameworkCore.Metadata.Builders;
                using SharpPersistence.Enums;
                using SharpPersistence.Generators;

                namespace Budgeting.Infrastructure.Persistence.EfCore.Configurations;

                public class BudgetConfig : IEntityTypeConfiguration<Budget>
                {
                    public void Configure(EntityTypeBuilder<Budget> builder)
                    {
                        var cc = new SqlCheckConstraintGenerator(SqlDialect.PostgreSql, SqlNamingConvention.LowerSnakeCase, false);
                        builder.ToTable(t =>
                        {
                            t.HasCheckConstraint(
                                "budget_valid_period",
                                cc.In(nameof(Budget.BudgetPeriod), [
                                    Budget.MonthlyBudgetPeriod.ToString(),
                                    Budget.YearlyBudgetPeriod.ToString()
                                ]));
                        });
                    }
                }
                """);

            File.WriteAllText(Path.Combine(configsDir, "LedgerTagConfig.cs"), """
                using Budgeting.Domain.Entities;
                using Microsoft.EntityFrameworkCore;
                using Microsoft.EntityFrameworkCore.Metadata.Builders;
                using SharpPersistence.Enums;
                using SharpPersistence.Generators;

                namespace Budgeting.Infrastructure.Persistence.EfCore.Configurations;

                public class LedgerTagConfig : IEntityTypeConfiguration<LedgerTag>
                {
                    public void Configure(EntityTypeBuilder<LedgerTag> builder)
                    {
                        var cc = new SqlCheckConstraintGenerator(SqlDialect.PostgreSql, SqlNamingConvention.LowerSnakeCase, false);
                        builder.ToTable(t =>
                        {
                            t.HasCheckConstraint(
                                "ledger_tag_valid_kind",
                                cc.In(nameof(LedgerTag.Kind), [LedgerTag.ActiveKind.ToString()]));
                        });
                    }
                }
                """);

            var results = EfCoreConfigTranslator.TranslateDirectory(configsDir, outputDirectory: null, dryRun: true, cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(2, results.Count);

            var budgetResult = Assert.Single(results, r => r.SourceFilePath.EndsWith("BudgetConfig.cs", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(".ToString()", budgetResult.TranslatedSource);
            Assert.Contains("Budget.MonthlyBudgetPeriod,", budgetResult.TranslatedSource);
            Assert.Contains("Budget.YearlyBudgetPeriod", budgetResult.TranslatedSource);

            var tagResult = Assert.Single(results, r => r.SourceFilePath.EndsWith("LedgerTagConfig.cs", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(".ToString()", tagResult.TranslatedSource);
            Assert.Contains("LedgerTag.ActiveKind", tagResult.TranslatedSource);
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
    public void TranslateDirectory_WithoutCsproj_StaysWithinSourceDirectoryOnly()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sp-translator-fileapp-{Guid.NewGuid():N}");
        try
        {
            // Parent folder has an unrelated entity (simulating a parent directory above a .NET 10 file-based app).
            Directory.CreateDirectory(tempRoot);
            File.WriteAllText(Path.Combine(tempRoot, "ParentOnlyEntity.cs"), """
                public class ParentOnlyEntity
                {
                    public const char Active = 'A';
                    public char Code { get; set; }
                }
                """);

            var appDir = Path.Combine(tempRoot, "FileBasedApp");
            Directory.CreateDirectory(appDir);

            // Local entity inside appDir IS resolved.
            File.WriteAllText(Path.Combine(appDir, "LocalEntity.cs"), """
                public class LocalEntity
                {
                    public const char Active = 'A';
                    public char Code { get; set; }
                }
                """);

            File.WriteAllText(Path.Combine(appDir, "Configs.cs"), """
                using Microsoft.EntityFrameworkCore;
                using Microsoft.EntityFrameworkCore.Metadata.Builders;
                using SharpPersistence.Enums;
                using SharpPersistence.Generators;

                public class LocalEntityConfig : IEntityTypeConfiguration<LocalEntity>
                {
                    public void Configure(EntityTypeBuilder<LocalEntity> builder)
                    {
                        var cc = new SqlCheckConstraintGenerator(SqlDialect.PostgreSql, SqlNamingConvention.LowerSnakeCase, false);
                        builder.ToTable(t => t.HasCheckConstraint("ck_local", cc.In(nameof(LocalEntity.Code), [LocalEntity.Active.ToString()])));
                    }
                }

                public class ParentOnlyEntityConfig : IEntityTypeConfiguration<ParentOnlyEntity>
                {
                    public void Configure(EntityTypeBuilder<ParentOnlyEntity> builder)
                    {
                        var cc = new SqlCheckConstraintGenerator(SqlDialect.PostgreSql, SqlNamingConvention.LowerSnakeCase, false);
                        builder.ToTable(t => t.HasCheckConstraint("ck_parent", cc.In(nameof(ParentOnlyEntity.Code), [ParentOnlyEntity.Active.ToString()])));
                    }
                }
                """);

            var results = EfCoreConfigTranslator.TranslateDirectory(appDir, outputDirectory: null, dryRun: true, cancellationToken: TestContext.Current.CancellationToken);

            var translated = Assert.Single(results).TranslatedSource;
            Assert.Contains("expr.Column(x => x.Code).In([LocalEntity.Active])", translated);
            Assert.Contains("expr.Column(x => x.Code).In([ParentOnlyEntity.Active.ToString()])", translated);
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
    public void TranslateSource_StripsNullAndEmptyHasFilterOnIndexes()
    {
        const string source = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            public class SampleEntity
            {
                public long Id { get; set; }
                public string Code { get; set; } = string.Empty;
                public string Name { get; set; } = string.Empty;
            }

            public class SampleEntityConfig : IEntityTypeConfiguration<SampleEntity>
            {
                public void Configure(EntityTypeBuilder<SampleEntity> builder)
                {
                    builder.HasIndex(x => x.Code)
                        .IsUnique()
                        .HasDatabaseName("UQ_SAMPLE_CODE")
                        .HasFilter(null);

                    builder.HasIndex(x => x.Name)
                        .HasFilter(default(string))
                        .IsUnique();

                    builder.HasIndex(x => new { x.Code, x.Name })
                        .HasFilter("");

                    var idx = builder.HasIndex(x => x.Code);
                    idx.HasFilter(null);
                }
            }
            """;

        var result = EfCoreConfigTranslator.TranslateSource(source, "SampleEntityConfig.cs");

        Assert.NotNull(result);
        Assert.DoesNotContain("HasFilter", result.TranslatedSource);
        Assert.DoesNotContain("idx;", result.TranslatedSource);
        Assert.Contains(""".HasDatabaseName("UQ_SAMPLE_CODE");""", result.TranslatedSource);
        Assert.Contains("builder.HasIndex(x => x.Name)", result.TranslatedSource);
        Assert.Contains(".IsUnique();", result.TranslatedSource);
        Assert.Contains("builder.HasIndex(x => new { x.Code, x.Name });", result.TranslatedSource);
    }

    [Fact]
    public void WorkspaceEntityPropertyIndex_DiscoversRecordClassAndRecordStructEntities()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sp-prop-idx-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(
                Path.Combine(tempDir, "Records.cs"),
                """
                namespace Demo.Domain;

                public sealed record class InvoiceRecord(long Id, string? ReferenceCode)
                {
                    public decimal TotalAmount { get; init; }
                }

                public readonly record struct MoneyKey(string CurrencyCode, int Scale);
                """);

            var index = WorkspaceEntityPropertyIndex.Build(
                tempDir,
                Path.Combine(tempDir, "out"),
                ["InvoiceRecord", "MoneyKey"],
                cancellationToken: TestContext.Current.CancellationToken);

            Assert.NotNull(index);
            Assert.Equal("long", index[("InvoiceRecord", "Id")]);
            Assert.Equal("string", index[("InvoiceRecord", "ReferenceCode")]);
            Assert.Equal("decimal", index[("InvoiceRecord", "TotalAmount")]);
            Assert.Equal("string", index[("MoneyKey", "CurrencyCode")]);
            Assert.Equal("int", index[("MoneyKey", "Scale")]);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void TranslateSource_EmitsExplicitIndexForUncoveredManyToOneFk_AndSeparatesStatementsWithBlankLines()
    {
        const string source = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            public class Order
            {
                public long TenantId { get; set; }
                public long Id { get; set; }
                public long CustomerId { get; set; }
                public long? ReviewerId { get; set; }
                public long ProfileId { get; set; }
                public Customer Customer { get; set; } = null!;
                public Tenant Tenant { get; set; } = null!;
                public User? Reviewer { get; set; }
                public OrderProfile Profile { get; set; } = null!;
            }

            public class OrderConfig : IEntityTypeConfiguration<Order>
            {
                public void Configure(EntityTypeBuilder<Order> builder)
                {
                    builder.HasKey(x => new { x.TenantId, x.Id });
                    builder.HasIndex(x => x.ReviewerId).HasFilter("reviewer_id IS NOT NULL");
                    builder.HasOne(x => x.Customer)
                        .WithMany()
                        .HasForeignKey(x => x.CustomerId)
                        .OnDelete(DeleteBehavior.Restrict);
                    builder.HasOne(x => x.Tenant)
                        .WithMany()
                        .HasForeignKey(x => x.TenantId);
                    builder.HasOne(x => x.Reviewer)
                        .WithMany()
                        .HasForeignKey(x => x.ReviewerId);
                    builder.HasOne(x => x.Profile)
                        .WithOne()
                        .HasForeignKey<Order>(x => x.ProfileId);
                }
            }
            """;

        var result = EfCoreConfigTranslator.TranslateSource(source, "OrderConfig.cs");

        Assert.NotNull(result);
        var normalized = result.TranslatedSource.Replace("\r\n", "\n");

        // Uncovered N:1 FK gets explicit HasIndex separated by a blank line
        Assert.Contains(
            ".OnDelete(DbReferentialAction.Restrict);\n\n        builder.HasIndex(x => x.CustomerId);",
            normalized);

        // Filtered HasIndex does NOT suppress the full N:1 FK index
        Assert.Contains("builder.HasIndex(x => x.ReviewerId);", normalized);

        // N:1 FK covered by leading PK column does NOT get a duplicate index
        Assert.DoesNotContain("builder.HasIndex(x => x.TenantId);", normalized);

        // 1:1 FK (WithOne) does NOT emit an extra HasIndex (SchemaFinalizer auto-creates uq_...)
        Assert.DoesNotContain("builder.HasIndex(x => x.ProfileId);", normalized);

        // Adjacent semicolon statements get a single blank line without doubling
        Assert.Contains("builder.HasKey(x => new { x.TenantId, x.Id });\n\n        builder.HasIndex(x => x.ReviewerId)", normalized);
        Assert.DoesNotContain("\n\n\n", normalized);
    }

    [Fact]
    public void TranslateSource_HasFilterAddsPostgresUsing_AndStrippedNullFilterDoesNot()
    {
        const string withRealFilter = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            namespace App.Configs;

            public class UserConfig : IEntityTypeConfiguration<User>
            {
                public void Configure(EntityTypeBuilder<User> builder)
                {
                    builder.HasIndex(x => x.Email).IsUnique().HasFilter("is_deleted = false");
                }
            }
            """;

        const string withNullFilter = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            namespace App.Configs;

            public class RoleConfig : IEntityTypeConfiguration<Role>
            {
                public void Configure(EntityTypeBuilder<Role> builder)
                {
                    builder.HasIndex(x => x.Code).IsUnique().HasFilter(null);
                }
            }
            """;

        var realResult = EfCoreConfigTranslator.TranslateSource(withRealFilter, "UserConfig.cs", addEntityConfigurationAttribute: true);
        Assert.NotNull(realResult);
        Assert.Contains("using SharpPersistence.Migrator.PostgreSql;", realResult.TranslatedSource);
        Assert.Contains(""".HasFilter("is_deleted = false")""", realResult.TranslatedSource);

        var nullResult = EfCoreConfigTranslator.TranslateSource(withNullFilter, "RoleConfig.cs", addEntityConfigurationAttribute: true);
        Assert.NotNull(nullResult);
        Assert.DoesNotContain("using SharpPersistence.Migrator.PostgreSql;", nullResult.TranslatedSource);
        Assert.DoesNotContain(".HasFilter(", nullResult.TranslatedSource);
    }

    [Fact]
    public void TranslateSource_OneToOneFkAlreadyCoveredByPrimaryKeyOrUniqueIndex_SkipsDuplicateHasUniqueIndex()
    {
        const string source = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            namespace App.Configs;

            public class ProfileConfig : IEntityTypeConfiguration<Profile>
            {
                public void Configure(EntityTypeBuilder<Profile> builder)
                {
                    builder.HasKey(x => x.UserId);
                    builder.HasOne<User>().WithOne().HasForeignKey<Profile>(x => x.UserId);

                    builder.HasIndex(x => x.BadgeId).IsUnique();
                    builder.HasOne<Badge>().WithOne().HasForeignKey<Profile>(x => x.BadgeId);

                    builder.HasOne<Wallet>().WithOne().HasForeignKey<Profile>(x => x.WalletId);
                }
            }
            """;

        var result = EfCoreConfigTranslator.TranslateSource(source, "ProfileConfig.cs", addEntityConfigurationAttribute: true);
        Assert.NotNull(result);

        var code = result.TranslatedSource;
        Assert.Contains("builder.HasForeignKey(x => x.UserId)", code);
        Assert.Contains("builder.HasForeignKey(x => x.BadgeId)", code);
        Assert.Contains("builder.HasForeignKey(x => x.WalletId)", code);

        // Only WalletId should emit .HasUniqueIndex() (UserId is PK, BadgeId already has unique HasIndex)
        var occurrences = code.Split(".HasUniqueIndex()", StringSplitOptions.None).Length - 1;
        Assert.Equal(1, occurrences);
    }

    [Fact]
    public void TranslateSource_PreservesLeadingTriviaFromRemovedEfCoreUsing()
    {
        const string source = """
            // Copyright (c) Contoso
            #nullable enable
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;
            using MyApp.Domain;

            namespace MyApp.Infrastructure;

            public sealed class OrderConfig : IEntityTypeConfiguration<Order>
            {
                public void Configure(EntityTypeBuilder<Order> builder)
                {
                    builder.ToTable("orders");
                    builder.HasKey(x => x.Id);
                }
            }
            """;

        var result = EfCoreConfigTranslator.TranslateSource(source, "OrderConfig.cs");
        Assert.NotNull(result);

        var code = result.TranslatedSource;
        Assert.Contains("// Copyright (c) Contoso", code);
        Assert.Contains("#nullable enable", code);
        Assert.True(
            code.IndexOf("#nullable enable", StringComparison.Ordinal) <
            code.IndexOf("using MyApp.Domain;", StringComparison.Ordinal));
    }
}
