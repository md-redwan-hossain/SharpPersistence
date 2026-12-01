using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using SharpPersistence.Abstractions;
using SharpPersistence.Generators;

namespace SharpPersistence.Tests;

public sealed class SqlStorageExtensionGeneratorTests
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

        refs.Add(MetadataReference.CreateFromFile(typeof(IParsedSqlStorage).Assembly.Location));
        return [.. refs];
    }

    private sealed class InMemoryAdditionalText(string path, string content) : AdditionalText
    {
        private readonly SourceText _text = SourceText.From(content);
        public override string Path => path;
        public override SourceText GetText(CancellationToken cancellationToken = default) => _text;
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
        RunGenerator(
            IEnumerable<(string Path, string Content)> sqlFiles,
            string? csharpSource = null,
            Dictionary<string, string>? buildProps = null)
    {
        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
        var trees = new List<SyntaxTree>
        {
            CSharpSyntaxTree.ParseText("global using System;", parseOptions)
        };

        if (!string.IsNullOrWhiteSpace(csharpSource))
        {
            trees.Add(CSharpSyntaxTree.ParseText(csharpSource, parseOptions));
        }

        var compilation = CSharpCompilation.Create(
            "Billing.Infrastructure",
            trees,
            BaseReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        AdditionalText[] additionalTexts = [.. sqlFiles.Select(f => new InMemoryAdditionalText(f.Path, f.Content))];
        IIncrementalGenerator[] generators = [new SqlStorageExtensionGenerator()];

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: generators.Select(GeneratorExtensions.AsSourceGenerator),
            additionalTexts: additionalTexts,
            parseOptions: parseOptions,
            optionsProvider: buildProps is not null ? new DictOptionsProvider(buildProps) : null);

        driver = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out var outputCompilation,
            out var diagnostics,
            TestContext.Current.CancellationToken);

        return ((CSharpCompilation)outputCompilation, diagnostics, driver.GetRunResult());
    }

    [Fact]
    public void GeneratesExtensionMethods_WithGetAndSqlConventions_AndCompilesCleanly()
    {
        const string billingSql = """
            -- #start# get_customer_balance
            SELECT COALESCE(SUM(amount), 0)
            FROM billing.ledger_entries
            WHERE customer_id = @customer_id;
            -- #end# get_customer_balance

            -- #start# insert_order
            INSERT INTO sales.orders (id) VALUES (@id);
            -- #end# insert_order

            -- #start# get_balance_sql
            SELECT 1;
            -- #end# get_balance_sql
            """;

        const string reportsSql = """
            -- #start# monthly_revenue
            SELECT 42;
            -- #end# monthly_revenue
            """;

        const string callerCode = """
            using SharpPersistence.Abstractions;
            using MyApp.Billing;

            namespace Caller;

            public static class Usage
            {
                public static string[] ReadAll(IParsedSqlStorage storage) =>
                [
                    storage.GetCustomerBalanceSql(),
                    storage.GetInsertOrderSql(),
                    storage.GetBalanceSql(),
                    storage.GetMonthlyRevenueSql()
                ];
            }
            """;

        var (outputComp, diags, runResult) = RunGenerator(
            [
                (@"D:\Repo\Billing\Queries\Billing.sql", billingSql),
                (@"D:\Repo\Billing\Queries\Reports.sql", reportsSql)
            ],
            csharpSource: callerCode,
            buildProps: new Dictionary<string, string>
            {
                ["build_property.RootNamespace"] = "MyApp.Billing",
                ["build_property.ProjectDir"] = @"D:\Repo\Billing\"
            });

        Assert.Empty(diags);
        Assert.Empty(outputComp.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(d => d.Severity == DiagnosticSeverity.Error));

        var generatedTree = Assert.Single(runResult.GeneratedTrees);
        var generatedCode = generatedTree.GetText(TestContext.Current.CancellationToken).ToString();

        Assert.Contains("namespace MyApp.Billing;", generatedCode);
        Assert.Contains("public static string GetCustomerBalanceSql(this global::SharpPersistence.Abstractions.IParsedSqlStorage storage)", generatedCode);
        Assert.Contains("=> storage[\"get_customer_balance\"];", generatedCode);
        Assert.Contains("public static string GetInsertOrderSql(this global::SharpPersistence.Abstractions.IParsedSqlStorage storage)", generatedCode);
        Assert.Contains("public static string GetBalanceSql(this global::SharpPersistence.Abstractions.IParsedSqlStorage storage)", generatedCode);
        Assert.Contains("public static string GetMonthlyRevenueSql(this global::SharpPersistence.Abstractions.IParsedSqlStorage storage)", generatedCode);
        Assert.Contains("Queries/Billing.sql", generatedCode);
        Assert.DoesNotContain("SqlTags", generatedCode);
    }

    [Fact]
    public void ReportsDiagnostics_ForUnclosedOrphanEmptyDuplicateAndCollidingTags()
    {
        const string badSqlA = """
            -- #start# unclosed_query
            SELECT 1;

            -- #end# orphan_end

            -- #start# empty_query
            -- #end# empty_query

            -- #start# dup_query
            SELECT 1;
            -- #end# dup_query

            -- #start# customer_balance
            SELECT 1;
            -- #end# customer_balance
            """;

        const string badSqlB = """
            -- #start# dup_query
            SELECT 2;
            -- #end# dup_query

            -- #start# get_customer_balance
            SELECT 2;
            -- #end# get_customer_balance
            """;

        var (_, diags, _) = RunGenerator(
            [
                (@"D:\Repo\Queries\A.sql", badSqlA),
                (@"D:\Repo\Queries\B.sql", badSqlB)
            ]);

        var ids = diags.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("SPSQL001", ids);
        Assert.Contains("SPSQL002", ids);
        Assert.Contains("SPSQL003", ids);
        Assert.Contains("SPSQL004", ids);
        Assert.Contains("SPSQL005", ids);
    }

    [Fact]
    public void OptOutProperty_SkipsGeneration()
    {
        const string sql = """
            -- #start# ping
            SELECT 1;
            -- #end# ping
            """;

        var (_, diags, runResult) = RunGenerator(
            [(@"D:\Repo\Queries\Ping.sql", sql)],
            buildProps: new Dictionary<string, string>
            {
                ["build_property.SharpPersistenceGenerateSqlExtensions"] = "false"
            });

        Assert.Empty(diags);
        Assert.Empty(runResult.GeneratedTrees);
    }

    [Fact]
    public async Task SqlTagUsageAnalyzer_ReportsSpsql006ForUnknownTag_AndAllowsLocalAndCrossAssemblyTags()
    {
        const string billingSql = """
            -- #start# get_invoice
            SELECT 1;
            -- #end# get_invoice
            """;

        // Simulate referenced module assembly that had SqlStorageExtensionGenerator run on it
        var (billingComp, _, _) = RunGenerator([(@"D:\Repo\Billing\Queries.sql", billingSql)]);
        var billingRef = billingComp.ToMetadataReference();

        const string apiSql = """
            -- #start# local_ping
            SELECT 1;
            -- #end# local_ping
            """;

        const string apiCode = """
            using SharpPersistence.Abstractions;

            namespace Api;

            public static class Queries
            {
                public static void Run(IParsedSqlStorage storage)
                {
                    _ = storage["local_ping"];             // valid local
                    _ = storage["get_invoice"];            // valid cross-assembly
                    _ = storage["does_not_exist"];         // SPSQL006
                    storage.TryGetParsedSql("bad_tag", out _); // SPSQL006
                }
            }
            """;

        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "Api",
            [CSharpSyntaxTree.ParseText(apiCode, parseOptions, cancellationToken: TestContext.Current.CancellationToken)],
            BaseReferences.Concat([billingRef]),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var analyzerOptions = new AnalyzerOptions([new InMemoryAdditionalText(@"D:\Repo\Api\Local.sql", apiSql)]);
        var compWithAnalyzers = compilation.WithAnalyzers([new SqlTagUsageAnalyzer()], analyzerOptions);
        var analyzerDiags = await compWithAnalyzers.GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);

        var spsql006 = analyzerDiags.Where(d => d.Id == "SPSQL006").ToList();
        Assert.Equal(2, spsql006.Count);
        Assert.Contains(spsql006, d => d.GetMessage().Contains("does_not_exist"));
        Assert.Contains(spsql006, d => d.GetMessage().Contains("bad_tag"));
    }

    [Fact]
    public void SqlStorageExtensionGenerator_ReportsSpsql001_OnOverlappingStartTags()
    {
        const string sql = """
            -- #start# outer_query
            SELECT 1;
            -- #start# inner_query
            SELECT 2;
            -- #end# outer_query
            -- #end# inner_query
            """;

        var (_, diags, runResult) = RunGenerator([(@"D:\Repo\App\Overlap.sql", sql)]);

        Assert.Contains(diags, d => d.Id == "SPSQL001" && d.GetMessage().Contains("inner_query"));
        var generated = string.Concat(runResult.GeneratedTrees.Select(t => t.GetText(TestContext.Current.CancellationToken).ToString()));
        Assert.DoesNotContain("GetOuterQuerySql", generated);
    }

    [Fact]
    public void SqlStorageExtensionGenerator_WhitespaceShiftInSqlAndUnrelatedCSharpEdit_KeepsEmitStepCached()
    {
        var ct = TestContext.Current.CancellationToken;
        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);

        const string sql = """
            -- #start# get_orders
            SELECT * FROM orders;
            -- #end# get_orders
            """;

        var csTree = CSharpSyntaxTree.ParseText("namespace SqlCacheDemo; public sealed class Helper { public int X => 1; }", parseOptions, path: "Helper.cs", cancellationToken: ct);
        var compilation = CSharpCompilation.Create(
            "SqlCacheDemo",
            [csTree],
            BaseReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        AdditionalText sqlFile = new InMemoryAdditionalText(@"D:\Repo\App\Orders.sql", sql);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [new SqlStorageExtensionGenerator().AsSourceGenerator()],
            additionalTexts: [sqlFile],
            parseOptions: parseOptions,
            driverOptions: new GeneratorDriverOptions(default, trackIncrementalGeneratorSteps: true));

        driver = driver.RunGenerators(compilation, ct);

        // Shift line numbers in the .sql file AND edit an unrelated C# file
        AdditionalText shiftedSqlFile = new InMemoryAdditionalText(@"D:\Repo\App\Orders.sql", "\n\n-- leading comment\n" + sql);
        var updatedCsTree = CSharpSyntaxTree.ParseText("namespace SqlCacheDemo; public sealed class Helper { public int X => 2; }", parseOptions, path: "Helper.cs", cancellationToken: ct);
        driver = driver.ReplaceAdditionalText(sqlFile, shiftedSqlFile);
        driver = driver.RunGenerators(compilation.ReplaceSyntaxTree(csTree, updatedCsTree), ct);

        var outputSteps = driver.GetRunResult().Results[0].TrackedOutputSteps["SourceOutput"]
            .SelectMany(step => step.Outputs)
            .ToList();

        Assert.NotEmpty(outputSteps);
        Assert.All(outputSteps, o =>
            Assert.True(
                o.Reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged,
                $"Expected Cached/Unchanged for SqlStorageExtensionGenerator outputs after whitespace shift, got {o.Reason}"));
    }
}