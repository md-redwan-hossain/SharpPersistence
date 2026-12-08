using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpPersistence.Migrator.Generators;

namespace SharpPersistence.Abstractions.Generators;

[Generator]
public sealed class EntityIndexGenerator : IIncrementalGenerator
{
    private readonly record struct IndexEntry
    {
        public required string GroupFullName { get; init; }
        public required string EntityFullName { get; init; }
        public required bool IsPubliclyAccessible { get; init; }
        public required string? NonPublicTypeFullName { get; init; }
        public required string? NonPublicMarkerName { get; init; }
        public required SourceLocationInfo? Location { get; init; }
    }

    private readonly record struct EmitEntry
    {
        public required string GroupFullName { get; init; }
        public required string EntityFullName { get; init; }
    }

    private readonly record struct DiagnosticEntry
    {
        public required string NonPublicTypeFullName { get; init; }
        public required string NonPublicMarkerName { get; init; }
        public required SourceLocationInfo? Location { get; init; }
    }

    private readonly record struct AssemblyIndexMeta
    {
        public required string? AssemblyName { get; init; }
        public required bool HasIndexAttribute { get; init; }
        public required bool HasDisableAttribute { get; init; }
    }

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var isDisabled = context.AnalyzerConfigOptionsProvider
            .Select(static (provider, _) =>
                provider.GlobalOptions.TryGetValue(EntityIndexGeneratorConstants.DisablePropertyName, out var value) &&
                string.Equals(value, "true", StringComparison.OrdinalIgnoreCase));

        var assemblyMeta = context.CompilationProvider
            .Select(static (compilation, _) => new AssemblyIndexMeta
            {
                AssemblyName = compilation.AssemblyName,
                HasIndexAttribute = compilation.GetTypeByMetadataName(EntityIndexGeneratorConstants.EntityIndexAttributeMetadataName) is not null,
                HasDisableAttribute = EntityIndexGeneratorConstants.HasAssemblyAttribute(
                    compilation,
                    EntityIndexGeneratorConstants.DisableEntityDiscoveryAttributeMetadataName)
            });

        // Stream 1: [Entity] (O(1) ForAttributeWithMetadataName)
        var rawDefaultEntities = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                EntityIndexGeneratorConstants.DefaultEntityAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax ||
                                     (node is RecordDeclarationSyntax r && !r.IsKind(SyntaxKind.RecordStructDeclaration)),
                static (ctx, _) => ExtractDefaultEntityEntry(ctx))
            .Where(static x => x.HasValue)
            .Select(static (x, _) => x!.Value);

        // Stream 2: [Entity<TGroup>] (O(1) ForAttributeWithMetadataName)
        var rawGroupedEntities = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                EntityIndexGeneratorConstants.GenericEntityAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax ||
                                     (node is RecordDeclarationSyntax r && !r.IsKind(SyntaxKind.RecordStructDeclaration)),
                static (ctx, _) => ExtractGroupedEntityEntries(ctx))
            .Where(static arr => arr.Length > 0)
            .SelectMany(static (arr, _) => arr);

        // Location-free emit pipeline (keeps incremental cache hot on edits inside entity files)
        var defaultEmitEntries = rawDefaultEntities
            .Where(static e => e.IsPubliclyAccessible)
            .Select(static (e, _) => new EmitEntry
            {
                GroupFullName = e.GroupFullName,
                EntityFullName = e.EntityFullName
            })
            .Collect()
            .Select(static (arr, _) => new EquatableArray<EmitEntry>(
                arr.Sort(Comparer<EmitEntry>.Create(static (a, b) =>
                {
                    var cmp = string.CompareOrdinal(a.GroupFullName, b.GroupFullName);
                    return cmp != 0 ? cmp : string.CompareOrdinal(a.EntityFullName, b.EntityFullName);
                }))));

        var groupedEmitEntries = rawGroupedEntities
            .Where(static e => e.IsPubliclyAccessible)
            .Select(static (e, _) => new EmitEntry
            {
                GroupFullName = e.GroupFullName,
                EntityFullName = e.EntityFullName
            })
            .Collect()
            .Select(static (arr, _) => new EquatableArray<EmitEntry>(
                arr.Sort(Comparer<EmitEntry>.Create(static (a, b) =>
                {
                    var cmp = string.CompareOrdinal(a.GroupFullName, b.GroupFullName);
                    return cmp != 0 ? cmp : string.CompareOrdinal(a.EntityFullName, b.EntityFullName);
                }))));

        var emitPipeline = assemblyMeta
            .Combine(defaultEmitEntries)
            .Combine(groupedEmitEntries)
            .Combine(isDisabled);

        context.RegisterSourceOutput(
            emitPipeline,
            static (spc, input) => EmitEntityIndex(
                spc,
                input.Left.Left.Left,
                input.Left.Left.Right,
                input.Left.Right,
                input.Right));

        // Separate diagnostic pipeline (only carries SourceLocationInfo for non-public errors)
        var defaultDiagEntries = rawDefaultEntities
            .Where(static e => !e.IsPubliclyAccessible)
            .Select(static (e, _) => new DiagnosticEntry
            {
                NonPublicTypeFullName = e.NonPublicTypeFullName ?? e.EntityFullName,
                NonPublicMarkerName = e.NonPublicMarkerName ?? e.GroupFullName,
                Location = e.Location
            })
            .Collect()
            .Select(static (arr, _) => new EquatableArray<DiagnosticEntry>(arr));

        var groupedDiagEntries = rawGroupedEntities
            .Where(static e => !e.IsPubliclyAccessible)
            .Select(static (e, _) => new DiagnosticEntry
            {
                NonPublicTypeFullName = e.NonPublicTypeFullName ?? e.EntityFullName,
                NonPublicMarkerName = e.NonPublicMarkerName ?? e.GroupFullName,
                Location = e.Location
            })
            .Collect()
            .Select(static (arr, _) => new EquatableArray<DiagnosticEntry>(arr));

        var diagPipeline = assemblyMeta
            .Combine(defaultDiagEntries)
            .Combine(groupedDiagEntries)
            .Combine(isDisabled);

        context.RegisterSourceOutput(
            diagPipeline,
            static (spc, input) => EmitDiagnostics(
                spc,
                input.Left.Left.Left,
                input.Left.Left.Right,
                input.Left.Right,
                input.Right));
    }

    private static bool HasGenericTypeInHierarchy(INamedTypeSymbol symbol)
    {
        for (var current = symbol; current is not null; current = current.ContainingType)
        {
            if (current.IsGenericType)
            {
                return true;
            }
        }

        return false;
    }

    private static IndexEntry? ExtractDefaultEntityEntry(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol symbol ||
            ctx.TargetNode is not TypeDeclarationSyntax typeDecl ||
            symbol.TypeKind == TypeKind.Error ||
            symbol.IsAbstract ||
            HasGenericTypeInHierarchy(symbol))
        {
            return null;
        }

        var isPublic = EntityIndexGeneratorConstants.IsPubliclyAccessible(symbol);
        var groupFullName = "global::" + EntityIndexGeneratorConstants.DefaultEntityAttributeMetadataName;
        var entityFullName = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        return new IndexEntry
        {
            GroupFullName = groupFullName,
            EntityFullName = entityFullName,
            IsPubliclyAccessible = isPublic,
            NonPublicTypeFullName = isPublic ? null : entityFullName,
            NonPublicMarkerName = isPublic ? null : groupFullName,
            Location = isPublic ? null : SourceLocationInfo.From(typeDecl.Identifier.GetLocation())
        };
    }

    private static EquatableArray<IndexEntry> ExtractGroupedEntityEntries(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol symbol ||
            ctx.TargetNode is not TypeDeclarationSyntax typeDecl ||
            symbol.TypeKind == TypeKind.Error ||
            symbol.IsAbstract ||
            HasGenericTypeInHierarchy(symbol))
        {
            return EquatableArray<IndexEntry>.Empty;
        }

        var builder = System.Collections.Immutable.ImmutableArray.CreateBuilder<IndexEntry>(ctx.Attributes.Length);
        var entityFullName = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var entityIsPublic = EntityIndexGeneratorConstants.IsPubliclyAccessible(symbol);
        SourceLocationInfo? entityLoc = null;

        foreach (var attr in ctx.Attributes)
        {
            if (attr.AttributeClass is not { IsGenericType: true, TypeArguments.Length: 1 } attrClass ||
                attrClass.TypeArguments[0] is not INamedTypeSymbol groupSymbol ||
                groupSymbol.TypeKind == TypeKind.Error ||
                groupSymbol.IsUnboundGenericType)
            {
                continue;
            }

            var groupFullName = groupSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            var groupIsPublic = EntityIndexGeneratorConstants.IsPubliclyAccessible(groupSymbol);
            var isPublic = entityIsPublic && groupIsPublic;

            string? nonPublicType = null;
            SourceLocationInfo? diagLoc = null;
            if (!entityIsPublic)
            {
                nonPublicType = entityFullName;
                diagLoc = entityLoc ??= SourceLocationInfo.From(typeDecl.Identifier.GetLocation());
            }
            else if (!groupIsPublic)
            {
                nonPublicType = groupFullName;
                diagLoc = SourceLocationInfo.From(
                              groupSymbol.Locations.FirstOrDefault(static loc => loc.IsInSource) ??
                              attr.ApplicationSyntaxReference?.GetSyntax().GetLocation())
                          ?? (entityLoc ??= SourceLocationInfo.From(typeDecl.Identifier.GetLocation()));
            }

            builder.Add(new IndexEntry
            {
                GroupFullName = groupFullName,
                EntityFullName = entityFullName,
                IsPubliclyAccessible = isPublic,
                NonPublicTypeFullName = nonPublicType,
                NonPublicMarkerName = isPublic ? null : groupFullName,
                Location = diagLoc
            });
        }

        return new EquatableArray<IndexEntry>(builder.ToImmutable());
    }

    private static void EmitEntityIndex(
        SourceProductionContext spc,
        AssemblyIndexMeta meta,
        EquatableArray<EmitEntry> defaultEntries,
        EquatableArray<EmitEntry> groupedEntries,
        bool isDisabled)
    {
        if (isDisabled || !meta.HasIndexAttribute || meta.HasDisableAttribute)
        {
            return;
        }

        if (defaultEntries.Length == 0 && groupedEntries.Length == 0)
        {
            return;
        }

        var entitiesByGroup = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        AddEmitEntries(defaultEntries, entitiesByGroup);
        AddEmitEntries(groupedEntries, entitiesByGroup);

        if (entitiesByGroup.Count == 0)
        {
            return;
        }

        var sanitizedAssembly = SharedRoslynHelpers.SanitizeAssemblyNameWithHash(meta.AssemblyName);
        var sb = new StringBuilder(Math.Max(256, (defaultEntries.Length + groupedEntries.Length) * 72));
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine($"namespace {EntityIndexGeneratorConstants.GeneratedNamespace};");
        sb.AppendLine();

        const int ChunkSize = 512;
        foreach (var kv in entitiesByGroup.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            var orderedEntities = kv.Value.OrderBy(e => e, StringComparer.Ordinal).ToList();
            for (var start = 0; start < orderedEntities.Count; start += ChunkSize)
            {
                var end = Math.Min(start + ChunkSize, orderedEntities.Count);
                sb.AppendLine($"[global::{EntityIndexGeneratorConstants.EntityIndexAttributeMetadataName}(");
                sb.AppendLine($"    typeof({kv.Key}),");
                for (var i = start; i < end; i++)
                {
                    var suffix = i < end - 1 ? "," : ")]";
                    sb.AppendLine($"    typeof({orderedEntities[i]}){suffix}");
                }
            }
        }

        sb.AppendLine($"public static class {EntityIndexGeneratorConstants.EntityIndexPrefix}{sanitizedAssembly}");
        sb.AppendLine("{");
        sb.AppendLine("}");

        spc.AddSource("SharpPersistence.Migrator.EntityIndex.g.cs", sb.ToString());
    }

    private static void EmitDiagnostics(
        SourceProductionContext spc,
        AssemblyIndexMeta meta,
        EquatableArray<DiagnosticEntry> defaultEntries,
        EquatableArray<DiagnosticEntry> groupedEntries,
        bool isDisabled)
    {
        if (isDisabled || !meta.HasIndexAttribute || meta.HasDisableAttribute)
        {
            return;
        }

        if (defaultEntries.Length == 0 && groupedEntries.Length == 0)
        {
            return;
        }

        var reportedNonPublic = new HashSet<(string TypeName, SourceLocationInfo? Location)>();
        ReportDiagnosticEntries(spc, defaultEntries, reportedNonPublic);
        ReportDiagnosticEntries(spc, groupedEntries, reportedNonPublic);
    }

    private static void AddEmitEntries(
        EquatableArray<EmitEntry> entries,
        Dictionary<string, HashSet<string>> entitiesByGroup)
    {
        foreach (var entry in entries)
        {
            if (!entitiesByGroup.TryGetValue(entry.GroupFullName, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                entitiesByGroup[entry.GroupFullName] = set;
            }

            set.Add(entry.EntityFullName);
        }
    }

    private static void ReportDiagnosticEntries(
        SourceProductionContext spc,
        EquatableArray<DiagnosticEntry> entries,
        HashSet<(string TypeName, SourceLocationInfo? Location)> reportedNonPublic)
    {
        foreach (var entry in entries)
        {
            if (reportedNonPublic.Add((entry.NonPublicTypeFullName, entry.Location)))
            {
                spc.ReportDiagnostic(Diagnostic.Create(
                    EntityIndexGeneratorConstants.EntityOrMarkerMustBePublic,
                    entry.Location?.ToLocation() ?? Location.None,
                    EntityIndexGeneratorConstants.StripGlobalPrefix(entry.NonPublicTypeFullName),
                    EntityIndexGeneratorConstants.StripGlobalPrefix(entry.NonPublicMarkerName)));
            }
        }
    }
}
