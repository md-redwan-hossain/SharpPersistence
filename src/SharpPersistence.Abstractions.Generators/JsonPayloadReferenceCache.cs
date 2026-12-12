using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using SharpPersistence.Abstractions.Generators.Constants;
using SharpPersistence.Migrator.Generators;

namespace SharpPersistence.Abstractions.Generators;

internal static class JsonPayloadReferenceCache
{
    private sealed class AssemblyPayloadSnapshot
    {
        public int Computed;
        public ImmutableArray<string> Payloads = ImmutableArray<string>.Empty;
    }

    private sealed class SetCacheEntry
    {
        public required int RefHashCode { get; init; }
        public required WeakReference<IAssemblySymbol>[] Refs { get; init; }
        public required EquatableArray<string> Payloads { get; init; }
    }

    private const int SetCacheSize = 256;
    private const int SetCacheMask = SetCacheSize - 1;
    private const int ProbeWindow = 4;

    private static readonly ConditionalWeakTable<IAssemblySymbol, AssemblyPayloadSnapshot> AssemblyCache = new();
    private static readonly SetCacheEntry?[] SetCache = new SetCacheEntry?[SetCacheSize];
    private static int _evictCounter;

    public static EquatableArray<string> GetReferencedPayloads(
        Compilation compilation,
        CancellationToken cancellationToken)
    {
        var refAsms = compilation.SourceModule.ReferencedAssemblySymbols;
        if (refAsms.IsDefaultOrEmpty)
        {
            return default;
        }

        var refHashCode = ComputeReferenceHashCode(refAsms);
        var baseSlot = refHashCode & SetCacheMask;
        var emptySlot = -1;

        for (var probe = 0; probe < ProbeWindow; probe++)
        {
            var idx = (baseSlot + probe) & SetCacheMask;
            var entry = Volatile.Read(ref SetCache[idx]);
            if (entry is null)
            {
                if (emptySlot < 0)
                {
                    emptySlot = idx;
                }

                continue;
            }

            if (entry.RefHashCode == refHashCode &&
                entry.Refs.Length == refAsms.Length &&
                ReferencesMatch(entry.Refs, refAsms))
            {
                return entry.Payloads;
            }
        }

        HashSet<string>? found = null;
        foreach (var assembly in refAsms)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (SharedRoslynHelpers.IsFrameworkAssemblyName(assembly.Name))
            {
                continue;
            }

            var payloads = GetAssemblyPayloads(assembly);
            if (payloads.Length == 0)
            {
                continue;
            }

            found ??= new HashSet<string>(StringComparer.Ordinal);
            foreach (var payload in payloads)
            {
                found.Add(payload);
            }
        }

        EquatableArray<string> merged;
        if (found is null || found.Count == 0)
        {
            merged = default;
        }
        else
        {
            var sorted = found.ToArray();
            Array.Sort(sorted, StringComparer.Ordinal);
            merged = new EquatableArray<string>(ImmutableArray.Create(sorted));
        }

        var weakRefs = new WeakReference<IAssemblySymbol>[refAsms.Length];
        for (var i = 0; i < refAsms.Length; i++)
        {
            weakRefs[i] = new WeakReference<IAssemblySymbol>(refAsms[i]);
        }

        var targetSlot = emptySlot >= 0
            ? emptySlot
            : (baseSlot + ((Interlocked.Increment(ref _evictCounter) & int.MaxValue) % ProbeWindow)) & SetCacheMask;
        Volatile.Write(ref SetCache[targetSlot], new SetCacheEntry
        {
            RefHashCode = refHashCode,
            Refs = weakRefs,
            Payloads = merged
        });

        return merged;
    }

    private static ImmutableArray<string> GetAssemblyPayloads(IAssemblySymbol assembly)
    {
        var snapshot = AssemblyCache.GetOrCreateValue(assembly);
        if (Volatile.Read(ref snapshot.Computed) == 1)
        {
            return snapshot.Payloads;
        }

        lock (snapshot)
        {
            if (Volatile.Read(ref snapshot.Computed) == 1)
            {
                return snapshot.Payloads;
            }

            var computed = ReadAssemblyPayloads(assembly);
            snapshot.Payloads = computed;
            Volatile.Write(ref snapshot.Computed, 1);
            return computed;
        }
    }

    private static ImmutableArray<string> ReadAssemblyPayloads(IAssemblySymbol assembly)
    {
        var generatedNs = FindNamespace(assembly.GlobalNamespace, JsonPayloadKnownNames.GeneratedNamespace);
        if (generatedNs is null)
        {
            return ImmutableArray<string>.Empty;
        }

        ImmutableArray<string>.Builder? builder = null;
        foreach (var type in generatedNs.GetTypeMembers())
        {
            if (!type.Name.StartsWith(JsonPayloadKnownNames.JsonPayloadIndexPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var attr in type.GetAttributes())
            {
                if (!IsJsonPayloadIndexAttribute(attr.AttributeClass) || attr.ConstructorArguments.Length != 1)
                {
                    continue;
                }

                var arg = attr.ConstructorArguments[0];
                if (arg.Kind != TypedConstantKind.Array)
                {
                    continue;
                }

                foreach (var item in arg.Values)
                {
                    if (item.Value is ITypeSymbol payloadType && payloadType.TypeKind != TypeKind.Error)
                    {
                        builder ??= ImmutableArray.CreateBuilder<string>();
                        builder.Add(JsonPayloadValidation.FormatTypeForTypeof(payloadType));
                    }
                }
            }
        }

        return builder?.ToImmutable() ?? ImmutableArray<string>.Empty;
    }

    private static bool IsJsonPayloadIndexAttribute(INamedTypeSymbol? attrClass)
    {
        if (attrClass is null || !string.Equals(attrClass.Name, "JsonPayloadIndexAttribute", StringComparison.Ordinal))
        {
            return false;
        }

        var nsAttributes = attrClass.ContainingNamespace;
        var nsAbstractions = nsAttributes?.ContainingNamespace;
        var nsRoot = nsAbstractions?.ContainingNamespace;
        return nsAttributes is not null &&
               nsAbstractions is not null &&
               nsRoot is not null &&
               string.Equals(nsAttributes.Name, "Attributes", StringComparison.Ordinal) &&
               string.Equals(nsAbstractions.Name, "Abstractions", StringComparison.Ordinal) &&
               string.Equals(nsRoot.Name, "SharpPersistence", StringComparison.Ordinal) &&
               nsRoot.ContainingNamespace is { IsGlobalNamespace: true };
    }

    private static INamespaceSymbol? FindNamespace(INamespaceSymbol root, string fullNamespace)
    {
        var current = root;
        foreach (var part in fullNamespace.Split('.'))
        {
            INamespaceSymbol? next = null;
            foreach (var ns in current.GetNamespaceMembers())
            {
                if (string.Equals(ns.Name, part, StringComparison.Ordinal))
                {
                    next = ns;
                    break;
                }
            }

            if (next is null)
            {
                return null;
            }

            current = next;
        }

        return current;
    }

    private static int ComputeReferenceHashCode(ImmutableArray<IAssemblySymbol> refs)
    {
        unchecked
        {
            var hash = 17;
            for (var i = 0; i < refs.Length; i++)
            {
                hash = (hash * 31) + RuntimeHelpers.GetHashCode(refs[i]);
            }

            return hash;
        }
    }

    private static bool ReferencesMatch(WeakReference<IAssemblySymbol>[] cached, ImmutableArray<IAssemblySymbol> current)
    {
        for (var i = 0; i < cached.Length; i++)
        {
            if (!cached[i].TryGetTarget(out var target) || !ReferenceEquals(target, current[i]))
            {
                return false;
            }
        }

        return true;
    }
}
