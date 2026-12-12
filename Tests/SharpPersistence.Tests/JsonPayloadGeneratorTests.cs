using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using SharpPersistence.Abstractions.Attributes;
using SharpPersistence.Abstractions.Generators;
using SharpPersistence.Abstractions.ValueObjects;
using Shouldly;

namespace SharpPersistence.Tests;

public sealed class JsonPayloadGeneratorTests
{
    private static readonly MetadataReference[] BaseReferences =
    [
        MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(DateOnly).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(JsonPayloadAttribute).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(System.ComponentModel.EditorBrowsableAttribute).Assembly.Location),
        MetadataReference.CreateFromFile(
            System.Reflection.Assembly.Load("System.Runtime").Location)
    ];

    private static (CSharpCompilation OutputCompilation, GeneratorDriverRunResult Result) RunGenerator(
        string source,
        string assemblyName = "TestAssembly",
        params MetadataReference[] extraReferences)
    {
        var tree = CSharpSyntaxTree.ParseText(source);
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [tree],
            BaseReferences.Concat(extraReferences),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var generator = new JsonPayloadGenerator();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(generator);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out _);
        return ((CSharpCompilation)outputCompilation, driver.GetRunResult());
    }

    private static async Task<ImmutableArray<Diagnostic>> RunAnalyzerAsync(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source);
        var compilation = CSharpCompilation.Create(
            "AnalyzerTestAssembly",
            [tree],
            BaseReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var analyzer = new JsonPayloadBinderAnalyzer();
        var withAnalyzers = compilation.WithAnalyzers([analyzer]);
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public void Generates_Index_For_Class_Struct_Record_And_Assembly_Registrations()
    {
        var source = """
            using System;
            using SharpPersistence.Abstractions.Attributes;
            using SharpPersistence.Abstractions.ValueObjects;

            [assembly: RegisterJsonPayload<DateOnly>]
            [assembly: RegisterJsonPayload<KeyData<long, string>>]

            namespace Demo;

            [JsonPayload]
            public sealed class OrderPayload;

            [JsonPayload]
            public readonly struct StructPayload;

            [JsonPayload]
            public sealed record RecordPayload(string Name);

            [JsonPayload]
            public readonly record struct RecordStructPayload(int Id);
            """;

        var (output, result) = RunGenerator(source, "Demo.Domain");
        result.Diagnostics.ShouldBeEmpty();
        output.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

        var generated = result.GeneratedTrees.Single().ToString();
        generated.ShouldContain("typeof(global::Demo.OrderPayload)");
        generated.ShouldContain("typeof(global::Demo.StructPayload)");
        generated.ShouldContain("typeof(global::Demo.RecordPayload)");
        generated.ShouldContain("typeof(global::Demo.RecordStructPayload)");
        generated.ShouldContain("typeof(global::System.DateOnly)");
        generated.ShouldContain("typeof(global::SharpPersistence.Abstractions.ValueObjects.KeyData<long, string>)");
    }

    [Fact]
    public void Generates_Host_BindAll_Across_Referenced_And_Local_Assemblies_Without_Duplicates()
    {
        var moduleSource = """
            using System;
            using SharpPersistence.Abstractions.Attributes;

            [assembly: RegisterJsonPayload<DateOnly>]

            namespace Sales.Domain;

            [JsonPayload]
            public sealed record OrderMeta(string Code);
            """;

        var (moduleCompilation, moduleResult) = RunGenerator(moduleSource, "Sales.Domain");
        moduleResult.Diagnostics.ShouldBeEmpty();

        var hostSource = """
            using System;
            using SharpPersistence.Abstractions.Attributes;

            [assembly: RegisterJsonPayload<DateOnly>]

            namespace AppRoot;

            [JsonPayload]
            public sealed class HostPayload;

            [GenerateJsonPayloadBindings]
            public static partial class DapperJsonBinder
            {
                private static void Bind<T>() { }
            }
            """;

        var (hostCompilation, hostResult) = RunGenerator(
            hostSource,
            "AppRoot",
            moduleCompilation.ToMetadataReference());

        hostResult.Diagnostics.ShouldBeEmpty();
        hostCompilation.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

        var binderTree = hostResult.GeneratedTrees
            .Single(t => t.FilePath.EndsWith("JsonPayloadBindings.g.cs", StringComparison.Ordinal))
            .ToString();

        binderTree.ShouldContain("public static void BindAll()");
        binderTree.ShouldContain("Bind<global::AppRoot.HostPayload>();");
        binderTree.ShouldContain("Bind<global::Sales.Domain.OrderMeta>();");
        binderTree.ShouldContain("Bind<global::System.DateOnly>();");

        // Deduplicated: DateOnly registered in both module and host must appear only once
        binderTree.Split("Bind<global::System.DateOnly>();").Length.ShouldBe(2);
    }

    [Fact]
    public void Generates_Context_BindAll_For_Generic_Attribute()
    {
        var source = """
            using System.Collections.Generic;
            using SharpPersistence.Abstractions.Attributes;

            namespace AppRoot;

            [JsonPayload]
            public sealed record ItemPayload(string Key);

            [GenerateJsonPayloadBindings<List<string>>]
            public static partial class CollectorBinder
            {
                private static void Bind<T>(List<string> context) => context.Add(typeof(T).Name);
            }
            """;

        var (output, result) = RunGenerator(source, "AppRoot");
        result.Diagnostics.ShouldBeEmpty();
        output.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

        var binderTree = result.GeneratedTrees
            .Single(t => t.FilePath.EndsWith("JsonPayloadBindings.g.cs", StringComparison.Ordinal))
            .ToString();

        binderTree.ShouldContain("public static void BindAll(global::System.Collections.Generic.List<string> context)");
        binderTree.ShouldContain("Bind<global::AppRoot.ItemPayload>(context);");
    }

    [Fact]
    public void Reports_SPJP001_For_NonPublic_Abstract_And_OpenGeneric_Payload_Types()
    {
        var source = """
            using SharpPersistence.Abstractions.Attributes;

            namespace Demo;

            [JsonPayload]
            internal sealed class InternalPayload;

            [JsonPayload]
            public abstract class AbstractPayload;

            [JsonPayload]
            public sealed class GenericPayload<T>;
            """;

        var (_, result) = RunGenerator(source, "Demo");
        result.Diagnostics.Count(d => d.Id == "SPJP001").ShouldBe(3);
        result.GeneratedTrees.ShouldBeEmpty();
    }

    [Fact]
    public async Task Analyzer_Reports_SPJP002_When_Binder_Not_Static_Partial()
    {
        var source = """
            using SharpPersistence.Abstractions.Attributes;

            namespace AppRoot;

            [GenerateJsonPayloadBindings]
            public sealed class NotStaticPartialBinder
            {
                private static void Bind<T>() { }
            }
            """;

        var diagnostics = await RunAnalyzerAsync(source);
        diagnostics.ShouldContain(d => d.Id == "SPJP002");
    }

    [Fact]
    public async Task Analyzer_Reports_SPJP003_When_Bind_Method_Missing_Or_Constrained()
    {
        var missingSource = """
            using SharpPersistence.Abstractions.Attributes;

            namespace AppRoot;

            [GenerateJsonPayloadBindings]
            public static partial class MissingBindBinder;
            """;

        var missingDiags = await RunAnalyzerAsync(missingSource);
        missingDiags.ShouldContain(d => d.Id == "SPJP003");

        var constrainedSource = """
            using SharpPersistence.Abstractions.Attributes;

            namespace AppRoot;

            [GenerateJsonPayloadBindings]
            public static partial class ConstrainedBindBinder
            {
                private static void Bind<T>() where T : class { }
            }
            """;

        var constrainedDiags = await RunAnalyzerAsync(constrainedSource);
        constrainedDiags.ShouldContain(d => d.Id == "SPJP003");
    }

    [Fact]
    public void IncrementalCache_CrossAssemblyAndUnrelatedEdit_KeepsOutputsCached()
    {
        var ct = TestContext.Current.CancellationToken;
        var (refComp, _) = RunGenerator("""
            using SharpPersistence.Abstractions.Attributes;
            namespace RefModule;
            [JsonPayload]
            public sealed record RemotePayload(string Code);
            """, assemblyName: "RefModule");

        var appTree = CSharpSyntaxTree.ParseText("""
            using SharpPersistence.Abstractions.Attributes;
            namespace AppRoot;
            [JsonPayload]
            public sealed record LocalPayload(int Id);

            [GenerateJsonPayloadBindings]
            public static partial class PayloadBinder
            {
                private static void Bind<T>() { }
            }
            """, path: "App.cs", cancellationToken: ct);
        var helperTree = CSharpSyntaxTree.ParseText("namespace AppRoot; public static class Helper { public static int X => 1; }", path: "Helper.cs", cancellationToken: ct);

        var compilation = CSharpCompilation.Create(
            "AppRoot",
            [appTree, helperTree],
            [.. BaseReferences, refComp.ToMetadataReference()],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [new JsonPayloadGenerator().AsSourceGenerator()],
            driverOptions: new GeneratorDriverOptions(default, trackIncrementalGeneratorSteps: true));

        driver = driver.RunGenerators(compilation, ct);
        var run1 = driver.GetRunResult().Results[0];
        run1.GeneratedSources.Length.ShouldBeGreaterThanOrEqualTo(2);

        var updatedHelper = CSharpSyntaxTree.ParseText("namespace AppRoot; public static class Helper { public static int X => 2; }", path: "Helper.cs", cancellationToken: ct);
        driver = driver.RunGenerators(compilation.ReplaceSyntaxTree(helperTree, updatedHelper), ct);
        var run2 = driver.GetRunResult().Results[0];

        var sourceReasons = run2.TrackedOutputSteps
            .SelectMany(kv => kv.Value)
            .SelectMany(s => s.Outputs)
            .Select(o => o.Reason)
            .ToArray();

        sourceReasons.ShouldNotBeEmpty();
        sourceReasons.ShouldAllBe(r => r == IncrementalStepRunReason.Cached || r == IncrementalStepRunReason.Unchanged);
    }

    [Fact]
    public void ArrayAndNamedTuplePayloads_AndInterfaceKeywordBinder_CompileCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText("""
            using SharpPersistence.Abstractions.Attributes;

            [assembly: RegisterJsonPayload<byte[]>]
            [assembly: RegisterJsonPayload<(int, string)>]

            namespace @event;

            public partial interface IOuter
            {
                [GenerateJsonPayloadBindings]
                public static partial class @class
                {
                    private static void Bind<T>() { }
                }
            }
            """, path: "Payloads.cs", cancellationToken: ct);

        var compilation = CSharpCompilation.Create(
            "TupleArrayTest",
            [tree],
            BaseReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new JsonPayloadGenerator());
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var genDiags, ct);

        genDiags.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        var compileErrors = outputCompilation.GetDiagnostics(ct)
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToArray();
        compileErrors.ShouldBeEmpty();

        var generated = string.Join("\n", outputCompilation.SyntaxTrees.Skip(1).Select(t => t.ToString()));
        generated.ShouldContain("typeof(byte[])");
        generated.ShouldContain("typeof(global::System.ValueTuple<int, string>)");
        generated.ShouldContain("partial interface IOuter");
        generated.ShouldContain("static partial class @class");
    }

    [Fact]
    public void NotNullConstraintOnBind_IsRejected()
    {
        var ct = TestContext.Current.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText("""
            using SharpPersistence.Abstractions.Attributes;

            namespace App;

            [JsonPayload]
            public sealed record Sample(int Id);

            [GenerateJsonPayloadBindings]
            public static partial class BadBinder
            {
                private static void Bind<T>() where T : notnull { }
            }
            """, path: "BadBinder.cs", cancellationToken: ct);

        var compilation = CSharpCompilation.Create(
            "NotNullTest",
            [tree],
            BaseReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new JsonPayloadGenerator());
        var run = driver.RunGenerators(compilation, ct).GetRunResult();
        run.GeneratedTrees.ShouldNotContain(t => t.FilePath.Contains("JsonPayloadBindings", StringComparison.Ordinal));
    }

    [Fact]
    public void ReferencedAssembly_ArrayAndTuplePayloads_AreDiscoveredAndCompileCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        var refTree = CSharpSyntaxTree.ParseText("""
            using SharpPersistence.Abstractions.Attributes;

            [assembly: RegisterJsonPayload<RefModule.RemoteDto[]>]
            [assembly: RegisterJsonPayload<(int, string)>]

            namespace RefModule;

            public sealed record RemoteDto(string Code);
            """, path: "RefPayloads.cs", cancellationToken: ct);

        var refComp = CSharpCompilation.Create(
            "RefModuleArrayTuple",
            [refTree],
            BaseReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver refDriver = CSharpGeneratorDriver.Create(new JsonPayloadGenerator());
        refDriver.RunGeneratorsAndUpdateCompilation(refComp, out var refOutputComp, out var refGenDiags, ct);
        refGenDiags.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        refOutputComp.GetDiagnostics(ct).Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

        var appTree = CSharpSyntaxTree.ParseText("""
            using SharpPersistence.Abstractions.Attributes;

            namespace AppRoot;

            [GenerateJsonPayloadBindings]
            public static partial class RemoteBinder
            {
                private static void Bind<T>() { }
            }
            """, path: "AppBinder.cs", cancellationToken: ct);

        var appComp = CSharpCompilation.Create(
            "AppRootArrayTuple",
            [appTree],
            [.. BaseReferences, refOutputComp.ToMetadataReference()],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver appDriver = CSharpGeneratorDriver.Create(new JsonPayloadGenerator());
        appDriver.RunGeneratorsAndUpdateCompilation(appComp, out var appOutputComp, out var appGenDiags, ct);

        appGenDiags.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        appOutputComp.GetDiagnostics(ct).Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

        var generated = string.Join("\n", appOutputComp.SyntaxTrees.Skip(1).Select(t => t.ToString()));
        generated.ShouldContain("Bind<global::RefModule.RemoteDto[]>()");
        generated.ShouldContain("Bind<global::System.ValueTuple<int, string>>()");
    }
}
