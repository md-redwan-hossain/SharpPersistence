using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.EntityFrameworkCore;
using SharpPersistence.Abstractions.Attributes;
using SharpPersistence.Abstractions.Generators;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.EfCore;
using SharpPersistence.Migrator.EfCore.Attributes;
using SharpPersistence.Migrator.EfCore.PostgreSql;
using SharpPersistence.Migrator.Generators;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Tests;

public sealed class DbContextBindingGeneratorTests
{
    private static readonly MetadataReference[] BaseReferences = BuildBaseReferences();

    private static MetadataReference[] BuildBaseReferences()
    {
        var trustedAssemblies = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))?
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries) ?? [];

        var refs = new List<MetadataReference>();
        foreach (var path in trustedAssemblies)
        {
            var fileName = Path.GetFileName(path);
            if (fileName.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("netstandard.dll", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("mscorlib.dll", StringComparison.OrdinalIgnoreCase))
            {
                refs.Add(MetadataReference.CreateFromFile(path));
            }
        }

        refs.Add(MetadataReference.CreateFromFile(typeof(IEntityGroup).Assembly.Location));
        refs.Add(MetadataReference.CreateFromFile(typeof(IEntityRegistry).Assembly.Location));
        refs.Add(MetadataReference.CreateFromFile(typeof(BindEntityRegistryAttribute<>).Assembly.Location));
        refs.Add(MetadataReference.CreateFromFile(typeof(DbContext).Assembly.Location));
        return [.. refs];
    }

    private static readonly MetadataReference PostgresBridgeReference =
        MetadataReference.CreateFromFile(typeof(PostgresEfCoreModelBridgeExtensions).Assembly.Location);

    private static (CSharpCompilation OutputCompilation, ImmutableArray<Diagnostic> Diagnostics, GeneratorDriverRunResult RunResult)
        RunGenerators(
            string assemblyName,
            string source,
            IEnumerable<MetadataReference>? extraRefs = null,
            bool includePostgresBridge = true)
    {
        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
        var implicitUsings = CSharpSyntaxTree.ParseText("global using System;", parseOptions);
        var tree = CSharpSyntaxTree.ParseText(source, parseOptions);
        IEnumerable<MetadataReference> refs = includePostgresBridge
            ? BaseReferences.Append(PostgresBridgeReference)
            : BaseReferences;
        if (extraRefs is not null)
        {
            refs = refs.Concat(extraRefs);
        }

        var compilation = CSharpCompilation.Create(
            assemblyName,
            [implicitUsings, tree],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        IIncrementalGenerator[] generators =
        [
            new EntityIndexGenerator(),
            new EntityRegistryGenerator(),
            new DbContextBindingGenerator()
        ];

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: generators.Select(GeneratorExtensions.AsSourceGenerator),
            parseOptions: parseOptions);

        driver = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out var outputCompilation,
            out var diagnostics,
            TestContext.Current.CancellationToken);

        return ((CSharpCompilation)outputCompilation, diagnostics, driver.GetRunResult());
    }

    [Fact]
    public void BindEntityRegistry_GeneratesDbSetsQueryablesCtorAndScopedOnModelCreating()
    {
        const string source = """
            using Microsoft.EntityFrameworkCore;
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;
            using SharpPersistence.Migrator.EfCore.Attributes;

            namespace Billing;

            public readonly record struct BillingGroup : IEntityGroup;
            public readonly record struct LookupGroup : IEntityGroup;

            [Entity<BillingGroup>]
            public sealed class Invoice { public Guid Id { get; set; } }

            [Entity<BillingGroup>]
            public sealed class AuditLog { public Guid Id { get; set; } }

            [Entity<BillingGroup>]
            public sealed class OutboxMessage { public Guid Id { get; set; } }

            [Entity<BillingGroup>]
            public sealed class PortfolioProduct { public Guid Id { get; set; } }

            [Entity<BillingGroup>]
            public sealed class InventoryCategory { public Guid Id { get; set; } }

            [Entity<BillingGroup>(ReadOnly = true)]
            public sealed class RefUser { public Guid Id { get; set; } }

            [Entity<LookupGroup>]
            public sealed class FinancialCurrency { public Guid Id { get; set; } }

            [EntityRegistry<BillingGroup>]
            public sealed partial class BillingRegistry : IEntityRegistry
            {
                public void Configure(IEntityRegistryBuilder registry) { }
            }

            [EntityRegistry<LookupGroup>]
            public sealed partial class LookupRegistry : IEntityRegistry
            {
                public void Configure(IEntityRegistryBuilder registry) { }
            }

            [BindEntityRegistry<BillingRegistry>]
            [BindEntityRegistry<LookupRegistry>(ReadOnly = true)]
            [EntityRegistryItem<AuditLog>(ReadOnly = true)]
            [EntityRegistryItem<InventoryCategory>(Pluralize = false)]
            [EntityRegistryItem<OutboxMessage>(Exclude = true)]
            public sealed partial class BillingDbContext : DbContext
            {
                public DbSet<PortfolioProduct> ProductPortfolios => Set<PortfolioProduct>();
            }
            """;

        var (outputComp, diags, runResult) = RunGenerators("Billing", source);

        Assert.Empty(diags);
        Assert.Empty(outputComp.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(d => d.Severity == DiagnosticSeverity.Error));

        var bindingTree = runResult.GeneratedTrees
            .Single(t => t.FilePath.EndsWith("Billing_BillingDbContext.DbContextBinding.g.cs", StringComparison.Ordinal));
        var generated = bindingTree.GetText(TestContext.Current.CancellationToken).ToString();

        // Generated single non-nullable constructor + scoped OnModelCreating + OnModelCreatingPartial
        Assert.Contains("public BillingDbContext(", generated);
        Assert.Contains("using SharpPersistence.Migrator.EfCore.PostgreSql;", generated);
        Assert.Contains("private readonly global::SharpPersistence.Migrator.Models.DbMigratorModel ____dbModel;", generated);
        Assert.Contains("global::SharpPersistence.Migrator.Models.DbMigratorModel dbModel)", generated);
        Assert.Contains(": base(options)", generated);
        Assert.Contains("global::System.ArgumentNullException.ThrowIfNull(dbModel);", generated);
        Assert.DoesNotContain(": this(options)", generated);
        Assert.DoesNotContain("if (____dbModel is not null)", generated);
        Assert.Contains("modelBuilder.ApplyDatabaseModelForPostgreSql(____dbModel, ____boundEntityTypes);", generated);
        Assert.Contains("partial void OnModelCreatingPartial(global::Microsoft.EntityFrameworkCore.ModelBuilder modelBuilder);", generated);

        // DbSet vs IQueryable precedence
        Assert.Contains("public global::Microsoft.EntityFrameworkCore.DbSet<global::Billing.Invoice> Invoices => Set<global::Billing.Invoice>();", generated);
        Assert.Contains("public global::System.Linq.IQueryable<global::Billing.AuditLog> AuditLogs => Set<global::Billing.AuditLog>().AsNoTracking();", generated);
        Assert.Contains("public global::System.Linq.IQueryable<global::Billing.RefUser> RefUsers => Set<global::Billing.RefUser>().AsNoTracking();", generated);
        Assert.Contains("public global::System.Linq.IQueryable<global::Billing.FinancialCurrency> FinancialCurrencies => Set<global::Billing.FinancialCurrency>().AsNoTracking();", generated);

        // Pluralize = false override
        Assert.Contains("public global::Microsoft.EntityFrameworkCore.DbSet<global::Billing.InventoryCategory> InventoryCategory => Set<global::Billing.InventoryCategory>();", generated);

        // Exclude = true omitted completely
        Assert.DoesNotContain("OutboxMessage", generated);

        // Manual property skipped from duplicate generation, but still in _boundEntityTypes
        Assert.DoesNotContain("PortfolioProducts", generated);
        Assert.Contains("typeof(global::Billing.PortfolioProduct)", generated);
    }

    [Fact]
    public void CustomCtorWithSchemaField_SkipsCtorAndGeneratesOnModelCreating()
    {
        const string source = """
            using Microsoft.EntityFrameworkCore;
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;
            using SharpPersistence.Migrator.EfCore.Attributes;
            using SharpPersistence.Migrator.Models;

            namespace CustomCtorDemo;

            [Entity]
            public sealed class Order { public Guid Id { get; set; } }

            [EntityRegistry]
            public sealed partial class AppRegistry : IEntityRegistry
            {
                public void Configure(IEntityRegistryBuilder registry) { }
            }

            [BindEntityRegistry<AppRegistry>]
            public sealed partial class AppDbContext : DbContext
            {
                private readonly DbMigratorModel _mySchema;

                public AppDbContext(DbContextOptions<AppDbContext> options, DbMigratorModel schema, string tenant)
                    : base(options)
                {
                    _mySchema = schema;
                }
            }
            """;

        var (outputComp, diags, runResult) = RunGenerators("CustomCtorDemo", source);

        Assert.Empty(diags);
        Assert.Empty(outputComp.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(d => d.Severity == DiagnosticSeverity.Error));

        var bindingTree = runResult.GeneratedTrees
            .Single(t => t.FilePath.EndsWith(".DbContextBinding.g.cs", StringComparison.Ordinal));
        var generated = bindingTree.GetText(TestContext.Current.CancellationToken).ToString();

        Assert.DoesNotContain("public AppDbContext(", generated);
        Assert.Contains("modelBuilder.ApplyDatabaseModelForPostgreSql(_mySchema, ____boundEntityTypes);", generated);
        Assert.Contains("public global::Microsoft.EntityFrameworkCore.DbSet<global::CustomCtorDemo.Order> Orders => Set<global::CustomCtorDemo.Order>();", generated);
    }

    [Fact]
    public void Diagnostics_ReportsSpm008ThroughSpm013()
    {
        const string source = """
            using Microsoft.EntityFrameworkCore;
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;
            using SharpPersistence.Migrator.EfCore.Attributes;

            namespace DiagDbContext;

            [Entity]
            public sealed class Branch { public Guid Id { get; set; } }

            [Entity]
            public sealed class Order { public Guid Id { get; set; } }

            public sealed class UnboundEntity { public Guid Id { get; set; } }

            [EntityRegistry]
            public sealed partial class AppRegistry : IEntityRegistry
            {
                public void Configure(IEntityRegistryBuilder registry) { }
            }

            // SPM008: not sealed, not partial
            [BindEntityRegistry<AppRegistry>]
            public class BadDbContext : DbContext { }

            // SPM011: EntityRegistryItem without BindEntityRegistry
            [EntityRegistryItem<Order>(ReadOnly = true)]
            public sealed partial class OrphanItemDbContext : DbContext { }

            // SPM009 + SPM010 + SPM011 + SPM012 + SPM013
            [BindEntityRegistry<AppRegistry>]
            [BindEntityRegistry<AppRegistry>]
            [EntityRegistryItem<Branch>(Exclude = true, ReadOnly = true)]
            [EntityRegistryItem<Order>(ReadOnly = true)]
            [EntityRegistryItem<Order>(ReadOnly = false)]
            [EntityRegistryItem<UnboundEntity>(ReadOnly = true)]
            public sealed partial class MultiDiagDbContext(DbContextOptions<MultiDiagDbContext> options)
                : DbContext(options)
            {
                public int Branches => 1;

                protected override void OnModelCreating(ModelBuilder modelBuilder)
                {
                    base.OnModelCreating(modelBuilder);
                }
            }
            """;

        var (_, diags, _) = RunGenerators("DiagDbContext", source);
        var ids = diags.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);

        Assert.Contains("SPM008", ids);
        Assert.Contains("SPM009", ids);
        Assert.Contains("SPM010", ids);
        Assert.Contains("SPM011", ids);
        Assert.Contains("SPM012", ids);
        Assert.Contains("SPM013", ids);
    }

    [Entity(ReadOnly = true)]
    private sealed class ReadOnlyProjectionStub
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    private sealed class ReadOnlyStubRegistry : IEntityRegistry
    {
        public void Configure(IEntityRegistryBuilder registry)
        {
            registry.Map<ReadOnlyProjectionStub>();
        }
    }

    [Fact]
    public void EntityMarkerReadOnly_AutomaticallySetsExcludeFromMigrationsInSchemaScanner()
    {
        var model = SchemaScanner.ScanRegistries(
            SqlDialect.PostgreSql,
            SqlIdentifierCase.LowerSnakeCase,
            registries: new ReadOnlyStubRegistry());

        var table = Assert.Single(model.Tables);
        Assert.True(table.ExcludeFromMigrations);
    }

    [Fact]
    public void InheritedBaseDbContextWithOnModelCreating_DoesNotReportSpm013()
    {
        const string source = """
            using Microsoft.EntityFrameworkCore;
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;
            using SharpPersistence.Migrator.EfCore;
            using SharpPersistence.Migrator.EfCore.Attributes;
            using SharpPersistence.Migrator.EfCore.PostgreSql;
            using SharpPersistence.Migrator.Models;

            namespace BaseCtxDemo;

            [Entity]
            public sealed class Invoice { public Guid Id { get; set; } }

            [EntityRegistry]
            public sealed partial class BillingRegistry : IEntityRegistry
            {
                public void Configure(IEntityRegistryBuilder registry) { }
            }

            public abstract class AppBaseDbContext<TContext>(DbContextOptions<TContext> options, DbMigratorModel schema)
                : DbContext(options) where TContext : DbContext
            {
                protected override void OnModelCreating(ModelBuilder modelBuilder)
                {
                    base.OnModelCreating(modelBuilder);
                    modelBuilder.ApplyDatabaseModelForPostgreSql(schema);
                }
            }

            [BindEntityRegistry<BillingRegistry>]
            public sealed partial class BillingDbContext(DbContextOptions<BillingDbContext> options, DbMigratorModel schema)
                : AppBaseDbContext<BillingDbContext>(options, schema);
            """;

        var (outputComp, diags, _) = RunGenerators("BaseCtxDemo", source);

        Assert.Empty(diags);
        Assert.Empty(outputComp.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(d => d.Severity == DiagnosticSeverity.Error));
    }

    [Fact]
    public void MissingProviderBridge_ReportsSpm017()
    {
        const string source = """
            using Microsoft.EntityFrameworkCore;
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;
            using SharpPersistence.Migrator.EfCore.Attributes;

            namespace MissingBridgeDemo;

            [Entity]
            public sealed class Order { public Guid Id { get; set; } }

            [EntityRegistry]
            public sealed partial class AppRegistry : IEntityRegistry
            {
                public void Configure(IEntityRegistryBuilder registry) { }
            }

            [BindEntityRegistry<AppRegistry>]
            public sealed partial class AppDbContext : DbContext;
            """;

        var (_, diags, _) = RunGenerators("MissingBridgeDemo", source, includePostgresBridge: false);
        Assert.Contains(diags, d => d.Id == "SPM017");
    }

    [Fact]
    public void OracleProviderBridgeReferenced_GeneratesApplyDatabaseModelForOracle()
    {
        const string source = """
            using Microsoft.EntityFrameworkCore;
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;
            using SharpPersistence.Migrator.EfCore.Attributes;
            using SharpPersistence.Migrator.Models;

            namespace SharpPersistence.Migrator.EfCore.Oracle
            {
                public static class OracleEfCoreModelBridgeExtensions
                {
                    public static void ApplyDatabaseModelForOracle(
                        this ModelBuilder modelBuilder,
                        DbMigratorModel schema,
                        System.Collections.Generic.IEnumerable<System.Type>? includedEntityTypes = null) { }
                }
            }

            namespace OracleBridgeDemo
            {
                [Entity]
                public sealed class Order { public Guid Id { get; set; } }

                [EntityRegistry]
                public sealed partial class AppRegistry : IEntityRegistry
                {
                    public void Configure(IEntityRegistryBuilder registry) { }
                }

                [BindEntityRegistry<AppRegistry>]
                public sealed partial class AppDbContext : DbContext;
            }
            """;

        var (outputComp, diags, runResult) = RunGenerators("OracleBridgeDemo", source, includePostgresBridge: false);

        Assert.Empty(diags);
        Assert.Empty(outputComp.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(d => d.Severity == DiagnosticSeverity.Error));

        var bindingTree = runResult.GeneratedTrees
            .Single(t => t.FilePath.EndsWith("OracleBridgeDemo_AppDbContext.DbContextBinding.g.cs", StringComparison.Ordinal));
        var generated = bindingTree.GetText(TestContext.Current.CancellationToken).ToString();

        Assert.Contains("using SharpPersistence.Migrator.EfCore.Oracle;", generated);
        Assert.Contains("modelBuilder.ApplyDatabaseModelForOracle(____dbModel, ____boundEntityTypes);", generated);
    }

    [Fact]
    public void BothProviderBridgesReferenced_ReportsSpm017()
    {
        const string source = """
            using Microsoft.EntityFrameworkCore;
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;
            using SharpPersistence.Migrator.EfCore.Attributes;
            using SharpPersistence.Migrator.Models;

            namespace SharpPersistence.Migrator.EfCore.Oracle
            {
                public static class OracleEfCoreModelBridgeExtensions
                {
                    public static void ApplyDatabaseModelForOracle(
                        this ModelBuilder modelBuilder,
                        DbMigratorModel schema,
                        System.Collections.Generic.IEnumerable<System.Type>? includedEntityTypes = null) { }
                }
            }

            namespace BothBridgesDemo
            {
                [Entity]
                public sealed class Order { public Guid Id { get; set; } }

                [EntityRegistry]
                public sealed partial class AppRegistry : IEntityRegistry
                {
                    public void Configure(IEntityRegistryBuilder registry) { }
                }

                [BindEntityRegistry<AppRegistry>]
                public sealed partial class AppDbContext : DbContext;
            }
            """;

        var (_, diags, _) = RunGenerators("BothBridgesDemo", source, includePostgresBridge: true);
        Assert.Contains(diags, d => d.Id == "SPM017");
    }

    [Fact]
    public void KeywordIdentifiers_InheritedBaseOnModelCreating_AndInheritedDbSet_CompileWithoutErrors()
    {
        const string source = """
            using Microsoft.EntityFrameworkCore;
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;
            using SharpPersistence.Migrator.EfCore.Attributes;
            using SharpPersistence.Migrator.EfCore.PostgreSql;
            using SharpPersistence.Migrator.Models;

            namespace MyApp.@event
            {
                [Entity]
                public sealed class @in { public long Id { get; set; } }

                [Entity]
                public sealed class Invoice { public long Id { get; set; } }

                [EntityRegistry]
                public sealed partial class @default : IEntityRegistry
                {
                    public void Configure(IEntityRegistryBuilder registry) { }
                }

                public abstract class BaseAppDbContext : DbContext
                {
                    private readonly DbMigratorModel _schema;

                    protected BaseAppDbContext(DbContextOptions options, DbMigratorModel schema)
                        : base(options)
                    {
                        _schema = schema;
                    }

                    public DbSet<Invoice> Invoices => Set<Invoice>();

                    protected override void OnModelCreating(ModelBuilder modelBuilder)
                    {
                        base.OnModelCreating(modelBuilder);
                        modelBuilder.ApplyDatabaseModelForPostgreSql(_schema);
                    }
                }

                [BindEntityRegistry<@default>(Pluralize = false)]
                public sealed partial class @record : BaseAppDbContext
                {
                    public @record(DbContextOptions<@record> options, DbMigratorModel schema)
                        : base(options, schema)
                    {
                    }

                    protected override void OnModelCreating(ModelBuilder modelBuilder)
                    {
                        base.OnModelCreating(modelBuilder);
                    }
                }
            }
            """;

        var (outputComp, diags, runResult) = RunGenerators("KeywordDemo", source, includePostgresBridge: true);

        Assert.Empty(diags);
        Assert.Empty(outputComp.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(d => d.Severity == DiagnosticSeverity.Error));

        var bindingTree = runResult.GeneratedTrees
            .Single(t => t.FilePath.EndsWith("DbContextBinding.g.cs", StringComparison.Ordinal));
        var generated = bindingTree.GetText(TestContext.Current.CancellationToken).ToString();
        Assert.Contains("partial class @record", generated);
        Assert.Contains("DbSet<global::MyApp.@event.@in> @in => Set<global::MyApp.@event.@in>();", generated);
        Assert.DoesNotContain("Invoices => Set<", generated);
    }

    [Fact]
    public void DbContextBindingGenerator_WhitespaceShiftAndUnrelatedEdit_KeepsEmitStepCached()
    {
        var ct = TestContext.Current.CancellationToken;
        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);

        const string dbContextSource = """
            using Microsoft.EntityFrameworkCore;
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;
            using SharpPersistence.Migrator.EfCore.Attributes;

            namespace DbCacheDemo;

            public readonly record struct SalesGroup : IEntityGroup;

            [Entity<SalesGroup>]
            public sealed class Order { public int Id { get; set; } }

            [EntityRegistry<SalesGroup>]
            public sealed partial class SalesRegistry : IEntityRegistry;

            [BindEntityRegistry<SalesRegistry>]
            public sealed partial class SalesDbContext : DbContext
            {
            }
            """;

        const string helperSource = "namespace DbCacheDemo; public sealed class Helper { public int X => 1; }";

        var dbTree = CSharpSyntaxTree.ParseText(dbContextSource, parseOptions, path: "SalesDbContext.cs", cancellationToken: ct);
        var helperTree = CSharpSyntaxTree.ParseText(helperSource, parseOptions, path: "Helper.cs", cancellationToken: ct);

        var compilation = CSharpCompilation.Create(
            "DbCacheDemo",
            [dbTree, helperTree],
            BaseReferences.Concat([PostgresBridgeReference]),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [new DbContextBindingGenerator().AsSourceGenerator()],
            parseOptions: parseOptions,
            driverOptions: new GeneratorDriverOptions(default, trackIncrementalGeneratorSteps: true));

        driver = driver.RunGenerators(compilation, ct);

        var shiftedDbTree = CSharpSyntaxTree.ParseText("// comment\n\n" + dbContextSource, parseOptions, path: "SalesDbContext.cs", cancellationToken: ct);
        var updatedHelperTree = CSharpSyntaxTree.ParseText("namespace DbCacheDemo; public sealed class Helper { public int X => 2; }", parseOptions, path: "Helper.cs", cancellationToken: ct);
        var updatedComp = compilation
            .ReplaceSyntaxTree(dbTree, shiftedDbTree)
            .ReplaceSyntaxTree(helperTree, updatedHelperTree);

        driver = driver.RunGenerators(updatedComp, ct);
        var outputSteps = driver.GetRunResult().Results[0].TrackedOutputSteps["SourceOutput"]
            .SelectMany(step => step.Outputs)
            .ToList();

        Assert.NotEmpty(outputSteps);
        Assert.All(outputSteps, o =>
            Assert.True(
                o.Reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged,
                $"Expected Cached/Unchanged for DbContextBindingGenerator emit output, got {o.Reason}"));
    }

    [Fact]
    public void DbContextBindingGenerator_IncludesManualDbSetAndIQueryableMarkedEntities_InIncludedEntityTypes()
    {
        const string source = """
            using System.Linq;
            using Microsoft.EntityFrameworkCore;
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;
            using SharpPersistence.Migrator.EfCore.Attributes;

            namespace ManualTwinDemo;

            public readonly record struct BillingGroup : IEntityGroup;
            public readonly record struct AcmGroup : IEntityGroup;

            [Entity<BillingGroup>]
            public sealed class Invoice { public long Id { get; set; } }

            [Entity<AcmGroup>(ReadOnly = true)]
            public sealed class AcmUser { public long Id { get; set; } public string Name { get; set; } = ""; }

            [Entity<AcmGroup>(ReadOnly = true)]
            public sealed class RefPolicy { public long Id { get; set; } }

            public sealed class UnmarkedDto { public string Label { get; set; } = ""; }

            [EntityRegistry<BillingGroup>]
            public sealed partial class BillingRegistry : IEntityRegistry;

            [BindEntityRegistry<BillingRegistry>]
            [EntityRegistryItem<ExcludedTwin>(Exclude = true)]
            public sealed partial class BillingDbContext : DbContext
            {
                public DbSet<AcmUser> AcmUsers => Set<AcmUser>();
                public IQueryable<RefPolicy> RefPolicies => Set<RefPolicy>().AsNoTracking();
                public IQueryable<ExcludedTwin> ExcludedTwins => Set<ExcludedTwin>().AsNoTracking();
                public IQueryable<UnmarkedDto> CustomDtos => Enumerable.Empty<UnmarkedDto>().AsQueryable();
            }

            [Entity<AcmGroup>(ReadOnly = true)]
            public sealed class ExcludedTwin { public long Id { get; set; } }
            """;

        var (_, diagnostics, runResult) = RunGenerators("ManualTwinDemo", source);
        Assert.Empty(diagnostics);

        var generatedText = runResult.GeneratedTrees
            .Single(t => t.FilePath.EndsWith("ManualTwinDemo_BillingDbContext.DbContextBinding.g.cs", StringComparison.Ordinal))
            .GetText(TestContext.Current.CancellationToken)
            .ToString();

        Assert.Contains("typeof(global::ManualTwinDemo.Invoice)", generatedText);
        Assert.Contains("typeof(global::ManualTwinDemo.AcmUser)", generatedText);
        Assert.Contains("typeof(global::ManualTwinDemo.RefPolicy)", generatedText);
        Assert.DoesNotContain("typeof(global::ManualTwinDemo.ExcludedTwin)", generatedText);
        Assert.DoesNotContain("typeof(global::ManualTwinDemo.UnmarkedDto)", generatedText);
        Assert.DoesNotContain("public DbSet<global::ManualTwinDemo.AcmUser>", generatedText);
        Assert.DoesNotContain("public DbSet<global::ManualTwinDemo.RefPolicy>", generatedText);
    }

    [Fact]
    public void ReplaceEntity_OmitsStubOnOwningDbContext_KeepsStubOnConsumerDbContext_AndEmitsReplaceEntityTypes()
    {
        const string source = """
            using Microsoft.EntityFrameworkCore;
            using SharpPersistence.Abstractions;
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;
            using SharpPersistence.Migrator.EfCore.Attributes;

            [assembly: EntityRegistryRoot]

            namespace ReplaceDemo.Common
            {
                public readonly record struct LookupGroup : IEntityGroup;

                [Entity<LookupGroup>]
                public sealed class AppFeature { public long Id { get; set; } }

                [Entity<LookupGroup>(ReadOnly = true)]
                public sealed class AcmUser { public long Id { get; set; } }

                [Entity<LookupGroup>(ReadOnly = true)]
                public sealed class User { public long Id { get; set; } }

                [EntityRegistry<LookupGroup>]
                public sealed partial class LookupRegistry : IEntityRegistry;

                [BindEntityRegistry<LookupRegistry>]
                public sealed partial class LookupDbContext : DbContext;
            }

            namespace ReplaceDemo.Acm
            {
                using ReplaceDemo.Common;

                public readonly record struct AcmGroup : IEntityGroup;

                [Entity<AcmGroup>]
                public sealed class User { public long Id { get; set; } }

                [EntityRegistry<AcmGroup>]
                [ReplaceEntity<AcmUser, User>]
                [ReplaceEntity<ReplaceDemo.Common.User, User>]
                public sealed partial class AcmRegistry : IEntityRegistry;

                [BindEntityRegistry<AcmRegistry>]
                [BindEntityRegistry<LookupRegistry>(ReadOnly = true)]
                [EntityRegistryItem<AcmUser>(Exclude = true)]
                public sealed partial class AcmDbContext : DbContext;
            }
            """;

        var (_, diagnostics, runResult) = RunGenerators("ReplaceDemoAsm", source);
        Assert.Empty(diagnostics);

        var acmCtxText = runResult.GeneratedTrees
            .Single(t => t.FilePath.EndsWith("ReplaceDemo_Acm_AcmDbContext.DbContextBinding.g.cs", StringComparison.Ordinal))
            .GetText(TestContext.Current.CancellationToken)
            .ToString();

        Assert.Contains("typeof(global::ReplaceDemo.Acm.User)", acmCtxText);
        Assert.Contains("typeof(global::ReplaceDemo.Common.AppFeature)", acmCtxText);
        Assert.DoesNotContain("AcmUser", acmCtxText);
        Assert.DoesNotContain("ReplaceDemo.Common.User", acmCtxText);

        var lookupCtxText = runResult.GeneratedTrees
            .Single(t => t.FilePath.EndsWith("ReplaceDemo_Common_LookupDbContext.DbContextBinding.g.cs", StringComparison.Ordinal))
            .GetText(TestContext.Current.CancellationToken)
            .ToString();

        Assert.Contains("typeof(global::ReplaceDemo.Common.AcmUser)", lookupCtxText);
        Assert.Contains("AcmUsers", lookupCtxText);

        var rootText = runResult.GeneratedTrees
            .Single(t => t.FilePath.EndsWith("SharpPersistence.Migrator.GeneratedEntityRegistries.g.cs", StringComparison.Ordinal))
            .GetText(TestContext.Current.CancellationToken)
            .ToString();

        Assert.Contains("builder.ReplaceEntityTypes(r =>", rootText);
        Assert.Contains("r.Replace<global::ReplaceDemo.Common.AcmUser, global::ReplaceDemo.Acm.User>();", rootText);
        Assert.Contains("r.Replace<global::ReplaceDemo.Common.User, global::ReplaceDemo.Acm.User>();", rootText);
    }

    [Fact]
    public void ReplaceEntity_DoesNotOmitStubWhenOwnerIsExcludedOnDbContext()
    {
        const string source = """
            using Microsoft.EntityFrameworkCore;
            using SharpPersistence.Abstractions;
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;
            using SharpPersistence.Migrator.EfCore.Attributes;

            namespace ExcludeOwnerDemo
            {
                public readonly record struct LookupGroup : IEntityGroup;
                public readonly record struct AcmGroup : IEntityGroup;

                [Entity<LookupGroup>(ReadOnly = true)]
                public sealed class AcmUser { public long Id { get; set; } }

                [Entity<AcmGroup>]
                public sealed class User { public long Id { get; set; } }

                [EntityRegistry<LookupGroup>]
                public sealed partial class LookupRegistry : IEntityRegistry;

                [EntityRegistry<AcmGroup>]
                [ReplaceEntity<AcmUser, User>]
                public sealed partial class AcmRegistry : IEntityRegistry;

                [BindEntityRegistry<AcmRegistry>]
                [BindEntityRegistry<LookupRegistry>(ReadOnly = true)]
                [EntityRegistryItem<User>(Exclude = true)]
                public sealed partial class CustomDbContext : DbContext;
            }
            """;

        var (_, diagnostics, runResult) = RunGenerators("ExcludeOwnerDemo", source);
        Assert.Empty(diagnostics);

        var ctxText = runResult.GeneratedTrees
            .Single(t => t.FilePath.EndsWith("ExcludeOwnerDemo_CustomDbContext.DbContextBinding.g.cs", StringComparison.Ordinal))
            .GetText(TestContext.Current.CancellationToken)
            .ToString();

        Assert.DoesNotContain("typeof(global::ExcludeOwnerDemo.User)", ctxText);
        Assert.Contains("typeof(global::ExcludeOwnerDemo.AcmUser)", ctxText);
    }

    [Fact]
    public void ReplaceEntity_ReportsSpm015_OnInvalidOrConflictingReplacements()
    {
        const string source = """
            using SharpPersistence.Abstractions;
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;

            namespace InvalidReplaceDemo
            {
                public readonly record struct GroupA : IEntityGroup;
                public readonly record struct GroupB : IEntityGroup;

                [Entity<GroupA>(ReadOnly = true)]
                public sealed class ReadOnlyStub { public long Id { get; set; } }

                [Entity<GroupA>]
                public sealed class OwnerOne { public long Id { get; set; } }

                [Entity<GroupB>]
                public sealed class OwnerTwo { public long Id { get; set; } }

                [EntityRegistry<GroupA>]
                [ReplaceEntity<OwnerOne, OwnerOne>]
                [ReplaceEntity<OwnerOne, ReadOnlyStub>]
                [ReplaceEntity<ReadOnlyStub, OwnerOne>]
                public sealed partial class RegA : IEntityRegistry;

                [EntityRegistry<GroupB>]
                [ReplaceEntity<ReadOnlyStub, OwnerTwo>]
                public sealed partial class RegB : IEntityRegistry;
            }
            """;

        var (_, diagnostics, _) = RunGenerators("InvalidReplaceDemo", source);
        var spm015 = diagnostics.Where(d => d.Id == "SPM015").ToList();
        Assert.Equal(3, spm015.Count);
    }

    [Fact]
    public void ReplaceEntity_InternalTypesOnPublicRegistry_ReportsSpm015()
    {
        const string source = """
            using SharpPersistence.Abstractions;
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;

            namespace InternalReplaceDemo
            {
                public readonly record struct InternalGroup : IEntityGroup;

                [Entity<InternalGroup>(ReadOnly = true)]
                internal sealed class InternalStub { public long Id { get; set; } }

                [Entity<InternalGroup>]
                public sealed class PublicOwner { public long Id { get; set; } }

                [EntityRegistry<InternalGroup>]
                [ReplaceEntity<InternalStub, PublicOwner>]
                public sealed partial class PublicRegistry : IEntityRegistry;
            }
            """;

        var (_, diagnostics, _) = RunGenerators("InternalReplaceDemo", source);
        var spm015 = diagnostics.Where(d => d.Id == "SPM015").ToList();
        Assert.Single(spm015);
    }

    [Fact]
    public void ReplaceEntity_CrossAssemblyConflict_ReportsSpm015InRootAndDbContext()
    {
        const string sharedSource = """
            using SharpPersistence.Abstractions;
            using SharpPersistence.Abstractions.Attributes;

            namespace SharedStubs
            {
                public readonly record struct SharedGroup : IEntityGroup;

                [Entity<SharedGroup>(ReadOnly = true)]
                public sealed class AcmUser { public long Id { get; set; } }
            }
            """;

        var (sharedComp, sharedDiags, _) = RunGenerators("SharedStubsAsm", sharedSource);
        Assert.Empty(sharedDiags);
        var sharedRef = sharedComp.ToMetadataReference();

        const string modASource = """
            using SharpPersistence.Abstractions;
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;
            using SharedStubs;

            namespace ModuleA
            {
                public readonly record struct GroupA : IEntityGroup;

                [Entity<GroupA>]
                public sealed class OwnerA { public long Id { get; set; } }

                [EntityRegistry<GroupA>]
                [ReplaceEntity<AcmUser, OwnerA>]
                public sealed partial class RegistryA : IEntityRegistry;
            }
            """;

        var (modAComp, modADiags, _) = RunGenerators("ModuleAAsm", modASource, [sharedRef]);
        Assert.Empty(modADiags);
        var modARef = modAComp.ToMetadataReference();

        const string modBSource = """
            using SharpPersistence.Abstractions;
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;
            using SharedStubs;

            namespace ModuleB
            {
                public readonly record struct GroupB : IEntityGroup;

                [Entity<GroupB>]
                public sealed class OwnerB { public long Id { get; set; } }

                [EntityRegistry<GroupB>]
                [ReplaceEntity<AcmUser, OwnerB>]
                public sealed partial class RegistryB : IEntityRegistry;
            }
            """;

        var (modBComp, modBDiags, _) = RunGenerators("ModuleBAsm", modBSource, [sharedRef]);
        Assert.Empty(modBDiags);
        var modBRef = modBComp.ToMetadataReference();

        const string rootSource = """
            using Microsoft.EntityFrameworkCore;
            using SharpPersistence.Migrator.Attributes;
            using SharpPersistence.Migrator.EfCore.Attributes;
            using ModuleA;
            using ModuleB;

            [assembly: EntityRegistryRoot]

            namespace RootHost
            {
                [BindEntityRegistry<RegistryA>]
                [BindEntityRegistry<RegistryB>]
                public sealed partial class UnifiedDbContext : DbContext;
            }
            """;

        var (_, rootDiags, _) = RunGenerators("RootHostAsm", rootSource, [sharedRef, modARef, modBRef]);
        var spm015 = rootDiags.Where(d => d.Id == "SPM015").ToList();
        Assert.Equal(2, spm015.Count);
        Assert.Contains(spm015, d => d.GetMessage().Contains("Conflicting [ReplaceEntity] mappings for 'AcmUser'", StringComparison.Ordinal));
        Assert.Contains(spm015, d => d.GetMessage().Contains("on 'UnifiedDbContext'", StringComparison.Ordinal));
    }

    [Fact]
    public void ReplaceEntity_ManualOwnerDbSet_SuppressesReplacedStub()
    {
        const string source = """
            using Microsoft.EntityFrameworkCore;
            using SharpPersistence.Abstractions;
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;
            using SharpPersistence.Migrator.EfCore.Attributes;

            namespace ManualOwnerDemo
            {
                public readonly record struct LookupGroup : IEntityGroup;

                [Entity<LookupGroup>(ReadOnly = true)]
                public sealed class AcmUser { public long Id { get; set; } }

                [Entity<LookupGroup>]
                public sealed class User { public long Id { get; set; } }

                [EntityRegistry<LookupGroup>]
                [ReplaceEntity<AcmUser, User>]
                public sealed partial class LookupRegistry : IEntityRegistry;

                [BindEntityRegistry<LookupRegistry>(ReadOnly = true)]
                public sealed partial class HybridDbContext : DbContext
                {
                    public DbSet<User> Users => Set<User>();
                }
            }
            """;

        var (_, diagnostics, runResult) = RunGenerators("ManualOwnerDemo", source);
        Assert.Empty(diagnostics);

        var ctxText = runResult.GeneratedTrees
            .Single(t => t.FilePath.EndsWith("ManualOwnerDemo_HybridDbContext.DbContextBinding.g.cs", StringComparison.Ordinal))
            .GetText(TestContext.Current.CancellationToken)
            .ToString();

        Assert.DoesNotContain("AcmUsers", ctxText);
        Assert.DoesNotContain("typeof(global::ManualOwnerDemo.AcmUser)", ctxText);
        Assert.Contains("typeof(global::ManualOwnerDemo.User)", ctxText);
    }

    [Fact]
    public void ReplaceEntity_ReportsSpm015_WhenOwnerDoesNotBelongToDeclaringRegistry()
    {
        const string domainSource = """
            using SharpPersistence.Abstractions;
            using SharpPersistence.Abstractions.Attributes;

            namespace OwnerCheckDomain
            {
                public readonly record struct AcmGroup : IEntityGroup;
                public readonly record struct BillingGroup : IEntityGroup;

                [Entity<AcmGroup>]
                public sealed class AcmAccount { public long Id { get; set; } }

                [Entity<BillingGroup>]
                public sealed class BillingInvoice { public long Id { get; set; } }

                public sealed class PlainDto { public long Id { get; set; } }
            }
            """;

        var (domainComp, domainDiags, _) = RunGenerators("OwnerCheckDomainAsm", domainSource);
        Assert.Empty(domainDiags);
        var domainRef = domainComp.ToMetadataReference();

        const string infraSource = """
            using SharpPersistence.Abstractions;
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;
            using OwnerCheckDomain;

            namespace OwnerCheckInfra
            {
                public readonly record struct StubGroup : IEntityGroup;

                [Entity<StubGroup>(ReadOnly = true)]
                public sealed class StubOne { public long Id { get; set; } }

                [Entity<StubGroup>(ReadOnly = true)]
                public sealed class StubTwo { public long Id { get; set; } }

                [Entity<StubGroup>(ReadOnly = true)]
                public sealed class StubThree { public long Id { get; set; } }

                [EntityRegistry<AcmGroup>]
                [ReplaceEntity<StubOne, AcmAccount>]
                [ReplaceEntity<StubTwo, BillingInvoice>]
                [ReplaceEntity<StubThree, PlainDto>]
                public sealed partial class AcmRegistry : IEntityRegistry;
            }
            """;

        var (_, infraDiags, _) = RunGenerators("OwnerCheckInfraAsm", infraSource, [domainRef]);
        var spm015 = infraDiags.Where(d => d.Id == "SPM015").ToList();
        Assert.Equal(2, spm015.Count);
        Assert.Contains(spm015, d => d.GetMessage().Contains("BillingInvoice", StringComparison.Ordinal));
        Assert.Contains(spm015, d => d.GetMessage().Contains("PlainDto", StringComparison.Ordinal));
        Assert.DoesNotContain(spm015, d => d.GetMessage().Contains("AcmAccount", StringComparison.Ordinal));
    }

    [Fact]
    public void DbContextBindingGenerator_AllowsStaticDbMigratorModelMember_ForDbContextPooling()
    {
        const string source = """
            using Microsoft.EntityFrameworkCore;
            using SharpPersistence.Abstractions;
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;
            using SharpPersistence.Migrator.EfCore;
            using SharpPersistence.Migrator.EfCore.Attributes;
            using SharpPersistence.Migrator.Models;

            namespace PoolingSample
            {
                public readonly record struct PoolGroup : IEntityGroup;

                [Entity<PoolGroup>]
                public sealed class PoolItem { public int Id { get; set; } }

                [EntityRegistry<PoolGroup>]
                public sealed partial class PoolRegistry : IEntityRegistry;

                [BindEntityRegistry<PoolRegistry>]
                public sealed partial class PooledDbContext : DbContext
                {
                    public static DbMigratorModel? SharedModel { get; set; }

                    public PooledDbContext(DbContextOptions<PooledDbContext> options)
                        : base(options)
                    {
                    }
                }
            }
            """;

        var (outputComp, diagnostics, runResult) = RunGenerators("PoolingSampleAsm", source);
        Assert.DoesNotContain(diagnostics, d => d.Id == "SPDB015");
        var compileErrors = outputComp.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).ToList();
        Assert.Empty(compileErrors);
        Assert.Contains(runResult.GeneratedTrees, t => t.ToString().Contains("ApplyDatabaseModelForPostgreSql(SharedModel", StringComparison.Ordinal));
    }

    [Fact]
    public void ReplaceEntity_AllowsOwnerMarkedWritableInOneGroupAndReadOnlyInAnother()
    {
        const string source = """
            using SharpPersistence.Abstractions;
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;

            namespace MultiGroupReplaceDemo
            {
                public readonly record struct OwnerGroup : IEntityGroup;
                public readonly record struct ReaderGroup : IEntityGroup;
                public readonly record struct StubGroup : IEntityGroup;

                [Entity<OwnerGroup>]
                [Entity<ReaderGroup>(ReadOnly = true)]
                public sealed class SharedUser { public int Id { get; set; } }

                [Entity<StubGroup>(ReadOnly = true)]
                public sealed class RefUser { public int Id { get; set; } }

                [EntityRegistry<OwnerGroup>]
                [ReplaceEntity<RefUser, SharedUser>]
                public sealed partial class OwnerRegistry : IEntityRegistry;
            }
            """;

        var (_, diagnostics, _) = RunGenerators("MultiGroupReplaceAsm", source);
        Assert.DoesNotContain(diagnostics, d => d.Id == "SPM015");
    }

    [Fact]
    public void Pluralizer_PreservesUppercaseAcronymsEndingInS()
    {
        const string source = """
            using Microsoft.EntityFrameworkCore;
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;
            using SharpPersistence.Migrator.EfCore.Attributes;

            namespace AcronymDemo
            {
                [Entity] public sealed class CompanyDNS { public int Id { get; set; } }
                [Entity] public sealed class OrderSMS { public int Id { get; set; } }

                [EntityRegistry]
                public sealed partial class AppRegistry : IEntityRegistry;

                [BindEntityRegistry<AppRegistry>]
                public sealed partial class AppDbContext : DbContext;
            }
            """;

        var (_, _, runResult) = RunGenerators("AcronymAsm", source);
        var generated = string.Join("\n", runResult.GeneratedTrees.Select(t => t.ToString()));
        Assert.Contains("DbSet<global::AcronymDemo.CompanyDNS> CompanyDNS", generated, StringComparison.Ordinal);
        Assert.Contains("DbSet<global::AcronymDemo.OrderSMS> OrderSMS", generated, StringComparison.Ordinal);
        Assert.DoesNotContain("CompanyDNs", generated, StringComparison.Ordinal);
        Assert.DoesNotContain("OrderSMs", generated, StringComparison.Ordinal);
    }

    [Fact]
    public void OnModelCreating_DelegatingToHelperMethod_DoesNotReportSpm013()
    {
        const string source = """
            using Microsoft.EntityFrameworkCore;
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;
            using SharpPersistence.Migrator.EfCore.Attributes;
            using SharpPersistence.Migrator.EfCore.PostgreSql;
            using SharpPersistence.Migrator.Models;

            namespace HelperDelegateDemo
            {
                [Entity] public sealed class Item { public int Id { get; set; } }

                [EntityRegistry]
                public sealed partial class AppRegistry : IEntityRegistry;

                [BindEntityRegistry<AppRegistry>]
                public sealed partial class AppDbContext : DbContext
                {
                    private readonly DbMigratorModel _model;

                    public AppDbContext(DbContextOptions<AppDbContext> options, DbMigratorModel model) : base(options)
                    {
                        _model = model;
                    }

                    protected override void OnModelCreating(ModelBuilder modelBuilder)
                    {
                        ConfigureSchema(modelBuilder);
                    }

                    private void ConfigureSchema(ModelBuilder modelBuilder)
                    {
                        modelBuilder.ApplyDatabaseModelForPostgreSql(_model);
                    }
                }
            }
            """;

        var (outputComp, diagnostics, _) = RunGenerators("HelperDelegateAsm", source);
        Assert.DoesNotContain(diagnostics, d => d.Id == "SPM013");
        Assert.Empty(outputComp.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));
    }

    [Fact]
    public void CustomBaseDbContextWithoutOneArgOptionsCtor_SkipsConstructorGeneration()
    {
        const string source = """
            using Microsoft.EntityFrameworkCore;
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;
            using SharpPersistence.Migrator.EfCore.Attributes;

            namespace CustomBaseCtorDemo
            {
                [Entity] public sealed class Item { public int Id { get; set; } }

                [EntityRegistry]
                public sealed partial class AppRegistry : IEntityRegistry;

                public abstract class BaseTenantDbContext : DbContext
                {
                    protected BaseTenantDbContext() { }
                }

                [BindEntityRegistry<AppRegistry>]
                public sealed partial class TenantDbContext : BaseTenantDbContext;
            }
            """;

        var (outputComp, diagnostics, runResult) = RunGenerators("CustomBaseCtorAsm", source);
        Assert.Contains(diagnostics, d => d.Id == "SPM013");
        var generated = string.Join("\n", runResult.GeneratedTrees.Select(t => t.ToString()));
        Assert.DoesNotContain(": base(options)", generated, StringComparison.Ordinal);
        Assert.Empty(outputComp.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(d => d.Id == "CS7036"));
    }

    [Fact]
    public void BindEntityRegistry_UnattributedManualRegistry_ReportsDiagnostic()
    {
        const string source = """
            using Microsoft.EntityFrameworkCore;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.EfCore.Attributes;

            namespace ManualRegistryDemo
            {
                public sealed class ManualRegistry : IEntityRegistry
                {
                    public void Configure(IEntityRegistryBuilder builder) { }
                }

                [BindEntityRegistry<ManualRegistry>]
                public sealed partial class AppDbContext : DbContext;
            }
            """;

        var (_, diagnostics, _) = RunGenerators("ManualRegistryAsm", source);
        Assert.Contains(diagnostics, d => d.Id == "SPM013");
    }
}