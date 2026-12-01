using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using SharpPersistence.Migrator.Generators;

namespace SharpPersistence.Generators;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class SqlTagUsageAnalyzer : DiagnosticAnalyzer
{
    private const string DiagnosticCategory = "SharpPersistence.SqlParser";
    private const string ParsedSqlStorageMetadataName = "SharpPersistence.Abstractions.IParsedSqlStorage";
    private const string AssemblyMetadataAttributeName = "System.Reflection.AssemblyMetadataAttribute";
    private const string SqlTagMetadataKey = "SharpPersistence.SqlTag";



    public static readonly DiagnosticDescriptor UnknownSqlTag = new(
        id: "SPSQL006",
        title: "Unknown SQL tag",
        messageFormat: "SQL tag '{0}' does not match any known '-- #start#' tag in this project or its referenced assemblies",
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [UnknownSqlTag];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(static compilationContext =>
        {
            var compilation = compilationContext.Compilation;
            var storageInterface = compilation.GetTypeByMetadataName(ParsedSqlStorageMetadataName);
            if (storageInterface is null)
            {
                return;
            }

            var knownTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var hasAnySqlSource = false;
            var hasLocalGeneratedTags = false;

            // 1. Read tags already emitted onto the current assembly by SqlStorageExtensionGenerator
            //    to avoid re-reading and re-parsing all .sql AdditionalFiles on every IDE keystroke.
            var asmMetaAttr = compilation.GetTypeByMetadataName(AssemblyMetadataAttributeName);
            if (asmMetaAttr is not null)
            {
                if (CollectAssemblySqlTags(compilation.Assembly, asmMetaAttr, knownTags))
                {
                    hasAnySqlSource = true;
                    hasLocalGeneratedTags = true;
                }

                // 2. Cross-project tags exposed via [assembly: AssemblyMetadata("SharpPersistence.SqlTag", "...")]
                //    Cached per IAssemblySymbol so unchanged referenced assemblies are O(1) hits per keystroke.
                foreach (var reference in compilation.References)
                {
                    if (compilation.GetAssemblyOrModuleSymbol(reference) is IAssemblySymbol asm &&
                        !SharedRoslynHelpers.IsFrameworkAssemblyName(asm.Name))
                    {
                        var refTags = SqlTagAssemblyCache.GetTags(asm, asmMetaAttr, SqlTagMetadataKey);
                        if (refTags.Length > 0)
                        {
                            hasAnySqlSource = true;
                            foreach (var tag in refTags)
                            {
                                knownTags.Add(tag);
                            }
                        }
                    }
                }
            }

            // 3. Fallback to local .sql AdditionalFiles only when the generator did not emit metadata
            //    (e.g. SharpPersistenceGenerateSqlExtensions=false or standalone analyzer tests).
            if (!hasLocalGeneratedTags)
            {
                foreach (var file in compilationContext.Options.AdditionalFiles)
                {
                    if (!file.Path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    hasAnySqlSource = true;
                    var text = file.GetText(compilationContext.CancellationToken)?.ToString();
                    foreach (var tag in SqlStorageExtensionGenerator.ExtractValidTags(text))
                    {
                        knownTags.Add(tag);
                    }
                }
            }

            // Skip projects with no .sql sources (e.g., ParseFromString-only unit test projects)
            if (!hasAnySqlSource)
            {
                return;
            }

            // Use SyntaxNodeAction with cheap syntax/constant pre-filters so unrelated indexers and
            // method calls across 20k-30k classes never allocate IOperation trees or walk AllInterfaces.
            compilationContext.RegisterSyntaxNodeAction(ctx =>
            {
                var elementAccess = (ElementAccessExpressionSyntax)ctx.Node;
                if (elementAccess.ArgumentList.Arguments.Count != 1)
                {
                    return;
                }

                var argExpr = elementAccess.ArgumentList.Arguments[0].Expression;
                if (!TryGetUnknownStringConstant(ctx, argExpr, knownTags, out var literalTag))
                {
                    return;
                }

                var receiverType = ctx.SemanticModel.GetTypeInfo(elementAccess.Expression, ctx.CancellationToken).Type;
                if (IsParsedSqlStorageType(receiverType, storageInterface))
                {
                    ctx.ReportDiagnostic(Diagnostic.Create(UnknownSqlTag, argExpr.GetLocation(), literalTag));
                }
            }, SyntaxKind.ElementAccessExpression);

            compilationContext.RegisterSyntaxNodeAction(ctx =>
            {
                var elementBinding = (ElementBindingExpressionSyntax)ctx.Node;
                if (elementBinding.ArgumentList.Arguments.Count != 1 ||
                    elementBinding.Parent is not ConditionalAccessExpressionSyntax conditional)
                {
                    return;
                }

                var argExpr = elementBinding.ArgumentList.Arguments[0].Expression;
                if (!TryGetUnknownStringConstant(ctx, argExpr, knownTags, out var literalTag))
                {
                    return;
                }

                var receiverType = ctx.SemanticModel.GetTypeInfo(conditional.Expression, ctx.CancellationToken).Type;
                if (IsParsedSqlStorageType(receiverType, storageInterface))
                {
                    ctx.ReportDiagnostic(Diagnostic.Create(UnknownSqlTag, argExpr.GetLocation(), literalTag));
                }
            }, SyntaxKind.ElementBindingExpression);

            compilationContext.RegisterSyntaxNodeAction(ctx =>
            {
                var invocation = (InvocationExpressionSyntax)ctx.Node;
                if (invocation.ArgumentList.Arguments.Count < 1 || !IsTryGetParsedSqlSyntax(invocation.Expression))
                {
                    return;
                }

                var argExpr = invocation.ArgumentList.Arguments[0].Expression;
                if (!TryGetUnknownStringConstant(ctx, argExpr, knownTags, out var literalTag))
                {
                    return;
                }

                if (ctx.SemanticModel.GetSymbolInfo(invocation, ctx.CancellationToken).Symbol is IMethodSymbol method &&
                    method.Name == "TryGetParsedSql" &&
                    IsParsedSqlStorageType(method.ContainingType, storageInterface))
                {
                    ctx.ReportDiagnostic(Diagnostic.Create(UnknownSqlTag, argExpr.GetLocation(), literalTag));
                }
            }, SyntaxKind.InvocationExpression);
        });
    }

    private static bool IsTryGetParsedSqlSyntax(ExpressionSyntax expr) => expr switch
    {
        MemberAccessExpressionSyntax ma => string.Equals(ma.Name.Identifier.ValueText, "TryGetParsedSql", StringComparison.Ordinal),
        MemberBindingExpressionSyntax mb => string.Equals(mb.Name.Identifier.ValueText, "TryGetParsedSql", StringComparison.Ordinal),
        IdentifierNameSyntax id => string.Equals(id.Identifier.ValueText, "TryGetParsedSql", StringComparison.Ordinal),
        _ => false
    };

    private static bool TryGetUnknownStringConstant(
        SyntaxNodeAnalysisContext ctx,
        ExpressionSyntax argExpr,
        HashSet<string> knownTags,
        out string literalTag)
    {
        literalTag = string.Empty;

        // Cheap syntax-only reject for obvious non-string literals (e.g., list[0], arr[1])
        if (argExpr is LiteralExpressionSyntax lit && !lit.IsKind(SyntaxKind.StringLiteralExpression))
        {
            return false;
        }

        var constVal = ctx.SemanticModel.GetConstantValue(argExpr, ctx.CancellationToken);
        if (constVal is not { HasValue: true, Value: string tag })
        {
            return false;
        }

        if (knownTags.Contains(tag))
        {
            return false;
        }

        literalTag = tag;
        return true;
    }

    private static bool CollectAssemblySqlTags(
        IAssemblySymbol asm,
        INamedTypeSymbol asmMetaAttr,
        HashSet<string> knownTags)
    {
        var found = false;
        foreach (var attr in asm.GetAttributes())
        {
            if (!SymbolEqualityComparer.Default.Equals(attr.AttributeClass, asmMetaAttr) ||
                attr.ConstructorArguments.Length != 2)
            {
                continue;
            }

            if (attr.ConstructorArguments[0].Value is string key &&
                string.Equals(key, SqlTagMetadataKey, StringComparison.Ordinal) &&
                attr.ConstructorArguments[1].Value is string tag &&
                !string.IsNullOrWhiteSpace(tag))
            {
                found = true;
                knownTags.Add(tag);
            }
        }

        return found;
    }

    private static bool IsParsedSqlStorageType(ITypeSymbol? type, INamedTypeSymbol storageInterface)
    {
        if (type is null)
        {
            return false;
        }

        if (SymbolEqualityComparer.Default.Equals(type, storageInterface))
        {
            return true;
        }

        foreach (var iface in type.AllInterfaces)
        {
            if (SymbolEqualityComparer.Default.Equals(iface, storageInterface))
            {
                return true;
            }
        }

        return false;
    }
}
internal static class SqlTagAssemblyCache
{
    private sealed class AssemblySqlTagsSnapshot
    {
        public ImmutableArray<string> Tags;
    }

    private static readonly ConditionalWeakTable<IAssemblySymbol, AssemblySqlTagsSnapshot> Cache = new();

    public static ImmutableArray<string> GetTags(
        IAssemblySymbol asm,
        INamedTypeSymbol asmMetaAttr,
        string sqlTagMetadataKey)
    {
        var snapshot = Cache.GetOrCreateValue(asm);
        var existing = snapshot.Tags;
        if (!existing.IsDefault)
        {
            return existing;
        }

        var builder = ImmutableArray.CreateBuilder<string>();
        foreach (var attr in asm.GetAttributes())
        {
            if (!SymbolEqualityComparer.Default.Equals(attr.AttributeClass, asmMetaAttr) ||
                attr.ConstructorArguments.Length != 2)
            {
                continue;
            }

            if (attr.ConstructorArguments[0].Value is string key &&
                string.Equals(key, sqlTagMetadataKey, StringComparison.Ordinal) &&
                attr.ConstructorArguments[1].Value is string tag &&
                !string.IsNullOrWhiteSpace(tag))
            {
                builder.Add(tag);
            }
        }

        var computed = builder.ToImmutable();
        return ImmutableInterlocked.InterlockedInitialize(ref snapshot.Tags, computed)
            ? computed
            : snapshot.Tags;
    }
}