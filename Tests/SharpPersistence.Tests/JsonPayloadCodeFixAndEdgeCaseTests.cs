using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using SharpPersistence.Abstractions.Attributes;
using SharpPersistence.Abstractions.CodeFixes;
using SharpPersistence.Abstractions.Generators;
using Shouldly;

namespace SharpPersistence.Tests;

public sealed class JsonPayloadCodeFixAndEdgeCaseTests
{
    private static readonly MetadataReference[] BaseReferences =
    [
        MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(DateOnly).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(List<>).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(JsonPayloadAttribute).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(System.ComponentModel.EditorBrowsableAttribute).Assembly.Location),
        MetadataReference.CreateFromFile(System.Reflection.Assembly.Load("System.Runtime").Location)
    ];

    private static async Task<(ImmutableArray<CodeAction> Actions, string? FixedText)> ApplyCodeFixAsync(string source)
    {
        var ct = TestContext.Current.CancellationToken;
        using var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        var documentId = DocumentId.CreateNewId(projectId);

        var solution = workspace.CurrentSolution
            .AddProject(projectId, "CodeFixTest", "CodeFixTest", LanguageNames.CSharp)
            .AddMetadataReferences(projectId, BaseReferences)
            .WithProjectCompilationOptions(projectId, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .AddDocument(documentId, "Test.cs", SourceText.From(source));

        var document = solution.GetDocument(documentId)!;
        var compilation = (await document.Project.GetCompilationAsync(ct))!;
        var withAnalyzers = compilation.WithAnalyzers([new JsonPayloadBinderAnalyzer()]);
        var diagnostics = await withAnalyzers.GetAnalyzerDiagnosticsAsync(ct);
        var spjp003 = diagnostics.First(d => d.Id == "SPJP003");

        var actions = new List<CodeAction>();
        var provider = new JsonPayloadBinderCodeFixProvider();
        var ctx = new CodeFixContext(
            document,
            spjp003,
            (action, _) => actions.Add(action),
            ct);

        await provider.RegisterCodeFixesAsync(ctx);
        if (actions.Count == 0)
        {
            return (ImmutableArray<CodeAction>.Empty, null);
        }

        var ops = await actions[0].GetOperationsAsync(ct);
        var applyOp = ops.OfType<ApplyChangesOperation>().Single();
        var updatedDoc = applyOp.ChangedSolution.GetDocument(documentId)!;
        var updatedText = (await updatedDoc.GetTextAsync(ct)).ToString();
        return ([.. actions], updatedText);
    }

    [Fact]
    public void Runtime_Generated_BindAll_Invokes_Bind_For_Real_Compiled_Payload()
    {
        var ct = TestContext.Current.CancellationToken;
        var source = """
            using System;
            using System.Collections.Generic;
            using SharpPersistence.Abstractions.Attributes;

            [assembly: RegisterJsonPayload<DateOnly>]

            namespace RuntimeTest;

            [JsonPayload]
            public sealed record SamplePayload(string Name);

            [GenerateJsonPayloadBindings<List<string>>]
            public static partial class SampleJsonBinder
            {
                private static void Bind<T>(List<string> context) => context.Add(typeof(T).Name);
            }
            """;

        var compilation = CSharpCompilation.Create(
            "RuntimeEmitTest",
            [CSharpSyntaxTree.ParseText(source, cancellationToken: ct)],
            BaseReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new JsonPayloadGenerator());
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _, ct);

        using var ms = new MemoryStream();
        var emitResult = output.Emit(ms, cancellationToken: ct);
        emitResult.Success.ShouldBeTrue();

        ms.Position = 0;
        var alc = new System.Runtime.Loader.AssemblyLoadContext("JsonPayloadRuntimeTest", isCollectible: true);
        try
        {
            var asm = alc.LoadFromStream(ms);
            var binderType = asm.GetType("RuntimeTest.SampleJsonBinder")!;
            var bindAll = binderType.GetMethod("BindAll")!;
            var bound = new List<string>();
            bindAll.Invoke(null, [bound]);

            bound.ShouldContain("SamplePayload");
            bound.ShouldContain("DateOnly");
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public async Task CodeFix_Adds_Bind_Method_To_Semicolon_And_Context_Binders()
    {
        var semicolonSource = """
            using SharpPersistence.Abstractions.Attributes;

            namespace AppRoot;

            [GenerateJsonPayloadBindings]
            public static partial class SemicolonBinder;
            """;

        var (actions1, fixed1) = await ApplyCodeFixAsync(semicolonSource);
        actions1.Length.ShouldBe(1);
        fixed1.ShouldNotBeNull();
        fixed1.ShouldContain("private static void Bind<T>()");
        fixed1.ShouldNotContain("SemicolonBinder;");

        var contextSource = """
            using System.Collections.Generic;
            using SharpPersistence.Abstractions.Attributes;

            namespace AppRoot;

            [GenerateJsonPayloadBindings<List<string>>]
            public static partial class ContextBinder
            {
            }
            """;

        var (actions2, fixed2) = await ApplyCodeFixAsync(contextSource);
        actions2.Length.ShouldBe(1);
        fixed2.ShouldNotBeNull();
        fixed2.ShouldContain("private static void Bind<T>(");
        fixed2.ShouldContain("context)");
    }

    [Fact]
    public async Task CodeFix_Fixes_Invalid_Bind_InPlace_Without_Adding_Duplicate()
    {
        var constrainedSource = """
            using SharpPersistence.Abstractions.Attributes;

            namespace AppRoot;

            [GenerateJsonPayloadBindings]
            public static partial class ConstrainedBinder
            {
                private static void Bind<T>() where T : class { }
            }
            """;

        var (actions, fixedText) = await ApplyCodeFixAsync(constrainedSource);
        actions.Length.ShouldBe(1);
        actions[0].Title.ShouldBe("Fix Bind<T> method signature");
        fixedText.ShouldNotBeNull();
        fixedText.ShouldNotContain("where T");
        fixedText.IndexOf("Bind<T>", StringComparison.Ordinal)
            .ShouldBe(fixedText.LastIndexOf("Bind<T>", StringComparison.Ordinal));
    }

    [Fact]
    public void Dual_Binding_Attributes_On_Same_Class_Generate_Without_HintName_Collision()
    {
        var source = """
            using System.Collections.Generic;
            using SharpPersistence.Abstractions.Attributes;

            namespace AppRoot;

            [JsonPayload]
            public sealed record DualPayload(int Id);

            [GenerateJsonPayloadBindings]
            [GenerateJsonPayloadBindings<List<string>>]
            public static partial class DualBinder
            {
                private static void Bind<T>() { }
                private static void Bind<T>(List<string> context) => context.Add(typeof(T).Name);
            }
            """;

        var ct = TestContext.Current.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: ct);
        var compilation = CSharpCompilation.Create(
            "DualApp",
            [tree],
            BaseReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new JsonPayloadGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _, ct);
        var result = driver.GetRunResult();

        result.Diagnostics.ShouldBeEmpty();
        output.GetDiagnostics(ct)
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ShouldBeEmpty();

        var binderFiles = result.GeneratedTrees
            .Where(t => t.FilePath.EndsWith("JsonPayloadBindings.g.cs", StringComparison.Ordinal))
            .ToArray();
        binderFiles.Length.ShouldBe(2);
    }

    [Fact]
    public void Accepts_Valid_Array_And_Reports_SPJP001_For_Invalid_Array_Element_And_Respects_DisableDiscovery()
    {
        var ct = TestContext.Current.CancellationToken;
        var arraySource = """
            using System;
            using SharpPersistence.Abstractions.Attributes;

            [assembly: RegisterJsonPayload<int[]>]
            [assembly: RegisterJsonPayload<IDisposable[]>]
            """;

        var arrayCompilation = CSharpCompilation.Create(
            "ArrayTest",
            [CSharpSyntaxTree.ParseText(arraySource, cancellationToken: ct)],
            BaseReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver arrayDriver = CSharpGeneratorDriver.Create(new JsonPayloadGenerator());
        arrayDriver = arrayDriver.RunGeneratorsAndUpdateCompilation(arrayCompilation, out _, out _, ct);
        var arrayDiagnostics = arrayDriver.GetRunResult().Diagnostics;
        arrayDiagnostics.Count(d => d.Id == "SPJP001").ShouldBe(1);

        var disabledSource = """
            using SharpPersistence.Abstractions.Attributes;

            [assembly: DisableJsonPayloadDiscovery]

            namespace AppRoot;

            [JsonPayload]
            public sealed record DisabledPayload(string Value);

            [GenerateJsonPayloadBindings]
            public static partial class DisabledBinder
            {
                private static void Bind<T>() { }
            }
            """;

        var disabledCompilation = CSharpCompilation.Create(
            "DisabledTest",
            [CSharpSyntaxTree.ParseText(disabledSource, cancellationToken: ct)],
            BaseReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver disabledDriver = CSharpGeneratorDriver.Create(new JsonPayloadGenerator());
        disabledDriver = disabledDriver.RunGeneratorsAndUpdateCompilation(disabledCompilation, out _, out _, ct);
        var disabledResult = disabledDriver.GetRunResult();

        disabledResult.GeneratedTrees.ShouldNotContain(t => t.FilePath.Contains("JsonPayloadIndex_"));
        var binderText = disabledResult.GeneratedTrees
            .Single(t => t.FilePath.EndsWith("JsonPayloadBindings.g.cs", StringComparison.Ordinal))
            .ToString();
        binderText.ShouldNotContain("DisabledPayload");
    }

    [Fact]
    public async Task Internal_Binder_With_Internal_Context_Compiles_And_File_Binder_Reports_SPJP002()
    {
        var ct = TestContext.Current.CancellationToken;
        var internalSource = """
            using SharpPersistence.Abstractions.Attributes;

            namespace AppRoot;

            [JsonPayload]
            public sealed record InternalTestPayload(int Id);

            internal sealed class InternalContext;

            [GenerateJsonPayloadBindings<InternalContext>]
            internal static partial class InternalBinder
            {
                private static void Bind<T>(InternalContext context) { }
            }
            """;

        var internalCompilation = CSharpCompilation.Create(
            "InternalTest",
            [CSharpSyntaxTree.ParseText(internalSource, cancellationToken: ct)],
            BaseReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new JsonPayloadGenerator());
        driver.RunGeneratorsAndUpdateCompilation(internalCompilation, out var output, out _, ct);
        output.GetDiagnostics(ct).Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

        var fileSource = """
            using SharpPersistence.Abstractions.Attributes;

            namespace AppRoot;

            [GenerateJsonPayloadBindings]
            file static partial class FileLocalBinder
            {
                private static void Bind<T>() { }
            }
            """;

        var fileCompilation = CSharpCompilation.Create(
            "FileLocalTest",
            [CSharpSyntaxTree.ParseText(fileSource, cancellationToken: ct)],
            BaseReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var fileDiags = await fileCompilation
            .WithAnalyzers([new JsonPayloadBinderAnalyzer()])
            .GetAnalyzerDiagnosticsAsync(ct);

        fileDiags.ShouldContain(d => d.Id == "SPJP002");
    }

    [Fact]
    public async Task RefStruct_RefParam_InternalArrayContext_And_SplitPartial_BehaveCorrectly()
    {
        var ct = TestContext.Current.CancellationToken;
        var source = """
            using System;
            using SharpPersistence.Abstractions.Attributes;

            namespace AppRoot;

            [JsonPayload]
            public ref struct RefSlicePayload;

            [JsonPayload]
            public sealed record ValidPayload(int Id);

            internal sealed class InternalCtx;

            [GenerateJsonPayloadBindings<InternalCtx[]>]
            public static partial class ArrayCtxBinder
            {
                private static void Bind<T>(InternalCtx[] context) { }
            }

            [GenerateJsonPayloadBindings<string>]
            public static partial class RefParamBinder
            {
                private static void Bind<T>(ref string context) { }
            }

            [GenerateJsonPayloadBindings]
            public static partial class SplitBinder { }

            [Obsolete]
            public static partial class SplitBinder { }
            """;

        var compilation = CSharpCompilation.Create(
            "EdgeAuditTest",
            [CSharpSyntaxTree.ParseText(source, cancellationToken: ct)],
            BaseReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new JsonPayloadGenerator());
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var genDiags, ct);

        genDiags.ShouldContain(d => d.Id == "SPJP001" && d.GetMessage().Contains("RefSlicePayload", StringComparison.Ordinal));
        output.GetDiagnostics(ct).Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

        var analyzerDiags = await compilation
            .WithAnalyzers([new JsonPayloadBinderAnalyzer()])
            .GetAnalyzerDiagnosticsAsync(ct);

        analyzerDiags.Count(d => d.Id == "SPJP003" && d.GetMessage().Contains("RefParamBinder", StringComparison.Ordinal)).ShouldBe(1);
        analyzerDiags.Count(d => d.Id == "SPJP003" && d.GetMessage().Contains("SplitBinder", StringComparison.Ordinal)).ShouldBe(1);
    }
}
