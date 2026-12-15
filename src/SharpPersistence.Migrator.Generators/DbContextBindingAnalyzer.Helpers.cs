using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpPersistence.Migrator.Constants;

namespace SharpPersistence.Migrator.Generators;

internal static partial class DbContextBindingAnalyzer
{
    private static bool HasCompatibleBaseOptionsConstructor(
        Compilation compilation,
        INamedTypeSymbol dbContextSymbol,
        INamedTypeSymbol dbContextBase,
        CompilationWellKnownSymbols wellKnown)
    {
        var baseType = dbContextSymbol.BaseType;
        if (baseType is null)
        {
            return false;
        }

        if (SymbolEqualityComparer.Default.Equals(baseType, dbContextBase))
        {
            return true;
        }

        var nonGenericOpts = wellKnown.DbContextOptions;
        var genericOpts = wellKnown.GenericDbContextOptions;

        foreach (var ctor in baseType.InstanceConstructors)
        {
            if (ctor.Parameters.Length == 0)
            {
                continue;
            }

            // Allow a 1-parameter options ctor or one whose trailing parameters are all optional.
            var trailingOptional = true;
            for (var i = 1; i < ctor.Parameters.Length; i++)
            {
                if (!ctor.Parameters[i].IsOptional)
                {
                    trailingOptional = false;
                    break;
                }
            }

            if (!trailingOptional || !compilation.IsSymbolAccessibleWithin(ctor, dbContextSymbol))
            {
                continue;
            }

            var paramType = ctor.Parameters[0].Type;
            if (nonGenericOpts is not null && SymbolEqualityComparer.Default.Equals(paramType, nonGenericOpts))
            {
                return true;
            }

            if (genericOpts is not null &&
                paramType is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } namedParam &&
                SymbolEqualityComparer.Default.Equals(namedParam.OriginalDefinition, genericOpts) &&
                SymbolEqualityComparer.Default.Equals(namedParam.TypeArguments[0], dbContextSymbol))
            {
                return true;
            }
        }

        return false;
    }

    private static bool CallsApplyDatabaseModel(
        Compilation compilation,
        IMethodSymbol onModelCreatingMethod,
        INamedTypeSymbol dbContextBase,
        CancellationToken cancellationToken)
    {
        var visited = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        var queue = new Queue<IMethodSymbol>();
        queue.Enqueue(onModelCreatingMethod);
        Dictionary<SyntaxTree, SemanticModel>? semanticModels = null;

        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = queue.Dequeue();
            if (SymbolEqualityComparer.Default.Equals(current.ContainingType, dbContextBase) ||
                !visited.Add(current))
            {
                continue;
            }

            // If inherited from a metadata-only referenced assembly (no syntax refs), assume base class handles wiring.
            if (current.DeclaringSyntaxReferences.IsDefaultOrEmpty)
            {
                return true;
            }

            var callsBaseOnModelCreating = false;
            foreach (var syntaxRef in current.DeclaringSyntaxReferences)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var syntax = syntaxRef.GetSyntax(cancellationToken);
                foreach (var node in syntax.DescendantNodes())
                {
                    if (node is not InvocationExpressionSyntax inv)
                    {
                        continue;
                    }

                    var invokedName = inv.Expression switch
                    {
                        MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                        MemberBindingExpressionSyntax mb => mb.Name.Identifier.ValueText,
                        IdentifierNameSyntax id => id.Identifier.ValueText,
                        _ => null
                    };
                    if (string.Equals(invokedName, KnownNames.Methods.ApplyDatabaseModelForPostgreSql, StringComparison.Ordinal) ||
                        string.Equals(invokedName, KnownNames.Methods.ApplyDatabaseModelForOracle, StringComparison.Ordinal))
                    {
                        return true;
                    }

                    if (inv.Expression is MemberAccessExpressionSyntax
                        {
                            Expression: BaseExpressionSyntax,
                            Name.Identifier.ValueText: KnownNames.Methods.OnModelCreating
                        })
                    {
                        callsBaseOnModelCreating = true;
                        continue;
                    }

                    // Trace helper methods invoked on the same DbContext hierarchy (e.g. ConfigureModel(modelBuilder) or this.ApplySchema(...))
                    if (invokedName is not null &&
                        (inv.Expression is IdentifierNameSyntax ||
                         inv.Expression is MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax }))
                    {
                        var foundInstanceHelper = false;
                        for (var owner = current.ContainingType;
                             owner is not null && !SymbolEqualityComparer.Default.Equals(owner, dbContextBase);
                             owner = owner.BaseType)
                        {
                            foreach (var member in owner.GetMembers(invokedName))
                            {
                                if (member is IMethodSymbol helper)
                                {
                                    foundInstanceHelper = true;
                                    if (!visited.Contains(helper))
                                    {
                                        queue.Enqueue(helper);
                                    }
                                }
                            }
                        }

                        if (foundInstanceHelper)
                        {
                            continue;
                        }
                    }

                    // Also trace same-compilation static/extension helper methods (e.g. SchemaHelper.Apply(modelBuilder, _model)).
                    if (invokedName is not null &&
                        inv.Expression is MemberAccessExpressionSyntax &&
                        compilation.ContainsSyntaxTree(syntax.SyntaxTree))
                    {
                        semanticModels ??= [];
                        if (!semanticModels.TryGetValue(syntax.SyntaxTree, out var model))
                        {
                            model = compilation.GetSemanticModel(syntax.SyntaxTree);
                            semanticModels[syntax.SyntaxTree] = model;
                        }

                        var sym = model.GetSymbolInfo(inv, cancellationToken).Symbol;
                        if (sym is IMethodSymbol helper &&
                            !helper.DeclaringSyntaxReferences.IsDefaultOrEmpty &&
                            !visited.Contains(helper))
                        {
                            queue.Enqueue(helper);
                        }
                    }
                }
            }

            if (callsBaseOnModelCreating && current.OverriddenMethod is { } overridden)
            {
                queue.Enqueue(overridden);
            }
        }

        return false;
    }

    private static string? FindAccessibleDatabaseModelMember(
        Compilation compilation,
        INamedTypeSymbol dbContextSymbol,
        INamedTypeSymbol databaseModelSymbol)
    {
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        var current = dbContextSymbol;
        var isBase = false;
        while (current is not null)
        {
            var currentNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var member in current.GetMembers())
            {
                if (member.IsImplicitlyDeclared ||
                    !compilation.IsSymbolAccessibleWithin(member, dbContextSymbol))
                {
                    continue;
                }

                currentNames.Add(member.Name);

                if (member is IFieldSymbol field &&
                    SymbolEqualityComparer.Default.Equals(field.Type, databaseModelSymbol))
                {
                    if (isBase && seenNames.Contains(field.Name))
                    {
                        return field.IsStatic
                            ? $"{current.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}.{GeneratorConstants.EscapeIdentifier(field.Name)}"
                            : $"base.{field.Name}";
                    }

                    return field.Name;
                }

                if (member is IPropertySymbol prop &&
                    !prop.IsIndexer &&
                    prop.GetMethod is not null &&
                    compilation.IsSymbolAccessibleWithin(prop.GetMethod, dbContextSymbol) &&
                    SymbolEqualityComparer.Default.Equals(prop.Type, databaseModelSymbol))
                {
                    if (isBase && seenNames.Contains(prop.Name))
                    {
                        return prop.IsStatic
                            ? $"{current.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}.{GeneratorConstants.EscapeIdentifier(prop.Name)}"
                            : $"base.{prop.Name}";
                    }

                    return prop.Name;
                }
            }

            foreach (var name in currentNames)
            {
                seenNames.Add(name);
            }

            current = current.BaseType;
            isBase = true;
        }

        // Check C# 12 primary constructor parameters on the DbContext itself (captured across partial declarations).
        foreach (var ctor in dbContextSymbol.InstanceConstructors)
        {
            if (ctor.IsImplicitlyDeclared)
            {
                continue;
            }

            var isPrimaryCtor = ctor.DeclaringSyntaxReferences.Any(static r => r.GetSyntax() is TypeDeclarationSyntax);
            if (!isPrimaryCtor)
            {
                continue;
            }

            foreach (var param in ctor.Parameters)
            {
                if (!seenNames.Contains(param.Name) &&
                    SymbolEqualityComparer.Default.Equals(param.Type, databaseModelSymbol))
                {
                    return param.Name;
                }
            }
        }

        return null;
    }

    internal static LocalDiscoveredEntity? ExtractLocalDefaultEntity(GeneratorAttributeSyntaxContext ctx)
    {
        if (ManifestDiscoveryCache.GetWellKnownSymbols(ctx.SemanticModel.Compilation).BindEntityRegistry is null)
        {
            return null;
        }

        if (ctx.TargetSymbol is not INamedTypeSymbol symbol ||
            symbol.TypeKind == TypeKind.Error ||
            symbol.IsAbstract ||
            SharedRoslynHelpers.HasGenericTypeInHierarchy(symbol) ||
            !SharedRoslynHelpers.IsAccessibleFromGeneratedSource(symbol))
        {
            return null;
        }

        var markedReadOnly = ctx.Attributes.Any(static a =>
            RoslynSymbolHelper.GetNamedBool(a, KnownNames.AttributeProperties.ReadOnly, out _));

        return new LocalDiscoveredEntity
        {
            GroupFullName = "global::" + GeneratorConstants.DefaultEntityAttributeMetadataName,
            FullTypeName = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            SimpleName = symbol.Name,
            MarkedReadOnly = markedReadOnly,
            IsPubliclyAccessible = SharedRoslynHelpers.IsPubliclyAccessible(symbol)
        };
    }

    internal static EquatableArray<LocalDiscoveredEntity> ExtractLocalGroupedEntities(GeneratorAttributeSyntaxContext ctx)
    {
        if (ManifestDiscoveryCache.GetWellKnownSymbols(ctx.SemanticModel.Compilation).BindEntityRegistry is null)
        {
            return EquatableArray<LocalDiscoveredEntity>.Empty;
        }

        if (ctx.TargetSymbol is not INamedTypeSymbol symbol ||
            symbol.TypeKind == TypeKind.Error ||
            symbol.IsAbstract ||
            SharedRoslynHelpers.HasGenericTypeInHierarchy(symbol) ||
            !SharedRoslynHelpers.IsAccessibleFromGeneratedSource(symbol))
        {
            return EquatableArray<LocalDiscoveredEntity>.Empty;
        }

        var builder = ImmutableArray.CreateBuilder<LocalDiscoveredEntity>(ctx.Attributes.Length);
        var fullName = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var isPublic = SharedRoslynHelpers.IsPubliclyAccessible(symbol);
        foreach (var attr in ctx.Attributes)
        {
            if (attr.AttributeClass is not { IsGenericType: true, TypeArguments.Length: 1 } ac ||
                ac.TypeArguments[0] is not INamedTypeSymbol groupSym ||
                groupSym.TypeKind == TypeKind.Error ||
                groupSym.IsUnboundGenericType)
            {
                continue;
            }

            builder.Add(new LocalDiscoveredEntity
            {
                GroupFullName = groupSym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                FullTypeName = fullName,
                SimpleName = symbol.Name,
                MarkedReadOnly = RoslynSymbolHelper.GetNamedBool(attr, KnownNames.AttributeProperties.ReadOnly, out _),
                IsPubliclyAccessible = isPublic
            });
        }

        return new EquatableArray<LocalDiscoveredEntity>(builder.ToImmutable());
    }

    internal static EquatableArray<EquatableArray<LocalDiscoveredEntity>> ExtractCrossAssemblyManifestEntities(
        Compilation compilation,
        CancellationToken cancellationToken)
    {
        var (manifestEntries, _) = ManifestDiscoveryCache.GetReferencedDiscovery(
            compilation,
            includeManifests: true,
            includeAggregators: false,
            cancellationToken);
        return manifestEntries;
    }

    private static string? ResolveRegistryGroupFullName(
        INamedTypeSymbol? defaultRegAttr,
        INamedTypeSymbol? genericRegAttr,
        INamedTypeSymbol registrySymbol)
    {
        string? resolved = null;
        var matchCount = 0;

        foreach (var attr in registrySymbol.GetAttributes())
        {
            var ac = attr.AttributeClass;
            if (ac is null)
            {
                continue;
            }

            if (genericRegAttr is not null &&
                ac.IsGenericType &&
                SymbolEqualityComparer.Default.Equals(ac.OriginalDefinition, genericRegAttr))
            {
                matchCount++;
                if (matchCount > 1)
                {
                    return null;
                }

                if (ac.TypeArguments.Length == 1 &&
                    ac.TypeArguments[0] is INamedTypeSymbol groupSym &&
                    groupSym.TypeKind != TypeKind.Error)
                {
                    resolved = groupSym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                }

                continue;
            }

            if (defaultRegAttr is not null && SymbolEqualityComparer.Default.Equals(ac, defaultRegAttr))
            {
                matchCount++;
                if (matchCount > 1)
                {
                    return null;
                }

                resolved = "global::" + GeneratorConstants.DefaultEntityAttributeMetadataName;
            }
        }

        return resolved;
    }

    private static string BuildHintName(INamedTypeSymbol symbol)
    {
        var fullName = GeneratorConstants.StripGlobalPrefix(
            symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
        var sanitized = GeneratorConstants.SanitizeAssemblyName(fullName);
        if (fullName.IndexOf('_') >= 0 || fullName.IndexOf('<') >= 0 || fullName.IndexOf(':') >= 0)
        {
            return $"{sanitized}_{GeneratorConstants.ComputeStableHashHex(fullName)}.DbContextBinding.g.cs";
        }

        return $"{sanitized}.DbContextBinding.g.cs";
    }

    private static BoundDbContextSnapshot CreateInvalidSnapshot(
        INamedTypeSymbol symbol,
        SourceLocationInfo? typeLocation,
        ImmutableArray<PendingDiagnostic> diagnostics) =>
        new()
        {
            HintName = BuildHintName(symbol),
            SimpleName = symbol.Name,
            Namespace = null,
            TypeLocation = typeLocation,
            ContainingTypeDeclarations = EquatableArray<string>.Empty,
            BoundGroups = EquatableArray<BoundRegistryGroupInfo>.Empty,
            DeclaredReplacements = EquatableArray<EntityReplacementPair>.Empty,
            ItemOverrides = EquatableArray<ItemOverrideSnapshot>.Empty,
            ExistingEntityPropertyTypes = EquatableArray<string>.Empty,
            ExistingMemberNames = EquatableArray<string>.Empty,
            GenerateConstructor = false,
            GenerateOnModelCreating = false,
            ExistingSchemaMemberName = null,
            ProviderKind = EfCoreProviderKind.None,
            InitialDiagnostics = new EquatableArray<PendingDiagnostic>(diagnostics),
            IsInvalidDeclaration = true,
            IsPubliclyAccessible = false
        };
}
