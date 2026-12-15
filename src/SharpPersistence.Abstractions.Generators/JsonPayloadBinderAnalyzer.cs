using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using SharpPersistence.Abstractions.Generators.Constants;

namespace SharpPersistence.Abstractions.Generators;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class JsonPayloadBinderAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [
            JsonPayloadDiagnostics.InvalidBinderClass,
            JsonPayloadDiagnostics.MissingOrInvalidBindMethod
        ];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(static compilationContext =>
        {
            var attr = compilationContext.Compilation.GetTypeByMetadataName(
                JsonPayloadKnownNames.GenerateJsonPayloadBindingsAttributeMetadataName);
            var genericAttr = compilationContext.Compilation.GetTypeByMetadataName(
                JsonPayloadKnownNames.GenericGenerateJsonPayloadBindingsAttributeMetadataName);

            if (attr is null && genericAttr is null)
            {
                return;
            }

            compilationContext.RegisterSyntaxNodeAction(
                ctx => AnalyzeClass(ctx, attr, genericAttr),
                SyntaxKind.ClassDeclaration, SyntaxKind.RecordDeclaration);
        });
    }

    private static void AnalyzeClass(
        SyntaxNodeAnalysisContext context,
        INamedTypeSymbol? attr,
        INamedTypeSymbol? genericAttr)
    {
        if (context.Node is not TypeDeclarationSyntax classDecl)
        {
            return;
        }

        if (classDecl.AttributeLists.Count == 0)
        {
            return;
        }

        if (context.SemanticModel.GetDeclaredSymbol(classDecl, context.CancellationToken) is not INamedTypeSymbol symbol ||
            symbol.TypeKind == TypeKind.Error)
        {
            return;
        }

        List<ITypeSymbol?>? contextTypes = null;
        var seenNonGeneric = false;
        HashSet<ITypeSymbol>? seenGenericContexts = null;

        foreach (var attrData in symbol.GetAttributes())
        {
            var attrClass = attrData.AttributeClass;
            if (attrClass is null)
            {
                continue;
            }

            var isNonGenericMatch = attr is not null && SymbolEqualityComparer.Default.Equals(attrClass, attr);
            ITypeSymbol? matchedGenericArg = null;
            if (!isNonGenericMatch &&
                genericAttr is not null &&
                attrClass.IsGenericType &&
                SymbolEqualityComparer.Default.Equals(attrClass.OriginalDefinition, genericAttr) &&
                attrClass.TypeArguments.Length == 1 &&
                attrClass.TypeArguments[0].TypeKind != TypeKind.Error)
            {
                matchedGenericArg = attrClass.TypeArguments[0];
            }

            if (!isNonGenericMatch && matchedGenericArg is null)
            {
                continue;
            }

            if (attrData.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken).Parent?.Parent != classDecl)
            {
                continue;
            }

            if (isNonGenericMatch)
            {
                if (!seenNonGeneric)
                {
                    seenNonGeneric = true;
                    (contextTypes ??= []).Add(null);
                }
            }
            else if (matchedGenericArg is not null)
            {
                seenGenericContexts ??= new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
                if (seenGenericContexts.Add(matchedGenericArg))
                {
                    (contextTypes ??= []).Add(matchedGenericArg);
                }
            }
        }

        if (contextTypes is null)
        {
            return;
        }

        if (!JsonPayloadValidation.IsValidBinderClass(symbol, classDecl))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                JsonPayloadDiagnostics.InvalidBinderClass,
                classDecl.Identifier.GetLocation(),
                symbol.Name));
            return;
        }

        foreach (var contextType in contextTypes)
        {
            if (JsonPayloadValidation.HasValidBindMethod(symbol, contextType))
            {
                continue;
            }

            var expectedSig = contextType is null
                ? $"{JsonPayloadKnownNames.BindMethodName}<T>()"
                : $"{JsonPayloadKnownNames.BindMethodName}<T>({contextType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)} context)";

            var props = contextType is null
                ? ImmutableDictionary<string, string?>.Empty
                : ImmutableDictionary<string, string?>.Empty.Add(
                    JsonPayloadKnownNames.ContextTypePropertyKey,
                    contextType.ToDisplayString(
                        SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(
                            SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier)));

            context.ReportDiagnostic(Diagnostic.Create(
                JsonPayloadDiagnostics.MissingOrInvalidBindMethod,
                classDecl.Identifier.GetLocation(),
                props,
                symbol.Name,
                expectedSig));
        }
    }
}
