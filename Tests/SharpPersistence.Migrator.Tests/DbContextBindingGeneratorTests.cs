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

        // Generated constructor + scoped OnModelCreating + OnModelCreatingPartial
        Assert.Contains("public BillingDbContext(", generated);
        Assert.Contains("using SharpPersistence.Migrator.EfCore.PostgreSql;", generated);
        Assert.Contains("private readonly global::SharpPersistence.Migrator.Models.DatabaseModel? ____dbModel;", generated);
        Assert.Contains(": this(options)", generated);
        Assert.Contains("if (____dbModel is not null)", generated);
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
                private readonly DatabaseModel _mySchema;

                public AppDbContext(DbContextOptions<AppDbContext> options, DatabaseModel schema, string tenant)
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

            public abstract class AppBaseDbContext<TContext>(DbContextOptions<TContext> options, DatabaseModel schema)
                : DbContext(options) where TContext : DbContext
            {
                protected override void OnModelCreating(ModelBuilder modelBuilder)
                {
                    base.OnModelCreating(modelBuilder);
                    modelBuilder.ApplyDatabaseModelForPostgreSql(schema);
                }
            }

            [BindEntityRegistry<BillingRegistry>]
            public sealed partial class BillingDbContext(DbContextOptions<BillingDbContext> options, DatabaseModel schema)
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
                        DatabaseModel schema,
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
                        DatabaseModel schema,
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
                    private readonly DatabaseModel _schema;

                    protected BaseAppDbContext(DbContextOptions options, DatabaseModel schema)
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
                    public @record(DbContextOptions<@record> options, DatabaseModel schema)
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
}