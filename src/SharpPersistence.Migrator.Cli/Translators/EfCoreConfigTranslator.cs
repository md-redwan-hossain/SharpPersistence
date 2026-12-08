using System.Collections.Concurrent;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpPersistence.Migrator.Cli.Config;

namespace SharpPersistence.Migrator.Cli.Translators;

internal sealed record CustomMetadataCallHint(
    string MethodName,
    bool IsColumnTarget,
    int ArgumentCount);

internal sealed record TranslatedEfCoreConfig(
    string SourceFilePath,
    string RelativePath,
    string EntityTypeName,
    string TranslatedSource,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<CustomMetadataCallHint>? CustomMetadataHints = null);

internal static class EfCoreConfigTranslator
{
    public const string DefaultOutputDirectoryName = "TranslatedEfConfigs";
    private static readonly HashSet<string> EfOnlyMethods = new(StringComparer.Ordinal)
    {
        "HasMany",
        "OwnsMany",
        "HasDiscriminator",
        "UsePropertyAccessMode",
        "HasData",
        "Navigation",
        "HasTrigger",
        "HasNoKey",
        "ToView",
        "ToSqlQuery",
        "ToFunction",
        "HasAlternateKey",
        "ComplexProperty"
    };

    private static readonly Dictionary<string, string> PgMethodMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["btree"] = "PostgresIndexMethod.BTree",
        ["hash"] = "PostgresIndexMethod.Hash",
        ["gist"] = "PostgresIndexMethod.Gist",
        ["spgist"] = "PostgresIndexMethod.SpGist",
        ["gin"] = "PostgresIndexMethod.Gin",
        ["brin"] = "PostgresIndexMethod.Brin"
    };

    public static TranslatedEfCoreConfig? TranslateSource(
        string sourceCode,
        string sourceFilePath = "Configuration.cs",
        string? relativePath = null,
        bool addEntityConfigurationAttribute = true,
        Func<string, string>? namespaceTransform = null,
        IReadOnlyDictionary<(string EntityName, string PropertyName), string>? entityPropertyTypes = null)
    {
        ArgumentNullException.ThrowIfNull(sourceCode);
        var root = CSharpSyntaxTree.ParseText(sourceCode).GetCompilationUnitRoot();
        return TranslateParsedSource(
            sourceCode,
            root,
            sourceFilePath,
            relativePath,
            addEntityConfigurationAttribute,
            namespaceTransform,
            entityPropertyTypes);
    }

    private static TranslatedEfCoreConfig? TranslateParsedSource(
        string sourceCode,
        CompilationUnitSyntax root,
        string sourceFilePath,
        string? relativePath,
        bool addEntityConfigurationAttribute,
        Func<string, string>? namespaceTransform,
        IReadOnlyDictionary<(string EntityName, string PropertyName), string>? entityPropertyTypes)
    {
        var hasConfigClass = root.DescendantNodes()
            .OfType<ClassDeclarationSyntax>()
            .Any(c => TryFindEfConfigEntityName(c, out _));

        if (!hasConfigClass)
        {
            return null;
        }

        if (entityPropertyTypes is null)
        {
            var inlineTypes = new Dictionary<(string EntityName, string PropertyName), string>();
            WorkspaceEntityPropertyIndex.ExtractFromRoot(root, targetEntityNames: null, inlineTypes);
            if (inlineTypes.Count > 0)
            {
                entityPropertyTypes = inlineTypes;
            }
        }

        var newline = sourceCode.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var candidateNamespaces = ExtractCandidateNamespaces(root);
        var rewriter = new EfCoreConfigSyntaxRewriter(
            addEntityConfigurationAttribute,
            newline,
            entityPropertyTypes,
            candidateNamespaces);
        var rewrittenRoot = (CompilationUnitSyntax)rewriter.Visit(root);
        if (namespaceTransform is not null)
        {
            rewrittenRoot = RewriteNamespaces(rewrittenRoot, namespaceTransform);
        }

        rewrittenRoot = RewriteUsings(rewrittenRoot, rewriter, newline);

        return new TranslatedEfCoreConfig(
            sourceFilePath,
            relativePath ?? Path.GetFileName(sourceFilePath),
            rewriter.PrimaryEntityTypeName ?? "Unknown",
            rewrittenRoot.ToFullString(),
            rewriter.Warnings,
            rewriter.CustomMetadataHints);
    }

    public static string ResolveOutputDirectory(string inputDirectory, string? outputDirectory = null)
    {
        var fullInput = Path.GetFullPath(inputDirectory);
        return string.IsNullOrWhiteSpace(outputDirectory)
            ? Path.Combine(fullInput, DefaultOutputDirectoryName)
            : Path.GetFullPath(outputDirectory);
    }

    public static IReadOnlyList<TranslatedEfCoreConfig> TranslateDirectory(
        string inputDirectory,
        string? outputDirectory = null,
        bool dryRun = false,
        bool addEntityConfigurationAttribute = true,
        string? targetNamespace = null,
        bool overwrite = false)
    {
        var fullInput = PathGuard.EnsureReadableDirectory(inputDirectory, "--source-path");
        var rawOutput = string.IsNullOrWhiteSpace(outputDirectory)
            ? Path.Combine(fullInput, DefaultOutputDirectoryName)
            : outputDirectory;
        var fullOutput = PathGuard.EnsureWritableDirectory(rawOutput, "--output-path", dryRun);
        var fullOutputPrefix = fullOutput.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;

        var files = SourceFileEnumerator.EnumerateFiles(fullInput, "*.cs", fullOutputPrefix).ToList();
        var configSources = new ConcurrentBag<(string FilePath, string Source, CompilationUnitSyntax Root)>();
        var targetEntities = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

        Parallel.ForEach(files, file =>
        {
            var source = File.ReadAllText(file);
            if (!source.Contains("IEntityTypeConfiguration", StringComparison.Ordinal))
            {
                return;
            }

            var root = CSharpSyntaxTree.ParseText(source).GetCompilationUnitRoot();
            configSources.Add((file, source, root));
            foreach (var cls in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                if (TryFindEfConfigEntityName(cls, out var entityName))
                {
                    targetEntities.TryAdd(entityName, 0);
                    var dotIdx = entityName.LastIndexOf('.');
                    if (dotIdx >= 0)
                    {
                        targetEntities.TryAdd(entityName[(dotIdx + 1)..], 0);
                    }
                }
            }
        });

        var entityPropertyTypes = WorkspaceEntityPropertyIndex.Build(fullInput, fullOutputPrefix, targetEntities.Keys);
        var bag = new ConcurrentBag<TranslatedEfCoreConfig>();
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        Parallel.ForEach(configSources, item =>
        {
            var (file, source, root) = item;
            var relative = Path.GetRelativePath(fullInput, file);
            var translated = TranslateParsedSource(
                source,
                root,
                file,
                relative,
                addEntityConfigurationAttribute,
                ns => ComputeTargetNamespace(ns, fullInput, fullOutput, relative, targetNamespace),
                entityPropertyTypes);
            if (translated is null)
            {
                return;
            }

            if (!dryRun)
            {
                var targetPath = Path.Combine(fullOutput, relative);
                if (!overwrite && File.Exists(targetPath))
                {
                    var warnings = new List<string>(translated.Warnings)
                    {
                        $"Skipped writing '{relative}' because target file already exists (pass --force / overwrite: true to overwrite)."
                    };
                    bag.Add(translated with { Warnings = warnings });
                    return;
                }

                var targetDir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrWhiteSpace(targetDir))
                {
                    Directory.CreateDirectory(targetDir);
                }

                File.WriteAllText(targetPath, translated.TranslatedSource, utf8NoBom);
            }

            bag.Add(translated);
        });

        return bag.OrderBy(static r => r.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static string ComputeTargetNamespace(
        string originalNamespace,
        string fullInputDirectory,
        string fullOutputDirectory,
        string relativeFilePath,
        string? explicitRootNamespace = null)
    {
        var relDir = Path.GetDirectoryName(relativeFilePath) ?? string.Empty;
        var subFolderSegments = SplitAndSanitizePathSegments(relDir);

        if (!string.IsNullOrWhiteSpace(explicitRootNamespace))
        {
            var rootNs = explicitRootNamespace.Trim();
            return subFolderSegments.Count == 0
                ? rootNs
                : $"{rootNs}.{string.Join('.', subFolderSegments)}";
        }

        var origSegments = originalNamespace
            .Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        if (origSegments.Count == 0)
        {
            return originalNamespace;
        }

        var baseSegments = origSegments.ToList();
        if (subFolderSegments.Count > 0 && baseSegments.Count > subFolderSegments.Count)
        {
            var matchesTrailingSubFolder = true;
            for (var i = 0; i < subFolderSegments.Count; i++)
            {
                if (!string.Equals(
                        baseSegments[baseSegments.Count - subFolderSegments.Count + i],
                        subFolderSegments[i],
                        StringComparison.OrdinalIgnoreCase))
                {
                    matchesTrailingSubFolder = false;
                    break;
                }
            }

            if (matchesTrailingSubFolder)
            {
                baseSegments.RemoveRange(baseSegments.Count - subFolderSegments.Count, subFolderSegments.Count);
            }
        }

        var relInputToOutput = Path.GetRelativePath(fullInputDirectory, fullOutputDirectory);
        if (Path.IsPathRooted(relInputToOutput))
        {
            var fallback = SanitizeNamespaceSegment(
                Path.GetFileName(fullOutputDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
            if (string.IsNullOrEmpty(fallback))
            {
                fallback = DefaultOutputDirectoryName;
            }

            baseSegments.Add(fallback);
            baseSegments.AddRange(subFolderSegments);
            return string.Join('.', baseSegments);
        }

        var rawParts = relInputToOutput.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        var upCount = 0;
        var downSegments = new List<string>();
        foreach (var part in rawParts)
        {
            if (part == ".")
            {
                continue;
            }

            if (part == ".." && downSegments.Count == 0)
            {
                upCount++;
            }
            else
            {
                var sanitized = SanitizeNamespaceSegment(part);
                if (!string.IsNullOrEmpty(sanitized))
                {
                    downSegments.Add(sanitized);
                }
            }
        }

        if (upCount == 0 && downSegments.Count == 0)
        {
            return originalNamespace;
        }

        if (upCount > 0 && upCount < baseSegments.Count)
        {
            baseSegments.RemoveRange(baseSegments.Count - upCount, upCount);
        }
        else if (upCount >= baseSegments.Count)
        {
            var fallback = downSegments.Count > 0 ? downSegments[^1] : DefaultOutputDirectoryName;
            baseSegments.Add(fallback);
            baseSegments.AddRange(subFolderSegments);
            return string.Join('.', baseSegments);
        }

        baseSegments.AddRange(downSegments);
        baseSegments.AddRange(subFolderSegments);
        return string.Join('.', baseSegments);
    }

    private static List<string> SplitAndSanitizePathSegments(string relativeDir)
    {
        var segments = new List<string>();
        if (string.IsNullOrWhiteSpace(relativeDir))
        {
            return segments;
        }

        foreach (var part in relativeDir.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            if (part is "." or "..")
            {
                continue;
            }

            var sanitized = SanitizeNamespaceSegment(part);
            if (!string.IsNullOrEmpty(sanitized))
            {
                segments.Add(sanitized);
            }
        }

        return segments;
    }

    private static string SanitizeNamespaceSegment(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw.Trim())
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_');
        }

        if (sb.Length > 0 && char.IsDigit(sb[0]))
        {
            sb.Insert(0, '_');
        }

        var ident = sb.ToString();
        if (SyntaxFacts.GetKeywordKind(ident) != SyntaxKind.None)
        {
            return "@" + ident;
        }

        return ident;
    }

    private static CompilationUnitSyntax RewriteNamespaces(
        CompilationUnitSyntax root,
        Func<string, string> namespaceTransform)
    {
        var rewriter = new NamespaceRewriter(namespaceTransform);
        return (CompilationUnitSyntax)rewriter.Visit(root);
    }

    private sealed class NamespaceRewriter(Func<string, string> transform) : CSharpSyntaxRewriter
    {
        public override SyntaxNode? VisitFileScopedNamespaceDeclaration(FileScopedNamespaceDeclarationSyntax node)
        {
            var visited = (FileScopedNamespaceDeclarationSyntax)base.VisitFileScopedNamespaceDeclaration(node)!;
            var oldName = visited.Name.ToString();
            var newName = transform(oldName);
            return string.Equals(oldName, newName, StringComparison.Ordinal)
                ? visited
                : visited.WithName(SyntaxFactory.ParseName(newName).WithTriviaFrom(visited.Name));
        }

        public override SyntaxNode? VisitNamespaceDeclaration(NamespaceDeclarationSyntax node)
        {
            var visited = (NamespaceDeclarationSyntax)base.VisitNamespaceDeclaration(node)!;
            var oldName = visited.Name.ToString();
            var newName = transform(oldName);
            return string.Equals(oldName, newName, StringComparison.Ordinal)
                ? visited
                : visited.WithName(SyntaxFactory.ParseName(newName).WithTriviaFrom(visited.Name));
        }
    }

    private static bool TryFindEfConfigEntityName(ClassDeclarationSyntax classDecl, out string entityTypeName)
    {
        if (classDecl.BaseList is not null)
        {
            foreach (var baseType in classDecl.BaseList.Types)
            {
                if (TryExtractGenericArg(baseType.Type, "IEntityTypeConfiguration", out entityTypeName))
                {
                    return true;
                }
            }
        }

        entityTypeName = string.Empty;
        return false;
    }

    private static bool TryExtractGenericArg(TypeSyntax typeSyntax, string expectedSimpleName, out string typeArg)
    {
        var generic = typeSyntax switch
        {
            GenericNameSyntax g => g,
            QualifiedNameSyntax { Right: GenericNameSyntax g } => g,
            _ => null
        };

        if (generic is not null &&
            string.Equals(generic.Identifier.ValueText, expectedSimpleName, StringComparison.Ordinal) &&
            generic.TypeArgumentList.Arguments.Count == 1)
        {
            typeArg = generic.TypeArgumentList.Arguments[0].ToString();
            return true;
        }

        typeArg = string.Empty;
        return false;
    }

    private static CompilationUnitSyntax RewriteUsings(
        CompilationUnitSyntax root,
        EfCoreConfigSyntaxRewriter state,
        string newline)
    {
        var existingNames = new HashSet<string>(StringComparer.Ordinal);
        var keptUsings = new List<UsingDirectiveSyntax>();

        foreach (var u in root.Usings)
        {
            var name = u.Name?.ToString() ?? string.Empty;
            if (string.Equals(name, "Microsoft.EntityFrameworkCore", StringComparison.Ordinal) ||
                string.Equals(name, "Microsoft.EntityFrameworkCore.Metadata.Builders", StringComparison.Ordinal))
            {
                continue;
            }

            keptUsings.Add(u);
            existingNames.Add(name);
        }

        var requiredUsings = new List<string>
        {
            "SharpPersistence.Migrator.Abstractions",
            "SharpPersistence.Migrator.Builders"
        };

        if (state.UsesAttributes)
        {
            requiredUsings.Add("SharpPersistence.Migrator.Attributes");
        }

        if (state.UsesEnums)
        {
            requiredUsings.Add("SharpPersistence.Migrator.Enums");
        }

        if (state.UsesEfCoreExtensions)
        {
            requiredUsings.Add("SharpPersistence.Migrator.EfCore");
        }

        if (state.UsesPostgresExtensions)
        {
            requiredUsings.Add("SharpPersistence.Migrator.PostgreSql");
        }

        if (state.UsesSqlColumnExtensions)
        {
            requiredUsings.Add("SharpPersistence.Extensions");
        }

        foreach (var req in requiredUsings)
        {
            if (existingNames.Add(req))
            {
                keptUsings.Add(SyntaxFactory.UsingDirective(SyntaxFactory.ParseName(req))
                    .WithUsingKeyword(SyntaxFactory.Token(SyntaxKind.UsingKeyword).WithTrailingTrivia(SyntaxFactory.Space))
                    .WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken).WithTrailingTrivia(SyntaxFactory.EndOfLine(newline))));
            }
        }

        return root.WithUsings(SyntaxFactory.List(keptUsings));
    }

    private static List<string> ExtractCandidateNamespaces(CompilationUnitSyntax root)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();

        foreach (var nsDecl in root.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>())
        {
            var fullNs = string.Join(
                '.',
                nsDecl.AncestorsAndSelf().OfType<BaseNamespaceDeclarationSyntax>()
                    .Reverse()
                    .Select(static n => n.Name.WithoutTrivia().ToFullString()));
            var ns = fullNs;
            while (!string.IsNullOrWhiteSpace(ns))
            {
                if (seen.Add(ns))
                {
                    result.Add(ns);
                }

                var dot = ns.LastIndexOf('.');
                ns = dot > 0 ? ns[..dot] : string.Empty;
            }
        }

        foreach (var u in root.Usings)
        {
            if (u.Alias is not null || u.StaticKeyword.IsKind(SyntaxKind.StaticKeyword) || u.Name is null)
            {
                continue;
            }

            var ns = u.Name.WithoutTrivia().ToFullString();
            if (!string.IsNullOrWhiteSpace(ns) && seen.Add(ns))
            {
                result.Add(ns);
            }
        }

        return result;
    }

    private sealed class EfCoreConfigSyntaxRewriter(
        bool addEntityConfigurationAttribute,
        string newline,
        IReadOnlyDictionary<(string EntityName, string PropertyName), string>? entityPropertyTypes = null,
        IReadOnlyList<string>? candidateNamespaces = null) : CSharpSyntaxRewriter
    {
        private string? _activeBuilderParam;
        private string? _activeEntityTypeName;
        private BlockSyntax? _activeConfigureBody;
        private string? _activeStatementIndent;
        private readonly Dictionary<string, string> _nameofColumnLocals = new(StringComparer.Ordinal);
        private readonly HashSet<string> _checkConstraintGeneratorLocals = new(StringComparer.Ordinal);
        private readonly HashSet<string> _consumedLocals = new(StringComparer.Ordinal);
        private readonly List<List<string>> _coveredIndexKeySequences = [];
        private readonly List<List<string>> _uniqueKeyOrIndexSequences = [];

        public string? PrimaryEntityTypeName { get; private set; }
        public bool UsesAttributes { get; private set; }
        public bool UsesEnums { get; private set; }
        public bool UsesEfCoreExtensions { get; private set; }
        public bool UsesPostgresExtensions { get; private set; }
        public bool UsesSqlColumnExtensions { get; private set; }
        public List<string> Warnings { get; } = [];

        public override SyntaxNode? VisitClassDeclaration(ClassDeclarationSyntax node)
        {
            if (!TryFindEfConfigEntityName(node, out var entityTypeName))
            {
                return base.VisitClassDeclaration(node);
            }

            PrimaryEntityTypeName ??= entityTypeName;

            var updated = (ClassDeclarationSyntax)base.VisitClassDeclaration(node)!;

            // Replace IEntityTypeConfiguration<T> -> IEntityConfiguration<T>
            if (updated.BaseList is not null)
            {
                var newTypes = new List<BaseTypeSyntax>(updated.BaseList.Types.Count);
                foreach (var bt in updated.BaseList.Types)
                {
                    if (TryExtractGenericArg(bt.Type, "IEntityTypeConfiguration", out var arg))
                    {
                        var replacementType = SyntaxFactory.ParseTypeName($"IEntityConfiguration<{arg}>")
                            .WithTriviaFrom(bt.Type);
                        newTypes.Add(SyntaxFactory.SimpleBaseType(replacementType).WithTriviaFrom(bt));
                    }
                    else
                    {
                        newTypes.Add(bt);
                    }
                }

                updated = updated.WithBaseList(updated.BaseList.WithTypes(SyntaxFactory.SeparatedList(newTypes)));
            }

            // Ensure sealed modifier (if not already sealed, abstract, generic base, or declaring virtual members)
            var isGenericBase = updated.TypeParameterList is not null;
            var hasVirtualMember = updated.Members.Any(m => m.Modifiers.Any(mod => mod.IsKind(SyntaxKind.VirtualKeyword)));
            if (!isGenericBase &&
                !hasVirtualMember &&
                !updated.Modifiers.Any(m => m.IsKind(SyntaxKind.SealedKeyword) || m.IsKind(SyntaxKind.AbstractKeyword)))
            {
                var modifiers = updated.Modifiers;
                if (modifiers.Count == 0)
                {
                    var keywordLeading = updated.Keyword.LeadingTrivia;
                    var sealedToken = SyntaxFactory.Token(SyntaxKind.SealedKeyword)
                        .WithLeadingTrivia(keywordLeading)
                        .WithTrailingTrivia(SyntaxFactory.Space);
                    updated = updated
                        .WithKeyword(updated.Keyword.WithLeadingTrivia())
                        .WithModifiers(SyntaxFactory.TokenList(sealedToken));
                }
                else
                {
                    var sealedToken = SyntaxFactory.Token(SyntaxKind.SealedKeyword).WithTrailingTrivia(SyntaxFactory.Space);
                    var insertIdx = modifiers.Count;
                    for (var i = 0; i < modifiers.Count; i++)
                    {
                        if (modifiers[i].IsKind(SyntaxKind.PartialKeyword))
                        {
                            insertIdx = i;
                            break;
                        }
                    }

                    updated = updated.WithModifiers(modifiers.Insert(insertIdx, sealedToken));
                }
            }

            // Add [EntityConfiguration<TEntity>] attribute if requested
            if (addEntityConfigurationAttribute &&
                !updated.AttributeLists.SelectMany(l => l.Attributes)
                    .Any(a => a.Name.ToString().Contains("EntityConfiguration", StringComparison.Ordinal)))
            {
                UsesAttributes = true;
                var originalLeadingTrivia = updated.GetLeadingTrivia();
                var indentTrivia = GetIndentationTrivia(updated);

                if (node.Parent is FileScopedNamespaceDeclarationSyntax &&
                    !originalLeadingTrivia.Any(t => t.IsKind(SyntaxKind.EndOfLineTrivia)))
                {
                    originalLeadingTrivia = originalLeadingTrivia.Insert(0, SyntaxFactory.EndOfLine(newline));
                }

                var attrList = SyntaxFactory.AttributeList(
                    SyntaxFactory.SingletonSeparatedList(
                        SyntaxFactory.Attribute(SyntaxFactory.ParseName($"EntityConfiguration<{entityTypeName}>"))))
                    .WithLeadingTrivia(originalLeadingTrivia)
                    .WithTrailingTrivia(SyntaxFactory.EndOfLine(newline));

                updated = updated
                    .WithLeadingTrivia(indentTrivia)
                    .WithAttributeLists(updated.AttributeLists.Insert(0, attrList));
            }

            return updated;
        }

        public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
        {
            if (string.Equals(node.Identifier.ValueText, "Configure", StringComparison.Ordinal) &&
                node.ParameterList.Parameters.Count == 1 &&
                node.ParameterList.Parameters[0].Type is TypeSyntax paramType &&
                TryExtractGenericArg(paramType, "EntityTypeBuilder", out var entityArg))
            {
                var param = node.ParameterList.Parameters[0];
                _activeBuilderParam = param.Identifier.ValueText;
                _activeEntityTypeName = entityArg;

                var newParamType = SyntaxFactory.ParseTypeName($"EntityBuilder<{entityArg}>")
                    .WithTriviaFrom(paramType);
                var newParam = param.WithType(newParamType);
                var newParamList = node.ParameterList.WithParameters(SyntaxFactory.SingletonSeparatedList(newParam));
                var updatedMethod = node.WithParameterList(newParamList);
                if (updatedMethod.ExplicitInterfaceSpecifier is { } explicitIface &&
                    TryExtractGenericArg(explicitIface.Name, "IEntityTypeConfiguration", out var ifaceEntityArg))
                {
                    var newIfaceName = SyntaxFactory.ParseName($"IEntityConfiguration<{ifaceEntityArg}>")
                        .WithTriviaFrom(explicitIface.Name);
                    updatedMethod = updatedMethod.WithExplicitInterfaceSpecifier(
                        explicitIface.WithName(newIfaceName));
                }

                _activeConfigureBody = updatedMethod.Body;
                _nameofColumnLocals.Clear();
                _checkConstraintGeneratorLocals.Clear();
                _consumedLocals.Clear();

                var visited = (MethodDeclarationSyntax)base.VisitMethodDeclaration(updatedMethod)!;
                _activeBuilderParam = null;
                _activeEntityTypeName = null;
                _activeConfigureBody = null;
                _activeStatementIndent = null;
                _nameofColumnLocals.Clear();
                _checkConstraintGeneratorLocals.Clear();
                _consumedLocals.Clear();
                return visited;
            }

            return base.VisitMethodDeclaration(node);
        }

        public override SyntaxNode? VisitBlock(BlockSyntax node)
        {
            if (_activeBuilderParam is null)
            {
                return base.VisitBlock(node);
            }

            var isConfigureRoot = ReferenceEquals(node, _activeConfigureBody);
            if (isConfigureRoot)
            {
                CollectConfigureLocals(node.Statements);
                CollectCoveredIndexKeySequences(node.Statements);
            }

            var newStatements = new List<StatementSyntax>();
            foreach (var stmt in node.Statements)
            {
                var prevIndent = _activeStatementIndent;
                _activeStatementIndent = GetIndentationString(stmt);
                try
                {
                    if (stmt is ExpressionStatementSyntax exprStmt)
                    {
                        if (TryFlattenToTableCallback(exprStmt, _activeBuilderParam, out var flattened))
                        {
                            newStatements.AddRange(flattened);
                            continue;
                        }

                        if (TryRewriteHasOneChain(exprStmt, _activeBuilderParam, out var rewrittenFkStatements))
                        {
                            newStatements.AddRange(rewrittenFkStatements);
                            continue;
                        }

                        var visitedStmt = (ExpressionStatementSyntax?)Visit(exprStmt);
                        if (visitedStmt is null)
                        {
                            continue;
                        }

                        visitedStmt = FlagEfOnlyCalls(visitedStmt);
                        newStatements.Add(visitedStmt);
                    }
                    else
                    {
                        newStatements.Add((StatementSyntax)Visit(stmt));
                    }
                }
                finally
                {
                    _activeStatementIndent = prevIndent;
                }
            }

            if (isConfigureRoot && _consumedLocals.Count > 0)
            {
                RemoveUnusedConsumedLocals(newStatements);
            }

            if (isConfigureRoot)
            {
                EnsureBlankLinesBetweenStatements(newStatements, newline);
            }

            return node.WithStatements(SyntaxFactory.List(newStatements));
        }

        private void CollectCoveredIndexKeySequences(SyntaxList<StatementSyntax> statements)
        {
            _coveredIndexKeySequences.Clear();
            _uniqueKeyOrIndexSequences.Clear();
            foreach (var stmt in statements)
            {
                ExpressionSyntax? expr = stmt switch
                {
                    ExpressionStatementSyntax exprStmt => exprStmt.Expression,
                    LocalDeclarationStatementSyntax localDecl when localDecl.Declaration.Variables.Count == 1
                        => localDecl.Declaration.Variables[0].Initializer?.Value,
                    _ => null
                };

                if (expr is null)
                {
                    continue;
                }

                var hasNonEmptyFilter = false;
                var isKey = false;
                var isUnique = false;
                List<string>? keyOrIndexProps = null;
                ExpressionSyntax? current = expr;
                while (current is InvocationExpressionSyntax inv && inv.Expression is MemberAccessExpressionSyntax ma)
                {
                    var methodName = ma.Name.Identifier.ValueText;
                    if (string.Equals(methodName, "HasFilter", StringComparison.Ordinal))
                    {
                        if (inv.ArgumentList.Arguments.Count >= 1 &&
                            !IsNullOrEmptyFilterArgument(inv.ArgumentList.Arguments[0].Expression))
                        {
                            hasNonEmptyFilter = true;
                        }
                    }
                    else if (string.Equals(methodName, "IsUnique", StringComparison.Ordinal))
                    {
                        isUnique = inv.ArgumentList.Arguments.Count == 0 ||
                            !string.Equals(inv.ArgumentList.Arguments[0].Expression.ToString(), "false", StringComparison.OrdinalIgnoreCase);
                    }
                    else if ((string.Equals(methodName, "HasKey", StringComparison.Ordinal) ||
                              string.Equals(methodName, "HasIndex", StringComparison.Ordinal)) &&
                             inv.ArgumentList.Arguments.Count >= 1 &&
                             TryExtractLambdaPropertyNames(inv.ArgumentList.Arguments[0].Expression, out var props))
                    {
                        keyOrIndexProps = props;
                        if (string.Equals(methodName, "HasKey", StringComparison.Ordinal))
                        {
                            isKey = true;
                        }
                    }

                    current = ma.Expression;
                }

                if (keyOrIndexProps is { Count: > 0 } && !hasNonEmptyFilter)
                {
                    _coveredIndexKeySequences.Add(keyOrIndexProps);
                    if (isKey || isUnique)
                    {
                        _uniqueKeyOrIndexSequences.Add(keyOrIndexProps);
                    }
                }
            }
        }

        private bool IsUniquelyCoveredByExistingKeyOrIndex(IReadOnlyList<string> fkProps)
        {
            foreach (var seq in _uniqueKeyOrIndexSequences)
            {
                if (seq.Count != fkProps.Count)
                {
                    continue;
                }

                var matches = true;
                for (var i = 0; i < fkProps.Count; i++)
                {
                    if (!string.Equals(seq[i], fkProps[i], StringComparison.Ordinal))
                    {
                        matches = false;
                        break;
                    }
                }

                if (matches)
                {
                    return true;
                }
            }

            return false;
        }

        private bool IsCoveredByExistingIndex(IReadOnlyList<string> fkProps)
        {
            foreach (var seq in _coveredIndexKeySequences)
            {
                if (seq.Count < fkProps.Count)
                {
                    continue;
                }

                var matches = true;
                for (var i = 0; i < fkProps.Count; i++)
                {
                    if (!string.Equals(seq[i], fkProps[i], StringComparison.Ordinal))
                    {
                        matches = false;
                        break;
                    }
                }

                if (matches)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool TryExtractLambdaPropertyNames(ExpressionSyntax expr, out List<string> propertyNames)
        {
            propertyNames = [];
            if (EfCoreCheckConstraintTranslator.UnwrapParentheses(expr) is not LambdaExpressionSyntax lambda)
            {
                return false;
            }

            var body = lambda.ExpressionBody;
            if (body is MemberAccessExpressionSyntax singleMa)
            {
                propertyNames.Add(singleMa.Name.Identifier.ValueText);
                return true;
            }

            if (body is AnonymousObjectCreationExpressionSyntax anon)
            {
                foreach (var init in anon.Initializers)
                {
                    if (init.NameEquals is not null)
                    {
                        propertyNames.Add(init.NameEquals.Name.Identifier.ValueText);
                    }
                    else if (init.Expression is MemberAccessExpressionSyntax propMa)
                    {
                        propertyNames.Add(propMa.Name.Identifier.ValueText);
                    }
                }

                return propertyNames.Count > 0;
            }

            return false;
        }

        private static void EnsureBlankLinesBetweenStatements(List<StatementSyntax> statements, string newline)
        {
            for (var i = 1; i < statements.Count; i++)
            {
                var prev = statements[i - 1];
                if (!prev.GetLastToken().IsKind(SyntaxKind.SemicolonToken))
                {
                    continue;
                }

                var prevTrailingEols = 0;
                foreach (var t in prev.GetTrailingTrivia())
                {
                    if (t.IsKind(SyntaxKind.EndOfLineTrivia))
                    {
                        prevTrailingEols++;
                    }
                }

                if (prevTrailingEols >= 2)
                {
                    continue;
                }

                var curr = statements[i];
                var leading = curr.GetLeadingTrivia();
                var hasLeadingBlankLine = false;
                foreach (var t in leading)
                {
                    if (t.IsKind(SyntaxKind.EndOfLineTrivia))
                    {
                        hasLeadingBlankLine = true;
                        break;
                    }

                    if (!t.IsKind(SyntaxKind.WhitespaceTrivia))
                    {
                        break;
                    }
                }

                if (!hasLeadingBlankLine)
                {
                    statements[i] = curr.WithLeadingTrivia(leading.Insert(0, SyntaxFactory.EndOfLine(newline)));
                }
            }
        }

        private void CollectConfigureLocals(SyntaxList<StatementSyntax> statements)
        {
            foreach (var stmt in statements)
            {
                if (stmt is not LocalDeclarationStatementSyntax localDecl)
                {
                    continue;
                }

                if (EfCoreCheckConstraintTranslator.IsGeneratorDeclaration(localDecl, out var genVar))
                {
                    _checkConstraintGeneratorLocals.Add(genVar);
                    continue;
                }

                if (localDecl.Declaration.Variables.Count == 1)
                {
                    var variable = localDecl.Declaration.Variables[0];
                    if (variable.Initializer?.Value is { } initValue &&
                        EfCoreFilterExpressionTranslator.TryExtractNameofProperty(
                            initValue,
                            _activeEntityTypeName,
                            out var propName))
                    {
                        _nameofColumnLocals[variable.Identifier.ValueText] = propName;
                    }
                }
            }
        }

        private void RemoveUnusedConsumedLocals(List<StatementSyntax> statements)
        {
            for (var i = statements.Count - 1; i >= 0; i--)
            {
                if (statements[i] is not LocalDeclarationStatementSyntax localDecl ||
                    localDecl.Declaration.Variables.Count != 1)
                {
                    continue;
                }

                var varName = localDecl.Declaration.Variables[0].Identifier.ValueText;
                if (!_consumedLocals.Contains(varName))
                {
                    continue;
                }

                var stillReferenced = false;
                for (var j = 0; j < statements.Count; j++)
                {
                    if (j == i)
                    {
                        continue;
                    }

                    if (statements[j].DescendantNodes()
                        .OfType<IdentifierNameSyntax>()
                        .Any(id => string.Equals(id.Identifier.ValueText, varName, StringComparison.Ordinal)))
                    {
                        stillReferenced = true;
                        break;
                    }
                }

                if (!stillReferenced)
                {
                    statements.RemoveAt(i);
                }
            }
        }

        public override SyntaxNode? VisitExpressionStatement(ExpressionStatementSyntax node)
        {
            if (_activeBuilderParam is not null &&
                node.Expression is InvocationExpressionSyntax inv &&
                inv.Expression is MemberAccessExpressionSyntax member &&
                string.Equals(member.Name.Identifier.ValueText, "HasFilter", StringComparison.Ordinal) &&
                inv.ArgumentList.Arguments.Count == 1 &&
                IsNullOrEmptyFilterArgument(inv.ArgumentList.Arguments[0].Expression) &&
                member.Expression is not InvocationExpressionSyntax)
            {
                return null;
            }

            var result = base.VisitExpressionStatement(node);
            if (_activeBuilderParam is not null &&
                result is ExpressionStatementSyntax stmt &&
                stmt.Expression is InvocationExpressionSyntax visitedInv &&
                TryRewriteEfOnlyFluentChain(visitedInv, out var efRewritten))
            {
                return stmt.WithExpression(efRewritten);
            }

            return result;
        }

        private readonly HashSet<string> _ownedBuilderParams = new(StringComparer.Ordinal);

        public override SyntaxNode? VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node)
        {
            var isOwnsOneBody = IsOwnsOneLambda(node);
            var paramName = node.Parameter.Identifier.ValueText;
            var added = isOwnsOneBody && _ownedBuilderParams.Add(paramName);
            try
            {
                var visited = (SimpleLambdaExpressionSyntax)base.VisitSimpleLambdaExpression(node)!;
                if (isOwnsOneBody &&
                    visited.ExpressionBody is InvocationExpressionSyntax inv &&
                    TryRewriteEfOnlyFluentChain(inv, out var rewritten))
                {
                    return visited.WithExpressionBody(rewritten);
                }

                return visited;
            }
            finally
            {
                if (added)
                {
                    _ownedBuilderParams.Remove(paramName);
                }
            }
        }

        public override SyntaxNode? VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node)
        {
            var isOwnsOneBody = IsOwnsOneLambda(node) && node.ParameterList.Parameters.Count == 1;
            var paramName = isOwnsOneBody ? node.ParameterList.Parameters[0].Identifier.ValueText : string.Empty;
            var added = isOwnsOneBody && _ownedBuilderParams.Add(paramName);
            try
            {
                var visited = (ParenthesizedLambdaExpressionSyntax)base.VisitParenthesizedLambdaExpression(node)!;
                if (isOwnsOneBody &&
                    visited.ExpressionBody is InvocationExpressionSyntax inv &&
                    TryRewriteEfOnlyFluentChain(inv, out var rewritten))
                {
                    return visited.WithExpressionBody(rewritten);
                }

                return visited;
            }
            finally
            {
                if (added)
                {
                    _ownedBuilderParams.Remove(paramName);
                }
            }
        }

        private static bool IsOwnsOneLambda(LambdaExpressionSyntax node) =>
            node.Parent is ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax ma } } } &&
            string.Equals(ma.Name.Identifier.ValueText, "OwnsOne", StringComparison.Ordinal);

        private bool TryRewriteEfOnlyFluentChain(
            InvocationExpressionSyntax invocation,
            out InvocationExpressionSyntax rewritten)
        {
            rewritten = invocation;

            var steps = new List<(MemberAccessExpressionSyntax Member, ArgumentListSyntax Args)>();
            ExpressionSyntax current = invocation;
            while (current is InvocationExpressionSyntax inv &&
                   inv.Expression is MemberAccessExpressionSyntax ma &&
                   ma.IsKind(SyntaxKind.SimpleMemberAccessExpression))
            {
                if (ma.Expression is MemberAccessExpressionSyntax prevMa &&
                    string.Equals(prevMa.Name.Identifier.ValueText, "Ef", StringComparison.Ordinal))
                {
                    return false;
                }

                steps.Add((ma, inv.ArgumentList));
                current = ma.Expression;
            }

            if (steps.Count == 0 || !IsKnownBuilderRoot(current))
            {
                return false;
            }

            steps.Reverse();

            var hasEfColumnCall = false;
            var hasEfEntityCall = false;
            for (var i = 0; i < steps.Count; i++)
            {
                var name = steps[i].Member.Name.Identifier.ValueText;
                var argc = steps[i].Args.Arguments.Count;
                if (IsEfOnlyColumnMethod(name, argc))
                {
                    hasEfColumnCall = true;
                }
                else if (IsEfOnlyEntityMethod(name, argc))
                {
                    hasEfEntityCall = true;
                }
            }

            if (!hasEfColumnCall && !hasEfEntityCall)
            {
                return false;
            }

            // Never mix entity-level HasQueryFilter with a chain that transitions to a child builder (e.g. .Property(...)).
            if (hasEfEntityCall && (hasEfColumnCall || steps.Any(s => TransitionsOffEntityBuilder(s.Member.Name.Identifier.ValueText))))
            {
                return false;
            }

            var normalSteps = new List<(MemberAccessExpressionSyntax Member, ArgumentListSyntax Args)>(steps.Count);
            var efSteps = new List<(MemberAccessExpressionSyntax Member, ArgumentListSyntax Args)>(steps.Count);
            foreach (var step in steps)
            {
                if (IsEfOnlyColumnMethod(step.Member.Name.Identifier.ValueText, step.Args.Arguments.Count) ||
                    IsEfOnlyEntityMethod(step.Member.Name.Identifier.ValueText, step.Args.Arguments.Count))
                {
                    efSteps.Add(step);
                }
                else
                {
                    normalSteps.Add(step);
                }
            }

            ExpressionSyntax expr = current;
            foreach (var (member, args) in normalSteps)
            {
                expr = SyntaxFactory.InvocationExpression(member.WithExpression(expr), args);
            }

            expr = SyntaxFactory.MemberAccessExpression(
                SyntaxKind.SimpleMemberAccessExpression,
                expr,
                SyntaxFactory.IdentifierName("Ef"));

            foreach (var (member, args) in efSteps)
            {
                expr = SyntaxFactory.InvocationExpression(member.WithExpression(expr), args);
            }

            UsesEfCoreExtensions = true;
            rewritten = (InvocationExpressionSyntax)expr;
            return true;
        }

        private bool IsKnownBuilderRoot(ExpressionSyntax expr) =>
            expr is IdentifierNameSyntax id &&
            ((_activeBuilderParam is not null && string.Equals(id.Identifier.ValueText, _activeBuilderParam, StringComparison.Ordinal)) ||
             _ownedBuilderParams.Contains(id.Identifier.ValueText));

        private static bool IsEfOnlyColumnMethod(string methodName, int argCount) =>
            (string.Equals(methodName, "IsConcurrencyToken", StringComparison.Ordinal) && argCount <= 1) ||
            (string.Equals(methodName, "HasSentinel", StringComparison.Ordinal) && argCount == 1);

        private static bool IsEfOnlyEntityMethod(string methodName, int argCount) =>
            string.Equals(methodName, "HasQueryFilter", StringComparison.Ordinal) && argCount is 1 or 2;

        private static bool TransitionsOffEntityBuilder(string methodName) =>
            methodName is "Property" or "HasKey" or "HasIndex" or "HasFunctionalIndex" or "HasForeignKey" or "HasCheckConstraint" or "OwnsOne";

        public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            var visited = (InvocationExpressionSyntax)base.VisitInvocationExpression(node)!;

            if (TryRewriteHasIdentityOptions(visited, out var rewrittenIdentity))
            {
                return rewrittenIdentity;
            }

            if (visited.Expression is MemberAccessExpressionSyntax member)
            {
                var methodName = member.Name.Identifier.ValueText;

                if (string.Equals(methodName, "HasConversion", StringComparison.Ordinal) &&
                    visited.ArgumentList.Arguments.Count <= 1)
                {
                    UsesEfCoreExtensions = true;
                }

                // Rewrite <target>.Metadata.SetAnnotation(...) -> <target>.SetAnnotation(...)
                // and <target>.HasAnnotation(...) -> <target>.SetAnnotation(...)
                if (string.Equals(methodName, "SetAnnotation", StringComparison.Ordinal) &&
                    member.Expression is MemberAccessExpressionSyntax annMetaAccess &&
                    string.Equals(annMetaAccess.Name.Identifier.ValueText, "Metadata", StringComparison.Ordinal))
                {
                    var newMember = member.WithExpression(annMetaAccess.Expression);
                    return visited.WithExpression(newMember);
                }

                if (string.Equals(methodName, "HasAnnotation", StringComparison.Ordinal) &&
                    visited.ArgumentList.Arguments.Count == 2)
                {
                    var newMember = member.WithName(SyntaxFactory.IdentifierName("SetAnnotation"));
                    return visited.WithExpression(newMember);
                }

                // Rewrite builder.Metadata.HasSchema("sales") / SetSchema("sales") -> builder.HasSchema("sales")
                if (_activeBuilderParam is not null &&
                    (string.Equals(methodName, "HasSchema", StringComparison.Ordinal) ||
                     string.Equals(methodName, "SetSchema", StringComparison.Ordinal)) &&
                    member.Expression is MemberAccessExpressionSyntax metaAccess &&
                    string.Equals(metaAccess.Name.Identifier.ValueText, "Metadata", StringComparison.Ordinal) &&
                    string.Equals(metaAccess.Expression.ToString(), _activeBuilderParam, StringComparison.Ordinal))
                {
                    var newMember = member.WithExpression(SyntaxFactory.IdentifierName(_activeBuilderParam))
                        .WithName(SyntaxFactory.IdentifierName("HasSchema"));
                    return visited.WithExpression(newMember);
                }

                // Strip .Metadata on parameterless custom metadata markers (e.g. .Property(x => x.Name).Metadata.SkipAutomatedIndexCreation())
                if (_activeBuilderParam is not null &&
                    member.Expression is MemberAccessExpressionSyntax customMetaAccess &&
                    string.Equals(customMetaAccess.Name.Identifier.ValueText, "Metadata", StringComparison.Ordinal) &&
                    !methodName.StartsWith("Set", StringComparison.Ordinal) &&
                    IsBuilderRooted(customMetaAccess.Expression))
                {
                    var isColumnTarget = IsPropertyBuilderExpression(customMetaAccess.Expression);
                    CustomMetadataHints.Add(new CustomMetadataCallHint(
                        methodName,
                        isColumnTarget,
                        visited.ArgumentList.Arguments.Count));
                    var newMember = member.WithExpression(customMetaAccess.Expression);
                    return visited.WithExpression(newMember);
                }

                // Rewrite builder.ToTable("orders", "sales") or chained builder.HasKey(...).ToTable("orders", "sales") -> ...ToTable("orders").HasSchema("sales")
                if (_activeBuilderParam is not null &&
                    string.Equals(methodName, "ToTable", StringComparison.Ordinal) &&
                    IsBuilderRooted(member.Expression) &&
                    visited.ArgumentList.Arguments.Count == 2 &&
                    !visited.ArgumentList.Arguments.Any(static a => a.Expression is LambdaExpressionSyntax))
                {
                    var args = visited.ArgumentList.Arguments;
                    var tableArg = args.FirstOrDefault(static a => string.Equals(a.NameColon?.Name.Identifier.ValueText, "name", StringComparison.Ordinal)) ?? args[0];
                    var schemaArg = args.FirstOrDefault(static a => string.Equals(a.NameColon?.Name.Identifier.ValueText, "schema", StringComparison.Ordinal)) ?? args[1];
                    return SyntaxFactory.ParseExpression($"{member.Expression}.ToTable({tableArg.Expression}).HasSchema({schemaArg.Expression})")
                        .WithTriviaFrom(visited);
                }

                // Rewrite HasMethod("gin") -> HasMethod(PostgresIndexMethod.Gin)
                if (string.Equals(methodName, "HasMethod", StringComparison.Ordinal) &&
                    visited.ArgumentList.Arguments.Count == 1 &&
                    visited.ArgumentList.Arguments[0].Expression is LiteralExpressionSyntax lit &&
                    lit.IsKind(SyntaxKind.StringLiteralExpression) &&
                    PgMethodMap.TryGetValue(lit.Token.ValueText, out var pgEnumExpr))
                {
                    UsesPostgresExtensions = true;
                    var arg = SyntaxFactory.Argument(SyntaxFactory.ParseExpression(pgEnumExpr));
                    return visited.WithArgumentList(SyntaxFactory.ArgumentList(SyntaxFactory.SingletonSeparatedList(arg)));
                }

                // Detect PostgreSQL extension methods that require using SharpPersistence.Migrator.PostgreSql;
                if (string.Equals(methodName, "AreNullsDistinct", StringComparison.Ordinal) ||
                    string.Equals(methodName, "IsCreatedConcurrently", StringComparison.Ordinal) ||
                    string.Equals(methodName, "IsDroppedConcurrently", StringComparison.Ordinal) ||
                    string.Equals(methodName, "UseConcurrentIndexDropStrategy", StringComparison.Ordinal) ||
                    string.Equals(methodName, "HasStorageParameter", StringComparison.Ordinal) ||
                    string.Equals(methodName, "HasExclusionConstraint", StringComparison.Ordinal) ||
                    string.Equals(methodName, "IsUnlogged", StringComparison.Ordinal) ||
                    string.Equals(methodName, "OnAlterCastDirectly", StringComparison.Ordinal) ||
                    string.Equals(methodName, "OnAlterCastUsing", StringComparison.Ordinal))
                {
                    UsesPostgresExtensions = true;
                }

                // Rewrite Npgsql HasOperators(...) -> HasOperator(...)
                if (string.Equals(methodName, "HasOperators", StringComparison.Ordinal) &&
                    TryRewriteHasOperators(visited, member, out var rewrittenOperators))
                {
                    UsesPostgresExtensions = true;
                    return rewrittenOperators;
                }

                // Strip HasFilter(null) / HasFilter(default) / HasFilter("") - EF Core clears default unique filters with this,
                // whereas SharpPersistence.Migrator has no default index filter and rejects null predicates.
                if (_activeBuilderParam is not null &&
                    string.Equals(methodName, "HasFilter", StringComparison.Ordinal) &&
                    visited.ArgumentList.Arguments.Count == 1 &&
                    member.Expression is InvocationExpressionSyntax &&
                    IsNullOrEmptyFilterArgument(visited.ArgumentList.Arguments[0].Expression))
                {
                    return member.Expression.WithTrailingTrivia(visited.GetTrailingTrivia());
                }

                // Remaining HasFilter(...) calls are PostgreSQL-only extension methods.
                if (string.Equals(methodName, "HasFilter", StringComparison.Ordinal))
                {
                    UsesPostgresExtensions = true;
                }

                // Rewrite HasFilter($"{colLocal} IS NULL") -> HasFilter(expr => expr.Column(x => x.Prop).IsNull())
                if (_activeBuilderParam is not null &&
                    string.Equals(methodName, "HasFilter", StringComparison.Ordinal) &&
                    visited.ArgumentList.Arguments.Count == 1 &&
                    EfCoreFilterExpressionTranslator.TryTranslate(
                        visited.ArgumentList.Arguments[0].Expression,
                        _nameofColumnLocals,
                        _activeEntityTypeName,
                        out var filterLambda,
                        out var filterConsumedLocals) &&
                    filterLambda is not null)
                {
                    foreach (var local in filterConsumedLocals)
                    {
                        _consumedLocals.Add(local);
                    }

                    var origArg = visited.ArgumentList.Arguments[0];
                    var newArg = origArg.WithExpression(filterLambda.WithTriviaFrom(origArg.Expression));
                    return visited.WithArgumentList(
                        visited.ArgumentList.WithArguments(SyntaxFactory.SingletonSeparatedList(newArg)));
                }

                // Rewrite HasCheckConstraint(name, cc.Or(cc.And(...))) -> HasCheckConstraint(name, expr => ...)
                if (_activeBuilderParam is not null &&
                    string.Equals(methodName, "HasCheckConstraint", StringComparison.Ordinal) &&
                    visited.ArgumentList.Arguments.Count == 2 &&
                    EfCoreCheckConstraintTranslator.TryTranslate(
                        visited.ArgumentList.Arguments[1].Expression,
                        _checkConstraintGeneratorLocals,
                        _nameofColumnLocals,
                        _activeEntityTypeName,
                        (_activeStatementIndent ?? string.Empty) + "    ",
                        newline,
                        out var checkLambda,
                        out var checkConsumedLocals,
                        out var usesSqlColumnExt,
                        entityPropertyTypes,
                        candidateNamespaces) &&
                    checkLambda is not null)
                {
                    foreach (var local in checkConsumedLocals)
                    {
                        _consumedLocals.Add(local);
                    }

                    if (usesSqlColumnExt)
                    {
                        UsesSqlColumnExtensions = true;
                    }

                    var origArg1 = visited.ArgumentList.Arguments[1];
                    var newArg1 = origArg1.WithExpression(checkLambda.WithTriviaFrom(origArg1.Expression));
                    var updatedArgs = visited.ArgumentList.Arguments.Replace(origArg1, newArg1);
                    return visited.WithArgumentList(visited.ArgumentList.WithArguments(updatedArgs));
                }
            }

            return visited;
        }

        public List<CustomMetadataCallHint> CustomMetadataHints { get; } = [];

        private bool IsBuilderRooted(ExpressionSyntax expr)
        {
            if (_activeBuilderParam is null)
            {
                return false;
            }

            ExpressionSyntax current = expr;
            while (true)
            {
                if (current is IdentifierNameSyntax id)
                {
                    return string.Equals(id.Identifier.ValueText, _activeBuilderParam, StringComparison.Ordinal);
                }

                if (current is InvocationExpressionSyntax inv)
                {
                    current = inv.Expression;
                    continue;
                }

                if (current is MemberAccessExpressionSyntax ma)
                {
                    current = ma.Expression;
                    continue;
                }

                return false;
            }
        }

        private static bool IsPropertyBuilderExpression(ExpressionSyntax expr)
        {
            ExpressionSyntax? current = expr;
            while (current is InvocationExpressionSyntax inv && inv.Expression is MemberAccessExpressionSyntax ma)
            {
                if (string.Equals(ma.Name.Identifier.ValueText, "Property", StringComparison.Ordinal))
                {
                    return true;
                }

                current = ma.Expression;
            }

            return false;
        }

        private bool TryRewriteHasOperators(
            InvocationExpressionSyntax visited,
            MemberAccessExpressionSyntax member,
            out ExpressionSyntax rewritten)
        {
            rewritten = visited;
            var opExprs = ExtractOperatorExpressions(visited.ArgumentList);
            if (opExprs is null || !TryExtractIndexPropertyNames(member.Expression, out var indexProps) || indexProps.Count == 0)
            {
                const string warning = "HasOperators(...) could not be mapped automatically; update to HasOperator(...) manually.";
                Warnings.Add(warning);
                return false;
            }

            var nonSkipped = new List<(int Index, ExpressionSyntax Expr)>();
            for (var i = 0; i < opExprs.Count && i < indexProps.Count; i++)
            {
                if (!IsSkippedOperatorExpression(opExprs[i]))
                {
                    nonSkipped.Add((i, opExprs[i]));
                }
            }

            if (nonSkipped.Count == 0)
            {
                rewritten = member.Expression.WithTrailingTrivia(visited.GetTrailingTrivia());
                return true;
            }

            if (indexProps.Count == 1)
            {
                var arg = SyntaxFactory.Argument(nonSkipped[0].Expr.WithoutTrivia());
                var newMember = member.WithName(SyntaxFactory.IdentifierName("HasOperator").WithTriviaFrom(member.Name));
                rewritten = visited
                    .WithExpression(newMember)
                    .WithArgumentList(SyntaxFactory.ArgumentList(SyntaxFactory.SingletonSeparatedList(arg)));
                return true;
            }

            ExpressionSyntax current = member.Expression;
            var firstDotTrivia = member.OperatorToken.LeadingTrivia;
            for (var n = 0; n < nonSkipped.Count; n++)
            {
                var (propIdx, opExpr) = nonSkipped[n];
                var propName = indexProps[propIdx];
                var keyArg = SyntaxFactory.Argument(SyntaxFactory.ParseExpression($"k => k.{propName}"));
                var opArg = SyntaxFactory.Argument(opExpr.WithoutTrivia());
                var args = SyntaxFactory.ArgumentList(SyntaxFactory.SeparatedList(
                [
                    keyArg,
                    opArg
                ],
                [
                    SyntaxFactory.Token(SyntaxKind.CommaToken).WithTrailingTrivia(SyntaxFactory.Space)
                ]));

                var dot = SyntaxFactory.Token(SyntaxKind.DotToken).WithLeadingTrivia(firstDotTrivia);
                var access = SyntaxFactory.MemberAccessExpression(
                    SyntaxKind.SimpleMemberAccessExpression,
                    current,
                    dot,
                    SyntaxFactory.IdentifierName("HasOperator"));
                current = SyntaxFactory.InvocationExpression(access, args);
            }

            rewritten = current.WithTrailingTrivia(visited.GetTrailingTrivia());
            return true;
        }

        private static List<ExpressionSyntax>? ExtractOperatorExpressions(ArgumentListSyntax argumentList)
        {
            var args = argumentList.Arguments;
            if (args.Count == 0)
            {
                return [];
            }

            if (args.Count == 1)
            {
                switch (args[0].Expression)
                {
                    case CollectionExpressionSyntax coll:
                        return coll.Elements.OfType<ExpressionElementSyntax>().Select(e => e.Expression).ToList();
                    case ImplicitArrayCreationExpressionSyntax impArr:
                        return [.. impArr.Initializer.Expressions];
                    case ArrayCreationExpressionSyntax arr when arr.Initializer is not null:
                        return [.. arr.Initializer.Expressions];
                }
            }

            return args.Select(a => a.Expression).ToList();
        }

        private static bool TryExtractIndexPropertyNames(ExpressionSyntax expr, out List<string> propertyNames)
        {
            propertyNames = [];
            ExpressionSyntax? current = expr;
            while (current is InvocationExpressionSyntax inv && inv.Expression is MemberAccessExpressionSyntax ma)
            {
                if (string.Equals(ma.Name.Identifier.ValueText, "HasIndex", StringComparison.Ordinal))
                {
                    if (inv.ArgumentList.Arguments.Count >= 1 &&
                        EfCoreCheckConstraintTranslator.UnwrapParentheses(inv.ArgumentList.Arguments[0].Expression) is LambdaExpressionSyntax lambda)
                    {
                        var body = lambda.ExpressionBody;
                        if (body is MemberAccessExpressionSyntax singleMa)
                        {
                            propertyNames.Add(singleMa.Name.Identifier.ValueText);
                            return true;
                        }

                        if (body is AnonymousObjectCreationExpressionSyntax anon)
                        {
                            foreach (var init in anon.Initializers)
                            {
                                if (init.NameEquals is not null)
                                {
                                    propertyNames.Add(init.NameEquals.Name.Identifier.ValueText);
                                }
                                else if (init.Expression is MemberAccessExpressionSyntax propMa)
                                {
                                    propertyNames.Add(propMa.Name.Identifier.ValueText);
                                }
                            }

                            return propertyNames.Count > 0;
                        }
                    }

                    return false;
                }

                current = ma.Expression;
            }

            return false;
        }

        private static bool IsSkippedOperatorExpression(ExpressionSyntax expr)
        {
            if (expr.IsKind(SyntaxKind.NullLiteralExpression))
            {
                return true;
            }

            if (expr is LiteralExpressionSyntax lit &&
                lit.IsKind(SyntaxKind.StringLiteralExpression) &&
                string.IsNullOrWhiteSpace(lit.Token.ValueText))
            {
                return true;
            }

            if (expr is MemberAccessExpressionSyntax ma &&
                string.Equals(ma.Name.Identifier.ValueText, "Empty", StringComparison.Ordinal))
            {
                var target = ma.Expression.ToString();
                if (string.Equals(target, "string", StringComparison.Ordinal) ||
                    string.Equals(target, "String", StringComparison.Ordinal) ||
                    string.Equals(target, "System.String", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        public override SyntaxNode? VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
        {
            var visited = (MemberAccessExpressionSyntax)base.VisitMemberAccessExpression(node)!;
            var exprText = visited.Expression.ToString();
            if (string.Equals(exprText, "DeleteBehavior", StringComparison.Ordinal) ||
                exprText.EndsWith(".DeleteBehavior", StringComparison.Ordinal))
            {
                UsesEnums = true;
                var mapped = visited.Name.Identifier.ValueText switch
                {
                    "Cascade" or "ClientCascade" => "Cascade",
                    "SetNull" => "SetNull",
                    "Restrict" => "Restrict",
                    _ => "NoAction"
                };

                return SyntaxFactory.ParseExpression($"DbReferentialAction.{mapped}").WithTriviaFrom(visited);
            }

            return visited;
        }

        private bool TryFlattenToTableCallback(
            ExpressionStatementSyntax stmt,
            string builderParam,
            out List<StatementSyntax> output)
        {
            output = [];
            if (stmt.Expression is not InvocationExpressionSyntax inv ||
                inv.Expression is not MemberAccessExpressionSyntax ma ||
                !string.Equals(ma.Expression.ToString(), builderParam, StringComparison.Ordinal) ||
                !string.Equals(ma.Name.Identifier.ValueText, "ToTable", StringComparison.Ordinal))
            {
                return false;
            }

            var args = inv.ArgumentList.Arguments;
            if (args.Count == 0 || args[^1].Expression is not LambdaExpressionSyntax lambda)
            {
                return false;
            }

            var tableParam = lambda switch
            {
                SimpleLambdaExpressionSyntax sl => sl.Parameter.Identifier.ValueText,
                ParenthesizedLambdaExpressionSyntax pl when pl.ParameterList.Parameters.Count == 1
                    => pl.ParameterList.Parameters[0].Identifier.ValueText,
                _ => null
            };
            if (tableParam is null)
            {
                return false;
            }

            var indent = GetIndentationString(stmt);
            var nonLambdaArgs = args.Take(args.Count - 1).ToList();
            if (nonLambdaArgs.Count == 1)
            {
                var arg0 = nonLambdaArgs[0];
                var stmtSql = string.Equals(arg0.NameColon?.Name.Identifier.ValueText, "schema", StringComparison.Ordinal)
                    ? $"{builderParam}.HasSchema({arg0.Expression});{newline}"
                    : $"{builderParam}.ToTable({arg0.Expression});{newline}";
                output.Add(SyntaxFactory.ParseStatement(stmtSql)
                    .WithLeadingTrivia(stmt.GetLeadingTrivia()));
            }
            else if (nonLambdaArgs.Count == 2)
            {
                var tableArg = nonLambdaArgs.FirstOrDefault(static a => string.Equals(a.NameColon?.Name.Identifier.ValueText, "name", StringComparison.Ordinal)) ?? nonLambdaArgs[0];
                var schemaArg = nonLambdaArgs.FirstOrDefault(static a => string.Equals(a.NameColon?.Name.Identifier.ValueText, "schema", StringComparison.Ordinal)) ?? nonLambdaArgs[1];
                output.Add(SyntaxFactory.ParseStatement($"{builderParam}.ToTable({tableArg.Expression}).HasSchema({schemaArg.Expression});{newline}")
                    .WithLeadingTrivia(stmt.GetLeadingTrivia()));
            }
            else if (nonLambdaArgs.Count > 2)
            {
                var argsText = string.Join(", ", nonLambdaArgs.Select(a => a.Expression.ToString()));
                output.Add(SyntaxFactory.ParseStatement($"{builderParam}.ToTable({argsText});{newline}")
                    .WithLeadingTrivia(stmt.GetLeadingTrivia()));
            }

            var innerStatements = lambda.Block is not null
                ? lambda.Block.Statements.ToList()
                : (lambda.ExpressionBody is ExpressionSyntax bodyExpr
                    ? [SyntaxFactory.ExpressionStatement(bodyExpr)]
                    : new List<StatementSyntax>());

            foreach (var inner in innerStatements)
            {
                if (inner is ExpressionStatementSyntax innerExprStmt)
                {
                    if (Visit(innerExprStmt) is not ExpressionStatementSyntax visitedInner)
                    {
                        continue;
                    }

                    var innerText = ReplaceLeadingIdentifier(visitedInner.Expression.ToString(), tableParam, builderParam);
                    var parsed = (ExpressionStatementSyntax)SyntaxFactory.ParseStatement($"{indent}{innerText};{newline}");
                    output.Add(FlagEfOnlyCalls(parsed));
                }
                else
                {
                    if (Visit(inner) is not StatementSyntax visitedOther)
                    {
                        continue;
                    }

                    var tableIds = visitedOther.DescendantNodes()
                        .OfType<IdentifierNameSyntax>()
                        .Where(id => string.Equals(id.Identifier.ValueText, tableParam, StringComparison.Ordinal) &&
                                     !(id.Parent is MemberAccessExpressionSyntax ma && ma.Name == id))
                        .ToList();
                    if (tableIds.Count > 0)
                    {
                        visitedOther = visitedOther.ReplaceNodes(tableIds, (orig, _) =>
                            SyntaxFactory.IdentifierName(builderParam).WithTriviaFrom(orig));
                    }
                    output.Add(visitedOther);
                }
            }

            return true;
        }

        private bool TryRewriteHasOneChain(
            ExpressionStatementSyntax stmt,
            string builderParam,
            out List<StatementSyntax> rewrittenStatements)
        {
            rewrittenStatements = [];
            if (stmt.Expression is not InvocationExpressionSyntax rootInv)
            {
                return false;
            }

            // Unwind fluent chain from root back to builderParam
            var calls = new List<(string Name, TypeArgumentListSyntax? TypeArgs, ArgumentListSyntax Args)>();
            ExpressionSyntax current = rootInv;
            while (current is InvocationExpressionSyntax inv && inv.Expression is MemberAccessExpressionSyntax ma)
            {
                var typeArgs = ma.Name is GenericNameSyntax gn ? gn.TypeArgumentList : null;
                calls.Add((ma.Name.Identifier.ValueText, typeArgs, inv.ArgumentList));
                current = ma.Expression;
            }

            if (!string.Equals(current.ToString(), builderParam, StringComparison.Ordinal))
            {
                return false;
            }

            calls.Reverse();
            if (calls.Count == 0 || !string.Equals(calls[0].Name, "HasOne", StringComparison.Ordinal))
            {
                return false;
            }

            string? principalType = calls[0].TypeArgs?.Arguments.FirstOrDefault()?.ToString();
            string? fkDependentType = null;
            ExpressionSyntax? fkExprSyntax = null;
            string? fkExpr = null;
            var fkArgCount = 0;
            string? principalKeyExpr = null;
            var principalKeyArgCount = 0;
            string? constraintNameExpr = null;
            string? onDeleteExpr = null;
            bool? fkIsRequired = null;
            var isOneToOne = false;

            foreach (var (name, typeArgs, args) in calls.Skip(1))
            {
                switch (name)
                {
                    case "WithOne":
                        isOneToOne = true;
                        break;
                    case "HasForeignKey":
                        fkDependentType = typeArgs?.Arguments.FirstOrDefault()?.ToString();
                        fkArgCount = args.Arguments.Count;
                        fkExprSyntax = args.Arguments.FirstOrDefault()?.Expression;
                        fkExpr = args.Arguments.Count > 1
                            ? string.Join(", ", args.Arguments.Select(static a => a.Expression.ToString()))
                            : fkExprSyntax?.ToString();
                        break;
                    case "HasPrincipalKey":
                        principalKeyArgCount = args.Arguments.Count;
                        principalKeyExpr = args.Arguments.Count > 1
                            ? string.Join(", ", args.Arguments.Select(static a => a.Expression.ToString()))
                            : args.Arguments.FirstOrDefault()?.ToString();
                        break;
                    case "HasConstraintName":
                        constraintNameExpr = args.Arguments.FirstOrDefault()?.ToString();
                        break;
                    case "IsRequired":
                        fkIsRequired = args.Arguments.Count == 0 ||
                                       !string.Equals(args.Arguments[0].Expression.ToString(), "false", StringComparison.OrdinalIgnoreCase);
                        break;
                    case "OnDelete":
                        if (args.Arguments.Count == 1)
                        {
                            var visitedArg = Visit(args.Arguments[0].Expression);
                            onDeleteExpr = visitedArg?.ToString();
                        }
                        break;
                }
            }

            if (string.IsNullOrWhiteSpace(fkExpr))
            {
                return false;
            }

            var indent = GetIndentationString(stmt);
            var sb = new StringBuilder();
            List<string>? todoComments = null;
            static string SimpleTypeName(string t)
            {
                var dot = t.LastIndexOf('.');
                return dot >= 0 ? t[(dot + 1)..] : t;
            }
            var targetsAnotherEntity = !string.IsNullOrWhiteSpace(fkDependentType) &&
                !string.IsNullOrWhiteSpace(_activeEntityTypeName) &&
                !string.Equals(SimpleTypeName(fkDependentType), SimpleTypeName(_activeEntityTypeName), StringComparison.Ordinal);

            if (targetsAnotherEntity)
            {
                var fkWarning = $"HasForeignKey<{fkDependentType}> targets another entity; move this foreign key configuration into '{fkDependentType}'.";
                Warnings.Add(fkWarning);
                todoComments ??= [];
                todoComments.Add($"// TODO(SharpPersistence.Migrator): {fkWarning}");
            }

            if (string.IsNullOrWhiteSpace(principalType))
            {
                const string warning = "HasOne(...) did not specify an explicit generic type; update References<TPrincipal>(...) manually.";
                Warnings.Add(warning);
                todoComments ??= [];
                todoComments.Add($"// TODO(SharpPersistence.Migrator): {warning}");
                principalType = "/* TPrincipal */ object";
            }

            if (fkArgCount > 1)
            {
                const string warning = "Multi-column string-based HasForeignKey(...) requires manual conversion to a composite lambda (e.g. x => new { x.Col1, x.Col2 }).";
                Warnings.Add(warning);
                todoComments ??= [];
                todoComments.Add($"// TODO(SharpPersistence.Migrator): {warning}");
            }

            if (principalKeyArgCount > 1)
            {
                const string warning = "Multi-column string-based HasPrincipalKey(...) requires manual conversion to a composite lambda (e.g. p => new { p.Col1, p.Col2 }).";
                Warnings.Add(warning);
                todoComments ??= [];
                todoComments.Add($"// TODO(SharpPersistence.Migrator): {warning}");
            }

            var refExpr = string.IsNullOrWhiteSpace(principalKeyExpr) ? "p => p.Id" : principalKeyExpr;
            sb.Append($"{builderParam}.HasForeignKey({fkExpr}){newline}");
            sb.Append($"{indent}    .References<{principalType}>({refExpr})");

            if (!string.IsNullOrWhiteSpace(constraintNameExpr))
            {
                sb.Append(newline);
                sb.Append($"{indent}    .HasConstraintName({constraintNameExpr})");
            }

            if (!string.IsNullOrWhiteSpace(onDeleteExpr))
            {
                sb.Append(newline);
                sb.Append($"{indent}    .OnDelete({onDeleteExpr})");
            }

            if (isOneToOne)
            {
                var alreadyUniquelyCovered =
                    !targetsAnotherEntity &&
                    fkExprSyntax is not null &&
                    TryExtractLambdaPropertyNames(fkExprSyntax, out var oneToOneProps) &&
                    IsUniquelyCoveredByExistingKeyOrIndex(oneToOneProps);

                if (!alreadyUniquelyCovered)
                {
                    sb.Append(newline);
                    sb.Append($"{indent}    .HasUniqueIndex()");
                }
            }

            sb.Append($";{newline}");
            var leadingTrivia = stmt.GetLeadingTrivia();
            if (todoComments is not null)
            {
                foreach (var todoComment in todoComments)
                {
                    leadingTrivia = leadingTrivia.AddRange(
                    [
                        SyntaxFactory.Comment(todoComment),
                        SyntaxFactory.EndOfLine(newline),
                        SyntaxFactory.Whitespace(indent)
                    ]);
                }
            }

            var fkStmt = SyntaxFactory.ParseStatement(sb.ToString())
                .WithLeadingTrivia(leadingTrivia);
            rewrittenStatements.Add(fkStmt);

            var isCompositeFk = fkArgCount > 1 ||
                (fkExprSyntax is not null &&
                 fkExprSyntax.DescendantNodesAndSelf().OfType<AnonymousObjectCreationExpressionSyntax>().Any());

            if (fkIsRequired.HasValue && !targetsAnotherEntity && !isCompositeFk)
            {
                var reqArg = fkIsRequired.Value ? string.Empty : "false";
                var reqStmt = SyntaxFactory.ParseStatement($"{builderParam}.Property({fkExpr}).IsRequired({reqArg});{newline}")
                    .WithLeadingTrivia(SyntaxFactory.Whitespace(indent));
                rewrittenStatements.Add(reqStmt);
            }

            if (!isOneToOne &&
                !targetsAnotherEntity &&
                fkExprSyntax is not null &&
                TryExtractLambdaPropertyNames(fkExprSyntax, out var fkProps) &&
                !IsCoveredByExistingIndex(fkProps))
            {
                _coveredIndexKeySequences.Add(fkProps);
                var indexStmt = SyntaxFactory.ParseStatement($"{builderParam}.HasIndex({fkExpr});{newline}")
                    .WithLeadingTrivia(SyntaxFactory.Whitespace(indent));
                rewrittenStatements.Add(indexStmt);
            }

            return true;
        }

        private ExpressionStatementSyntax FlagEfOnlyCalls(ExpressionStatementSyntax stmt)
        {
            var matched = stmt.DescendantNodes()
                .OfType<MemberAccessExpressionSyntax>()
                .Select(m => m.Name.Identifier.ValueText)
                .FirstOrDefault(EfOnlyMethods.Contains);

            if (matched is null)
            {
                return stmt;
            }

            var warning = $"EF Core-specific call '{matched}' requires manual review.";
            Warnings.Add(warning);
            var indent = GetIndentationTrivia(stmt);
            var comment = SyntaxFactory.Comment($"// TODO(SharpPersistence.Migrator): {warning}");
            var newLeading = stmt.GetLeadingTrivia()
                .Insert(0, SyntaxFactory.EndOfLine(newline))
                .Insert(0, comment)
                .Insert(0, indent);

            return stmt.WithLeadingTrivia(newLeading);
        }

        private static bool TryRewriteHasIdentityOptions(
            InvocationExpressionSyntax inv,
            out InvocationExpressionSyntax rewritten)
        {
            rewritten = inv;
            if (inv.Expression is not MemberAccessExpressionSyntax ma ||
                !string.Equals(ma.Name.Identifier.ValueText, "HasIdentityOptions", StringComparison.Ordinal))
            {
                return false;
            }

            var args = inv.ArgumentList.Arguments;
            if (args.Count == 1 && args[0].NameColon is null &&
                args[0].Expression is ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax)
            {
                return false;
            }

            string? startValue = null;
            string? incrementBy = null;
            string? minValue = null;
            string? maxValue = null;
            string? cyclic = null;
            string? numbersToCache = null;

            for (var i = 0; i < args.Count; i++)
            {
                var arg = args[i];
                var exprText = arg.Expression.ToString();
                if (string.Equals(exprText, "null", StringComparison.Ordinal))
                {
                    continue;
                }

                var paramName = arg.NameColon?.Name.Identifier.ValueText;
                if (paramName is not null)
                {
                    switch (paramName)
                    {
                        case "startValue": startValue = exprText; break;
                        case "incrementBy": incrementBy = exprText; break;
                        case "minValue": minValue = exprText; break;
                        case "maxValue": maxValue = exprText; break;
                        case "cyclic": cyclic = exprText; break;
                        case "numbersToCache": numbersToCache = exprText; break;
                    }
                }
                else
                {
                    switch (i)
                    {
                        case 0: startValue = exprText; break;
                        case 1: incrementBy = exprText; break;
                        case 2: minValue = exprText; break;
                        case 3: maxValue = exprText; break;
                        case 4: cyclic = exprText; break;
                        case 5: numbersToCache = exprText; break;
                    }
                }
            }

            var assignments = new List<string>(6)
            {
                $"StartValue = {startValue ?? "1"}",
                $"IncrementBy = {incrementBy ?? "1"}"
            };

            if (minValue is not null) assignments.Add($"MinValue = {minValue}");
            if (maxValue is not null) assignments.Add($"MaxValue = {maxValue}");
            if (cyclic is not null) assignments.Add($"Cyclic = {cyclic}");
            if (numbersToCache is not null) assignments.Add($"NumbersToCache = {numbersToCache}");

            var dtoExpr = SyntaxFactory.ParseExpression(
                $"new IdentityColumnOptions {{ {string.Join(", ", assignments)} }}");
            var newArgList = SyntaxFactory.ArgumentList(
                SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Argument(dtoExpr)));

            rewritten = inv.WithArgumentList(newArgList).WithTriviaFrom(inv);
            return true;
        }

        private static string ReplaceLeadingIdentifier(string expr, string oldIdent, string newIdent)
        {
            if (expr.StartsWith(oldIdent + ".", StringComparison.Ordinal))
            {
                return newIdent + expr[oldIdent.Length..];
            }

            return expr;
        }

        private static SyntaxTrivia GetIndentationTrivia(SyntaxNode node)
        {
            var ws = node.GetLeadingTrivia()
                .Reverse()
                .FirstOrDefault(t => t.IsKind(SyntaxKind.WhitespaceTrivia));
            return ws == default ? SyntaxFactory.Whitespace(string.Empty) : ws;
        }

        private static bool IsNullOrEmptyFilterArgument(ExpressionSyntax expr) =>
            expr switch
            {
                LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.NullLiteralExpression) => true,
                LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.DefaultLiteralExpression) => true,
                DefaultExpressionSyntax => true,
                LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.StringLiteralExpression)
                    && string.IsNullOrWhiteSpace(lit.Token.ValueText) => true,
                _ => false
            };

        private static string GetIndentationString(SyntaxNode node) =>
            GetIndentationTrivia(node).ToString();
    }
}
