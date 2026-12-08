using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Configuration;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.PostgreSql;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Tests;

public sealed class EntityProvenanceAnalyzerTests
{
    private interface ISoftDeletable
    {
        bool IsSoftDeleted { get; set; }
    }

    private sealed class ProvenanceToken : ISoftDeletable
    {
        public long Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string TokenHash { get; set; } = string.Empty;
        public bool IsSoftDeleted { get; set; }
        public DateTime CreatedAtUtc { get; set; }
    }

    private sealed class ProvenanceTokenConfig : IEntityConfiguration<ProvenanceToken>
    {
        public void Configure(EntityBuilder<ProvenanceToken> builder)
        {
            builder.Property(x => x.TokenHash)
                .HasMaxLength(128)
                .HasComment("SHA-256 hash");

            builder.HasIndex(x => x.TokenHash)
                .IsUnique()
                .HasDatabaseName("ix_provenance_tokens_token_hash");

            builder.HasCheckConstraint(
                "ck_provenance_tokens_name",
                expr => expr.Column(x => x.Name).IsNotNull());
        }
    }

    private sealed class ProvenanceRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder builder)
        {
            builder.HasDefaultSchema("auth");
            builder.Map<ProvenanceToken, ProvenanceTokenConfig>();
        }
    }

    [Fact]
    public void Analyze_TracksLayeredColumnFacetOverridesAndSchemaObjects()
    {
        var registry = new ProvenanceRegistry();
        var optionsBuilder = new DbMigratorOptionsBuilder();
        optionsBuilder
            .UsePostgreSql(() => throw new NotSupportedException())
            .UseNamingConvention(SqlIdentifierCase.LowerSnakeCase)
            .PluralizeTableNames()
            .ConfigureProperties<string>(ModelCreationPhase.BeforeEntityConfigClass, c => c.HasMaxLength(255))
            .ConfigureProperties<DateTime>(ModelCreationPhase.BeforeEntityConfigClass, c => c.HasDefaultValueSql("NOW()"))
            .ConfigureEntities(ModelCreationPhase.AfterEntityConfigClass, e =>
            {
                if (typeof(ISoftDeletable).IsAssignableFrom(e.ClrType))
                {
                    e.Property("IsSoftDeleted").HasDefaultValue(false);
                    e.HasIndex(["IsSoftDeleted"]).HasDatabaseName("ix_provenance_tokens_soft_delete");
                }
            })
            .AddRegistry(registry);

        var options = optionsBuilder.Build();
        var report = EntityProvenanceAnalyzer.Analyze(
            registry,
            typeof(ProvenanceToken),
            typeof(ProvenanceTokenConfig),
            options);

        Assert.Equal("ProvenanceTokenConfig", report.ConfigClassName);
        Assert.Equal("Default (lower_snake_case, pluralized)", report.TableNameSource);
        Assert.NotNull(report.PrimaryKey);
        Assert.Equal("Default ('Id' convention)", report.PrimaryKey!.SetBy);

        var tokenHash = Assert.Single(report.Columns, c => c.PropertyName == nameof(ProvenanceToken.TokenHash));
        Assert.Equal("Entity Config: ProvenanceTokenConfig", tokenHash.SetBy);
        Assert.Contains("Global: ConfigureProperties<string>", tokenHash.LayerChain);
        Assert.Contains("Entity Config: ProvenanceTokenConfig", tokenHash.LayerChain);

        var maxLenFacet = Assert.Single(tokenHash.Facets, f => f.Facet == "Max Length");
        Assert.Equal("128", maxLenFacet.EffectiveValue);
        Assert.Equal("Entity Config: ProvenanceTokenConfig", maxLenFacet.SetBy);
        Assert.Equal("255 (Global: ConfigureProperties<string>)", maxLenFacet.Overrode);

        var softDel = Assert.Single(report.Columns, c => c.PropertyName == nameof(ProvenanceToken.IsSoftDeleted));
        Assert.Equal("Global: ConfigureEntities (After Config Class)", softDel.SetBy);

        var tokenIx = Assert.Single(report.Indexes, i => i.Name == "ix_provenance_tokens_token_hash");
        Assert.Equal("Entity Config: ProvenanceTokenConfig", tokenIx.SetBy);

        var softDelIx = Assert.Single(report.Indexes, i => i.Name == "ix_provenance_tokens_soft_delete");
        Assert.Equal("Global: ConfigureEntities (After Config Class)", softDelIx.SetBy);

        var check = Assert.Single(report.CheckConstraints, c => c.Name == "ck_provenance_tokens_name");
        Assert.Equal("Entity Config: ProvenanceTokenConfig", check.SetBy);
    }

    private sealed class OwnedAddress
    {
        public string City { get; set; } = string.Empty;
    }

    private sealed class ProvenanceCustomer
    {
        public long Id { get; set; }
        public string ZebraCode { get; set; } = string.Empty;
        public string AlphaCode { get; set; } = string.Empty;
        public OwnedAddress Address { get; set; } = new();
    }

    private sealed class ProvenanceCustomerConfig : IEntityConfiguration<ProvenanceCustomer>
    {
        public void Configure(EntityBuilder<ProvenanceCustomer> builder)
        {
            // Registered out of alphabetical order ("ix_z_..." before "ix_a_...")
            builder.HasIndex(x => x.ZebraCode).HasDatabaseName("ix_z_customer_zebra");
            builder.OwnsOne(x => x.Address);
        }
    }

    private sealed class OwnedProvenanceRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder builder)
        {
            builder.HasDefaultSchema("sales");
            builder.Map<ProvenanceCustomer, ProvenanceCustomerConfig>();
        }
    }

    [Fact]
    public void Analyze_MatchesUnsortedIndexesAgainstSortedFinalizedTable_AndAppliesPropertyConventionsToOwnedColumns()
    {
        var registry = new OwnedProvenanceRegistry();
        var optionsBuilder = new DbMigratorOptionsBuilder();
        optionsBuilder
            .UsePostgreSql(() => throw new NotSupportedException())
            .UseNamingConvention(SqlIdentifierCase.LowerSnakeCase)
            .ConfigureProperties<string>(ModelCreationPhase.BeforeEntityConfigClass, c => c.HasMaxLength(200))
            .ConfigureEntities(ModelCreationPhase.AfterEntityConfigClass, e =>
            {
                if (e.ClrType == typeof(ProvenanceCustomer))
                {
                    e.HasIndex(["AlphaCode"]).HasDatabaseName("ix_a_customer_alpha");
                }
            })
            .AddRegistry(registry);

        var options = optionsBuilder.Build();
        var finalizedModel = SchemaScanner.ScanRegistry(registry, options);
        var finalizedTable = Assert.Single(finalizedModel.Tables);

        // Confirm SchemaFinalizer sorted indexes alphabetically (ix_a before ix_z)
        Assert.Equal("ix_a_customer_alpha", finalizedTable.Indexes[0].Name);
        Assert.Equal("ix_z_customer_zebra", finalizedTable.Indexes[1].Name);

        var report = EntityProvenanceAnalyzer.Analyze(
            registry,
            typeof(ProvenanceCustomer),
            typeof(ProvenanceCustomerConfig),
            options,
            finalizedTable);

        var alphaIx = Assert.Single(report.Indexes, i => i.Name == "ix_a_customer_alpha");
        Assert.Equal("Global: ConfigureEntities (After Config Class)", alphaIx.SetBy);

        var zebraIx = Assert.Single(report.Indexes, i => i.Name == "ix_z_customer_zebra");
        Assert.Equal("Entity Config: ProvenanceCustomerConfig", zebraIx.SetBy);

        var cityCol = Assert.Single(report.Columns, c => c.PropertyName == "Address.City");
        var maxLen = Assert.Single(cityCol.Facets, f => f.Facet == "Max Length");
        Assert.Equal("200", maxLen.EffectiveValue);
        Assert.Equal("Global: ConfigureProperties<string>", maxLen.SetBy);
    }
}
