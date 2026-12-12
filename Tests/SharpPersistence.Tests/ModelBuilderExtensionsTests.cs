using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SharpPersistence.Abstractions.Attributes;
using SharpPersistence.EfCore;
using Shouldly;

namespace SharpPersistence.Tests;

public class ModelBuilderExtensionsTests
{
    public sealed class ScannedVisibleEntity
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    public sealed class ScannedHiddenEntity
    {
        public int Id { get; set; }
        public string Secret { get; set; } = string.Empty;
    }

    public sealed class ScannedVisibleEntityConfiguration : IEntityTypeConfiguration<ScannedVisibleEntity>
    {
        public void Configure(EntityTypeBuilder<ScannedVisibleEntity> builder)
        {
            builder.ToTable("scanned_visible_entities");
            builder.HasKey(x => x.Id);
        }
    }

    [HideFromDbContextAssemblyScan]
    public sealed class ScannedHiddenEntityConfiguration : IEntityTypeConfiguration<ScannedHiddenEntity>
    {
        public void Configure(EntityTypeBuilder<ScannedHiddenEntity> builder)
        {
            builder.ToTable("scanned_hidden_entities");
            builder.HasKey(x => x.Id);
        }
    }

    private sealed class ScanTestDbContext(
        DbContextOptions<ScanTestDbContext> options,
        Action<ModelBuilder> configure) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => configure(modelBuilder);
    }

    private static ScanTestDbContext CreateContext(Action<ModelBuilder> configure)
    {
        var options = new DbContextOptionsBuilder<ScanTestDbContext>()
            .UseSqlite("DataSource=:memory:")
            .EnableServiceProviderCaching(false)
            .Options;
        return new ScanTestDbContext(options, configure);
    }

    [Fact]
    public void ApplyScannedConfigurationsFromAssembly_SkipsHiddenConfigurations()
    {
        using var ctx = CreateContext(mb =>
            mb.ApplyScannedConfigurationsFromAssembly(typeof(ModelBuilderExtensionsTests).Assembly));

        var visible = ctx.Model.FindEntityType(typeof(ScannedVisibleEntity));
        visible.ShouldNotBeNull();
        visible.GetTableName().ShouldBe("scanned_visible_entities");

        ctx.Model.FindEntityType(typeof(ScannedHiddenEntity)).ShouldBeNull();
    }

    [Fact]
    public void ApplyScannedConfigurationsFromAssemblies_ComposesPredicateAndStillSkipsHidden()
    {
        using var ctx = CreateContext(mb =>
            mb.ApplyScannedConfigurationsFromAssemblies(
                [typeof(ModelBuilderExtensionsTests).Assembly],
                type => type == typeof(ScannedVisibleEntityConfiguration)
                        || type == typeof(ScannedHiddenEntityConfiguration)));

        ctx.Model.FindEntityType(typeof(ScannedVisibleEntity)).ShouldNotBeNull();
        ctx.Model.FindEntityType(typeof(ScannedHiddenEntity)).ShouldBeNull();

        using var excludedCtx = CreateContext(mb =>
            mb.ApplyScannedConfigurationsFromAssemblies(
                [typeof(ModelBuilderExtensionsTests).Assembly],
                _ => false));

        excludedCtx.Model.FindEntityType(typeof(ScannedVisibleEntity)).ShouldBeNull();
        excludedCtx.Model.FindEntityType(typeof(ScannedHiddenEntity)).ShouldBeNull();
    }

    [Fact]
    public void ApplyScannedConfigurationsFromAssemblies_ParamsOverload_AppliesVisibleOnly()
    {
        using var ctx = CreateContext(mb =>
            mb.ApplyScannedConfigurationsFromAssemblies(typeof(ModelBuilderExtensionsTests).Assembly));

        ctx.Model.FindEntityType(typeof(ScannedVisibleEntity)).ShouldNotBeNull();
        ctx.Model.FindEntityType(typeof(ScannedHiddenEntity)).ShouldBeNull();
    }

    [Fact]
    public void ApplyScannedConfigurations_NullArguments_ThrowArgumentNullException()
    {
        var modelBuilder = new ModelBuilder();
        var assembly = typeof(ModelBuilderExtensionsTests).Assembly;

        Should.Throw<ArgumentNullException>(() =>
            ModelBuilderExtensions.ApplyScannedConfigurationsFromAssembly(null!, assembly));
        Should.Throw<ArgumentNullException>(() =>
            modelBuilder.ApplyScannedConfigurationsFromAssembly(null!));
        Should.Throw<ArgumentNullException>(() =>
            ModelBuilderExtensions.ApplyScannedConfigurationsFromAssemblies(null!, [assembly]));
        Should.Throw<ArgumentNullException>(() =>
            modelBuilder.ApplyScannedConfigurationsFromAssemblies((IEnumerable<Assembly>)null!));
        Should.Throw<ArgumentNullException>(() =>
            modelBuilder.ApplyScannedConfigurationsFromAssemblies([assembly, null!]));
    }
}
