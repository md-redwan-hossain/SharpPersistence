using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using SharpPersistence.Migrator.Generators;

namespace SharpPersistence.Generators;

[Generator]
public sealed class SqlStorageExtensionGenerator : IIncrementalGenerator
{
    private const string DiagnosticCategory = "SharpPersistence.SqlParser";
    private const string ParsedSqlStorageMetadataName = "SharpPersistence.Abstractions.IParsedSqlStorage";
    private const string GenerateExtensionsProperty = "build_property.SharpPersistenceGenerateSqlExtensions";
    private const string RootNamespaceProperty = "build_property.RootNamespace";
    private const string ProjectDirProperty = "build_property.ProjectDir";
    private const string StartPrefix = "#start#";
    private const string EndPrefix = "#end#";

    private static readonly string[] NewLineSeparators = ["\r\n", "\n", "\r"];

    private static readonly DiagnosticDescriptor InvalidOrUnclosedStartTag = new(
        id: "SPSQL001",
        title: "Invalid or unclosed SQL start tag",
        messageFormat: "{0}",
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor InvalidOrDuplicateEndTag = new(
        id: "SPSQL002",
        title: "Invalid or duplicate SQL end tag",
        messageFormat: "{0}",
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor EmptySqlBlock = new(
        id: "SPSQL003",
        title: "SQL block is empty",
        messageFormat: "SQL block '{0}' is empty",
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor DuplicateSqlTag = new(
        id: "SPSQL004",
        title: "Duplicate SQL tag",
        messageFormat: "Duplicate SQL tag '{0}' found ({1}). Each tag must be unique.",
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor DuplicateMethodName = new(
        id: "SPSQL005",
        title: "Generated SQL extension method name collision",
        messageFormat: "SQL tags '{0}' and '{1}' both normalize to extension method '{2}'. Rename one of the tags.",
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private sealed record GeneratorOptions(bool IsEnabled, string RootNamespace, string ProjectDir);

    private sealed record CompilationMeta(bool HasParsedSqlStorage, string AssemblyName);

    private sealed record SqlBlockRecord(
        string Tag,
        string SqlPreview,
        string FilePath,
        int LineIndex,
        int StartCol,
        int EndCol);

    private sealed record SqlDiagnosticRecord(
        string DiagnosticId,
        string Message,
        string FilePath,
        int LineIndex,
        int StartCol,
        int EndCol);

    private sealed record ParsedSqlFile(
        string FilePath,
        EquatableArray<SqlBlockRecord> Blocks,
        EquatableArray<SqlDiagnosticRecord> Diagnostics);

    private readonly record struct SqlEmitBlock(string Tag, string SqlPreview);

    private sealed record ParsedSqlEmitFile(
        string FilePath,
        EquatableArray<SqlEmitBlock> Blocks);

    private readonly record struct SqlEmitMethod(
        string MethodName,
        string Tag,
        string SqlPreview,
        string DisplayPath);

    private sealed record SqlEmitModel(
        string TargetNamespace,
        string ClassName,
        EquatableArray<SqlEmitMethod> Methods);

    private sealed class MutableBlockInfo
    {
        public int StartLineIndex { get; set; }
        public int StartCol { get; set; }
        public int EndCol { get; set; }
        public int EndLineIndex { get; set; }
        public bool EndFound { get; set; }
        public bool HasOverlapError { get; set; }
    }

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var options = context.AnalyzerConfigOptionsProvider
            .Select(static (provider, _) =>
            {
                var enabled = !(provider.GlobalOptions.TryGetValue(GenerateExtensionsProperty, out var flag) &&
                                string.Equals(flag?.Trim(), "false", StringComparison.OrdinalIgnoreCase));
                provider.GlobalOptions.TryGetValue(RootNamespaceProperty, out var rootNs);
                provider.GlobalOptions.TryGetValue(ProjectDirProperty, out var projectDir);
                return new GeneratorOptions(enabled, rootNs?.Trim() ?? string.Empty, projectDir?.Trim() ?? string.Empty);
            });

        var compilationMeta = context.CompilationProvider
            .Select(static (compilation, _) => new CompilationMeta(
                compilation.GetTypeByMetadataName(ParsedSqlStorageMetadataName) is not null,
                compilation.AssemblyName ?? "SharpPersistence"));

        var parsedSqlFiles = context.AdditionalTextsProvider
            .Where(static text => text.Path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            .Select(static (text, ct) => ParseSqlFile(text.Path, text.GetText(ct)?.ToString()))
            .Collect()
            .Select(static (arr, _) => new EquatableArray<ParsedSqlFile>(arr));

        // Diagnostic output (carries line/column spans)
        var diagnosticPipeline = parsedSqlFiles
            .Combine(options)
            .Combine(compilationMeta);

        var diagnosticOutput = diagnosticPipeline.Select(static (input, _) =>
        {
            var files = input.Left.Left;
            var opts = input.Left.Right;
            var meta = input.Right;

            if (!opts.IsEnabled || !meta.HasParsedSqlStorage || files.Length == 0)
            {
                return EquatableArray<SqlDiagnosticRecord>.Empty;
            }

            var sortedFiles = files.OrderBy(static f => f.FilePath, StringComparer.Ordinal).ToList();
            var diags = ImmutableArray.CreateBuilder<SqlDiagnosticRecord>();
            foreach (var file in sortedFiles)
            {
                diags.AddRange(file.Diagnostics);
            }

            var seenTags = new Dictionary<string, SqlBlockRecord>(StringComparer.OrdinalIgnoreCase);
            var seenMethods = new Dictionary<string, SqlBlockRecord>(StringComparer.Ordinal);
            foreach (var file in sortedFiles)
            {
                foreach (var block in file.Blocks)
                {
                    if (seenTags.TryGetValue(block.Tag, out var existingTagBlock))
                    {
                        var existingDisplay = GetDisplayPath(existingTagBlock.FilePath, opts.ProjectDir);
                        diags.Add(new SqlDiagnosticRecord(
                            "SPSQL004_CROSS",
                            $"{block.Tag}\n{existingDisplay}",
                            block.FilePath,
                            block.LineIndex,
                            block.StartCol,
                            block.EndCol));
                        continue;
                    }

                    seenTags[block.Tag] = block;
                    var methodName = BuildMethodName(block.Tag);
                    if (seenMethods.TryGetValue(methodName, out var existingMethodBlock))
                    {
                        diags.Add(new SqlDiagnosticRecord(
                            "SPSQL005",
                            $"{existingMethodBlock.Tag}\n{block.Tag}\n{methodName}",
                            block.FilePath,
                            block.LineIndex,
                            block.StartCol,
                            block.EndCol));
                        continue;
                    }

                    seenMethods[methodName] = block;
                }
            }

            return new EquatableArray<SqlDiagnosticRecord>(diags.ToImmutable());
        });

        // Code-generation output (stripped of line/column spans and diagnostics so whitespace edits in .sql files stay cached)
        var emitSqlFiles = parsedSqlFiles.Select(static (files, _) =>
        {
            var builder = ImmutableArray.CreateBuilder<ParsedSqlEmitFile>(files.Length);
            foreach (var file in files)
            {
                if (file.Blocks.Length == 0)
                {
                    continue;
                }

                var blocks = ImmutableArray.CreateBuilder<SqlEmitBlock>(file.Blocks.Length);
                foreach (var block in file.Blocks)
                {
                    blocks.Add(new SqlEmitBlock(block.Tag, block.SqlPreview));
                }

                builder.Add(new ParsedSqlEmitFile(file.FilePath, new EquatableArray<SqlEmitBlock>(blocks.ToImmutable())));
            }

            return new EquatableArray<ParsedSqlEmitFile>(builder.ToImmutable());
        });

        var emitModel = emitSqlFiles
            .Combine(options)
            .Combine(compilationMeta)
            .Select(static (input, _) =>
        {
            var files = input.Left.Left;
            var opts = input.Left.Right;
            var meta = input.Right;

            if (!opts.IsEnabled || !meta.HasParsedSqlStorage || files.Length == 0)
            {
                return null;
            }

            var sortedFiles = files.OrderBy(static f => f.FilePath, StringComparer.Ordinal).ToList();
            var seenTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenMethods = new HashSet<string>(StringComparer.Ordinal);
            var validMethods = new List<SqlEmitMethod>();

            foreach (var file in sortedFiles)
            {
                foreach (var block in file.Blocks)
                {
                    if (!seenTags.Add(block.Tag))
                    {
                        continue;
                    }

                    var methodName = BuildMethodName(block.Tag);
                    if (!seenMethods.Add(methodName))
                    {
                        continue;
                    }

                    validMethods.Add(new SqlEmitMethod(
                        methodName,
                        block.Tag,
                        block.SqlPreview,
                        GetDisplayPath(file.FilePath, opts.ProjectDir)));
                }
            }

            if (validMethods.Count == 0)
            {
                return null;
            }

            validMethods.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.MethodName, b.MethodName));
            return new SqlEmitModel(
                ResolveNamespace(opts.RootNamespace, meta.AssemblyName),
                $"ParsedSqlStorageExtensions_{SharedRoslynHelpers.SanitizeAssemblyName(meta.AssemblyName)}",
                new EquatableArray<SqlEmitMethod>([.. validMethods]));
        });

        context.RegisterSourceOutput(diagnosticOutput, static (spc, diagnostics) =>
        {
            foreach (var diag in diagnostics)
            {
                if (diag.DiagnosticId == "SPSQL004_CROSS")
                {
                    var parts = diag.Message.Split('\n');
                    spc.ReportDiagnostic(Diagnostic.Create(
                        DuplicateSqlTag,
                        CreateLocation(diag.FilePath, diag.LineIndex, diag.StartCol, diag.EndCol),
                        parts[0],
                        $"already defined in {parts[1]}"));
                }
                else if (diag.DiagnosticId == "SPSQL005")
                {
                    var parts = diag.Message.Split('\n');
                    spc.ReportDiagnostic(Diagnostic.Create(
                        DuplicateMethodName,
                        CreateLocation(diag.FilePath, diag.LineIndex, diag.StartCol, diag.EndCol),
                        parts[0],
                        parts[1],
                        parts[2]));
                }
                else
                {
                    ReportParsedDiagnostic(spc, diag);
                }
            }
        });

        context.RegisterSourceOutput(emitModel, static (spc, model) =>
        {
            if (model is null || model.Methods.Length == 0)
            {
                return;
            }

            var sb = new StringBuilder(model.Methods.Length * 256);
            sb.AppendLine("// <auto-generated/>");
            sb.AppendLine("#nullable enable");
            sb.AppendLine();
            sb.AppendLine($"namespace {model.TargetNamespace};");
            sb.AppendLine();
            sb.AppendLine($"public static class {model.ClassName}");
            sb.AppendLine("{");

            for (var i = 0; i < model.Methods.Length; i++)
            {
                var item = model.Methods[i];
                var displayPath = EscapeXml(item.DisplayPath);
                var escapedTagXml = EscapeXml(item.Tag);
                var escapedPreviewXml = EscapeXml(item.SqlPreview);
                var escapedTagLiteral = EscapeCSharpString(item.Tag);

                if (i > 0)
                {
                    sb.AppendLine();
                }

                sb.AppendLine("    /// <summary>");
                sb.AppendLine($"    /// Returns the SQL query for tag <c>{escapedTagXml}</c> (from <c>{displayPath}</c>).");
                if (!string.IsNullOrEmpty(escapedPreviewXml))
                {
                    sb.AppendLine($"    /// <para><c>{escapedPreviewXml}</c></para>");
                }

                sb.AppendLine("    /// </summary>");
                sb.AppendLine($"    public static string {item.MethodName}(this global::{ParsedSqlStorageMetadataName} storage)");
                sb.AppendLine($"        => storage[\"{escapedTagLiteral}\"];");
            }

            sb.AppendLine("}");

            spc.AddSource("ParsedSqlStorageExtensions.g.cs", sb.ToString());
        });
    }

    private static ParsedSqlFile ParseSqlFile(string filePath, string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return new ParsedSqlFile(filePath, EquatableArray<SqlBlockRecord>.Empty, EquatableArray<SqlDiagnosticRecord>.Empty);
        }

        if (content![0] == '\uFEFF')
        {
            content = content.Substring(1);
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            return new ParsedSqlFile(filePath, EquatableArray<SqlBlockRecord>.Empty, EquatableArray<SqlDiagnosticRecord>.Empty);
        }

        var lines = content.Split(NewLineSeparators, StringSplitOptions.None);
        var blocksByTag = new Dictionary<string, MutableBlockInfo>(StringComparer.OrdinalIgnoreCase);
        var tagOrder = new List<string>();
        var diagnostics = ImmutableArray.CreateBuilder<SqlDiagnosticRecord>();
        string? activeOpenTag = null;
        var inSingleQuote = false;
        var inDoubleQuote = false;
        var inBacktickQuote = false;
        var inBracketQuote = false;
        var inBlockComment = false;

        for (var i = 0; i < lines.Length; i++)
        {
            var lineText = lines[i];
            var wasInsideMultiLineToken = inSingleQuote || inDoubleQuote || inBacktickQuote || inBracketQuote || inBlockComment;
            AdvanceSqlLexicalState(lineText, ref inSingleQuote, ref inDoubleQuote, ref inBacktickQuote, ref inBracketQuote, ref inBlockComment);

            if (wasInsideMultiLineToken || string.IsNullOrWhiteSpace(lineText))
            {
                continue;
            }

            if (TryMatchBlockTag(lineText, StartPrefix, out var tag, out var col))
            {
                if (string.IsNullOrEmpty(tag))
                {
                    diagnostics.Add(new SqlDiagnosticRecord(
                        "SPSQL001",
                        "The tag name is empty in #start# declaration.",
                        filePath,
                        i,
                        col,
                        lineText.Length));
                    continue;
                }

                if (blocksByTag.ContainsKey(tag))
                {
                    diagnostics.Add(new SqlDiagnosticRecord(
                        "SPSQL004",
                        tag,
                        filePath,
                        i,
                        col,
                        lineText.Length));
                    continue;
                }

                if (activeOpenTag is not null)
                {
                    diagnostics.Add(new SqlDiagnosticRecord(
                        "SPSQL001",
                        $"Nested or overlapping start tag '{tag}' found while block '{activeOpenTag}' is still open.",
                        filePath,
                        i,
                        col,
                        lineText.Length));
                    if (blocksByTag.TryGetValue(activeOpenTag, out var prevBlock))
                    {
                        prevBlock.HasOverlapError = true;
                    }
                }

                blocksByTag[tag] = new MutableBlockInfo
                {
                    StartLineIndex = i,
                    StartCol = col,
                    EndCol = lineText.Length,
                    EndFound = false
                };
                tagOrder.Add(tag);
                activeOpenTag = tag;
            }
            else if (TryMatchBlockTag(lineText, EndPrefix, out tag, out col))
            {
                if (string.IsNullOrEmpty(tag))
                {
                    diagnostics.Add(new SqlDiagnosticRecord(
                        "SPSQL002",
                        "The tag name is empty in #end# declaration.",
                        filePath,
                        i,
                        col,
                        lineText.Length));
                    continue;
                }

                if (blocksByTag.TryGetValue(tag, out var block))
                {
                    if (block.EndFound)
                    {
                        diagnostics.Add(new SqlDiagnosticRecord(
                            "SPSQL002",
                            $"Duplicate end tag '{tag}' found. Each tag must have a single end tag.",
                            filePath,
                            i,
                            col,
                            lineText.Length));
                    }
                    else
                    {
                        block.EndLineIndex = i;
                        block.EndFound = true;
                        if (string.Equals(activeOpenTag, tag, StringComparison.OrdinalIgnoreCase))
                        {
                            activeOpenTag = null;
                        }
                    }
                }
                else
                {
                    diagnostics.Add(new SqlDiagnosticRecord(
                        "SPSQL002",
                        $"End tag '{tag}' found without corresponding start tag.",
                        filePath,
                        i,
                        col,
                        lineText.Length));
                }
            }
        }

        var validBlocks = ImmutableArray.CreateBuilder<SqlBlockRecord>();
        foreach (var tag in tagOrder)
        {
            var info = blocksByTag[tag];
            if (!info.EndFound)
            {
                if (!info.HasOverlapError)
                {
                    diagnostics.Add(new SqlDiagnosticRecord(
                        "SPSQL001",
                        $"End tag '{tag}' is missing.",
                        filePath,
                        info.StartLineIndex,
                        info.StartCol,
                        info.EndCol));
                }
                continue;
            }

            if (info.HasOverlapError)
            {
                continue;
            }

            var previewLines = new List<string>(3);
            for (var lineIdx = info.StartLineIndex + 1; lineIdx < info.EndLineIndex; lineIdx++)
            {
                var trimmed = lines[lineIdx].Trim();
                if (trimmed.Length > 0)
                {
                    previewLines.Add(trimmed);
                    if (previewLines.Count == 3)
                    {
                        break;
                    }
                }
            }

            if (previewLines.Count == 0)
            {
                diagnostics.Add(new SqlDiagnosticRecord(
                    "SPSQL003",
                    tag,
                    filePath,
                    info.StartLineIndex,
                    info.StartCol,
                    info.EndCol));
                continue;
            }

            var preview = BuildSqlPreview(previewLines);
            validBlocks.Add(new SqlBlockRecord(
                tag,
                preview,
                filePath,
                info.StartLineIndex,
                info.StartCol,
                info.EndCol));
        }

        return new ParsedSqlFile(
            filePath,
            new EquatableArray<SqlBlockRecord>(validBlocks.ToImmutable()),
            new EquatableArray<SqlDiagnosticRecord>(diagnostics.ToImmutable()));
    }

    private static void AdvanceSqlLexicalState(
        string line,
        ref bool inSingleQuote,
        ref bool inDoubleQuote,
        ref bool inBacktickQuote,
        ref bool inBracketQuote,
        ref bool inBlockComment)
    {
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];

            if (inBlockComment)
            {
                if (c == '*' && i + 1 < line.Length && line[i + 1] == '/')
                {
                    inBlockComment = false;
                    i++;
                }

                continue;
            }

            if (inSingleQuote)
            {
                if (c == '\'')
                {
                    if (i + 1 < line.Length && line[i + 1] == '\'')
                    {
                        i++;
                    }
                    else
                    {
                        inSingleQuote = false;
                    }
                }

                continue;
            }

            if (inDoubleQuote)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        i++;
                    }
                    else
                    {
                        inDoubleQuote = false;
                    }
                }

                continue;
            }

            if (inBacktickQuote)
            {
                if (c == '`')
                {
                    if (i + 1 < line.Length && line[i + 1] == '`')
                    {
                        i++;
                    }
                    else
                    {
                        inBacktickQuote = false;
                    }
                }

                continue;
            }

            if (inBracketQuote)
            {
                if (c == '\'')
                {
                    inSingleQuote = true;
                }
                else if (c == ']')
                {
                    if (i + 1 < line.Length && line[i + 1] == ']')
                    {
                        i++;
                    }
                    else
                    {
                        inBracketQuote = false;
                    }
                }

                continue;
            }

            if (c == '\'')
            {
                inSingleQuote = true;
            }
            else if (c == '"')
            {
                inDoubleQuote = true;
            }
            else if (c == '`')
            {
                inBacktickQuote = true;
            }
            else if (c == '[')
            {
                inBracketQuote = true;
            }
            else if (c == '-' && i + 1 < line.Length && line[i + 1] == '-')
            {
                break;
            }
            else if (c == '/' && i + 1 < line.Length && line[i + 1] == '*')
            {
                inBlockComment = true;
                i++;
            }
        }
    }

    private static bool TryMatchBlockTag(string lineText, string prefix, out string tag, out int col)
    {
        tag = string.Empty;
        col = 0;

        if (string.IsNullOrEmpty(lineText))
        {
            return false;
        }

        var idx = 0;
        var len = lineText.Length;
        while (idx < len && char.IsWhiteSpace(lineText[idx]))
        {
            idx++;
        }

        if (idx + 1 >= len || lineText[idx] != '-' || lineText[idx + 1] != '-')
        {
            return false;
        }

        idx += 2;
        while (idx < len && char.IsWhiteSpace(lineText[idx]))
        {
            idx++;
        }

        if (idx + prefix.Length > len ||
            string.Compare(lineText, idx, prefix, 0, prefix.Length, StringComparison.OrdinalIgnoreCase) != 0)
        {
            return false;
        }

        col = idx + prefix.Length;
        tag = col < len ? lineText.Substring(col).Trim() : string.Empty;
        return true;
    }

    internal static string BuildMethodName(string tag)
    {
        var tokens = TokenizeTag(tag);
        if (tokens.Count == 0)
        {
            return "GetSql";
        }

        var normalized = new List<string>(tokens.Count + 2);
        for (var i = 0; i < tokens.Count; i++)
        {
            normalized.Add(NormalizeToken(tokens[i]));
        }

        if (!string.Equals(normalized[0], "Get", StringComparison.OrdinalIgnoreCase))
        {
            normalized.Insert(0, "Get");
        }

        if (!string.Equals(normalized[normalized.Count - 1], "Sql", StringComparison.OrdinalIgnoreCase))
        {
            normalized.Add("Sql");
        }

        return string.Concat(normalized);
    }

    private static List<string> TokenizeTag(string tag)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();

        for (var i = 0; i < tag.Length; i++)
        {
            var c = tag[i];
            if (!char.IsLetterOrDigit(c))
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            if (current.Length > 0 && char.IsUpper(c))
            {
                var prev = current[current.Length - 1];
                var nextIsLower = i + 1 < tag.Length && char.IsLower(tag[i + 1]);
                if (char.IsLower(prev) || char.IsDigit(prev) || (char.IsUpper(prev) && nextIsLower))
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
            }

            current.Append(c);
        }

        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }

    private static string NormalizeToken(string token)
    {
        if (token.Length == 0)
        {
            return token;
        }

        var allUpper = true;
        for (var i = 0; i < token.Length; i++)
        {
            if (char.IsLetter(token[i]) && !char.IsUpper(token[i]))
            {
                allUpper = false;
                break;
            }
        }

        if (allUpper && token.Length > 1)
        {
            return char.ToUpperInvariant(token[0]) + token.Substring(1).ToLowerInvariant();
        }

        return char.ToUpperInvariant(token[0]) + token.Substring(1);
    }

    private static string BuildSqlPreview(List<string> previewLines)
    {
        var joined = string.Join(" ", previewLines);
        if (joined.Length > 180)
        {
            return joined.Substring(0, 177) + "...";
        }

        return joined;
    }

    private static void ReportParsedDiagnostic(SourceProductionContext spc, SqlDiagnosticRecord diag)
    {
        var location = CreateLocation(diag.FilePath, diag.LineIndex, diag.StartCol, diag.EndCol);
        switch (diag.DiagnosticId)
        {
            case "SPSQL001":
                spc.ReportDiagnostic(Diagnostic.Create(InvalidOrUnclosedStartTag, location, diag.Message));
                break;
            case "SPSQL002":
                spc.ReportDiagnostic(Diagnostic.Create(InvalidOrDuplicateEndTag, location, diag.Message));
                break;
            case "SPSQL003":
                spc.ReportDiagnostic(Diagnostic.Create(EmptySqlBlock, location, diag.Message));
                break;
            case "SPSQL004":
                spc.ReportDiagnostic(Diagnostic.Create(DuplicateSqlTag, location, diag.Message, "duplicate in file"));
                break;
        }
    }

    private static Location CreateLocation(string filePath, int lineIndex, int startCol, int endCol)
    {
        var safeLine = lineIndex < 0 ? 0 : lineIndex;
        var safeStart = startCol < 0 ? 0 : startCol;
        var safeEnd = endCol < safeStart ? safeStart : endCol;

        return Location.Create(
            filePath,
            default,
            new LinePositionSpan(
                new LinePosition(safeLine, safeStart),
                new LinePosition(safeLine, safeEnd)));
    }

    private static string ResolveNamespace(string rootNamespace, string assemblyName)
    {
        var candidate = !string.IsNullOrWhiteSpace(rootNamespace)
            ? rootNamespace
            : !string.IsNullOrWhiteSpace(assemblyName)
                ? assemblyName
                : "SharpPersistence.Generated";

        var segments = candidate.Split('.');
        var validSegments = new List<string>(segments.Length);
        foreach (var seg in segments)
        {
            var sb = new StringBuilder(seg.Length);
            for (var i = 0; i < seg.Length; i++)
            {
                var c = seg[i];
                if (char.IsLetterOrDigit(c) || c == '_')
                {
                    if (sb.Length == 0 && char.IsDigit(c))
                    {
                        sb.Append('_');
                    }

                    sb.Append(c);
                }
                else
                {
                    sb.Append('_');
                }
            }

            if (sb.Length > 0)
            {
                var segmentText = sb.ToString();
                if (SyntaxFacts.GetKeywordKind(segmentText) != SyntaxKind.None ||
                    SyntaxFacts.GetContextualKeywordKind(segmentText) != SyntaxKind.None)
                {
                    segmentText = "@" + segmentText;
                }
                validSegments.Add(segmentText);
            }
        }

        return validSegments.Count > 0 ? string.Join(".", validSegments) : "SharpPersistence.Generated";
    }

    private static string GetDisplayPath(string filePath, string projectDir)
    {
        var normalizedFile = filePath.Replace('\\', '/');
        if (!string.IsNullOrWhiteSpace(projectDir))
        {
            var normalizedDir = projectDir.Replace('\\', '/');
            if (!normalizedDir.EndsWith("/", StringComparison.Ordinal))
            {
                normalizedDir += "/";
            }

            if (normalizedFile.StartsWith(normalizedDir, StringComparison.OrdinalIgnoreCase))
            {
                return normalizedFile.Substring(normalizedDir.Length);
            }
        }

        return normalizedFile;
    }

    private static string EscapeXml(string value) =>
        value
            .Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;");

    private static string EscapeCSharpString(string value) =>
        value
            .Replace("\\", "\\\\")
            .Replace("\"", "\\\"")
            .Replace("\r", "\\r")
            .Replace("\n", "\\n");
}
