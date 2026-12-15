using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using SharpPersistence.Migrator.Constants;

namespace SharpPersistence.Migrator.Generators;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class MigratorUsageAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
    [
        GeneratorConstants.RequiredColumnInsideOptionalOwnedNavigation,
        GeneratorConstants.InvalidEntityReplacement,
        GeneratorConstants.InvalidRegistryEntityReference
    ];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(static compilationContext =>
        {
            var compilation = compilationContext.Compilation;
            var replacementBuilderType = compilation.GetTypeByMetadataName(GeneratorConstants.EntityTypeReplacementBuilderMetadataName);
            var defaultEntityAttr = compilation.GetTypeByMetadataName(GeneratorConstants.DefaultEntityAttributeMetadataName);
            var genericEntityAttr = compilation.GetTypeByMetadataName(GeneratorConstants.GenericEntityAttributeMetadataName);
            var defaultRegistryAttr = compilation.GetTypeByMetadataName(GeneratorConstants.EntityRegistryAttributeMetadataName);
            var genericRegistryAttr = compilation.GetTypeByMetadataName(GeneratorConstants.GenericEntityRegistryAttributeMetadataName);
            var registryBuilderInterface = compilation.GetTypeByMetadataName(GeneratorConstants.IEntityRegistryBuilderMetadataName);
            var nonGenericEntityBuilderType = compilation.GetTypeByMetadataName(GeneratorConstants.NonGenericEntityBuilderMetadataName);
            var entityBuilderDef = compilation.GetTypeByMetadataName(GeneratorConstants.EntityBuilderMetadataName);
            var ownedBuilderDef = compilation.GetTypeByMetadataName(GeneratorConstants.OwnedEntityBuilderMetadataName);
            var columnBuilderBaseDef = compilation.GetTypeByMetadataName(GeneratorConstants.ColumnBuilderBaseMetadataName);

            if (replacementBuilderType is not null || columnBuilderBaseDef is not null)
            {
                // Syntax-first pre-filtering avoids building IOperation trees across all 20k-30k classes
                // when only a tiny fraction of invocations call Replace<TFrom, TTo> or IsRequired inside OwnsOne.
                compilationContext.RegisterSyntaxNodeAction(syntaxCtx =>
                {
                    var invSyntax = (InvocationExpressionSyntax)syntaxCtx.Node;
                    var methodName = GetInvokedMethodName(invSyntax.Expression);
                    if (methodName is null)
                    {
                        return;
                    }

                    // SPM015: EntityTypeReplacementBuilder.Replace<TFrom, TTo>()
                    if (replacementBuilderType is not null &&
                        string.Equals(methodName, KnownNames.Methods.Replace, StringComparison.Ordinal))
                    {
                        if (invSyntax.ArgumentList.Arguments.Count == 0 &&
                            GetInvokedSimpleName(invSyntax.Expression) is GenericNameSyntax { TypeArgumentList.Arguments.Count: 2 } &&
                            syntaxCtx.SemanticModel.GetSymbolInfo(invSyntax, syntaxCtx.CancellationToken).Symbol is IMethodSymbol method &&
                            method.TypeArguments.Length == 2 &&
                            SymbolEqualityComparer.Default.Equals(method.ContainingType, replacementBuilderType))
                        {
                            AnalyzeEntityReplacement(syntaxCtx, invSyntax, method);
                        }

                        return;
                    }

                    // SPM014: ColumnBuilderBase<T>.IsRequired(true) inside optional OwnsOne(...)
                    if (columnBuilderBaseDef is not null &&
                        string.Equals(methodName, KnownNames.Methods.IsRequired, StringComparison.Ordinal) &&
                        HasEnclosingOwnsOneSyntax(invSyntax))
                    {
                        if (syntaxCtx.SemanticModel.GetOperation(invSyntax, syntaxCtx.CancellationToken) is IInvocationOperation invocation &&
                            RoslynSymbolHelper.InheritsGenericDefinition(invocation.TargetMethod.ContainingType, columnBuilderBaseDef))
                        {
                            AnalyzeIsRequiredInsideOwnsOne(syntaxCtx, invocation, entityBuilderDef, ownedBuilderDef);
                        }
                    }
                }, SyntaxKind.InvocationExpression);
            }

            if (registryBuilderInterface is not null && (defaultRegistryAttr is not null || genericRegistryAttr is not null))
            {
                compilationContext.RegisterSyntaxNodeAction(syntaxCtx =>
                {
                    if (syntaxCtx.Node is not MethodDeclarationSyntax methodDecl ||
                        !string.Equals(methodDecl.Identifier.ValueText, KnownNames.Methods.Configure, StringComparison.Ordinal) ||
                        methodDecl.ParameterList.Parameters.Count != 1)
                    {
                        return;
                    }

                    if (syntaxCtx.SemanticModel.GetDeclaredSymbol(methodDecl, syntaxCtx.CancellationToken) is not IMethodSymbol method ||
                        method.ContainingType is not { TypeKind: TypeKind.Class, IsStatic: false } registryClass ||
                        !SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, registryBuilderInterface) ||
                        !TryGetRegistryGroup(registryClass, defaultRegistryAttr, genericRegistryAttr, out var registryGroup))
                    {
                        return;
                    }

                    var bodySyntax = (SyntaxNode?)methodDecl.Body ?? methodDecl.ExpressionBody;
                    if (bodySyntax is null ||
                        syntaxCtx.SemanticModel.GetOperation(bodySyntax, syntaxCtx.CancellationToken) is not { } rootOp)
                    {
                        return;
                    }

                    AnalyzeRegistryConfigureBlock(
                        syntaxCtx,
                        rootOp,
                        registryClass,
                        registryGroup,
                        registryBuilderInterface,
                        nonGenericEntityBuilderType,
                        defaultEntityAttr,
                        genericEntityAttr);
                }, SyntaxKind.MethodDeclaration);
            }
        });
    }

    private static SimpleNameSyntax? GetInvokedSimpleName(ExpressionSyntax expr) => expr switch
    {
        MemberAccessExpressionSyntax ma => ma.Name,
        MemberBindingExpressionSyntax mb => mb.Name,
        SimpleNameSyntax sn => sn,
        _ => null
    };

    private static string? GetInvokedMethodName(ExpressionSyntax expr) =>
        GetInvokedSimpleName(expr)?.Identifier.ValueText;

    private static bool HasEnclosingOwnsOneSyntax(InvocationExpressionSyntax invocation)
    {
        for (var current = invocation.Parent; current is not null; current = current.Parent)
        {
            if (current is InvocationExpressionSyntax enclosing &&
                string.Equals(GetInvokedMethodName(enclosing.Expression), KnownNames.Methods.OwnsOne, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static void AnalyzeEntityReplacement(
        SyntaxNodeAnalysisContext syntaxCtx,
        InvocationExpressionSyntax invSyntax,
        IMethodSymbol method)
    {
        var sourceType = method.TypeArguments[0];
        var targetType = method.TypeArguments[1];

        if (sourceType.TypeKind == TypeKind.Error || targetType.TypeKind == TypeKind.Error)
        {
            return;
        }

        if (SymbolEqualityComparer.Default.Equals(sourceType, targetType))
        {
            syntaxCtx.ReportDiagnostic(Diagnostic.Create(
                GeneratorConstants.InvalidEntityReplacement,
                invSyntax.GetLocation(),
                $"Cannot replace entity type '{sourceType.Name}' with itself in ReplaceEntityTypes."));
            return;
        }

        if (targetType is INamedTypeSymbol targetNamed &&
            RoslynSymbolHelper.AreAllEntityAttributesReadOnly(targetNamed))
        {
            syntaxCtx.ReportDiagnostic(Diagnostic.Create(
                GeneratorConstants.InvalidEntityReplacement,
                invSyntax.GetLocation(),
                $"Cannot replace entity type '{sourceType.Name}' with '{targetType.Name}' because '{targetType.Name}' is marked ReadOnly = true."));
        }
    }

    private static void AnalyzeIsRequiredInsideOwnsOne(
        SyntaxNodeAnalysisContext syntaxCtx,
        IInvocationOperation invocation,
        INamedTypeSymbol? entityBuilderDef,
        INamedTypeSymbol? ownedBuilderDef)
    {
        // Only flag IsRequired() or IsRequired(true); IsRequired(false) is valid
        if (invocation.Arguments.Length == 1 &&
            invocation.Arguments[0].Value.ConstantValue is { HasValue: true, Value: false })
        {
            return;
        }

        // Walk enclosing operations looking for any OwnsOne(...) lambda whose navigation property is nullable
        for (var current = invocation.Parent; current is not null; current = current.Parent)
        {
            if (current is not IInvocationOperation enclosingCall)
            {
                continue;
            }

            var enclosingMethod = enclosingCall.TargetMethod;
            if (enclosingMethod.Name != KnownNames.Methods.OwnsOne || enclosingCall.Arguments.Length < 2)
            {
                continue;
            }

            var containingDef = enclosingMethod.ContainingType?.OriginalDefinition;
            var isOwnsOneBuilder =
                (entityBuilderDef is not null && SymbolEqualityComparer.Default.Equals(containingDef, entityBuilderDef)) ||
                (ownedBuilderDef is not null && SymbolEqualityComparer.Default.Equals(containingDef, ownedBuilderDef));

            if (!isOwnsOneBuilder)
            {
                continue;
            }

            // Ensure the IsRequired() call is actually inside the configure lambda (argument 1), not the navigation expression
            if (!IsDescendantOf(invocation, enclosingCall.Arguments[1]))
            {
                continue;
            }

            var nullableSeg = FindNullableNavigationProperty(enclosingCall.Arguments[0].Value);
            if (nullableSeg is not null)
            {
                syntaxCtx.ReportDiagnostic(Diagnostic.Create(
                    GeneratorConstants.RequiredColumnInsideOptionalOwnedNavigation,
                    invocation.Syntax.GetLocation(),
                    nullableSeg.Name));
                return;
            }
        }
    }

    private static IPropertySymbol? FindNullableNavigationProperty(IOperation navigationArgValue)
    {
        var queue = new Queue<IOperation>();
        queue.Enqueue(navigationArgValue);

        while (queue.Count > 0)
        {
            var op = queue.Dequeue();
            if (op is IPropertyReferenceOperation propRef && IsNullableProperty(propRef.Property))
            {
                return propRef.Property;
            }

            foreach (var child in op.ChildOperations)
            {
                queue.Enqueue(child);
            }
        }

        return null;
    }

    private static bool IsNullableProperty(IPropertySymbol prop)
    {
        if (prop.NullableAnnotation == NullableAnnotation.Annotated)
        {
            return true;
        }

        return prop.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T };
    }

    private static bool IsDescendantOf(IOperation node, IOperation ancestor)
    {
        for (var current = node.Parent; current is not null; current = current.Parent)
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }
        }

        return false;
    }

    private static void AnalyzeRegistryConfigureBlock(
        SyntaxNodeAnalysisContext syntaxCtx,
        IOperation rootOp,
        INamedTypeSymbol registryClass,
        ITypeSymbol? registryGroup,
        INamedTypeSymbol registryBuilderInterface,
        INamedTypeSymbol? nonGenericEntityBuilderType,
        INamedTypeSymbol? defaultEntityAttr,
        INamedTypeSymbol? genericEntityAttr)
    {
        var mapInvocations = new List<(IInvocationOperation Invocation, INamedTypeSymbol EntityType)>();
        var entityInvocations = new List<(IInvocationOperation Invocation, INamedTypeSymbol EntityType)>();
        var explicitlyMapped = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);

        foreach (var op in rootOp.DescendantsAndSelf())
        {
            if (op is not IInvocationOperation inv)
            {
                continue;
            }

            var target = inv.TargetMethod;
            if (target.Name == KnownNames.Methods.Map &&
                target.TypeArguments.Length is 1 or 2 &&
                SymbolEqualityComparer.Default.Equals(target.ContainingType, registryBuilderInterface) &&
                target.TypeArguments[0] is INamedTypeSymbol mappedType &&
                mappedType.TypeKind != TypeKind.Error)
            {
                mapInvocations.Add((inv, mappedType));
            }
            else if (nonGenericEntityBuilderType is not null &&
                     target.Name == KnownNames.Methods.Entity &&
                     target.TypeArguments.Length == 1 &&
                     SymbolEqualityComparer.Default.Equals(target.ContainingType, nonGenericEntityBuilderType) &&
                     target.TypeArguments[0] is INamedTypeSymbol entityType &&
                     entityType.TypeKind != TypeKind.Error &&
                     IsInsideRegistryConfigureEntities(inv, registryBuilderInterface))
            {
                entityInvocations.Add((inv, entityType));
            }
        }

        foreach (var (inv, mappedType) in mapInvocations)
        {
            if (HasMismatchedEntityAttribute(mappedType, registryGroup, defaultEntityAttr, genericEntityAttr))
            {
                syntaxCtx.ReportDiagnostic(Diagnostic.Create(
                    GeneratorConstants.InvalidRegistryEntityReference,
                    inv.Syntax.GetLocation(),
                    $"Entity type '{mappedType.Name}' is marked for a different entity group and does not belong to registry '{registryClass.Name}'."));
            }
            else
            {
                explicitlyMapped.Add(mappedType);
            }
        }

        foreach (var (inv, entityType) in entityInvocations)
        {
            if (entityType.TypeKind != TypeKind.Class || entityType.IsAbstract)
            {
                continue;
            }

            if (explicitlyMapped.Contains(entityType))
            {
                continue;
            }

            if (MatchesRegistryEntityAttribute(entityType, registryGroup, defaultEntityAttr, genericEntityAttr))
            {
                continue;
            }

            syntaxCtx.ReportDiagnostic(Diagnostic.Create(
                GeneratorConstants.InvalidRegistryEntityReference,
                inv.Syntax.GetLocation(),
                $"Concrete entity type '{entityType.Name}' does not belong to registry '{registryClass.Name}'."));
        }
    }

    private static bool TryGetRegistryGroup(
        INamedTypeSymbol registryClass,
        INamedTypeSymbol? defaultRegistryAttr,
        INamedTypeSymbol? genericRegistryAttr,
        out ITypeSymbol? groupType)
    {
        groupType = null;
        foreach (var attr in registryClass.GetAttributes())
        {
            var attrClass = attr.AttributeClass;
            if (attrClass is null)
            {
                continue;
            }

            if (defaultRegistryAttr is not null && SymbolEqualityComparer.Default.Equals(attrClass, defaultRegistryAttr))
            {
                groupType = null;
                return true;
            }

            if (genericRegistryAttr is not null &&
                attrClass.IsGenericType &&
                SymbolEqualityComparer.Default.Equals(attrClass.OriginalDefinition, genericRegistryAttr))
            {
                if (attrClass.TypeArguments[0].TypeKind == TypeKind.Error)
                {
                    return false;
                }

                groupType = attrClass.TypeArguments[0];
                return true;
            }
        }

        return false;
    }

    private static bool MatchesRegistryEntityAttribute(
        INamedTypeSymbol entityType,
        ITypeSymbol? registryGroup,
        INamedTypeSymbol? defaultEntityAttr,
        INamedTypeSymbol? genericEntityAttr)
    {
        foreach (var attr in entityType.GetAttributes())
        {
            var attrClass = attr.AttributeClass;
            if (attrClass is null)
            {
                continue;
            }

            if (registryGroup is null &&
                defaultEntityAttr is not null &&
                SymbolEqualityComparer.Default.Equals(attrClass, defaultEntityAttr))
            {
                return true;
            }

            if (registryGroup is not null &&
                genericEntityAttr is not null &&
                attrClass.IsGenericType &&
                SymbolEqualityComparer.Default.Equals(attrClass.OriginalDefinition, genericEntityAttr) &&
                SymbolEqualityComparer.Default.Equals(attrClass.TypeArguments[0], registryGroup))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasMismatchedEntityAttribute(
        INamedTypeSymbol entityType,
        ITypeSymbol? registryGroup,
        INamedTypeSymbol? defaultEntityAttr,
        INamedTypeSymbol? genericEntityAttr)
    {
        var hasAnyEntityAttr = false;
        foreach (var attr in entityType.GetAttributes())
        {
            var attrClass = attr.AttributeClass;
            if (attrClass is null)
            {
                continue;
            }

            var isDefault = defaultEntityAttr is not null && SymbolEqualityComparer.Default.Equals(attrClass, defaultEntityAttr);
            var isGeneric = genericEntityAttr is not null &&
                            attrClass.IsGenericType &&
                            SymbolEqualityComparer.Default.Equals(attrClass.OriginalDefinition, genericEntityAttr);

            if (!isDefault && !isGeneric)
            {
                continue;
            }

            hasAnyEntityAttr = true;
            if (registryGroup is null && isDefault)
            {
                return false;
            }

            if (registryGroup is not null && isGeneric && SymbolEqualityComparer.Default.Equals(attrClass.TypeArguments[0], registryGroup))
            {
                return false;
            }
        }

        return hasAnyEntityAttr;
    }

    private static bool IsInsideRegistryConfigureEntities(
        IInvocationOperation invocation,
        INamedTypeSymbol registryBuilderInterface)
    {
        for (var current = invocation.Parent; current is not null; current = current.Parent)
        {
            if (current is IInvocationOperation enclosing &&
                enclosing.TargetMethod.Name == KnownNames.Methods.ConfigureEntities &&
                SymbolEqualityComparer.Default.Equals(enclosing.TargetMethod.ContainingType, registryBuilderInterface))
            {
                return true;
            }
        }

        return false;
    }
}