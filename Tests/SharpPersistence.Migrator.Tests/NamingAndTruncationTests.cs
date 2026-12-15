using System.Text;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Diffing;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Tests;

public sealed class NamingAndTruncationTests
{
    [Theory]
    [InlineData("UserProfile", SqlIdentifierCase.LowerSnakeCase, "user_profile")]
    [InlineData("UserProfile", SqlIdentifierCase.UpperSnakeCase, "USER_PROFILE")]
    [InlineData("user_profile", SqlIdentifierCase.PascalCase, "UserProfile")]
    [InlineData("UserProfile", SqlIdentifierCase.CamelCase, "userProfile")]
    [InlineData("UserProfile", SqlIdentifierCase.LowerCase, "userprofile")]
    [InlineData("UserProfile", SqlIdentifierCase.UpperCase, "USERPROFILE")]
    public void Format_RespectsConvention(string input, SqlIdentifierCase convention, string expected)
    {
        Assert.Equal(expected, NamingFormatter.Format(input, convention));
    }

    [Fact]
    public void TruncateIdentifier_Postgres_CapsAt63BytesDeterministically()
    {
        var longName = "fk_very_long_order_line_items_table_customer_shipping_address_identifier";
        var truncated1 = NamingFormatter.TruncateIdentifier(longName, SqlDialect.PostgreSql);
        var truncated2 = NamingFormatter.TruncateIdentifier(longName, SqlDialect.PostgreSql);

        Assert.Equal(truncated1, truncated2);
        Assert.True(Encoding.UTF8.GetByteCount(truncated1) <= 63);
        Assert.Matches("_[0-9a-f]{8}$", truncated1);
    }

    [Fact]
    public void TruncateIdentifier_Oracle_CapsAt128BytesDeterministically()
    {
        var longName = new string('A', 150);
        var truncated = NamingFormatter.TruncateIdentifier(longName, SqlDialect.Oracle);

        Assert.True(Encoding.UTF8.GetByteCount(truncated) <= 128);
        Assert.Matches("_[0-9a-f]{8}$", truncated);
    }

    [Fact]
    public void TruncateIdentifier_ShortName_Unchanged()
    {
        const string name = "pk_users";
        Assert.Equal(name, NamingFormatter.TruncateIdentifier(name, SqlDialect.PostgreSql));
        Assert.Equal(name, NamingFormatter.TruncateIdentifier(name, SqlDialect.Oracle));
    }

    private sealed class OrderCategory
    {
        public int Id { get; set; }
        public string DisplayName { get; set; } = string.Empty;
    }

    private sealed class ExplicitNameItem
    {
        public int Id { get; set; }
    }

    private sealed class PluralNamingRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Map<OrderCategory>();
            registry.Entity<ExplicitNameItem>(e => e.ToTable("custom_singular"));
        }
    }

    [Fact]
    public void UseNamingConvention_And_PluralizeTableNames_ApplyGloballyWithoutOverridingExplicitToTable()
    {
        var builder = new DbMigratorOptionsBuilder();
        builder.UsePostgreSql();
        builder.UseNamingConvention(SqlIdentifierCase.LowerSnakeCase)
            .PluralizeTableNames();

        var options = builder.Build();
        var reg = new PluralNamingRegistry();
        var schema = SchemaScanner.ScanRegistry(
            reg,
            options.Dialect,
            options.IdentifierCase,
            [reg],
            pluralizeTableNames: options.PluralizeTableNames);

        var catTable = schema.Tables.Single(t => t.EntityName.EndsWith(nameof(OrderCategory), StringComparison.Ordinal));
        Assert.Equal("order_categories", catTable.TableName);
        Assert.Contains(catTable.Columns, c => c.ColumnName == "display_name");

        var explicitTable = schema.Tables.Single(t => t.EntityName.EndsWith(nameof(ExplicitNameItem), StringComparison.Ordinal));
        Assert.Equal("custom_singular", explicitTable.TableName);
    }

    private sealed class LongRenameEntity
    {
        public int Id { get; set; }
        public string Value { get; set; } = string.Empty;
    }

    private sealed class LongRenameV1Config : IEntityConfiguration<LongRenameEntity>
    {
        public const string LongOldTable = "enterprise_customer_billing_subscription_adjustment_audit_ledger_entries_v1";
        public const string LongOldColumn = "enterprise_customer_billing_subscription_adjustment_audit_description_text_v1";

        public void Configure(EntityBuilder<LongRenameEntity> builder)
        {
            builder.ToTable(LongOldTable);
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Value).HasColumnName(LongOldColumn);
        }
    }

    private sealed class LongRenameV2Config : IEntityConfiguration<LongRenameEntity>
    {
        public void Configure(EntityBuilder<LongRenameEntity> builder)
        {
            builder.ToTable("billing_ledger_entries")
                .HasPreviousTableName(LongRenameV1Config.LongOldTable);
            builder.HasKey(x => x.Id);
            builder.Property(x => x.Value)
                .HasColumnName("audit_description")
                .HasPreviousColumnName(LongRenameV1Config.LongOldColumn);
        }
    }

    private sealed class LongRenameV1Registry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry) =>
            registry.Map<LongRenameEntity, LongRenameV1Config>();
    }

    private sealed class LongRenameV2Registry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry) =>
            registry.Map<LongRenameEntity, LongRenameV2Config>();
    }

    [Fact]
    public void SchemaFinalizer_TruncatesPreviousTableAndColumnNames_SoLongRenamesEmitRenameInsteadOfDropCreate()
    {
        var reg1 = new LongRenameV1Registry();
        var reg2 = new LongRenameV2Registry();

        var v1Model = SchemaScanner.ScanRegistry(reg1, SqlDialect.PostgreSql, SqlIdentifierCase.LowerSnakeCase, [reg1]);
        var v2Model = SchemaScanner.ScanRegistry(reg2, SqlDialect.PostgreSql, SqlIdentifierCase.LowerSnakeCase, [reg2]);

        var expectedTruncatedTable = NamingFormatter.TruncateIdentifier(LongRenameV1Config.LongOldTable, SqlDialect.PostgreSql);
        var expectedTruncatedCol = NamingFormatter.TruncateIdentifier(LongRenameV1Config.LongOldColumn, SqlDialect.PostgreSql);

        var v2Table = Assert.Single(v2Model.Tables);
        Assert.Equal(expectedTruncatedTable, v2Table.PreviousTableName);
        Assert.Equal(expectedTruncatedCol, v2Table.Columns.Single(c => c.PropertyName == nameof(LongRenameEntity.Value)).PreviousColumnName);

        var v1Diff = StandaloneSchemaDiffer.GenerateDiff(v1Model, null, SqlDialect.PostgreSql, interactiveRenamePrompt: false);
        var v2Diff = StandaloneSchemaDiffer.GenerateDiff(v2Model, v1Diff.UpdatedSnapshotJson, SqlDialect.PostgreSql, interactiveRenamePrompt: false);

        Assert.Contains($"RENAME TO \"billing_ledger_entries\"", v2Diff.SqlScript);
        Assert.Contains($"RENAME COLUMN \"{expectedTruncatedCol}\" TO \"audit_description\"", v2Diff.SqlScript);
        Assert.DoesNotContain("DROP TABLE", v2Diff.SqlScript);
        Assert.DoesNotContain("DROP COLUMN", v2Diff.SqlScript);
    }
}
