using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpPersistence.Migrator.Constants;

namespace SharpPersistence.Migrator.Generators;

[Generator]
public sealed class DbContextBindingGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var isDisabled = context.AnalyzerConfigOptionsProvider
            .Select(static (provider, _) =>
                provider.GlobalOptions.TryGetValue(GeneratorConstants.DisablePropertyName, out var value) &&
                string.Equals(value, "true", StringComparison.OrdinalIgnoreCase));

        var hasDisableDiscoveryAttr = context.CompilationProvider
            .Select(static (compilation, _) => GeneratorConstants.HasAssemblyAttribute(
                compilation,
                GeneratorConstants.DisableEntityDiscoveryAttributeMetadataName));

        var boundDbContexts = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                GeneratorConstants.BindEntityRegistryAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax ||
                                     (node is RecordDeclarationSyntax r && !r.IsKind(SyntaxKind.RecordStructDeclaration)),
                static (ctx, ct) => DbContextBindingAnalyzer.AnalyzeBoundDbContext(ctx, ct))
            .Where(static x => x is not null)
            .Select(static (x, _) => x!);

        var hasAnyBoundDbContext = boundDbContexts
            .Collect()
            .Select(static (arr, _) => arr.Length > 0);

        var crossAssemblyState = context.CompilationProvider
            .Combine(hasAnyBoundDbContext)
            .Combine(isDisabled.Combine(hasDisableDiscoveryAttr))
            .Select(static (tuple, ct) =>
            {
                var ((compilation, hasBound), (disabled, hasDisableAttr)) = tuple;
                if (disabled || hasDisableAttr || !hasBound)
                {
                    return (IsDisabled: disabled || hasDisableAttr, Entities: EquatableArray<EquatableArray<LocalDiscoveredEntity>>.Empty);
                }

                return (
                    IsDisabled: false,
                    Entities: DbContextBindingAnalyzer.ExtractCrossAssemblyManifestEntities(compilation, ct));
            });

        var localDefaultEntities = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                GeneratorConstants.DefaultEntityAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax ||
                                     (node is RecordDeclarationSyntax r && !r.IsKind(SyntaxKind.RecordStructDeclaration)),
                static (ctx, _) => DbContextBindingAnalyzer.ExtractLocalDefaultEntity(ctx))
            .Where(static x => x.HasValue)
            .Select(static (x, _) => x!.Value)
            .Collect()
            .Select(static (arr, _) => new EquatableArray<LocalDiscoveredEntity>(
                arr.Sort(Comparer<LocalDiscoveredEntity>.Create(static (a, b) =>
                {
                    var cmp = string.CompareOrdinal(a.GroupFullName, b.GroupFullName);
                    return cmp != 0 ? cmp : string.CompareOrdinal(a.FullTypeName, b.FullTypeName);
                }))));

        var localGroupedEntities = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                GeneratorConstants.GenericEntityAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax ||
                                     (node is RecordDeclarationSyntax r && !r.IsKind(SyntaxKind.RecordStructDeclaration)),
                static (ctx, _) => DbContextBindingAnalyzer.ExtractLocalGroupedEntities(ctx))
            .Where(static arr => arr.Length > 0)
            .SelectMany(static (arr, _) => arr)
            .Collect()
            .Select(static (arr, _) => new EquatableArray<LocalDiscoveredEntity>(
                arr.Sort(Comparer<LocalDiscoveredEntity>.Create(static (a, b) =>
                {
                    var cmp = string.CompareOrdinal(a.GroupFullName, b.GroupFullName);
                    return cmp != 0 ? cmp : string.CompareOrdinal(a.FullTypeName, b.FullTypeName);
                }))));

        var localEntities = localDefaultEntities.Combine(localGroupedEntities);

        var emitModels = boundDbContexts
            .Select(static (snapshot, _) => snapshot.WithoutLocations())
            .Combine(localEntities)
            .Combine(crossAssemblyState)
            .Where(static tuple => !tuple.Right.IsDisabled)
            .Select(static (pair, _) => DbContextEmitModel.From(
                DbContextBindingAnalyzer.FinalizeModel(
                    pair.Left.Left,
                    pair.Left.Right.Left,
                    pair.Left.Right.Right,
                    pair.Right.Entities)))
            .Where(static model => model is not null)
            .Select(static (model, _) => model!);

        var orphanItemDiagnostics = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                GeneratorConstants.EntityRegistryItemAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax ||
                                     (node is RecordDeclarationSyntax r && !r.IsKind(SyntaxKind.RecordStructDeclaration)),
                static (ctx, _) => DbContextBindingAnalyzer.AnalyzeOrphanItemClass(ctx))
            .Where(static arr => arr.Length > 0)
            .Combine(isDisabled.Combine(hasDisableDiscoveryAttr))
            .Where(static pair => !pair.Right.Left && !pair.Right.Right)
            .Select(static (pair, _) => pair.Left);

        var bindingDiagnostics = boundDbContexts
            .Combine(localEntities)
            .Combine(crossAssemblyState)
            .Where(static tuple => !tuple.Right.IsDisabled)
            .Select(static (pair, _) =>
                DbContextBindingAnalyzer.FinalizeModel(
                    pair.Left.Left,
                    pair.Left.Right.Left,
                    pair.Left.Right.Right,
                    pair.Right.Entities).Diagnostics)
            .Where(static diags => diags.Length > 0);

        context.RegisterSourceOutput(emitModels, static (spc, model) =>
        {
            spc.AddSource(model.HintName, DbContextBindingEmitter.Emit(model));
        });

        context.RegisterSourceOutput(bindingDiagnostics, static (spc, diagnostics) =>
        {
            foreach (var diag in diagnostics)
            {
                ReportDiagnostic(spc, diag);
            }
        });

        context.RegisterSourceOutput(orphanItemDiagnostics, static (spc, diagnostics) =>
        {
            foreach (var diag in diagnostics)
            {
                ReportDiagnostic(spc, diag);
            }
        });
    }

    private static void ReportDiagnostic(SourceProductionContext spc, PendingDiagnostic diag)
    {
        var location = diag.Location?.ToLocation() ?? Location.None;
        switch (diag.DiagnosticId)
        {
            case DiagnosticIds.DbContextMustBeSealedPartial:
                spc.ReportDiagnostic(Diagnostic.Create(GeneratorConstants.DbContextMustBeSealedPartial, location, diag.Arg0));
                break;
            case DiagnosticIds.InvalidRegistryItemCombination:
                spc.ReportDiagnostic(Diagnostic.Create(GeneratorConstants.InvalidRegistryItemCombination, location, diag.Arg0, diag.Arg1));
                break;
            case DiagnosticIds.DuplicateDbContextBindingAttribute:
                spc.ReportDiagnostic(Diagnostic.Create(GeneratorConstants.DuplicateDbContextBindingAttribute, location, diag.Arg0, diag.Arg1, diag.Arg2));
                break;
            case DiagnosticIds.OrphanEntityRegistryItem:
                spc.ReportDiagnostic(Diagnostic.Create(GeneratorConstants.OrphanEntityRegistryItem, location, diag.Arg0, diag.Arg1, diag.Arg2));
                break;
            case DiagnosticIds.DbContextPropertyNameCollision:
                spc.ReportDiagnostic(Diagnostic.Create(GeneratorConstants.DbContextPropertyNameCollision, location, diag.Arg0, diag.Arg1, diag.Arg2, diag.Arg3));
                break;
            case DiagnosticIds.DbContextMissingSchemaWiring:
                spc.ReportDiagnostic(Diagnostic.Create(GeneratorConstants.DbContextSchemaNotWired, location, diag.Arg0, diag.Arg1));
                break;
            case DiagnosticIds.DbContextMissingEfCoreProviderBridge:
                spc.ReportDiagnostic(Diagnostic.Create(GeneratorConstants.DbContextMissingEfCoreProviderBridge, location, diag.Arg0, diag.Arg1));
                break;
            case DiagnosticIds.InvalidEntityReplacement:
                spc.ReportDiagnostic(Diagnostic.Create(GeneratorConstants.InvalidEntityReplacement, location, diag.Arg0));
                break;
        }
    }
}
