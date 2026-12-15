using System.Collections.Concurrent;
using System.Collections.Frozen;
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

internal static partial class EfCoreConfigTranslator
{
    public const string DefaultOutputDirectoryName = "TranslatedEfConfigs";
    private static readonly FrozenSet<string> EfOnlyMethods = FrozenSet.ToFrozenSet(
        [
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
        ],
        StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, string> PgMethodMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["btree"] = "PostgresIndexMethod.BTree",
        ["hash"] = "PostgresIndexMethod.Hash",
        ["gist"] = "PostgresIndexMethod.Gist",
        ["spgist"] = "PostgresIndexMethod.SpGist",
        ["gin"] = "PostgresIndexMethod.Gin",
        ["brin"] = "PostgresIndexMethod.Brin"
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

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
        List<string>? preservedOriginalNamespaces = null;
        if (namespaceTransform is not null)
        {
            foreach (var nsDecl in rewrittenRoot.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>())
            {
                var origNs = nsDecl.Name.WithoutTrivia().ToFullString();
                if (string.IsNullOrWhiteSpace(origNs))
                {
                    continue;
                }

                var newNs = namespaceTransform(origNs);
                if (!string.IsNullOrWhiteSpace(newNs) &&
                    !string.Equals(newNs, origNs, StringComparison.Ordinal) &&
                    !newNs.StartsWith(origNs + ".", StringComparison.Ordinal))
                {
                    (preservedOriginalNamespaces ??= []).Add(origNs);
                }
            }

            rewrittenRoot = RewriteNamespaces(rewrittenRoot, namespaceTransform);
        }

        rewrittenRoot = RewriteUsings(rewrittenRoot, rewriter, newline, preservedOriginalNamespaces);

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
        bool overwrite = false,
        CancellationToken cancellationToken = default)
    {
        var fullInput = PathGuard.EnsureReadableDirectory(inputDirectory, "--source-path");
        var rawOutput = string.IsNullOrWhiteSpace(outputDirectory)
            ? Path.Combine(fullInput, DefaultOutputDirectoryName)
            : outputDirectory;
        var fullOutput = PathGuard.EnsureWritableDirectory(rawOutput, "--output-path", dryRun);
        var fullOutputPrefix = fullOutput.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;

        var files = SourceFileEnumerator.EnumerateFiles(fullInput, "*.cs", fullOutputPrefix).ToList();
        var configFilePaths = new ConcurrentBag<string>();
        var targetEntities = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var parallelOptions = new ParallelOptions { CancellationToken = cancellationToken };

        // Pass 1: stream files to identify EF configs and target entity names without holding syntax trees in memory.
        Parallel.ForEach(files, parallelOptions, file =>
        {
            var source = File.ReadAllText(file);
            if (!source.Contains("IEntityTypeConfiguration", StringComparison.Ordinal))
            {
                return;
            }

            var root = CSharpSyntaxTree.ParseText(source).GetCompilationUnitRoot();
            var hasConfig = false;
            foreach (var cls in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                if (TryFindEfConfigEntityName(cls, out var entityName))
                {
                    hasConfig = true;
                    targetEntities.TryAdd(entityName, 0);
                    var dotIdx = entityName.LastIndexOf('.');
                    if (dotIdx >= 0)
                    {
                        targetEntities.TryAdd(entityName[(dotIdx + 1)..], 0);
                    }
                }
            }

            if (hasConfig)
            {
                configFilePaths.Add(file);
            }
        });

        var entityPropertyTypes = WorkspaceEntityPropertyIndex.Build(fullInput, fullOutputPrefix, targetEntities.Keys, cancellationToken);
        var bag = new ConcurrentBag<TranslatedEfCoreConfig>();
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        // Pass 2: stream each config file, parse on demand, rewrite, and write to disk.
        Parallel.ForEach(configFilePaths, parallelOptions, file =>
        {
            var source = File.ReadAllText(file);
            var root = CSharpSyntaxTree.ParseText(source).GetCompilationUnitRoot();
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
                    bag.Add(translated with { TranslatedSource = string.Empty, Warnings = warnings });
                    return;
                }

                var targetDir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrWhiteSpace(targetDir))
                {
                    Directory.CreateDirectory(targetDir);
                }

                File.WriteAllText(targetPath, translated.TranslatedSource, utf8NoBom);
                bag.Add(translated with { TranslatedSource = string.Empty });
                return;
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
        string newline,
        IReadOnlyList<string>? extraUsings = null)
    {
        var existingNames = new HashSet<string>(StringComparer.Ordinal);
        var keptUsings = new List<UsingDirectiveSyntax>();
        var preservedLeadingTrivia = SyntaxTriviaList.Empty;

        foreach (var u in root.Usings)
        {
            var name = u.Name?.ToString() ?? string.Empty;
            if (string.Equals(name, "Microsoft.EntityFrameworkCore", StringComparison.Ordinal) ||
                string.Equals(name, "Microsoft.EntityFrameworkCore.Metadata.Builders", StringComparison.Ordinal))
            {
                if (preservedLeadingTrivia.Count == 0 && keptUsings.Count == 0 && u.HasLeadingTrivia)
                {
                    preservedLeadingTrivia = u.GetLeadingTrivia();
                }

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

        if (extraUsings is { Count: > 0 })
        {
            requiredUsings.AddRange(extraUsings);
        }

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
            requiredUsings.Add("SharpPersistence");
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

        if (preservedLeadingTrivia.Count > 0 && keptUsings.Count > 0)
        {
            keptUsings[0] = keptUsings[0].WithLeadingTrivia(
                preservedLeadingTrivia.AddRange(keptUsings[0].GetLeadingTrivia()));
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
}
