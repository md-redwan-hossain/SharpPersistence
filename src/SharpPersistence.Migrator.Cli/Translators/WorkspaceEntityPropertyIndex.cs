using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpPersistence.Migrator.Cli.Config;

namespace SharpPersistence.Migrator.Cli.Translators;

/// <summary>
/// Builds a lightweight <c>(EntityName, PropertyName) -&gt; DeclaredType</c> lookup across
/// a workspace in O(files) time using a single generated regex pre-filter before Roslyn parsing.
/// </summary>
internal static partial class WorkspaceEntityPropertyIndex
{
    [GeneratedRegex(@"\b(?:class|record|struct)\s+([A-Za-z_]\w*)\b", RegexOptions.CultureInvariant)]
    private static partial Regex TypeDeclNameRegex();

    public static IReadOnlyDictionary<(string EntityName, string PropertyName), string>? Build(
        string inputDirectory,
        string excludedOutputPrefix,
        ICollection<string> targetEntityNames)
    {
        if (targetEntityNames.Count == 0)
        {
            return null;
        }

        var searchRoot = FindWorkspaceRoot(inputDirectory);
        var entitySet = new HashSet<string>(targetEntityNames, StringComparer.Ordinal);
        var map = new ConcurrentDictionary<(string EntityName, string PropertyName), string>();

        var candidateFiles = SourceFileEnumerator.EnumerateFiles(searchRoot, "*.cs", excludedOutputPrefix);
        Parallel.ForEach(candidateFiles, file =>
        {
            var source = File.ReadAllText(file);
            if (!ContainsAnyTargetTypeDeclaration(source, entitySet))
            {
                return;
            }

            var root = CSharpSyntaxTree.ParseText(source).GetCompilationUnitRoot();
            var localMap = new Dictionary<(string EntityName, string PropertyName), string>();
            ExtractFromRoot(root, entitySet, localMap);
            foreach (var kv in localMap)
            {
                map.TryAdd(kv.Key, kv.Value);
            }
        });

        return map.Count > 0 ? map : null;
    }

    public static void ExtractFromRoot(
        CompilationUnitSyntax root,
        IReadOnlySet<string>? targetEntityNames,
        Dictionary<(string EntityName, string PropertyName), string> output)
    {
        foreach (var typeDecl in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            var typeName = typeDecl.Identifier.ValueText;
            if (targetEntityNames is not null && !targetEntityNames.Contains(typeName))
            {
                continue;
            }

            foreach (var prop in typeDecl.Members.OfType<PropertyDeclarationSyntax>())
            {
                var declaredType = UnwrapNullableType(prop.Type);
                output.TryAdd((typeName, prop.Identifier.ValueText), declaredType);
            }
        }
    }

    private static bool ContainsAnyTargetTypeDeclaration(string source, HashSet<string> entitySet)
    {
        foreach (Match match in TypeDeclNameRegex().Matches(source))
        {
            if (entitySet.Contains(match.Groups[1].Value))
            {
                return true;
            }
        }

        return false;
    }

    private static string FindWorkspaceRoot(string startDirectory)
    {
        var current = new DirectoryInfo(startDirectory);
        for (var depth = 0; depth < 5 && current is not null; depth++)
        {
            if (Directory.Exists(Path.Combine(current.FullName, ".git")) ||
                current.EnumerateFiles("*.sln").Any() ||
                current.EnumerateFiles("*.slnx").Any())
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        return startDirectory;
    }

    private static string UnwrapNullableType(TypeSyntax typeSyntax)
    {
        while (typeSyntax is NullableTypeSyntax nullable)
        {
            typeSyntax = nullable.ElementType;
        }

        return typeSyntax.WithoutTrivia().ToFullString();
    }
}
