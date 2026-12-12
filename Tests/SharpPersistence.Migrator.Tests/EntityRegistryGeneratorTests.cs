using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using SharpPersistence.Abstractions;
using SharpPersistence.Abstractions.Attributes;
using SharpPersistence.Abstractions.Generators;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Generators;

namespace SharpPersistence.Migrator.Tests;

public sealed class EntityRegistryGeneratorTests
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
        return [.. refs];
    }

    private sealed class DictOptions(Dictionary<string, string> values) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value) =>
            values.TryGetValue(key, out value);
    }

    private sealed class DictOptionsProvider(Dictionary<string, string> globalValues) : AnalyzerConfigOptionsProvider
    {
        private readonly AnalyzerConfigOptions _global = new DictOptions(globalValues);
        private readonly AnalyzerConfigOptions _empty = new DictOptions([]);

        public override AnalyzerConfigOptions GlobalOptions => _global;
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => _empty;
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => _empty;
    }

    private static (CSharpCompilation OutputCompilation, ImmutableArray<Diagnostic> Diagnostics, GeneratorDriverRunResult RunResult)
        RunGenerators(
            string assemblyName,
            string source,
            IEnumerable<MetadataReference>? extraRefs = null,
            Dictionary<string, string>? buildProps = null)
    {
        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
        var implicitUsingsTree = CSharpSyntaxTree.ParseText("global using System;", parseOptions);
        var tree = CSharpSyntaxTree.ParseText(source, parseOptions);
        var refs = extraRefs is null ? BaseReferences : BaseReferences.Concat(extraRefs);

        var compilation = CSharpCompilation.Create(
            assemblyName,
            [implicitUsingsTree, tree],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        IIncrementalGenerator[] generators = [new EntityIndexGenerator(), new EntityRegistryGenerator()];
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: generators.Select(GeneratorExtensions.AsSourceGenerator),
            parseOptions: parseOptions,
            optionsProvider: buildProps is not null ? new DictOptionsProvider(buildProps) : null);

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);
        return ((CSharpCompilation)outputCompilation, diagnostics, driver.GetRunResult());
    }

    [Fact]
    public void BuiltInEntityAttribute_SingleProject_GeneratesExplicitInterfaceConfigureAndPairsConfig()
    {
        const string source = """
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;
            using SharpPersistence.Migrator.Builders;

            namespace DemoApp;

            [Entity]
            public sealed class Role
            {
                public Guid Id { get; set; }
            }

            [Entity]
            public sealed class UserRole
            {
                public Guid Id { get; set; }
            }

            [EntityConfiguration<Role>]
            public sealed class RoleConfiguration : IEntityConfiguration<Role>
            {
                public void Configure(EntityBuilder<Role> builder) => builder.ToTable("roles");
            }

            [EntityRegistry]
            public sealed partial class AppRegistry : IEntityRegistry
            {
                public void Configure(IEntityRegistryBuilder registry)
                {
                    registry.HasDefaultSchema("public");
                }
            }
            """;

        var (outputComp, diags, runResult) = RunGenerators("DemoApp", source);

        Assert.Empty(diags);
        Assert.Empty(outputComp.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error));

        var registryTree = runResult.GeneratedTrees
            .Single(t => t.FilePath.EndsWith("DemoApp_AppRegistry.g.cs", StringComparison.Ordinal));
        var registryGen = registryTree.GetText(TestContext.Current.CancellationToken).ToString();

        Assert.Contains("void global::SharpPersistence.Migrator.Abstractions.IEntityRegistry.Configure(", registryGen);
        Assert.Contains("registry.Map<global::DemoApp.Role>(configClass: new global::DemoApp.RoleConfiguration(), isReadOnly: false);", registryGen);
        Assert.Contains("registry.Map<global::DemoApp.UserRole>(isReadOnly: false);", registryGen);
        Assert.Contains("Configure(registry);", registryGen);
    }

    [Fact]
    public void CrossAssembly_CustomMarker_DomainToInfrastructureToRoot_IsolatesModulesAndEmitsRootExtension()
    {
        const string aclDomainSource = """
            using SharpPersistence.Abstractions.Attributes;

            namespace AccessControl.Domain;

            public readonly record struct AccessControlGroup : IEntityGroup;

            [Entity<AccessControlGroup>]
            public sealed class Role { public Guid Id { get; set; } }

            [Entity<AccessControlGroup>]
            public sealed class UserRole { public Guid Id { get; set; } }
            """;

        const string billingDomainSource = """
            using SharpPersistence.Abstractions.Attributes;

            namespace Billing.Domain;

            public readonly record struct BillingGroup : IEntityGroup;

            [Entity<BillingGroup>]
            public sealed class Invoice { public Guid Id { get; set; } }
            """;

        var (aclDomainComp, aclDomainDiags, _) = RunGenerators("AccessControl.Domain", aclDomainSource);
        Assert.Empty(aclDomainDiags);
        Assert.Empty(aclDomainComp.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error));

        var (billingDomainComp, billingDomainDiags, _) = RunGenerators("Billing.Domain", billingDomainSource);
        Assert.Empty(billingDomainDiags);
        Assert.Empty(billingDomainComp.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error));

        // AccessControl.Infrastructure references BOTH Domain assemblies (e.g. for cross-module FKs)
        // and must only pick up AccessControlEntityAttribute entities.
        const string aclInfraSource = """
            using AccessControl.Domain;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;
            using SharpPersistence.Migrator.Builders;

            namespace AccessControl.Infrastructure;

            [EntityConfiguration<Role>]
            public sealed class RoleConfiguration : IEntityConfiguration<Role>
            {
                public void Configure(EntityBuilder<Role> builder) => builder.ToTable("roles");
            }

            [EntityRegistry<AccessControlGroup>]
            public sealed partial class AccessControlRegistry : IEntityRegistry
            {
                public void Configure(IEntityRegistryBuilder registry)
                {
                    registry.HasDefaultSchema("acl");
                }
            }
            """;

        var (aclInfraComp, aclInfraDiags, aclInfraResult) = RunGenerators(
            "AccessControl.Infrastructure",
            aclInfraSource,
            extraRefs: [aclDomainComp.ToMetadataReference(), billingDomainComp.ToMetadataReference()]);

        Assert.Empty(aclInfraDiags);
        Assert.Empty(aclInfraComp.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error));

        var aclRegistryText = aclInfraResult.GeneratedTrees
            .Single(t => t.FilePath.EndsWith("AccessControlRegistry.g.cs", StringComparison.Ordinal))
            .GetText(TestContext.Current.CancellationToken)
            .ToString();

        Assert.Contains("registry.Map<global::AccessControl.Domain.Role>(configClass: new global::AccessControl.Infrastructure.RoleConfiguration(), isReadOnly: false);", aclRegistryText);
        Assert.Contains("registry.Map<global::AccessControl.Domain.UserRole>(isReadOnly: false);", aclRegistryText);
        Assert.DoesNotContain("Invoice", aclRegistryText);

        // Root startup project via type-safe [assembly: EntityRegistryRoot]
        const string rootSource = """
            using SharpPersistence.Migrator.Attributes;

            [assembly: EntityRegistryRoot]

            namespace WebApi;
            public static class Marker { }
            """;

        var (rootComp, rootDiags, rootResult) = RunGenerators(
            "WebApi",
            rootSource,
            extraRefs: [aclDomainComp.ToMetadataReference(), billingDomainComp.ToMetadataReference(), aclInfraComp.ToMetadataReference()]);

        Assert.Empty(rootDiags);
        Assert.Empty(rootComp.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error));

        var rootText = rootResult.GeneratedTrees
            .Single(t => t.FilePath.EndsWith("GeneratedEntityRegistries.g.cs", StringComparison.Ordinal))
            .GetText(TestContext.Current.CancellationToken)
            .ToString();

        Assert.Contains("AddGeneratedEntityRegistries(", rootText);
        Assert.Contains("builder.AddRegistry<global::AccessControl.Infrastructure.AccessControlRegistry>();", rootText);
    }

    [Fact]
    public void Diagnostics_ReportsSpm001ThroughSpm005()
    {
        const string source = """
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;
            using SharpPersistence.Migrator.Builders;

            namespace DiagDemo;

            [Entity]
            public sealed class Item { public Guid Id { get; set; } }

            [Entity]
            public sealed class Other { public Guid Id { get; set; } }

            // SPM001: not sealed / not partial
            [EntityRegistry]
            public class BadRegistry : IEntityRegistry
            {
                public void Configure(IEntityRegistryBuilder registry) { }
            }

            // SPM002: not implementing IEntityConfiguration<Other>
            [EntityConfiguration<Other>]
            public sealed class BadConfig { }

            // SPM003: duplicate configs for Item
            [EntityConfiguration<Item>]
            public sealed class ItemConfigA : IEntityConfiguration<Item>
            {
                public void Configure(EntityBuilder<Item> builder) { }
            }

            [EntityConfiguration<Item>]
            public sealed class ItemConfigB : IEntityConfiguration<Item>
            {
                public void Configure(EntityBuilder<Item> builder) { }
            }

            // SPM004: missing public void Configure(IEntityRegistryBuilder)
            [EntityRegistry]
            public sealed partial class MissingConfigureRegistry : IEntityRegistry
            {
                void IEntityRegistry.Configure(IEntityRegistryBuilder registry) { }
            }

            // SPM005: two valid registries matching the same [Entity]
            [EntityRegistry]
            public sealed partial class FirstRegistry : IEntityRegistry
            {
                public void Configure(IEntityRegistryBuilder registry) { }
            }

            [EntityRegistry]
            public sealed partial class SecondRegistry : IEntityRegistry
            {
                public void Configure(IEntityRegistryBuilder registry) { }
            }
            """;

        var (_, diags, _) = RunGenerators("DiagDemo", source);
        var ids = diags.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);

        Assert.Contains("SPM001", ids);
        Assert.Contains("SPM002", ids);
        Assert.Contains("SPM003", ids);
        Assert.DoesNotContain("SPM004", ids);
        Assert.Contains("SPM005", ids);
    }

    [Fact]
    public void Diagnostics_ReportsSpm006ForNonPublicEntityAndSpm007ForOrphanConfig()
    {
        const string source = """
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;
            using SharpPersistence.Migrator.Builders;

            namespace DiagExtra;

            // SPM006: internal entity cannot be emitted into public EntityManifest
            [Entity]
            internal sealed class InternalEntity { public Guid Id { get; set; } }

            // Public entity WITHOUT [Entity] attribute
            public sealed class UnmarkedEntity { public Guid Id { get; set; } }

            // SPM007: orphan [EntityConfiguration<UnmarkedEntity>] not matched by any registry
            [EntityConfiguration<UnmarkedEntity>]
            public sealed class UnmarkedConfig : IEntityConfiguration<UnmarkedEntity>
            {
                public void Configure(EntityBuilder<UnmarkedEntity> builder) { }
            }

            [EntityRegistry]
            public sealed partial class AppRegistry : IEntityRegistry
            {
                public void Configure(IEntityRegistryBuilder registry) { }
            }
            """;

        var (_, diags, _) = RunGenerators("DiagExtra", source);
        var ids = diags.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);

        Assert.Contains("SPM006", ids);
        Assert.Contains("SPM007", ids);
    }

    [Fact]
    public void DisableEntityDiscovery_AssemblyAttributeAndMsBuildProp_SkipsAllGeneration()
    {
        const string source = """
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;

            namespace DisabledDemo;

            [Entity]
            public sealed class Role { public Guid Id { get; set; } }

            [EntityRegistry]
            public sealed partial class AppRegistry : IEntityRegistry
            {
                public void Configure(IEntityRegistryBuilder registry) { }
            }
            """;

        var (_, propDiags, propResult) = RunGenerators(
            "DisabledDemo",
            source,
            buildProps: new Dictionary<string, string>
            {
                ["build_property.DisableEntityDiscovery"] = "true",
                ["build_property.EntityRegistryRoot"] = "true"
            });

        Assert.Empty(propDiags);
        Assert.Empty(propResult.GeneratedTrees);

        const string attrDisabledSource = """
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;

            [assembly: DisableEntityDiscovery]
            [assembly: EntityRegistryRoot]

            namespace DisabledDemo;

            [Entity]
            public sealed class Role { public Guid Id { get; set; } }

            [EntityRegistry]
            public sealed partial class AppRegistry : IEntityRegistry
            {
                public void Configure(IEntityRegistryBuilder registry) { }
            }
            """;

        var (_, attrDiags, attrResult) = RunGenerators("DisabledDemoAttr", attrDisabledSource);
        Assert.Empty(attrDiags);
        Assert.Empty(attrResult.GeneratedTrees);
    }

    [Fact]
    public void IncrementalCaching_UnrelatedEditAndCommentAboveEntity_ReusesCachedOutputs()
    {
        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
        const string entitySource = """
            using SharpPersistence.Abstractions.Attributes;

            namespace CacheDemo;

            public readonly record struct SalesGroup : IEntityGroup;

            [Entity<SalesGroup>]
            public sealed class Order { public Guid Id { get; set; } }
            """;

        const string registrySource = """
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;

            namespace CacheDemo;

            [EntityRegistry<SalesGroup>]
            public sealed partial class SalesRegistry : IEntityRegistry
            {
                public void Configure(IEntityRegistryBuilder registry) { }
            }
            """;

        var ct = TestContext.Current.CancellationToken;
        var entityTree = CSharpSyntaxTree.ParseText(entitySource, parseOptions, path: "Order.cs", cancellationToken: ct);
        var registryTree = CSharpSyntaxTree.ParseText(registrySource, parseOptions, path: "SalesRegistry.cs", cancellationToken: ct);
        var unrelatedTree = CSharpSyntaxTree.ParseText("namespace CacheDemo; public sealed class Helper { }", parseOptions, path: "Helper.cs", cancellationToken: ct);

        var compilation = CSharpCompilation.Create(
            "CacheDemo",
            [CSharpSyntaxTree.ParseText("global using System;", parseOptions, cancellationToken: ct), entityTree, registryTree, unrelatedTree],
            BaseReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators:
            [
                new EntityIndexGenerator().AsSourceGenerator(),
                new EntityRegistryGenerator().AsSourceGenerator()
            ],
            parseOptions: parseOptions,
            driverOptions: new GeneratorDriverOptions(default, trackIncrementalGeneratorSteps: true));

        driver = driver.RunGenerators(compilation, ct);

        // Edit 1: add a comment/blank line above the valid [Entity<SalesGroup>] AND modify an unrelated class
        var updatedEntityTree = CSharpSyntaxTree.ParseText("// comment\n\n" + entitySource, parseOptions, path: "Order.cs", cancellationToken: ct);
        var updatedUnrelatedTree = CSharpSyntaxTree.ParseText("namespace CacheDemo; public sealed class Helper { public int X => 1; }", parseOptions, path: "Helper.cs", cancellationToken: ct);
        var updatedCompilation = compilation
            .ReplaceSyntaxTree(entityTree, updatedEntityTree)
            .ReplaceSyntaxTree(unrelatedTree, updatedUnrelatedTree);

        driver = driver.RunGenerators(updatedCompilation, TestContext.Current.CancellationToken);
        var runResult = driver.GetRunResult();

        foreach (var genResult in runResult.Results)
        {
            var outputSteps = genResult.TrackedOutputSteps
                .SelectMany(kv => kv.Value)
                .SelectMany(step => step.Outputs)
                .ToList();

            Assert.NotEmpty(outputSteps);
            Assert.All(outputSteps, output =>
                Assert.True(
                    output.Reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged,
                    $"Expected Cached/Unchanged for {genResult.Generator.GetGeneratorType().Name}, got {output.Reason}"));
        }
    }

    [Fact]
    public void OneLineEntityRegistry_WithoutConfigureMethod_CompilesCleanlyAndMapsEntities()
    {
        const string source = """
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;

            namespace OneLineDemo;

            public readonly record struct AccessGroup : IEntityGroup;

            [Entity<AccessGroup>]
            public sealed class User { public Guid Id { get; set; } }

            [EntityRegistry<AccessGroup>]
            public sealed partial class AccessRegistry : IEntityRegistry;
            """;

        var (outComp, diags, result) = RunGenerators("OneLineDemo", source);

        Assert.Empty(diags);
        var compileErrors = outComp.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();
        Assert.Empty(compileErrors);

        var generated = string.Join("\n", result.GeneratedTrees.Select(t => t.ToString()));
        Assert.Contains("registry.Map<global::OneLineDemo.User>(isReadOnly: false);", generated);
        Assert.DoesNotContain("Configure(registry);", generated);
    }

    [Fact]
    public void EntityRegistryGenerator_WhitespaceShiftAndUnrelatedGroupEdit_KeepsUntouchedRegistryCached()
    {
        var ct = TestContext.Current.CancellationToken;
        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);

        const string groupsSource = """
            using SharpPersistence.Migrator.Abstractions;
            namespace SplitCacheDemo;
            public readonly record struct SalesGroup : IEntityGroup;
            public readonly record struct BillingGroup : IEntityGroup;
            """;

        const string salesSource = """
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;
            using SharpPersistence.Migrator.Configuration;
            namespace SplitCacheDemo;

            [Entity<SalesGroup>]
            public sealed class Order { public int Id { get; set; } }

            [EntityConfiguration<Order>]
            public sealed class OrderConfig : IEntityConfiguration<Order>
            {
                public void Configure(EntityBuilder<Order> entity) { }
            }

            [EntityRegistry<SalesGroup>]
            public sealed partial class SalesRegistry : IEntityRegistry;
            """;

        const string billingSource = """
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;
            namespace SplitCacheDemo;

            [Entity<BillingGroup>]
            public sealed class Invoice { public int Id { get; set; } }

            [EntityRegistry<BillingGroup>]
            public sealed partial class BillingRegistry : IEntityRegistry;
            """;

        var groupsTree = CSharpSyntaxTree.ParseText(groupsSource, parseOptions, path: "Groups.cs", cancellationToken: ct);
        var salesTree = CSharpSyntaxTree.ParseText(salesSource, parseOptions, path: "Sales.cs", cancellationToken: ct);
        var billingTree = CSharpSyntaxTree.ParseText(billingSource, parseOptions, path: "Billing.cs", cancellationToken: ct);

        var compilation = CSharpCompilation.Create(
            "SplitCacheDemo",
            [groupsTree, salesTree, billingTree],
            BaseReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [new EntityRegistryGenerator().AsSourceGenerator()],
            parseOptions: parseOptions,
            driverOptions: new GeneratorDriverOptions(default, trackIncrementalGeneratorSteps: true));

        driver = driver.RunGenerators(compilation, ct);

        // Edit 1: insert blank lines/comments above [EntityConfiguration] and [EntityRegistry] in Sales.cs
        var shiftedSalesTree = CSharpSyntaxTree.ParseText("// shift line numbers\n\n\n" + salesSource, parseOptions, path: "Sales.cs", cancellationToken: ct);
        var shiftedCompilation = compilation.ReplaceSyntaxTree(salesTree, shiftedSalesTree);
        driver = driver.RunGenerators(shiftedCompilation, ct);

        var shiftSteps = driver.GetRunResult().Results[0].TrackedOutputSteps["SourceOutput"]
            .SelectMany(step => step.Outputs)
            .ToList();
        // Per-registry emit steps and aggregator emit step must be Cached/Unchanged; only the diagnostic output step may re-run on line shifts.
        var cachedCountAfterShift = shiftSteps.Count(o => o.Reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged);
        Assert.True(cachedCountAfterShift >= 3, $"Expected at least 3 Cached/Unchanged emit outputs after whitespace shift, got {cachedCountAfterShift}");

        // Edit 2: add a new entity to SalesGroup only -> BillingRegistry + aggregator must stay Cached/Unchanged
        var extendedSalesTree = CSharpSyntaxTree.ParseText(
            shiftedSalesTree.ToString() + "\n[Entity<SalesGroup>]\npublic sealed class OrderLine { public int Id { get; set; } }\n",
            parseOptions,
            path: "Sales.cs",
            cancellationToken: ct);
        var extendedCompilation = shiftedCompilation.ReplaceSyntaxTree(shiftedSalesTree, extendedSalesTree);
        driver = driver.RunGenerators(extendedCompilation, ct);

        var groupEditSteps = driver.GetRunResult().Results[0].TrackedOutputSteps["SourceOutput"]
            .SelectMany(step => step.Outputs)
            .ToList();
        var cachedCountAfterGroupEdit = groupEditSteps.Count(o => o.Reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged);
        Assert.True(cachedCountAfterGroupEdit >= 2, $"Expected BillingRegistry + aggregator to stay Cached/Unchanged when only SalesGroup changed, got {cachedCountAfterGroupEdit}");
    }

    [Fact]
    public void FileLocalEntityConfiguration_IsSkippedByGenerator()
    {
        const string source = """
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;
            using SharpPersistence.Migrator.Configuration;
            namespace FileConfigDemo;

            public sealed class GroupA;

            [Entity<GroupA>]
            public sealed class Order { public int Id { get; set; } }

            [EntityConfiguration<Order>]
            file sealed class HiddenOrderConfig : IEntityConfiguration<Order>
            {
                public void Configure(EntityBuilder<Order> entity) { }
            }

            [EntityRegistry<GroupA>]
            public sealed partial class GroupARegistry : IEntityRegistry;
            """;

        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
        var tree = CSharpSyntaxTree.ParseText(source, parseOptions, path: "FileConfig.cs", cancellationToken: TestContext.Current.CancellationToken);
        var compilation = CSharpCompilation.Create(
            "FileConfigDemo",
            [tree],
            BaseReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [new EntityRegistryGenerator().AsSourceGenerator()],
            parseOptions: parseOptions);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out _, TestContext.Current.CancellationToken);

        var generatedSources = string.Join("\n", outputCompilation.SyntaxTrees.Skip(1).Select(t => t.ToString()));
        Assert.DoesNotContain("HiddenOrderConfig", generatedSources, StringComparison.Ordinal);
    }

    [Fact]
    public void EntityRegistryRoot_MultipleReplaceEntityAttributes_GeneratesCompilableBlock()
    {
        const string source = """
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;
            [assembly: EntityRegistryRoot]
            namespace MultiReplaceDemo;
            public readonly struct StubGroup : IEntityGroup;
            public readonly struct OwnerGroup : IEntityGroup;
            [Entity<StubGroup>] public sealed class StubA { public int Id { get; set; } }
            [Entity<StubGroup>] public sealed class StubB { public int Id { get; set; } }
            [Entity<OwnerGroup>] public sealed class OwnerA { public int Id { get; set; } }
            [Entity<OwnerGroup>] public sealed class OwnerB { public int Id { get; set; } }
            [EntityRegistry<StubGroup>] public sealed partial class StubRegistry : IEntityRegistry;
            [EntityRegistry<OwnerGroup>, ReplaceEntity<StubA, OwnerA>, ReplaceEntity<StubB, OwnerB>]
            public sealed partial class OwnerRegistry : IEntityRegistry;
            """;

        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
        var tree = CSharpSyntaxTree.ParseText(source, parseOptions, path: "MultiReplace.cs", cancellationToken: TestContext.Current.CancellationToken);
        var compilation = CSharpCompilation.Create("MultiReplaceDemo", [tree], BaseReferences, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(generators: [new EntityRegistryGenerator().AsSourceGenerator()], parseOptions: parseOptions);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var genDiagnostics, TestContext.Current.CancellationToken);

        Assert.Empty(genDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Empty(outputCompilation.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error));
        var generatedSources = string.Join("\n", outputCompilation.SyntaxTrees.Skip(1).Select(t => t.ToString()));
        Assert.Contains("r.Replace<global::MultiReplaceDemo.StubA, global::MultiReplaceDemo.OwnerA>();", generatedSources, StringComparison.Ordinal);
        Assert.Contains("r.Replace<global::MultiReplaceDemo.StubB, global::MultiReplaceDemo.OwnerB>();", generatedSources, StringComparison.Ordinal);
    }

    [Fact]
    public void EntityRegistryGenerator_EmitsExplicitIsReadOnly_MatchingAllEntityAttributesSemantics()
    {
        const string source = """
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;
            using SharpPersistence.Migrator.Builders;

            namespace ReadOnlyEmitDemo;

            public readonly struct GroupA : IEntityGroup;
            public readonly struct GroupB : IEntityGroup;

            [Entity<GroupA>(ReadOnly = true)]
            public sealed class ReadOnlyWithConfig { public int Id { get; set; } }

            [EntityConfiguration<ReadOnlyWithConfig>]
            public sealed class ReadOnlyWithConfigConfiguration : IEntityConfiguration<ReadOnlyWithConfig>
            {
                public void Configure(EntityBuilder<ReadOnlyWithConfig> builder) => builder.ToTable("ro_cfg");
            }

            [Entity<GroupA>(ReadOnly = true)]
            public sealed class ReadOnlyPlain { public int Id { get; set; } }

            [Entity<GroupA>(ReadOnly = true)]
            [Entity]
            public sealed class MixedReadOnly { public int Id { get; set; } }

            [EntityRegistry<GroupA>]
            public sealed partial class GroupARegistry : IEntityRegistry;
            """;

        var (outputComp, diags, runResult) = RunGenerators("ReadOnlyEmitDemo", source);

        Assert.Empty(diags);
        Assert.Empty(outputComp.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error));

        var registryGen = runResult.GeneratedTrees
            .Single(t => t.FilePath.EndsWith("GroupARegistry.g.cs", StringComparison.Ordinal))
            .GetText(TestContext.Current.CancellationToken)
            .ToString();

        Assert.Contains("registry.Map<global::ReadOnlyEmitDemo.ReadOnlyWithConfig>(configClass: new global::ReadOnlyEmitDemo.ReadOnlyWithConfigConfiguration(), isReadOnly: true);", registryGen);
        Assert.Contains("registry.Map<global::ReadOnlyEmitDemo.ReadOnlyPlain>(isReadOnly: true);", registryGen);
        Assert.Contains("registry.Map<global::ReadOnlyEmitDemo.MixedReadOnly>(isReadOnly: false);", registryGen);
    }

    [Fact]
    public void EntityIndexGenerator_WhitespaceShiftAndUnrelatedEdit_KeepsIndexCached()
    {
        var ct = TestContext.Current.CancellationToken;
        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);

        var entityTree = CSharpSyntaxTree.ParseText("""
            using SharpPersistence.Abstractions.Attributes;
            namespace IndexCacheDemo;
            public readonly struct BillingGroup : IEntityGroup;
            [Entity<BillingGroup>]
            public sealed class Invoice { public int Id { get; set; } }
            """, parseOptions, path: "Invoice.cs", cancellationToken: ct);
        var helperTree = CSharpSyntaxTree.ParseText("namespace IndexCacheDemo; public static class Helper { public static int V => 1; }", parseOptions, path: "Helper.cs", cancellationToken: ct);

        var compilation = CSharpCompilation.Create(
            "IndexCacheDemo",
            [entityTree, helperTree],
            BaseReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [new EntityIndexGenerator().AsSourceGenerator()],
            parseOptions: parseOptions,
            driverOptions: new GeneratorDriverOptions(default, trackIncrementalGeneratorSteps: true));

        driver = driver.RunGenerators(compilation, ct);
        Assert.Single(driver.GetRunResult().Results[0].GeneratedSources);

        var shiftedEntityTree = CSharpSyntaxTree.ParseText("""


            using SharpPersistence.Abstractions.Attributes;
            namespace IndexCacheDemo;
            public readonly struct BillingGroup : IEntityGroup;
            [Entity<BillingGroup>]
            public sealed class Invoice { public int Id { get; set; } }
            """, parseOptions, path: "Invoice.cs", cancellationToken: ct);
        var editedHelperTree = CSharpSyntaxTree.ParseText("namespace IndexCacheDemo; public static class Helper { public static int V => 2; }", parseOptions, path: "Helper.cs", cancellationToken: ct);

        driver = driver.RunGenerators(
            compilation.ReplaceSyntaxTree(entityTree, shiftedEntityTree).ReplaceSyntaxTree(helperTree, editedHelperTree),
            ct);

        var reasons = driver.GetRunResult().Results[0].TrackedOutputSteps
            .SelectMany(kv => kv.Value)
            .SelectMany(s => s.Outputs)
            .Select(o => o.Reason)
            .ToArray();

        Assert.NotEmpty(reasons);
        Assert.All(reasons, r => Assert.True(r is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged));
    }
}