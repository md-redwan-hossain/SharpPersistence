using System.Collections.Concurrent;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpPersistence.Migrator.Cli.Config;

namespace SharpPersistence.Migrator.Cli.Translators;

internal sealed record ResolvedMarkerAttribute(
    string AttributeShortName,
    string AttributeFullName,
    string? AttributeNamespace,
    string? GroupNamespace = null);

internal sealed record AnnotatedEntityItem(
    string EntityName,
    string FilePath,
    string RelativePath,
    bool AlreadyAnnotated,
    bool Modified);

internal sealed record EntityAnnotationResult(
    ResolvedMarkerAttribute MarkerAttribute,
    IReadOnlyList<AnnotatedEntityItem> Items,
    IReadOnlyList<string> Warnings);

internal static class EntityAnnotator
{
    public const string DefaultAttributeName = "Entity";
    public const string DefaultAttributeNamespace = "SharpPersistence.Attributes";

    public static ResolvedMarkerAttribute ResolveMarkerAttribute(
        string? entityGroupName,
        string? entityGroupNamespace = null)
    {
        var hasName = !string.IsNullOrWhiteSpace(entityGroupName);
        var hasNamespace = !string.IsNullOrWhiteSpace(entityGroupNamespace);
        if (hasName != hasNamespace)
        {
            throw new ArgumentException("Both entity group name and entity group namespace must be provided together.");
        }

        if (!hasName)
        {
            return new ResolvedMarkerAttribute(
                DefaultAttributeName,
                "EntityAttribute",
                DefaultAttributeNamespace);
        }

        var trimmedName = entityGroupName!.Trim();
        var trimmedNs = entityGroupNamespace!.Trim();

        return new ResolvedMarkerAttribute(
            $"{DefaultAttributeName}<{trimmedName}>",
            $"EntityAttribute<{trimmedName}>",
            DefaultAttributeNamespace,
            trimmedNs);
    }

    public static EntityAnnotationResult AnnotateDirectory(
        string directory,
        string? entityGroupName = null,
        string? entityGroupNamespace = null,
        bool readOnly = false,
        bool dryRun = false,
        CancellationToken cancellationToken = default)
    {
        var fullDir = PathGuard.EnsureReadableDirectory(directory, "--directory");
        var marker = ResolveMarkerAttribute(entityGroupName, entityGroupNamespace);
        var items = new List<AnnotatedEntityItem>();
        var warnings = new List<string>();

        var files = SourceFileEnumerator.EnumerateFiles(fullDir, "*.cs").ToList();
        var parallelOptions = new ParallelOptions { CancellationToken = cancellationToken };

        // Pass 1: stream files to collect already-marked partial class keys without retaining syntax trees in memory.
        var alreadyMarkedPartials = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        Parallel.For(0, files.Count, parallelOptions, i =>
        {
            var source = File.ReadAllText(files[i]);
            if (!source.Contains("partial", StringComparison.Ordinal))
            {
                return;
            }

            var root = CSharpSyntaxTree.ParseText(source).GetCompilationUnitRoot();
            foreach (var cls in EnumerateEligibleClasses(root))
            {
                if (cls.Modifiers.Any(SyntaxKind.PartialKeyword) &&
                    EntityAnnotationSyntaxRewriter.HasMarkerAttribute(cls, marker))
                {
                    alreadyMarkedPartials.TryAdd(BuildClassKey(cls), 0);
                }
            }
        });

        // Pass 2: stream files in parallel to rewrite and write to disk, preserving deterministic ordering.
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var perFileItems = new List<AnnotatedEntityItem>?[files.Count];
        Parallel.For(0, files.Count, parallelOptions, i =>
        {
            var file = files[i];
            var source = File.ReadAllText(file);
            if (!source.Contains("class", StringComparison.Ordinal))
            {
                return;
            }

            var newline = DetectNewLine(source);
            var root = CSharpSyntaxTree.ParseText(source).GetCompilationUnitRoot();
            var rewriter = new EntityAnnotationSyntaxRewriter(marker, readOnly, newline, alreadyMarkedPartials);
            var (updated, changes, modified) = AnnotateParsedRoot(source, root, marker, newline, rewriter);
            if (changes.Count == 0)
            {
                return;
            }

            if (modified && !dryRun)
            {
                File.WriteAllText(file, updated, utf8NoBom);
            }

            var relPath = Path.GetRelativePath(fullDir, file).Replace('\\', '/');
            var fileItems = new List<AnnotatedEntityItem>(changes.Count);
            foreach (var (entityName, alreadyAnnotated, itemModified) in changes)
            {
                fileItems.Add(new AnnotatedEntityItem(entityName, file, relPath, alreadyAnnotated, itemModified));
            }

            perFileItems[i] = fileItems;
        });

        for (var i = 0; i < perFileItems.Length; i++)
        {
            if (perFileItems[i] is { Count: > 0 } fileItems)
            {
                items.AddRange(fileItems);
            }
        }

        if (items.Count == 0)
        {
            warnings.Add($"No eligible entity classes found under '{fullDir}'.");
        }

        return new EntityAnnotationResult(marker, items, warnings);
    }

    public static (string UpdatedSource, IReadOnlyList<(string EntityName, bool AlreadyAnnotated, bool Modified)> Changes, bool Modified)
        AnnotateSource(string sourceCode, ResolvedMarkerAttribute marker, bool readOnly = false)
    {
        ArgumentNullException.ThrowIfNull(sourceCode);
        ArgumentNullException.ThrowIfNull(marker);

        var newline = DetectNewLine(sourceCode);
        var tree = CSharpSyntaxTree.ParseText(sourceCode);
        var root = tree.GetCompilationUnitRoot();
        var rewriter = new EntityAnnotationSyntaxRewriter(marker, readOnly, newline, markedPartials: null);
        return AnnotateParsedRoot(sourceCode, root, marker, newline, rewriter);
    }

    private static (string UpdatedSource, IReadOnlyList<(string EntityName, bool AlreadyAnnotated, bool Modified)> Changes, bool Modified)
        AnnotateParsedRoot(
            string sourceCode,
            CompilationUnitSyntax root,
            ResolvedMarkerAttribute marker,
            string newline,
            EntityAnnotationSyntaxRewriter rewriter)
    {
        var rewrittenRoot = (CompilationUnitSyntax)rewriter.Visit(root)!;

        if (!rewriter.AnyModified)
        {
            return (sourceCode, rewriter.Changes, false);
        }

        if (!string.IsNullOrWhiteSpace(marker.AttributeNamespace))
        {
            rewrittenRoot = EnsureUsingDirective(rewrittenRoot, marker.AttributeNamespace, newline);
        }

        if (!string.IsNullOrWhiteSpace(marker.GroupNamespace))
        {
            rewrittenRoot = EnsureUsingDirective(rewrittenRoot, marker.GroupNamespace, newline);
        }

        return (rewrittenRoot.ToFullString(), rewriter.Changes, true);
    }

    private static IEnumerable<ClassDeclarationSyntax> EnumerateEligibleClasses(CompilationUnitSyntax root) =>
        root.DescendantNodes()
            .OfType<ClassDeclarationSyntax>()
            .Where(static cls =>
                cls.Parent is not TypeDeclarationSyntax &&
                !cls.Modifiers.Any(SyntaxKind.AbstractKeyword) &&
                !cls.Modifiers.Any(SyntaxKind.StaticKeyword) &&
                !cls.Modifiers.Any(SyntaxKind.FileKeyword) &&
                cls.TypeParameterList is null);

    private static string BuildClassKey(ClassDeclarationSyntax cls)
    {
        var nsParts = cls.Ancestors().OfType<BaseNamespaceDeclarationSyntax>()
            .Reverse()
            .Select(static n => n.Name.ToString());
        var ns = string.Join('.', nsParts);
        return $"{ns}::{cls.Identifier.ValueText}";
    }

    private static string DetectNewLine(string source) =>
        source.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

    private static CompilationUnitSyntax EnsureUsingDirective(
        CompilationUnitSyntax root,
        string targetNamespace,
        string newline)
    {
        var alreadyHasUsing = root.Usings.Any(u =>
            u.StaticKeyword.IsKind(SyntaxKind.None) &&
            u.Alias is null &&
            string.Equals(u.Name?.ToString(), targetNamespace, StringComparison.Ordinal));

        if (alreadyHasUsing)
        {
            return root;
        }

        var fileNamespace = string.Join(
            '.',
            root.DescendantNodes()
                .OfType<BaseNamespaceDeclarationSyntax>()
                .TakeWhile(static ns => ns is FileScopedNamespaceDeclarationSyntax || ns.Parent is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
                .Select(static ns => ns.Name.ToString()));
        if (string.Equals(fileNamespace, targetNamespace, StringComparison.Ordinal))
        {
            return root;
        }

        var usingDirective = SyntaxFactory.UsingDirective(SyntaxFactory.ParseName(targetNamespace))
            .WithUsingKeyword(SyntaxFactory.Token(SyntaxKind.UsingKeyword).WithTrailingTrivia(SyntaxFactory.Space))
            .WithTrailingTrivia(SyntaxFactory.EndOfLine(newline));

        if (root.Usings.Count > 0)
        {
            var last = root.Usings[^1];
            var hadBlankAfterLast = last.GetTrailingTrivia().ToFullString().Contains(newline + newline, StringComparison.Ordinal);
            var normalizedExisting = root.Usings
                .Select((u, idx) => idx == root.Usings.Count - 1
                    ? u.WithTrailingTrivia(SyntaxFactory.EndOfLine(newline))
                    : u)
                .ToList();
            var finalNew = hadBlankAfterLast
                ? usingDirective.WithTrailingTrivia(SyntaxFactory.EndOfLine(newline), SyntaxFactory.EndOfLine(newline))
                : usingDirective;
            normalizedExisting.Add(finalNew);
            return root.WithUsings(SyntaxFactory.List(normalizedExisting));
        }

        // Preserve leading #nullable/#pragma directives separated from the first declaration by a blank line.
        var firstToken = root.GetFirstToken();
        if (firstToken != default && firstToken.LeadingTrivia.Count > 0)
        {
            var leading = firstToken.LeadingTrivia;
            var splitIdx = -1;
            var sawBlankAfterSplit = false;
            for (var i = 0; i < leading.Count; i++)
            {
                if (leading[i].IsDirective)
                {
                    splitIdx = i;
                    sawBlankAfterSplit = false;
                }
                else if (leading[i].IsKind(SyntaxKind.EndOfLineTrivia) &&
                         i + 1 < leading.Count &&
                         leading[i + 1].IsKind(SyntaxKind.EndOfLineTrivia) &&
                         i > splitIdx)
                {
                    // Treat comments before a blank line as file header rather than member doc/inline comments.
                    var hasCommentBefore = false;
                    for (var j = Math.Max(0, splitIdx + 1); j < i; j++)
                    {
                        if (leading[j].IsKind(SyntaxKind.SingleLineCommentTrivia) ||
                            leading[j].IsKind(SyntaxKind.MultiLineCommentTrivia))
                        {
                            hasCommentBefore = true;
                            break;
                        }
                    }

                    if (hasCommentBefore)
                    {
                        splitIdx = i - 1;
                        sawBlankAfterSplit = true;
                    }
                }
            }

            if (splitIdx >= 0)
            {
                var headerEnd = splitIdx + 1;
                while (headerEnd < leading.Count && leading[headerEnd].IsKind(SyntaxKind.EndOfLineTrivia))
                {
                    headerEnd++;
                }

                var headerTrivia = SyntaxFactory.TriviaList(leading.Take(headerEnd));
                if (!headerTrivia.LastOrDefault().IsKind(SyntaxKind.EndOfLineTrivia))
                {
                    headerTrivia = headerTrivia.Add(SyntaxFactory.EndOfLine(newline));
                }

                var remainderTrivia = sawBlankAfterSplit || headerEnd < leading.Count
                    ? SyntaxFactory.TriviaList(leading.Skip(headerEnd))
                    : SyntaxFactory.TriviaList();
                var updatedRoot = root.ReplaceToken(firstToken, firstToken.WithLeadingTrivia(remainderTrivia));
                var insertedUsing = usingDirective
                    .WithLeadingTrivia(headerTrivia)
                    .WithTrailingTrivia(
                        SyntaxFactory.EndOfLine(newline),
                        SyntaxFactory.EndOfLine(newline));
                return updatedRoot.WithUsings(SyntaxFactory.SingletonList(insertedUsing));
            }
        }

        var withBlankLine = usingDirective.WithTrailingTrivia(
            SyntaxFactory.EndOfLine(newline),
            SyntaxFactory.EndOfLine(newline));

        return root.WithUsings(SyntaxFactory.SingletonList(withBlankLine));
    }

    private sealed class EntityAnnotationSyntaxRewriter(
        ResolvedMarkerAttribute marker,
        bool readOnly,
        string newline,
        ConcurrentDictionary<string, byte>? markedPartials) : CSharpSyntaxRewriter
    {
        public List<(string EntityName, bool AlreadyAnnotated, bool Modified)> Changes { get; } = [];
        public bool AnyModified { get; private set; }

        public override SyntaxNode? VisitClassDeclaration(ClassDeclarationSyntax node)
        {
            // Skip nested classes so helper types inside an entity are not marked as entities
            if (node.Parent is TypeDeclarationSyntax)
            {
                return node;
            }

            if (node.Modifiers.Any(SyntaxKind.AbstractKeyword) ||
                node.Modifiers.Any(SyntaxKind.StaticKeyword) ||
                node.Modifiers.Any(SyntaxKind.FileKeyword) ||
                node.TypeParameterList is not null)
            {
                return node;
            }

            var className = node.Identifier.ValueText;
            if (HasMarkerAttribute(node, marker))
            {
                Changes.Add((className, AlreadyAnnotated: true, Modified: false));
                return node;
            }

            if (markedPartials is not null && node.Modifiers.Any(SyntaxKind.PartialKeyword))
            {
                var key = BuildClassKey(node);
                if (!markedPartials.TryAdd(key, 0))
                {
                    Changes.Add((className, AlreadyAnnotated: true, Modified: false));
                    return node;
                }
            }

            var attrName = SyntaxFactory.ParseName(marker.AttributeShortName);
            var parsedAttr = readOnly
                ? SyntaxFactory.Attribute(attrName, SyntaxFactory.ParseAttributeArgumentList("(ReadOnly = true)"))
                : SyntaxFactory.Attribute(attrName);

            var indent = GetIndentation(node);
            var attrList = SyntaxFactory.AttributeList(SyntaxFactory.SingletonSeparatedList(parsedAttr))
                .WithLeadingTrivia(node.GetLeadingTrivia())
                .WithTrailingTrivia(SyntaxFactory.EndOfLine(newline));

            var cleanNode = node.WithLeadingTrivia(
                string.IsNullOrEmpty(indent)
                    ? SyntaxTriviaList.Empty
                    : SyntaxFactory.TriviaList(SyntaxFactory.Whitespace(indent)));

            AnyModified = true;
            Changes.Add((className, AlreadyAnnotated: false, Modified: true));
            return cleanNode.WithAttributeLists(cleanNode.AttributeLists.Insert(0, attrList));
        }

        public static bool HasMarkerAttribute(ClassDeclarationSyntax cls, ResolvedMarkerAttribute marker)
        {
            foreach (var list in cls.AttributeLists)
            {
                foreach (var attr in list.Attributes)
                {
                    var normalized = NormalizeAttributeName(attr.Name);
                    if (string.Equals(normalized, marker.AttributeShortName, StringComparison.Ordinal) ||
                        string.Equals(normalized, marker.AttributeFullName, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static string NormalizeAttributeName(NameSyntax name) =>
            name switch
            {
                QualifiedNameSyntax q => NormalizeAttributeName(q.Right),
                AliasQualifiedNameSyntax a => NormalizeAttributeName(a.Name),
                _ => name.ToString().Replace(" ", string.Empty, StringComparison.Ordinal)
            };

        private static string GetIndentation(SyntaxNode node)
        {
            var leading = node.GetLeadingTrivia();
            for (var i = leading.Count - 1; i >= 0; i--)
            {
                if (leading[i].IsKind(SyntaxKind.WhitespaceTrivia))
                {
                    return leading[i].ToFullString();
                }

                if (leading[i].IsKind(SyntaxKind.EndOfLineTrivia))
                {
                    break;
                }
            }

            return string.Empty;
        }
    }
}
