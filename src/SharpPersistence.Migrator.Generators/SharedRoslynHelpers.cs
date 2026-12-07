using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace SharpPersistence.Migrator.Generators;

internal readonly record struct SourceLocationInfo(string FilePath, TextSpan TextSpan, LinePositionSpan LineSpan)
{
    public static SourceLocationInfo? From(Location? location)
    {
        if (location is null || !location.IsInSource)
        {
            return null;
        }

        var lineSpan = location.GetLineSpan();
        return new SourceLocationInfo(
            lineSpan.Path ?? string.Empty,
            location.SourceSpan,
            lineSpan.Span);
    }

    public Location ToLocation() => Location.Create(FilePath, TextSpan, LineSpan);
}

internal static class SharedRoslynHelpers
{
    public static bool HasAssemblyAttribute(Compilation compilation, string attributeMetadataName)
    {
        var attrSymbol = compilation.GetTypeByMetadataName(attributeMetadataName);
        if (attrSymbol is null)
        {
            return false;
        }

        foreach (var attr in compilation.Assembly.GetAttributes())
        {
            if (SymbolEqualityComparer.Default.Equals(attr.AttributeClass, attrSymbol))
            {
                return true;
            }
        }

        return false;
    }

    public static string StripGlobalPrefix(string fullTypeName) =>
        fullTypeName.StartsWith("global::", StringComparison.Ordinal)
            ? fullTypeName.Substring("global::".Length)
            : fullTypeName;

    public static bool IsFrameworkAssemblyName(string? name) =>
        string.IsNullOrWhiteSpace(name) ||
        name!.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("System", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("netstandard", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("mscorlib", StringComparison.OrdinalIgnoreCase);

    public static bool IsPubliclyAccessible(INamedTypeSymbol symbol)
    {
        var current = symbol;
        while (current is not null)
        {
            if (current.DeclaredAccessibility != Accessibility.Public)
            {
                return false;
            }

            if (current.IsGenericType)
            {
                foreach (var typeArg in current.TypeArguments)
                {
                    if (!IsTypeSymbolPubliclyAccessible(typeArg))
                    {
                        return false;
                    }
                }
            }

            current = current.ContainingType;
        }

        return true;
    }

    private static bool IsTypeSymbolPubliclyAccessible(ITypeSymbol typeSymbol)
    {
        while (true)
        {
            if (typeSymbol is INamedTypeSymbol named)
            {
                return IsPubliclyAccessible(named);
            }

            if (typeSymbol is IArrayTypeSymbol array)
            {
                typeSymbol = array.ElementType;
                continue;
            }

            if (typeSymbol is IPointerTypeSymbol pointer)
            {
                typeSymbol = pointer.PointedAtType;
                continue;
            }

            return true;
        }
    }

    public static bool HasFileLocalModifier(INamedTypeSymbol symbol)
    {
        for (var current = symbol; current is not null; current = current.ContainingType)
        {
            foreach (var syntaxRef in current.DeclaringSyntaxReferences)
            {
                if (syntaxRef.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax td)
                {
                    foreach (var modifier in td.Modifiers)
                    {
                        if (modifier.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.FileKeyword))
                        {
                            return true;
                        }
                    }
                }
            }
        }

        return false;
    }

    public static bool IsAccessibleFromGeneratedSource(INamedTypeSymbol symbol)
    {
        if (HasFileLocalModifier(symbol))
        {
            return false;
        }

        for (var current = symbol; current is not null; current = current.ContainingType)
        {
            if (current.ContainingType is not null &&
                current.DeclaredAccessibility is Accessibility.Private or Accessibility.Protected or Accessibility.ProtectedAndInternal)
            {
                return false;
            }
        }

        return true;
    }

    public static string SanitizeAssemblyName(string? assemblyName)
    {
        if (string.IsNullOrWhiteSpace(assemblyName))
        {
            return "Unknown";
        }

        var raw = assemblyName!;
        var sb = new StringBuilder(raw.Length + 9);
        for (var i = 0; i < raw.Length; i++)
        {
            var c = raw[i];
            if (char.IsLetterOrDigit(c) || c == '_')
            {
                if (i == 0 && char.IsDigit(c))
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

        if (sb.Length == 0)
        {
            return "Unknown";
        }

        return sb.ToString();
    }

    public static string SanitizeAssemblyNameWithHash(string? assemblyName)
    {
        var sanitized = SanitizeAssemblyName(assemblyName);
        if (string.IsNullOrWhiteSpace(assemblyName))
        {
            return sanitized;
        }

        return $"{sanitized}_{ComputeFnv1a32Hex(assemblyName!)}";
    }

    private static string ComputeFnv1a32Hex(string value)
    {
        unchecked
        {
            const uint offsetBasis = 2166136261u;
            const uint prime = 16777619u;
            var hash = offsetBasis;
            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];
                hash ^= (byte)(c & 0xFF);
                hash *= prime;
                if (c > 0xFF)
                {
                    hash ^= (byte)(c >> 8);
                    hash *= prime;
                }
            }

            return hash.ToString("x8", System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}