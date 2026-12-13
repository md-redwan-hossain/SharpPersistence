using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using System.Xml.Linq;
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
    internal const string AmbiguousSentinel = "\0__AMBIGUOUS__";

    [GeneratedRegex(@"\b(?:record\s+(?:class|struct)|class|record|struct)\s+([A-Za-z_]\w*)\b", RegexOptions.CultureInvariant)]
    private static partial Regex TypeDeclNameRegex();

    public static IReadOnlyDictionary<(string EntityName, string PropertyName), string>? Build(
        string inputDirectory,
        string excludedOutputPrefix,
        ICollection<string> targetEntityNames,
        CancellationToken cancellationToken = default)
    {
        if (targetEntityNames.Count == 0)
        {
            return null;
        }

        var searchRoots = ResolveSearchRoots(inputDirectory);
        var entitySet = new HashSet<string>(targetEntityNames, StringComparer.Ordinal);
        var map = new ConcurrentDictionary<(string EntityName, string PropertyName), string>();
        var baseTypeMap = new ConcurrentDictionary<string, ConcurrentBag<string>>(StringComparer.Ordinal);
        var typeToFiles = new ConcurrentDictionary<string, ConcurrentBag<string>>(StringComparer.Ordinal);
        var parsedFiles = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var parallelOptions = new ParallelOptions { CancellationToken = cancellationToken };

        var candidateFiles = searchRoots
            .SelectMany(root => SourceFileEnumerator.EnumerateFiles(root, "*.cs", excludedOutputPrefix));
        Parallel.ForEach(candidateFiles, parallelOptions, file =>
        {
            var source = File.ReadAllText(file);
            var matchedTarget = false;
            foreach (Match match in TypeDeclNameRegex().Matches(source))
            {
                var declaredName = match.Groups[1].Value;
                typeToFiles.GetOrAdd(declaredName, static _ => []).Add(file);
                if (entitySet.Contains(declaredName))
                {
                    matchedTarget = true;
                }
            }

            if (!matchedTarget)
            {
                return;
            }

            parsedFiles.TryAdd(file, 0);
            ParseFileIntoMaps(source, targetTypeNames: null, map, baseTypeMap);
        });

        // Resolve inherited base-class properties using the single-pass type->file index (no extra workspace scan).
        var resolvedTypes = new HashSet<string>(entitySet, StringComparer.Ordinal);
        var frontier = CollectUnresolvedBaseTypes(entitySet, baseTypeMap, resolvedTypes);
        for (var hop = 0; hop < 8 && frontier.Count > 0; hop++)
        {
            var filesToParse = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var baseName in frontier)
            {
                resolvedTypes.Add(baseName);
                if (typeToFiles.TryGetValue(baseName, out var files))
                {
                    foreach (var f in files)
                    {
                        if (parsedFiles.TryAdd(f, 0))
                        {
                            filesToParse.Add(f);
                        }
                    }
                }
            }

            if (filesToParse.Count > 0)
            {
                Parallel.ForEach(filesToParse, parallelOptions, file =>
                {
                    var source = File.ReadAllText(file);
                    ParseFileIntoMaps(source, targetTypeNames: null, map, baseTypeMap);
                });
            }

            frontier = CollectUnresolvedBaseTypes(frontier, baseTypeMap, resolvedTypes);
        }

        // Propagate inherited properties down to each target entity (both short and namespace-qualified keys).
        var targetKeys = map.Keys
            .Select(k => k.EntityName)
            .Where(name =>
            {
                var dotIdx = name.LastIndexOf('.');
                var shortName = dotIdx >= 0 ? name[(dotIdx + 1)..] : name;
                return entitySet.Contains(shortName);
            })
            .Concat(baseTypeMap.Keys.Where(name =>
            {
                var dotIdx = name.LastIndexOf('.');
                var shortName = dotIdx >= 0 ? name[(dotIdx + 1)..] : name;
                return entitySet.Contains(shortName);
            }))
            .ToHashSet(StringComparer.Ordinal);

        PropagateInheritedProperties(
            targetKeys,
            map,
            baseTypeMap.ToDictionary(kv => kv.Key, kv => (IEnumerable<string>)kv.Value, StringComparer.Ordinal));

        RemoveAmbiguousEntries(map);

        return map.Count > 0 ? map : null;
    }

    public static void ExtractFromRoot(
        CompilationUnitSyntax root,
        IReadOnlySet<string>? targetEntityNames,
        Dictionary<(string EntityName, string PropertyName), string> output)
    {
        var baseTypeMap = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        ExtractFromRootCore(root, targetEntityNames, output, baseTypeMap);

        if (baseTypeMap.Count > 0)
        {
            var allTypes = baseTypeMap.Keys.ToHashSet(StringComparer.Ordinal);
            PropagateInheritedProperties(
                allTypes,
                output,
                baseTypeMap.ToDictionary(kv => kv.Key, kv => (IEnumerable<string>)kv.Value, StringComparer.Ordinal));
        }

        RemoveAmbiguousEntries(output);
    }

    private static void ParseFileIntoMaps(
        string source,
        IReadOnlySet<string>? targetTypeNames,
        ConcurrentDictionary<(string EntityName, string PropertyName), string> map,
        ConcurrentDictionary<string, ConcurrentBag<string>> baseTypeMap)
    {
        var root = CSharpSyntaxTree.ParseText(source).GetCompilationUnitRoot();
        var localProps = new Dictionary<(string EntityName, string PropertyName), string>();
        var localBases = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        ExtractFromRootCore(root, targetTypeNames, localProps, localBases);

        foreach (var kv in localProps)
        {
            var incoming = kv.Value;
            map.AddOrUpdate(
                kv.Key,
                incoming,
                (_, existing) => string.Equals(existing, incoming, StringComparison.Ordinal) ? existing : AmbiguousSentinel);
        }

        foreach (var kv in localBases)
        {
            var bag = baseTypeMap.GetOrAdd(kv.Key, static _ => []);
            foreach (var b in kv.Value)
            {
                bag.Add(b);
            }
        }
    }

    private static void ExtractFromRootCore(
        CompilationUnitSyntax root,
        IReadOnlySet<string>? targetEntityNames,
        Dictionary<(string EntityName, string PropertyName), string> output,
        Dictionary<string, List<string>> baseTypes)
    {
        foreach (var typeDecl in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            if (typeDecl is InterfaceDeclarationSyntax)
            {
                continue;
            }

            var typeName = typeDecl.Identifier.ValueText;
            if (targetEntityNames is not null && !targetEntityNames.Contains(typeName))
            {
                continue;
            }

            var enclosingNs = GetEnclosingNamespace(typeDecl);
            var qualifiedName = string.IsNullOrEmpty(enclosingNs) ? null : $"{enclosingNs}.{typeName}";

            if (typeDecl is RecordDeclarationSyntax { ParameterList: not null } recordDecl)
            {
                foreach (var param in recordDecl.ParameterList.Parameters)
                {
                    if (param.Type is not null)
                    {
                        var declaredType = UnwrapNullableType(param.Type);
                        AddPropertyKeys(output, typeName, qualifiedName, param.Identifier.ValueText, declaredType);
                    }
                }
            }

            foreach (var prop in typeDecl.Members.OfType<PropertyDeclarationSyntax>())
            {
                var declaredType = UnwrapNullableType(prop.Type);
                AddPropertyKeys(output, typeName, qualifiedName, prop.Identifier.ValueText, declaredType);
            }

            if (typeDecl.BaseList is not null)
            {
                foreach (var bt in typeDecl.BaseList.Types)
                {
                    var simpleBase = ExtractSimpleTypeName(bt.Type);
                    if (!string.IsNullOrWhiteSpace(simpleBase) &&
                        !string.Equals(simpleBase, typeName, StringComparison.Ordinal))
                    {
                        AddBaseType(baseTypes, typeName, simpleBase);
                        if (qualifiedName is not null)
                        {
                            AddBaseType(baseTypes, qualifiedName, simpleBase);
                        }
                    }
                }
            }
        }
    }

    private static void AddPropertyKeys(
        Dictionary<(string EntityName, string PropertyName), string> output,
        string shortName,
        string? qualifiedName,
        string propertyName,
        string declaredType)
    {
        if (qualifiedName is not null)
        {
            AddOrMarkAmbiguous(output, (qualifiedName, propertyName), declaredType);
        }

        AddOrMarkAmbiguous(output, (shortName, propertyName), declaredType);
    }

    private static void AddOrMarkAmbiguous(
        IDictionary<(string EntityName, string PropertyName), string> output,
        (string EntityName, string PropertyName) key,
        string declaredType)
    {
        if (!output.TryGetValue(key, out var existing))
        {
            output[key] = declaredType;
        }
        else if (!string.Equals(existing, declaredType, StringComparison.Ordinal))
        {
            output[key] = AmbiguousSentinel;
        }
    }

    private static void RemoveAmbiguousEntries(IDictionary<(string EntityName, string PropertyName), string> map)
    {
        List<(string EntityName, string PropertyName)>? ambiguousKeys = null;
        foreach (var kv in map)
        {
            if (string.Equals(kv.Value, AmbiguousSentinel, StringComparison.Ordinal))
            {
                (ambiguousKeys ??= []).Add(kv.Key);
            }
        }

        if (ambiguousKeys is null)
        {
            return;
        }

        foreach (var key in ambiguousKeys)
        {
            map.Remove(key);
        }
    }

    private static void AddBaseType(
        Dictionary<string, List<string>> baseTypes,
        string typeKey,
        string baseTypeName)
    {
        if (!baseTypes.TryGetValue(typeKey, out var list))
        {
            list = [];
            baseTypes[typeKey] = list;
        }

        if (!list.Contains(baseTypeName, StringComparer.Ordinal))
        {
            list.Add(baseTypeName);
        }
    }

    private static string GetEnclosingNamespace(SyntaxNode node)
    {
        var parts = new List<string>();
        for (var current = node.Parent; current is not null; current = current.Parent)
        {
            if (current is BaseNamespaceDeclarationSyntax nsDecl)
            {
                parts.Add(nsDecl.Name.WithoutTrivia().ToFullString());
            }
        }

        if (parts.Count == 0)
        {
            return string.Empty;
        }

        parts.Reverse();
        return string.Join('.', parts);
    }

    private static HashSet<string> CollectUnresolvedBaseTypes(
        IEnumerable<string> sourceTypes,
        ConcurrentDictionary<string, ConcurrentBag<string>> baseTypeMap,
        HashSet<string> alreadyResolved)
    {
        var next = new HashSet<string>(StringComparer.Ordinal);
        foreach (var typeName in sourceTypes)
        {
            if (baseTypeMap.TryGetValue(typeName, out var bases))
            {
                foreach (var b in bases)
                {
                    if (!alreadyResolved.Contains(b))
                    {
                        next.Add(b);
                    }
                }
            }
        }

        return next;
    }

    private static void PropagateInheritedProperties(
        IReadOnlyCollection<string> targetTypes,
        IDictionary<(string EntityName, string PropertyName), string> map,
        IReadOnlyDictionary<string, IEnumerable<string>> baseTypeMap)
    {
        if (baseTypeMap.Count == 0)
        {
            return;
        }

        var propsByType = new Dictionary<string, List<(string PropertyName, string DeclaredType)>>(StringComparer.Ordinal);
        foreach (var kv in map)
        {
            if (string.Equals(kv.Value, AmbiguousSentinel, StringComparison.Ordinal))
            {
                continue;
            }

            if (!propsByType.TryGetValue(kv.Key.EntityName, out var list))
            {
                list = [];
                propsByType[kv.Key.EntityName] = list;
            }

            list.Add((kv.Key.PropertyName, kv.Value));
        }

        foreach (var entityName in targetTypes)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal) { entityName };
            var queue = new Queue<string>();
            if (baseTypeMap.TryGetValue(entityName, out var directBases))
            {
                foreach (var b in directBases)
                {
                    if (visited.Add(b))
                    {
                        queue.Enqueue(b);
                    }
                }
            }

            while (queue.Count > 0)
            {
                var currentBase = queue.Dequeue();
                if (propsByType.TryGetValue(currentBase, out var baseProps))
                {
                    foreach (var (propName, declaredType) in baseProps)
                    {
                        map.TryAdd((entityName, propName), declaredType);
                    }
                }

                if (baseTypeMap.TryGetValue(currentBase, out var nextBases))
                {
                    foreach (var nb in nextBases)
                    {
                        if (visited.Add(nb))
                        {
                            queue.Enqueue(nb);
                        }
                    }
                }
            }
        }
    }

    private static string? ExtractSimpleTypeName(TypeSyntax typeSyntax)
    {
        return typeSyntax switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            GenericNameSyntax gen => gen.Identifier.ValueText,
            QualifiedNameSyntax q => ExtractSimpleTypeName(q.Right),
            AliasQualifiedNameSyntax aq => ExtractSimpleTypeName(aq.Name),
            _ => null
        };
    }

    private static IReadOnlyList<string> ResolveSearchRoots(string startDirectory)
    {
        var fullStart = Path.GetFullPath(startDirectory);
        var nearestProjects = FindNearestProjectFiles(fullStart);
        if (nearestProjects.Count == 0)
        {
            // No .csproj above startDirectory (e.g., .NET 10 file-based apps): stay strictly inside startDirectory.
            return [fullStart];
        }

        var visitedProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();
        var projectDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var proj in nearestProjects)
        {
            var fullProj = Path.GetFullPath(proj);
            if (visitedProjects.Add(fullProj))
            {
                queue.Enqueue(fullProj);
            }
        }

        while (queue.Count > 0)
        {
            var projPath = queue.Dequeue();
            var projDir = Path.GetDirectoryName(projPath);
            if (string.IsNullOrWhiteSpace(projDir) || !Directory.Exists(projDir))
            {
                continue;
            }

            projectDirs.Add(projDir);

            foreach (var referencedProj in ReadProjectReferences(projPath, projDir))
            {
                if (visitedProjects.Add(referencedProj))
                {
                    queue.Enqueue(referencedProj);
                }
            }
        }

        if (projectDirs.Count == 0)
        {
            return [fullStart];
        }

        return PruneNestedDirectories(projectDirs);
    }

    private static List<string> FindNearestProjectFiles(string startDirectory)
    {
        var current = new DirectoryInfo(startDirectory);
        while (current is not null && current.Parent is not null)
        {
            List<string> csprojFiles;
            try
            {
                csprojFiles = current.EnumerateFiles("*.csproj").Select(f => f.FullName).ToList();
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                return [];
            }

            if (csprojFiles.Count > 0)
            {
                return csprojFiles;
            }

            current = current.Parent;
        }

        return [];
    }

    private static IEnumerable<string> ReadProjectReferences(string csprojPath, string csprojDir)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Load(csprojPath);
        }
        catch
        {
            yield break;
        }

        foreach (var element in doc.Descendants())
        {
            if (!string.Equals(element.Name.LocalName, "ProjectReference", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var include = element.Attribute("Include")?.Value;
            if (string.IsNullOrWhiteSpace(include) || include.Contains("$(", StringComparison.Ordinal))
            {
                continue;
            }

            var normalized = include.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
            string resolved;
            try
            {
                resolved = Path.GetFullPath(Path.Combine(csprojDir, normalized));
            }
            catch
            {
                continue;
            }

            if (File.Exists(resolved))
            {
                yield return resolved;
            }
        }
    }

    private static List<string> PruneNestedDirectories(IEnumerable<string> directories)
    {
        var sorted = directories
            .Select(d => Path.GetFullPath(d).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(d => d.Length)
            .ToList();

        var result = new List<string>(sorted.Count);
        foreach (var dir in sorted)
        {
            var isNested = result.Any(parent =>
                dir.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
            if (!isNested)
            {
                result.Add(dir);
            }
        }

        return result;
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
