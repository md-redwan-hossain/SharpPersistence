using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpPersistence.Abstractions.Generators.Constants;
using SharpPersistence.Migrator.Generators;

namespace SharpPersistence.Abstractions.Generators;

[Generator]
public sealed class JsonPayloadGenerator : IIncrementalGenerator
{
    private readonly record struct PayloadTypeEntry
    {
        public required string TypeFullName { get; init; }
        public required bool IsValid { get; init; }
        public required SourceLocationInfo? Location { get; init; }
    }

    private readonly record struct PayloadDiagnosticEntry
    {
        public required string TypeFullName { get; init; }
        public required SourceLocationInfo? Location { get; init; }
    }

    private readonly record struct AssemblyMeta
    {
        public required string? AssemblyName { get; init; }
        public required bool HasIndexAttribute { get; init; }
        public required bool HasDisableAttribute { get; init; }
    }

    private readonly record struct BinderEntry
    {
        public required string? Namespace { get; init; }
        public required string ClassName { get; init; }
        public required EquatableArray<string> ContainingTypeDeclarations { get; init; }
        public required string? ContextTypeFullName { get; init; }
        public required string BindAllAccessibility { get; init; }
        public required string HintName { get; init; }
    }

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var isDisabled = context.AnalyzerConfigOptionsProvider
            .Select(static (provider, _) =>
                provider.GlobalOptions.TryGetValue(JsonPayloadKnownNames.DisablePropertyName, out var value) &&
                string.Equals(value, "true", StringComparison.OrdinalIgnoreCase));

        var assemblyMeta = context.CompilationProvider
            .Select(static (compilation, _) => new AssemblyMeta
            {
                AssemblyName = compilation.AssemblyName,
                HasIndexAttribute = compilation.GetTypeByMetadataName(
                    JsonPayloadKnownNames.JsonPayloadIndexAttributeMetadataName) is not null,
                HasDisableAttribute = SharedRoslynHelpers.HasAssemblyAttribute(
                    compilation,
                    JsonPayloadKnownNames.DisableJsonPayloadDiscoveryAttributeMetadataName)
            });

        // Stream 1: [JsonPayload] on class/struct/record (O(1) ForAttributeWithMetadataName)
        var typePayloads = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                JsonPayloadKnownNames.JsonPayloadAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax or StructDeclarationSyntax or RecordDeclarationSyntax,
                static (ctx, _) => ExtractTypePayload(ctx))
            .Where(static x => x.HasValue)
            .Select(static (x, _) => x!.Value);

        // Stream 2: [assembly: RegisterJsonPayload<T>]
        var assemblyPayloads = context.CompilationProvider
            .Select(static (compilation, ct) => ExtractAssemblyPayloads(compilation, ct));

        // Location-free valid payload names for current assembly (empty when discovery is disabled)
        var localValidTypes = typePayloads
            .Where(static p => p.IsValid)
            .Select(static (p, _) => p.TypeFullName)
            .Collect()
            .Combine(assemblyPayloads.Select(static (arr, _) =>
            {
                var builder = ImmutableArray.CreateBuilder<string>();
                foreach (var p in arr)
                {
                    if (p.IsValid)
                    {
                        builder.Add(p.TypeFullName);
                    }
                }
                return new EquatableArray<string>(builder.ToImmutable());
            }))
            .Combine(assemblyMeta)
            .Combine(isDisabled)
            .Select(static (data, _) =>
            {
                var (((typeArr, asmArr), meta), disabled) = data;
                if (disabled || meta.HasDisableAttribute)
                {
                    return default;
                }

                return MergeSortedUnique(new EquatableArray<string>(typeArr), asmArr);
            });

        // Emit per-assembly JsonPayloadIndex
        var indexInput = localValidTypes.Combine(assemblyMeta).Combine(isDisabled);
        context.RegisterSourceOutput(indexInput, static (spc, data) =>
        {
            var ((types, meta), disabled) = data;
            if (disabled || meta.HasDisableAttribute || !meta.HasIndexAttribute || types.Length == 0)
            {
                return;
            }

            EmitJsonPayloadIndex(spc, meta.AssemblyName, types);
        });

        // Diagnostics for invalid [JsonPayload] / [RegisterJsonPayload<T>]
        var invalidTypeDiags = typePayloads
            .Where(static p => !p.IsValid)
            .Select(static (p, _) => new PayloadDiagnosticEntry
            {
                TypeFullName = p.TypeFullName,
                Location = p.Location
            })
            .Collect();

        var invalidAsmDiags = assemblyPayloads
            .Select(static (arr, _) =>
            {
                var builder = ImmutableArray.CreateBuilder<PayloadDiagnosticEntry>();
                foreach (var p in arr)
                {
                    if (!p.IsValid)
                    {
                        builder.Add(new PayloadDiagnosticEntry
                        {
                            TypeFullName = p.TypeFullName,
                            Location = p.Location
                        });
                    }
                }
                return new EquatableArray<PayloadDiagnosticEntry>(builder.ToImmutable());
            });

        context.RegisterSourceOutput(
            invalidTypeDiags.Combine(invalidAsmDiags).Combine(assemblyMeta).Combine(isDisabled),
            static (spc, data) =>
            {
                var (((typeDiags, asmDiags), meta), disabled) = data;
                if (disabled || meta.HasDisableAttribute)
                {
                    return;
                }

                foreach (var d in typeDiags)
                {
                    spc.ReportDiagnostic(Diagnostic.Create(
                        JsonPayloadDiagnostics.InvalidJsonPayloadType,
                        d.Location?.ToLocation() ?? Location.None,
                        SharedRoslynHelpers.StripGlobalPrefix(d.TypeFullName)));
                }

                foreach (var d in asmDiags)
                {
                    spc.ReportDiagnostic(Diagnostic.Create(
                        JsonPayloadDiagnostics.InvalidJsonPayloadType,
                        d.Location?.ToLocation() ?? Location.None,
                        SharedRoslynHelpers.StripGlobalPrefix(d.TypeFullName)));
                }
            });

        // Host binder streams: [GenerateJsonPayloadBindings] & [GenerateJsonPayloadBindings<TContext>]
        var simpleBinders = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                JsonPayloadKnownNames.GenerateJsonPayloadBindingsAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, _) => ExtractBinder(ctx, isGeneric: false))
            .Where(static x => x.HasValue)
            .Select(static (x, _) => x!.Value);

        var contextBinders = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                JsonPayloadKnownNames.GenericGenerateJsonPayloadBindingsAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, _) => ExtractBinder(ctx, isGeneric: true))
            .Where(static x => x.HasValue)
            .Select(static (x, _) => x!.Value);

        var hasSimpleBinders = simpleBinders
            .Collect()
            .Select(static (arr, _) => !arr.IsEmpty);

        var hasContextBinders = contextBinders
            .Collect()
            .Select(static (arr, _) => !arr.IsEmpty);

        var hasBinders = hasSimpleBinders
            .Combine(hasContextBinders)
            .Select(static (pair, _) => pair.Left || pair.Right);

        var referencedPayloads = context.CompilationProvider
            .Combine(hasBinders)
            .Select(static (pair, cancellationToken) =>
                pair.Right ? JsonPayloadReferenceCache.GetReferencedPayloads(pair.Left, cancellationToken) : default);

        var allPayloads = localValidTypes
            .Combine(referencedPayloads)
            .Select(static (pair, _) => MergeSortedUnique(pair.Left, pair.Right));

        context.RegisterSourceOutput(
            simpleBinders.Combine(allPayloads),
            static (spc, pair) => EmitBinder(spc, pair.Left, pair.Right));

        context.RegisterSourceOutput(
            contextBinders.Combine(allPayloads),
            static (spc, pair) => EmitBinder(spc, pair.Left, pair.Right));
    }

    private static PayloadTypeEntry? ExtractTypePayload(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol symbol)
        {
            return null;
        }

        var location = ctx.TargetNode is TypeDeclarationSyntax typeDecl
            ? typeDecl.Identifier.GetLocation()
            : ctx.TargetNode.GetLocation();

        return new PayloadTypeEntry
        {
            TypeFullName = JsonPayloadValidation.FormatTypeForTypeof(symbol),
            IsValid = JsonPayloadValidation.IsValidPayloadType(symbol),
            Location = SourceLocationInfo.From(location)
        };
    }

    private static EquatableArray<PayloadTypeEntry> ExtractAssemblyPayloads(
        Compilation compilation,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var registerAttr = compilation.GetTypeByMetadataName(
            JsonPayloadKnownNames.RegisterJsonPayloadAttributeMetadataName);
        if (registerAttr is null)
        {
            return default;
        }

        var builder = ImmutableArray.CreateBuilder<PayloadTypeEntry>();
        foreach (var attr in compilation.Assembly.GetAttributes())
        {
            cancellationToken.ThrowIfCancellationRequested();

            var attrClass = attr.AttributeClass;
            if (attrClass is null ||
                !attrClass.IsGenericType ||
                !SymbolEqualityComparer.Default.Equals(attrClass.OriginalDefinition, registerAttr) ||
                attrClass.TypeArguments.Length != 1)
            {
                continue;
            }

            var typeArg = attrClass.TypeArguments[0];
            var location = attr.ApplicationSyntaxReference is { } syntaxRef
                ? SourceLocationInfo.From(syntaxRef.GetSyntax(cancellationToken).GetLocation())
                : null;

            builder.Add(new PayloadTypeEntry
            {
                TypeFullName = JsonPayloadValidation.FormatTypeForTypeof(typeArg),
                IsValid = JsonPayloadValidation.IsValidPayloadType(typeArg),
                Location = location
            });
        }

        return new EquatableArray<PayloadTypeEntry>(builder.ToImmutable());
    }

    private static BinderEntry? ExtractBinder(GeneratorAttributeSyntaxContext ctx, bool isGeneric)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol symbol ||
            ctx.TargetNode is not ClassDeclarationSyntax classDecl)
        {
            return null;
        }

        ITypeSymbol? contextType = null;
        if (isGeneric)
        {
            var attrData = ctx.Attributes.FirstOrDefault();
            if (attrData?.AttributeClass is not { IsGenericType: true, TypeArguments.Length: 1 } attrClass)
            {
                return null;
            }

            contextType = attrClass.TypeArguments[0];
        }

        if (!JsonPayloadValidation.IsValidBinderClass(symbol, classDecl) ||
            !JsonPayloadValidation.HasValidBindMethod(symbol, contextType))
        {
            return null;
        }

        var containing = ImmutableArray.CreateBuilder<string>();
        var stack = new Stack<INamedTypeSymbol>();
        for (var parent = symbol.ContainingType; parent is not null; parent = parent.ContainingType)
        {
            stack.Push(parent);
        }

        while (stack.Count > 0)
        {
            var p = stack.Pop();
            var kind = p.TypeKind == TypeKind.Interface
                ? "interface"
                : p.IsRecord
                    ? (p.IsValueType ? "record struct" : "record")
                    : (p.IsValueType ? "struct" : "class");
            var mod = p.IsStatic ? "static partial" : "partial";
            containing.Add($"{mod} {kind} {JsonPayloadValidation.EscapeIdentifier(p.Name)}");
        }

        var ns = JsonPayloadValidation.FormatNamespace(symbol.ContainingNamespace);
        var contextFullName = contextType is null
            ? null
            : JsonPayloadValidation.FormatTypeForTypeof(contextType);
        var fullSymbolName = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var hintBase = SharedRoslynHelpers.SanitizeAssemblyNameWithHash(fullSymbolName);
        var hintName = contextFullName is null
            ? $"{hintBase}.JsonPayloadBindings.g.cs"
            : $"{hintBase}.{SharedRoslynHelpers.SanitizeAssemblyNameWithHash(contextFullName)}.JsonPayloadBindings.g.cs";

        var bindAllAccessibility =
            symbol.DeclaredAccessibility == Accessibility.Public &&
            (contextType is null || SharedRoslynHelpers.IsTypeSymbolPubliclyAccessible(contextType))
                ? "public"
                : "internal";

        return new BinderEntry
        {
            Namespace = ns,
            ClassName = JsonPayloadValidation.EscapeIdentifier(symbol.Name),
            ContainingTypeDeclarations = new EquatableArray<string>(containing.ToImmutable()),
            ContextTypeFullName = contextFullName,
            BindAllAccessibility = bindAllAccessibility,
            HintName = hintName
        };
    }

    private static EquatableArray<string> MergeSortedUnique(
        EquatableArray<string> first,
        EquatableArray<string> second)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in first)
        {
            set.Add(item);
        }

        foreach (var item in second)
        {
            set.Add(item);
        }

        if (set.Count == 0)
        {
            return default;
        }

        var arr = set.ToArray();
        Array.Sort(arr, StringComparer.Ordinal);
        return new EquatableArray<string>(ImmutableArray.Create(arr));
    }

    private static void EmitJsonPayloadIndex(
        SourceProductionContext spc,
        string? assemblyName,
        EquatableArray<string> types)
    {
        var sanitized = SharedRoslynHelpers.SanitizeAssemblyNameWithHash(assemblyName);
        var className = $"{JsonPayloadKnownNames.JsonPayloadIndexPrefix}{sanitized}";

        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine($"namespace {JsonPayloadKnownNames.GeneratedNamespace};");
        sb.AppendLine();
        sb.AppendLine("[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
        sb.Append($"[global::{JsonPayloadKnownNames.JsonPayloadIndexAttributeMetadataName}(");

        for (var i = 0; i < types.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }
            sb.Append($"typeof({types[i]})");
        }

        sb.AppendLine(")]");
        sb.AppendLine($"public static class {className};");

        spc.AddSource($"{className}.g.cs", sb.ToString());
    }

    private static void EmitBinder(
        SourceProductionContext spc,
        BinderEntry binder,
        EquatableArray<string> payloads)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();

        var indent = 0;
        if (!string.IsNullOrEmpty(binder.Namespace))
        {
            sb.AppendLine($"namespace {binder.Namespace};");
            sb.AppendLine();
        }

        foreach (var outer in binder.ContainingTypeDeclarations)
        {
            AppendIndent(sb, indent);
            sb.AppendLine(outer);
            AppendIndent(sb, indent);
            sb.AppendLine("{");
            indent++;
        }

        AppendIndent(sb, indent);
        sb.AppendLine($"static partial class {binder.ClassName}");
        AppendIndent(sb, indent);
        sb.AppendLine("{");
        indent++;

        var paramDecl = binder.ContextTypeFullName is null
            ? string.Empty
            : $"{binder.ContextTypeFullName} context";
        var argPass = binder.ContextTypeFullName is null ? string.Empty : "context";

        AppendIndent(sb, indent);
        sb.AppendLine($"{binder.BindAllAccessibility} static void {JsonPayloadKnownNames.BindAllMethodName}({paramDecl})");
        AppendIndent(sb, indent);
        sb.AppendLine("{");
        indent++;

        foreach (var payload in payloads)
        {
            AppendIndent(sb, indent);
            sb.AppendLine($"{JsonPayloadKnownNames.BindMethodName}<{payload}>({argPass});");
        }

        indent--;
        AppendIndent(sb, indent);
        sb.AppendLine("}");

        indent--;
        AppendIndent(sb, indent);
        sb.AppendLine("}");

        for (var i = 0; i < binder.ContainingTypeDeclarations.Length; i++)
        {
            indent--;
            AppendIndent(sb, indent);
            sb.AppendLine("}");
        }

        spc.AddSource(binder.HintName, sb.ToString());
    }

    private static void AppendIndent(StringBuilder sb, int level)
    {
        for (var i = 0; i < level; i++)
        {
            sb.Append("    ");
        }
    }
}
