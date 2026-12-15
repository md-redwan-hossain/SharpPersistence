using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SharpPersistence.Abstractions.CodeFixes;
using SharpPersistence.Abstractions.Generators;
using SharpPersistence.Attributes;
using SharpPersistence.EfCore;
using SharpPersistence.Enums;
using SharpPersistence.Parsers;
using Shouldly;

namespace SharpPersistence.Tests;

public sealed class ProductionAuditRegressionTests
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

    private sealed class AuditItem
    {
        public int Id { get; set; }
        public string Group { get; set; } = string.Empty;
        public int Rank { get; set; }
        public bool IsDeleted { get; set; }
    }

    private sealed class AuditProjection
    {
        public string Group { get; init; } = string.Empty;
        public int Rank { get; init; }
    }

    private sealed class AuditDbContext(DbContextOptions<AuditDbContext> options) : DbContext(options)
    {
        public DbSet<AuditItem> Items => Set<AuditItem>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<AuditItem>().HasQueryFilter(x => !x.IsDeleted);
        }
    }

    private sealed class AuditRepository(AuditDbContext context) : RepositoryCore<AuditItem, AuditDbContext>(context);

    [Fact]
    public async Task OrderedEntityProjectedQuery_ChainedOrderBy_PreservesPrimarySort()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(ct);

        var options = new DbContextOptionsBuilder<AuditDbContext>()
            .UseSqlite(connection)
            .Options;

        await using var db = new AuditDbContext(options);
        await db.Database.EnsureCreatedAsync(ct);
        db.Items.AddRange(
            new AuditItem { Id = 1, Group = "B", Rank = 1 },
            new AuditItem { Id = 2, Group = "A", Rank = 2 },
            new AuditItem { Id = 3, Group = "A", Rank = 1 },
            new AuditItem { Id = 4, Group = "B", Rank = 2 });
        await db.SaveChangesAsync(ct);

        IRepositoryCore<AuditItem> repo = new AuditRepository(db);
        var asc = await repo.Query()
            .Select(x => new AuditProjection { Group = x.Group, Rank = x.Rank })
            .OrderBy(x => x.Group)
            .OrderBy(x => x.Rank)
            .GetAllAsync(ct);

        asc.Select(x => (x.Group, x.Rank)).ShouldBe([("A", 1), ("A", 2), ("B", 1), ("B", 2)]);

        var desc = await repo.Query()
            .Select(x => new AuditProjection { Group = x.Group, Rank = x.Rank })
            .OrderByDesc(x => x.Group)
            .OrderByDesc(x => x.Rank)
            .GetAllAsync(ct);

        desc.Select(x => (x.Group, x.Rank)).ShouldBe([("B", 2), ("B", 1), ("A", 2), ("A", 1)]);
    }

    [Fact]
    public void IRepositoryCore_ExposesTwoParameterRemoveManyDirectIgnoringFiltersAsync()
    {
        var methods = typeof(IRepositoryCore<AuditItem>)
            .GetMethods()
            .Where(m => m.Name == nameof(IRepositoryCore<AuditItem>.RemoveManyDirectIgnoringFiltersAsync))
            .ToList();

        methods.Count.ShouldBe(2);
        methods.ShouldContain(m => m.GetParameters().Length == 2);
        methods.ShouldContain(m => m.GetParameters().Length == 3);
    }

    private sealed class ShiftEntity
    {
        public TimeOnly OpensAt { get; set; }
    }

    [Fact]
    public void SqlCheckConstraintBuilder_OracleTimeOnly_EmitsIntervalDayToSecondLiteral()
    {
        var cc = new SqlCheckConstraintBuilder<ShiftEntity>
        {
            Dialect = SqlDialect.Oracle,
            IdentifierCase = SqlIdentifierCase.UpperSnakeCase,
            DelimitIdentifiers = true
        };

        string sql = cc.Column(x => x.OpensAt).GreaterThanOrEqual(new TimeOnly(9, 30, 0));
        sql.ShouldContain("INTERVAL '0 09:30:00' DAY(1) TO SECOND(7)");
    }

    [Fact]
    public void SqlParser_MultilinePostgresArrayAndSpacedSubscript_DoesNotCorruptBlockEnd()
    {
        const string sql = """
            -- #start# pg_array_test
            SELECT ARRAY
            ['a]b', '-- #end# pg_array_test'] AS arr,
            (ARRAY['x]y']) [1] AS first_val;
            -- #end# pg_array_test
            """;

        var storage = new SqlParser().ParseFromString(sql);
        var body = storage["pg_array_test"];
        body.ShouldContain("first_val");
    }

    [Fact]
    public async Task JsonPayloadBinderAnalyzer_RecordClass_ReportsSpjp002()
    {
        var ct = TestContext.Current.CancellationToken;
        const string source = """
            using SharpPersistence.Attributes;
            namespace TestApp;

            [GenerateJsonPayloadBindings]
            public partial record InvalidRecordBinder;
            """;

        var compilation = CSharpCompilation.Create(
            "RecordBinderTest",
            [CSharpSyntaxTree.ParseText(source, cancellationToken: ct)],
            BaseReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var withAnalyzers = compilation.WithAnalyzers([new JsonPayloadBinderAnalyzer()]);
        var diags = await withAnalyzers.GetAnalyzerDiagnosticsAsync(ct);

        diags.ShouldContain(d => d.Id == "SPJP002");
    }

    [Fact]
    public async Task JsonPayloadGeneratorAndAnalyzer_NullableAndNonNullableContext_DeduplicatedWithoutCs0111()
    {
        var ct = TestContext.Current.CancellationToken;
        const string source = """
            #nullable enable
            using SharpPersistence.Attributes;
            namespace TestApp;

            public sealed class MyContext;

            [JsonPayload]
            public sealed class SamplePayload { public int Id { get; set; } }

            [GenerateJsonPayloadBindings<MyContext>]
            [GenerateJsonPayloadBindings<MyContext?>]
            public static partial class DualContextBinder
            {
                private static void Bind<T>(MyContext context) { }
            }
            """;

        var compilation = CSharpCompilation.Create(
            "NullableContextDedupeTest",
            [CSharpSyntaxTree.ParseText(source, cancellationToken: ct)],
            BaseReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var driver = CSharpGeneratorDriver.Create(new JsonPayloadGenerator());
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputComp, out _, ct);

        outputComp.GetDiagnostics(ct).Where(d => d.Id == "CS0111").ShouldBeEmpty();

        var withAnalyzers = compilation.WithAnalyzers([new JsonPayloadBinderAnalyzer()]);
        var analyzerDiags = await withAnalyzers.GetAnalyzerDiagnosticsAsync(ct);
        analyzerDiags.ShouldBeEmpty();
    }

    [Fact]
    public async Task JsonPayloadBinderCodeFix_PartialSignatureAndUnsafeExpressionBody_HandledSafely()
    {
        var ct = TestContext.Current.CancellationToken;
        const string partialSource = """
            using SharpPersistence.Attributes;
            namespace TestApp;

            [GenerateJsonPayloadBindings]
            public static partial class PartialMethodBinder
            {
                private static partial int Bind<T>();
            }
            """;

        var (_, fixedPartial) = await ApplySingleCodeFixAsync(partialSource, ct);
        fixedPartial.ShouldNotBeNull();
        fixedPartial.ShouldNotContain("partial void Bind");
        fixedPartial.ShouldContain("void Bind<T>()");

        const string unsafeExprSource = """
            using SharpPersistence.Attributes;
            namespace TestApp;

            [GenerateJsonPayloadBindings]
            public static partial class UnsafeExprBinder
            {
                private static bool _enabled = true;
                private static bool TryReg<T>() => true;
                private static bool Bind<T>() => _enabled && TryReg<T>();
            }
            """;

        var (unsafeActions, _) = await ApplySingleCodeFixAsync(unsafeExprSource, ct);
        unsafeActions.ShouldBeEmpty();
    }

    [Fact]
    public async Task JsonPayloadBinderCodeFix_FixAll_AddsAllMissingBindStubsOnSingleClass()
    {
        var ct = TestContext.Current.CancellationToken;
        const string source = """
            using SharpPersistence.Attributes;
            namespace TestApp;

            public sealed class CtxA;
            public sealed class CtxB;

            [GenerateJsonPayloadBindings]
            [GenerateJsonPayloadBindings<CtxA>]
            [GenerateJsonPayloadBindings<CtxB>]
            public static partial class MultiContextBinder
            {
            }
            """;

        using var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        var documentId = DocumentId.CreateNewId(projectId);
        var solution = workspace.CurrentSolution
            .AddProject(projectId, "FixAllTest", "FixAllTest", LanguageNames.CSharp)
            .AddMetadataReferences(projectId, BaseReferences)
            .WithProjectCompilationOptions(projectId, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .AddDocument(documentId, "Test.cs", SourceText.From(source));

        var document = solution.GetDocument(documentId)!;
        var compilation = (await document.Project.GetCompilationAsync(ct))!;
        var diags = await compilation.WithAnalyzers([new JsonPayloadBinderAnalyzer()]).GetAnalyzerDiagnosticsAsync(ct);
        var spjp003 = diags.Where(d => d.Id == "SPJP003").ToImmutableArray();
        spjp003.Length.ShouldBe(3);

        var provider = new JsonPayloadBinderCodeFixProvider();
        var fixAll = provider.GetFixAllProvider();
        fixAll.ShouldNotBeNull();

        var fixAllContext = new FixAllContext(
            document,
            provider,
            FixAllScope.Document,
            "Generate Bind<T> method",
            ["SPJP003"],
            new SimpleDiagnosticProvider(spjp003),
            ct);

        var action = await fixAll.GetFixAsync(fixAllContext);
        action.ShouldNotBeNull();
        var ops = await action.GetOperationsAsync(ct);
        var applyOp = ops.OfType<ApplyChangesOperation>().Single();
        var updatedText = (await applyOp.ChangedSolution.GetDocument(documentId)!.GetTextAsync(ct)).ToString();

        updatedText.ShouldContain("Bind<T>()");
        updatedText.ShouldContain("CtxA context");
        updatedText.ShouldContain("CtxB context");
    }

    [Fact]
    public void JsonPayloadIndexAttribute_AllowsMultipleChunks()
    {
        var usage = typeof(SharpPersistence.Attributes.JsonPayloadIndexAttribute)
            .GetCustomAttributes(typeof(AttributeUsageAttribute), inherit: false)
            .OfType<AttributeUsageAttribute>()
            .Single();

        usage.AllowMultiple.ShouldBeTrue();
    }

    [Theory]
    [InlineData("-- @query Test\nSELECT 1 /* unclosed comment")]
    [InlineData("-- @query Test\nSELECT 'unclosed string")]
    [InlineData("-- @query Test\nSELECT $$unclosed dollar")]
    public void SqlParser_RejectsUnclosedConstructAtEof(string sql)
    {
        var ex = Should.Throw<Exception>(() =>
            new SharpPersistence.Parsers.SqlParser().ParseFromString(sql));
        ex.Message.ShouldContain("Unclosed");
    }

    [Fact]
    public void SqlCheckConstraintGenerator_FormatsNegativeIntegersWithInvariantCulture()
    {
        var prev = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("fi-FI");
#pragma warning disable CS0618
            var gen = new SharpPersistence.Generators.SqlCheckConstraintGenerator(
                SharpPersistence.Enums.Rdbms.PostgreSql,
                SharpPersistence.Enums.SqlNamingConvention.LowerSnakeCase);
            var sqlBetween = gen.Between("Balance", -100, -10);
            var sqlIn = gen.In("Code", [-5, -1, 0]);
#pragma warning restore CS0618

            sqlBetween.ShouldContain("-100");
            sqlBetween.ShouldContain("-10");
            sqlBetween.ShouldNotContain("\u2212");
            sqlIn.ShouldContain("-5, -1, 0");
            sqlIn.ShouldNotContain("\u2212");
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = prev;
        }
    }

    private static async Task<(ImmutableArray<CodeAction> Actions, string? FixedText)> ApplySingleCodeFixAsync(
        string source,
        CancellationToken ct)
    {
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
        var diags = await compilation.WithAnalyzers([new JsonPayloadBinderAnalyzer()]).GetAnalyzerDiagnosticsAsync(ct);
        var target = diags.FirstOrDefault(d => d.Id == "SPJP003");
        if (target is null)
        {
            return ([], null);
        }

        var actions = new List<CodeAction>();
        var provider = new JsonPayloadBinderCodeFixProvider();
        await provider.RegisterCodeFixesAsync(new CodeFixContext(
            document,
            target,
            (a, _) => actions.Add(a),
            ct));

        if (actions.Count == 0)
        {
            return ([], null);
        }

        var ops = await actions[0].GetOperationsAsync(ct);
        var apply = ops.OfType<ApplyChangesOperation>().Single();
        var text = (await apply.ChangedSolution.GetDocument(documentId)!.GetTextAsync(ct)).ToString();
        return ([.. actions], text);
    }

    private sealed class SimpleDiagnosticProvider(ImmutableArray<Diagnostic> diagnostics)
        : FixAllContext.DiagnosticProvider
    {
        public override Task<IEnumerable<Diagnostic>> GetAllDiagnosticsAsync(Project project, CancellationToken cancellationToken) =>
            Task.FromResult<IEnumerable<Diagnostic>>(diagnostics);

        public override Task<IEnumerable<Diagnostic>> GetDocumentDiagnosticsAsync(Document document, CancellationToken cancellationToken) =>
            Task.FromResult<IEnumerable<Diagnostic>>(diagnostics);

        public override Task<IEnumerable<Diagnostic>> GetProjectDiagnosticsAsync(Project project, CancellationToken cancellationToken) =>
            Task.FromResult<IEnumerable<Diagnostic>>(diagnostics);
    }
}
