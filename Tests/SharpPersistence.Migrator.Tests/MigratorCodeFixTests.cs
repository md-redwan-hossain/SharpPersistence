using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.Text;
using SharpPersistence.Migrator.CodeFixes;
using Shouldly;

namespace SharpPersistence.Migrator.Tests;

public sealed class MigratorCodeFixTests
{
    private static async Task<string> ApplyCodeFixAsync(
        CodeFixProvider provider,
        string source,
        string diagnosticId,
        string targetSnippet,
        int actionIndex = 0)
    {
        using var workspace = new AdhocWorkspace();
        var project = workspace.AddProject("TestProject", LanguageNames.CSharp);
        var document = workspace.AddDocument(project.Id, "Test.cs", SourceText.From(source));

        var start = source.IndexOf(targetSnippet, StringComparison.Ordinal);
        start.ShouldBeGreaterThanOrEqualTo(0);
        var span = new TextSpan(start, targetSnippet.Length);
        var tree = await document.GetSyntaxTreeAsync();
        var location = Location.Create(tree!, span);

        var descriptor = new DiagnosticDescriptor(
            diagnosticId, "Test", "Test", "SharpPersistence.Migrator", DiagnosticSeverity.Error, true);
        var diagnostic = Diagnostic.Create(descriptor, location);

        var actions = new List<CodeAction>();
        var context = new CodeFixContext(
            document,
            diagnostic,
            (action, _) => actions.Add(action),
            CancellationToken.None);

        await provider.RegisterCodeFixesAsync(context);
        actions.Count.ShouldBeGreaterThan(actionIndex);

        var operations = await actions[actionIndex].GetOperationsAsync(CancellationToken.None);
        var applyOp = operations.OfType<ApplyChangesOperation>().Single();
        var changedDoc = applyOp.ChangedSolution.GetDocument(document.Id)!;
        var text = await changedDoc.GetTextAsync();
        return text.ToString();
    }

    [Fact]
    public async Task Spm001_MakesRegistrySealedPartialImplementingInterface()
    {
        const string source = """
            [EntityRegistry]
            public class SalesRegistry { }
            """;

        var result = await ApplyCodeFixAsync(new EntityRegistryCodeFixProvider(), source, "SPM001", "SalesRegistry");
        result.ShouldContain("public sealed partial class SalesRegistry : IEntityRegistry");
        result.ShouldContain("using SharpPersistence.Migrator.Abstractions;");
    }

    [Fact]
    public async Task Spm002_FixesConfigurationDeclarationAndAddsParameterlessCtor()
    {
        const string source = """
            [EntityConfiguration<Order>]
            public class OrderConfig
            {
                public OrderConfig(int x) { }
            }
            """;

        var result = await ApplyCodeFixAsync(new EntityRegistryCodeFixProvider(), source, "SPM002", "OrderConfig");
        result.ShouldContain("public sealed class OrderConfig : IEntityConfiguration<Order>");
        result.ShouldContain("public OrderConfig()");
    }

    [Fact]
    public async Task Spm006_MakesEntityAndContainingClassPublic()
    {
        const string source = """
            internal class Outer
            {
                [Entity]
                private class Order { }
            }
            """;

        var result = await ApplyCodeFixAsync(new EntityRegistryCodeFixProvider(), source, "SPM006", "Order");
        result.ShouldContain("public class Outer");
        result.ShouldContain("public class Order");

        const string groupSource = """
            internal readonly record struct SalesGroup : IEntityGroup;
            """;

        var groupResult = await ApplyCodeFixAsync(new EntityRegistryCodeFixProvider(), groupSource, "SPM006", "SalesGroup");
        groupResult.ShouldContain("public readonly record struct SalesGroup : IEntityGroup;");
    }

    [Fact]
    public async Task Spm008_MakesDbContextSealedPartialInheritingDbContext()
    {
        const string source = """
            [BindEntityRegistry<SalesRegistry>]
            public class SalesDbContext { }
            """;

        var result = await ApplyCodeFixAsync(new DbContextBindingCodeFixProvider(), source, "SPM008", "SalesDbContext");
        result.ShouldContain("public sealed partial class SalesDbContext : DbContext");
        result.ShouldContain("using Microsoft.EntityFrameworkCore;");
    }

    [Fact]
    public async Task Spm009_RemovesConflictingArguments()
    {
        const string source = """
            [BindEntityRegistry<SalesRegistry>]
            [EntityRegistryItem<Order>(Exclude = true, ReadOnly = true)]
            public sealed partial class SalesDbContext : DbContext { }
            """;

        var keepExclude = await ApplyCodeFixAsync(new DbContextBindingCodeFixProvider(), source, "SPM009", "EntityRegistryItem<Order>(Exclude = true, ReadOnly = true)", actionIndex: 0);
        keepExclude.ShouldContain("Exclude = true");
        keepExclude.ShouldNotContain("ReadOnly");

        var removeExclude = await ApplyCodeFixAsync(new DbContextBindingCodeFixProvider(), source, "SPM009", "EntityRegistryItem<Order>(Exclude = true, ReadOnly = true)", actionIndex: 1);
        removeExclude.ShouldContain("ReadOnly = true");
        removeExclude.ShouldNotContain("Exclude");
    }

    [Fact]
    public async Task Spm010_And_Spm011_RemovesAttribute()
    {
        const string source = """
            [EntityRegistryItem<Order>(ReadOnly = true)]
            public sealed partial class SalesDbContext : DbContext { }
            """;

        var result = await ApplyCodeFixAsync(new DbContextBindingCodeFixProvider(), source, "SPM011", "EntityRegistryItem<Order>(ReadOnly = true)");
        result.ShouldNotContain("EntityRegistryItem");
    }

    [Fact]
    public async Task Spm013_ConvertsOnModelCreatingToOnModelCreatingPartial()
    {
        const string source = """
            namespace Microsoft.EntityFrameworkCore { public class DbContext { } public class ModelBuilder { public void HasDefaultSchema(string schema) { } } }
            namespace SharpPersistence.Migrator.EfCore.PostgreSql { public static class PostgresEfCoreModelBridgeExtensions { } }
            namespace App
            {
                using Microsoft.EntityFrameworkCore;

                [BindEntityRegistry<SalesRegistry>]
                public sealed partial class SalesDbContext : DbContext
                {
                    protected override void OnModelCreating(ModelBuilder modelBuilder)
                    {
                        base.OnModelCreating(modelBuilder);
                        modelBuilder.HasDefaultSchema("sales");
                    }
                }
            }
            """;

        var result = await ApplyCodeFixAsync(new DbContextBindingCodeFixProvider(), source, "SPM013", "OnModelCreating");
        result.ShouldContain("partial void OnModelCreatingPartial(ModelBuilder modelBuilder)");
        result.ShouldNotContain("base.OnModelCreating");
        result.ShouldContain("""modelBuilder.HasDefaultSchema("sales");""");
    }

    [Fact]
    public async Task Spm014_RemovesIsRequiredFromOptionalOwnedChain()
    {
        const string source = """
            class C
            {
                void M(dynamic a)
                {
                    a.Property(x => x.City).IsRequired().HasMaxLength(50);
                }
            }
            """;

        var result = await ApplyCodeFixAsync(new MigratorUsageCodeFixProvider(), source, "SPM014", "IsRequired()");
        result.ShouldNotContain(".IsRequired()");
        result.ShouldContain("a.Property(x => x.City).HasMaxLength(50);");
    }

    [Fact]
    public async Task Spm015_RemovesInvalidEntityTypeReplacement()
    {
        const string source = """
            class C
            {
                void M(dynamic replacements)
                {
                    replacements.Replace<User, User>();
                }
            }
            """;

        var result = await ApplyCodeFixAsync(new MigratorUsageCodeFixProvider(), source, "SPM015", "Replace<User, User>()");
        result.ShouldNotContain("Replace<User, User>");
    }

    [Fact]
    public async Task Spm013_SemicolonPrimaryConstructorDbContext_ConvertsToBracedBody()
    {
        var ct = TestContext.Current.CancellationToken;
        const string source = """
            using Microsoft.EntityFrameworkCore;

            public sealed partial class SalesDbContext(DbContextOptions<SalesDbContext> options) : DbContext(options);
            """;

        var result = await ApplyCodeFixAsync(new DbContextBindingCodeFixProvider(), source, "SPM013", "SalesDbContext");
        var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(result, cancellationToken: ct);
        Assert.DoesNotContain(tree.GetDiagnostics(ct), d => d.Severity == DiagnosticSeverity.Error);
        result.ShouldContain("DbMigratorModel schema");
        result.ShouldContain("= schema;");
    }

    [Fact]
    public async Task Spm008_CustomBaseDbContext_DoesNotAddDuplicateDbContextBaseClass()
    {
        const string source = """
            namespace Microsoft.EntityFrameworkCore { public class DbContext { } }
            namespace App
            {
                using Microsoft.EntityFrameworkCore;

                public abstract class AppBaseDbContext : DbContext { }
                public class SalesDbContext : AppBaseDbContext { }
            }
            """;

        var result = await ApplyCodeFixAsync(new DbContextBindingCodeFixProvider(), source, "SPM008", "SalesDbContext");
        result.ShouldContain("public sealed partial class SalesDbContext : AppBaseDbContext");
        result.ShouldNotContain(": DbContext, AppBaseDbContext");
    }

    [Fact]
    public async Task Spm001_DocCommentAboveAttribute_DoesNotDuplicateTrivia()
    {
        const string source = """
            using SharpPersistence.Migrator.Attributes;

            /// <summary>Sales registry docs.</summary>
            [EntityRegistry]
            public class SalesRegistry { }
            """;

        var result = await ApplyCodeFixAsync(new EntityRegistryCodeFixProvider(), source, "SPM001", "SalesRegistry");
        var count = result.Split("Sales registry docs.").Length - 1;
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task Spm002_NonSealedConfigWithDefaultConstructor_DoesNotInjectEmptyConstructor()
    {
        const string source = """
            using SharpPersistence.Migrator.Abstractions;
            using SharpPersistence.Migrator.Attributes;
            using SharpPersistence.Migrator.Builders;

            public sealed class Order { }

            [EntityConfiguration<Order>]
            public class OrderConfig : IEntityConfiguration<Order>
            {
                public void Configure(EntityBuilder<Order> builder) { }
            }
            """;

        var result = await ApplyCodeFixAsync(new EntityRegistryCodeFixProvider(), source, "SPM002", "OrderConfig");
        result.ShouldContain("public sealed class OrderConfig");
        result.ShouldNotContain("public OrderConfig()");
    }

    [Fact]
    public async Task Spm001_And_Spm008_NestedTypes_PreserveInnerEditsAndMakeAncestorsPartial()
    {
        const string regSource = """
            public class OuterModule
            {
                [EntityRegistry]
                public class InnerRegistry { }
            }
            """;

        var regResult = await ApplyCodeFixAsync(new EntityRegistryCodeFixProvider(), regSource, "SPM001", "InnerRegistry");
        regResult.ShouldContain("public partial class OuterModule");
        regResult.ShouldContain("public sealed partial class InnerRegistry : IEntityRegistry");

        const string ctxSource = """
            public class OuterModule
            {
                [BindEntityRegistry<InnerRegistry>]
                public class InnerDbContext { }
            }
            """;

        var ctxResult = await ApplyCodeFixAsync(new DbContextBindingCodeFixProvider(), ctxSource, "SPM008", "InnerDbContext");
        ctxResult.ShouldContain("public partial class OuterModule");
        ctxResult.ShouldContain("public sealed partial class InnerDbContext : DbContext");
    }

    [Fact]
    public async Task Spm013_VerbatimKeywordClassAndParamsCtor_ProducesValidCSharpSyntax()
    {
        const string source = """
            public sealed partial class @event : DbContext
            {
                public @event(DbContextOptions<@event> options, params int[] flags) : base(options) { }
            }
            """;

        var fixedDoc = await ApplyCodeFixAsync(new DbContextBindingCodeFixProvider(), source, "SPM013", "@event");
        fixedDoc.ShouldContain("DbMigratorModel schema, params int[] flags");
        fixedDoc.ShouldNotContain("params int[] flags, DbMigratorModel schema");

        const string defaultCtorSource = """
            public sealed partial class @event : DbContext
            {
            }
            """;
        var fixedDefaultDoc = await ApplyCodeFixAsync(new DbContextBindingCodeFixProvider(), defaultCtorSource, "SPM013", "@event");
        fixedDefaultDoc.ShouldContain("public @event(DbMigratorModel schema)");
    }

    [Fact]
    public async Task Spm002_WrongEntityConfigBaseType_And_Spm014_ConditionalAccess_AreFixed()
    {
        const string wrongConfig = """
            [EntityConfiguration<Order>]
            public sealed class OrderConfig : IEntityConfiguration<WrongOrder>
            {
                public void Configure(EntityBuilder<Order> builder) { }
            }
            """;

        var configResult = await ApplyCodeFixAsync(new EntityRegistryCodeFixProvider(), wrongConfig, "SPM002", "OrderConfig");
        configResult.ShouldContain("IEntityConfiguration<Order>");

        const string conditionalCall = """
            class C
            {
                void M(dynamic? col)
                {
                    col?.IsRequired();
                }
            }
            """;
        var usageResult = await ApplyCodeFixAsync(new MigratorUsageCodeFixProvider(), conditionalCall, "SPM014", "IsRequired");
        usageResult.ShouldNotContain("IsRequired");

        const string chainedConditionalCall = """
            class C
            {
                void M(dynamic? col)
                {
                    col?.IsRequired()?.HasMaxLength(50);
                }
            }
            """;
        var chainedResult = await ApplyCodeFixAsync(new MigratorUsageCodeFixProvider(), chainedConditionalCall, "SPM014", "IsRequired");
        chainedResult.ShouldNotContain("IsRequired");
        chainedResult.ShouldContain("HasMaxLength(50)");
    }
}
