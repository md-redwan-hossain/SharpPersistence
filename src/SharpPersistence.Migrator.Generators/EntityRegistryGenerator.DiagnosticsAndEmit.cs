using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpPersistence.Migrator.Constants;

namespace SharpPersistence.Migrator.Generators;

public sealed partial class EntityRegistryGenerator
{
    private enum DeferredRegistryDiagnosticKind
    {
        ConfigurationInvalid,
        DuplicateEntityConfiguration,
        RegistryInvalid,
        OrphanEntityConfiguration,
        DuplicateEntityAcrossRegistries,
        InvalidEntityReplacement
    }

    private readonly record struct NamedLocationEntry(string Key, SourceLocationInfo? Location);

    private readonly record struct DeferredRegistryDiagnostic(
        DeferredRegistryDiagnosticKind Kind,
        bool IsConfigLocation,
        string LocationKey,
        string Arg1,
        string? Arg2 = null);

    private static void EmitResolvedDiagnostics(
        SourceProductionContext spc,
        EquatableArray<DeferredRegistryDiagnostic> diagnostics,
        EquatableArray<NamedLocationEntry> registryLocations,
        EquatableArray<NamedLocationEntry> configLocations)
    {
        var regLocMap = new Dictionary<string, SourceLocationInfo?>(registryLocations.Length, StringComparer.Ordinal);
        foreach (var entry in registryLocations)
        {
            if (!regLocMap.ContainsKey(entry.Key))
            {
                regLocMap[entry.Key] = entry.Location;
            }
        }

        var cfgLocMap = new Dictionary<string, SourceLocationInfo?>(configLocations.Length, StringComparer.Ordinal);
        foreach (var entry in configLocations)
        {
            if (!cfgLocMap.ContainsKey(entry.Key))
            {
                cfgLocMap[entry.Key] = entry.Location;
            }
        }

        foreach (var diag in diagnostics)
        {
            var locInfo = diag.IsConfigLocation
                ? (cfgLocMap.TryGetValue(diag.LocationKey, out var cl) ? cl : null)
                : (regLocMap.TryGetValue(diag.LocationKey, out var rl) ? rl : null);
            var location = locInfo?.ToLocation() ?? Location.None;

            switch (diag.Kind)
            {
                case DeferredRegistryDiagnosticKind.ConfigurationInvalid:
                    spc.ReportDiagnostic(Diagnostic.Create(GeneratorConstants.ConfigurationInvalid, location, diag.Arg1, diag.Arg2!));
                    break;
                case DeferredRegistryDiagnosticKind.DuplicateEntityConfiguration:
                    spc.ReportDiagnostic(Diagnostic.Create(GeneratorConstants.DuplicateEntityConfiguration, location, diag.Arg1, diag.Arg2!));
                    break;
                case DeferredRegistryDiagnosticKind.RegistryInvalid:
                    spc.ReportDiagnostic(Diagnostic.Create(GeneratorConstants.RegistryMustBeSealedPartialImplementingInterface, location, diag.Arg1));
                    break;
                case DeferredRegistryDiagnosticKind.OrphanEntityConfiguration:
                    spc.ReportDiagnostic(Diagnostic.Create(GeneratorConstants.OrphanEntityConfiguration, location, diag.Arg1, diag.Arg2!));
                    break;
                case DeferredRegistryDiagnosticKind.DuplicateEntityAcrossRegistries:
                    spc.ReportDiagnostic(Diagnostic.Create(GeneratorConstants.DuplicateEntityAcrossRegistries, location, diag.Arg1, diag.Arg2!));
                    break;
                case DeferredRegistryDiagnosticKind.InvalidEntityReplacement:
                    spc.ReportDiagnostic(Diagnostic.Create(GeneratorConstants.InvalidEntityReplacement, location, diag.Arg1));
                    break;
            }
        }
    }

    private static EquatableArray<DeferredRegistryDiagnostic> ComputeDiagnostics(
        EquatableArray<EquatableArray<LocalDiscoveredEntity>> refManifests,
        EquatableArray<RegistryCandidate> defaultRegs,
        EquatableArray<RegistryCandidate> genericRegs,
        EquatableArray<ConfigCandidate> configCandidates,
        EquatableArray<EntityGroupEntry> localDefault,
        EquatableArray<EntityGroupEntry> localGrouped)
    {
        var result = ImmutableArray.CreateBuilder<DeferredRegistryDiagnostic>();

        var seenConfigPairs = new HashSet<(string ConfigFullName, string EntityFullName)>();
        var configsByEntity = new Dictionary<string, List<ConfigCandidate>>(StringComparer.Ordinal);
        foreach (var cfg in configCandidates)
        {
            if (!seenConfigPairs.Add((cfg.ConfigFullName, cfg.EntityFullName)))
            {
                continue;
            }

            if (!cfg.IsValid)
            {
                result.Add(new DeferredRegistryDiagnostic(
                    DeferredRegistryDiagnosticKind.ConfigurationInvalid,
                    IsConfigLocation: true,
                    $"{cfg.ConfigFullName}|{cfg.EntityFullName}",
                    GeneratorConstants.StripGlobalPrefix(cfg.ConfigFullName),
                    GeneratorConstants.StripGlobalPrefix(cfg.EntityFullName)));
                continue;
            }

            if (!configsByEntity.TryGetValue(cfg.EntityFullName, out var list))
            {
                list = [];
                configsByEntity[cfg.EntityFullName] = list;
            }

            list.Add(cfg);
        }

        var validConfigByEntity = new Dictionary<string, ConfigCandidate>(StringComparer.Ordinal);
        foreach (var kv in configsByEntity)
        {
            if (kv.Value.Count > 1)
            {
                var names = string.Join(", ", kv.Value
                    .Select(c => GeneratorConstants.StripGlobalPrefix(c.ConfigFullName))
                    .OrderBy(x => x, StringComparer.Ordinal));
                foreach (var dup in kv.Value)
                {
                    result.Add(new DeferredRegistryDiagnostic(
                        DeferredRegistryDiagnosticKind.DuplicateEntityConfiguration,
                        IsConfigLocation: true,
                        $"{dup.ConfigFullName}|{dup.EntityFullName}",
                        GeneratorConstants.StripGlobalPrefix(kv.Key),
                        names));
                }
            }
            else
            {
                validConfigByEntity[kv.Key] = kv.Value[0];
            }
        }

        var validRegistries = new List<RegistryCandidate>();
        var seenRegistryTypes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reg in defaultRegs.Concat(genericRegs))
        {
            if (!seenRegistryTypes.Add(reg.FullTypeName))
            {
                continue;
            }

            if (reg.HasDuplicateRegistryAttribute || !reg.IsSealed || !reg.HasPublicParameterlessCtor || !reg.IsPartial || !reg.ImplementsInterface)
            {
                result.Add(new DeferredRegistryDiagnostic(
                    DeferredRegistryDiagnosticKind.RegistryInvalid,
                    IsConfigLocation: false,
                    reg.FullTypeName,
                    GeneratorConstants.StripGlobalPrefix(reg.FullTypeName)));
                continue;
            }

            validRegistries.Add(reg);
        }

        if (validRegistries.Count == 0)
        {
            foreach (var kv in validConfigByEntity)
            {
                result.Add(new DeferredRegistryDiagnostic(
                    DeferredRegistryDiagnosticKind.OrphanEntityConfiguration,
                    IsConfigLocation: true,
                    $"{kv.Value.ConfigFullName}|{kv.Value.EntityFullName}",
                    GeneratorConstants.StripGlobalPrefix(kv.Value.ConfigFullName),
                    GeneratorConstants.StripGlobalPrefix(kv.Key)));
            }

            return new EquatableArray<DeferredRegistryDiagnostic>(result.ToImmutable());
        }

        var activeGroups = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reg in validRegistries)
        {
            activeGroups.Add(reg.GroupFullName);
        }

        var entitiesByGroup = BuildEntitiesByGroup(refManifests, localDefault, localGrouped, activeGroups);
        var firstRegistryByEntity = new Dictionary<string, RegistryCandidate>(StringComparer.Ordinal);
        Dictionary<string, List<RegistryCandidate>>? duplicateRegistriesByEntity = null;
        var allMatchedEntities = new HashSet<string>(StringComparer.Ordinal);

        foreach (var reg in validRegistries)
        {
            if (!entitiesByGroup.TryGetValue(reg.GroupFullName, out var matched))
            {
                continue;
            }

            foreach (var entity in matched.Keys)
            {
                allMatchedEntities.Add(entity);
                if (!firstRegistryByEntity.TryGetValue(entity, out var firstReg))
                {
                    firstRegistryByEntity[entity] = reg;
                }
                else
                {
                    duplicateRegistriesByEntity ??= new Dictionary<string, List<RegistryCandidate>>(StringComparer.Ordinal);
                    if (!duplicateRegistriesByEntity.TryGetValue(entity, out var dups))
                    {
                        dups = [firstReg];
                        duplicateRegistriesByEntity[entity] = dups;
                    }

                    dups.Add(reg);
                }
            }
        }

        if (duplicateRegistriesByEntity is not null)
        {
            foreach (var kv in duplicateRegistriesByEntity)
            {
                var regNames = string.Join(", ", kv.Value
                    .Select(r => GeneratorConstants.StripGlobalPrefix(r.FullTypeName))
                    .OrderBy(x => x, StringComparer.Ordinal));
                foreach (var reg in kv.Value)
                {
                    result.Add(new DeferredRegistryDiagnostic(
                        DeferredRegistryDiagnosticKind.DuplicateEntityAcrossRegistries,
                        IsConfigLocation: false,
                        reg.FullTypeName,
                        GeneratorConstants.StripGlobalPrefix(kv.Key),
                        regNames));
                }
            }
        }

        foreach (var kv in validConfigByEntity)
        {
            if (!allMatchedEntities.Contains(kv.Key))
            {
                result.Add(new DeferredRegistryDiagnostic(
                    DeferredRegistryDiagnosticKind.OrphanEntityConfiguration,
                    IsConfigLocation: true,
                    $"{kv.Value.ConfigFullName}|{kv.Value.EntityFullName}",
                    GeneratorConstants.StripGlobalPrefix(kv.Value.ConfigFullName),
                    GeneratorConstants.StripGlobalPrefix(kv.Key)));
            }
        }

        var localOwnerByStub = new Dictionary<string, (string OwnerFullTypeName, RegistryCandidate Registry)>(StringComparer.Ordinal);
        foreach (var reg in validRegistries)
        {
            foreach (var rep in reg.Replacements)
            {
                if (string.Equals(rep.StubFullTypeName, rep.OwnerFullTypeName, StringComparison.Ordinal))
                {
                    result.Add(new DeferredRegistryDiagnostic(
                        DeferredRegistryDiagnosticKind.InvalidEntityReplacement,
                        IsConfigLocation: false,
                        reg.FullTypeName,
                        $"ReplaceEntity<{rep.StubSimpleName}, {rep.OwnerSimpleName}> on '{reg.SimpleName}' cannot replace '{rep.StubSimpleName}' with itself."));
                    continue;
                }

                if (rep.OwnerMarkedReadOnly)
                {
                    result.Add(new DeferredRegistryDiagnostic(
                        DeferredRegistryDiagnosticKind.InvalidEntityReplacement,
                        IsConfigLocation: false,
                        reg.FullTypeName,
                        $"ReplaceEntity<{rep.StubSimpleName}, {rep.OwnerSimpleName}> on '{reg.SimpleName}' cannot replace '{rep.StubSimpleName}' with ReadOnly entity '{rep.OwnerSimpleName}'."));
                    continue;
                }

                if (!rep.BothAccessibleFromRoot)
                {
                    result.Add(new DeferredRegistryDiagnostic(
                        DeferredRegistryDiagnosticKind.InvalidEntityReplacement,
                        IsConfigLocation: false,
                        reg.FullTypeName,
                        $"ReplaceEntity<{rep.StubSimpleName}, {rep.OwnerSimpleName}> on '{reg.SimpleName}' requires both '{rep.StubSimpleName}' and '{rep.OwnerSimpleName}' to be accessible from generated root code."));
                    continue;
                }

                if (!entitiesByGroup.TryGetValue(reg.GroupFullName, out var regEntities) ||
                    !regEntities.ContainsKey(rep.OwnerFullTypeName))
                {
                    result.Add(new DeferredRegistryDiagnostic(
                        DeferredRegistryDiagnosticKind.InvalidEntityReplacement,
                        IsConfigLocation: false,
                        reg.FullTypeName,
                        $"ReplaceEntity<{rep.StubSimpleName}, {rep.OwnerSimpleName}> on '{reg.SimpleName}' requires owner entity '{rep.OwnerSimpleName}' to belong to '{reg.SimpleName}'."));
                    continue;
                }

                if (localOwnerByStub.TryGetValue(rep.StubFullTypeName, out var existing) &&
                    !string.Equals(existing.OwnerFullTypeName, rep.OwnerFullTypeName, StringComparison.Ordinal))
                {
                    result.Add(new DeferredRegistryDiagnostic(
                        DeferredRegistryDiagnosticKind.InvalidEntityReplacement,
                        IsConfigLocation: false,
                        reg.FullTypeName,
                        $"Conflicting [ReplaceEntity] mappings for '{rep.StubSimpleName}': '{GeneratorConstants.StripGlobalPrefix(existing.OwnerFullTypeName)}' (on '{existing.Registry.SimpleName}') vs '{GeneratorConstants.StripGlobalPrefix(rep.OwnerFullTypeName)}' (on '{reg.SimpleName}')."));
                    continue;
                }

                localOwnerByStub[rep.StubFullTypeName] = (rep.OwnerFullTypeName, reg);
            }
        }

        if (localOwnerByStub.Count > 0)
        {
            var stubToOwner = new Dictionary<string, string>(localOwnerByStub.Count, StringComparer.Ordinal);
            foreach (var kv in localOwnerByStub)
            {
                stubToOwner[kv.Key] = kv.Value.OwnerFullTypeName;
            }

            var (_, cycles) = RoslynSymbolHelper.FindCyclicReplacementStubs(stubToOwner);
            foreach (var cycle in cycles)
            {
                var chain = string.Join(" -> ", cycle.Select(GeneratorConstants.StripGlobalPrefix)) +
                            " -> " + GeneratorConstants.StripGlobalPrefix(cycle[0]);
                var reportedRegistries = new HashSet<string>(StringComparer.Ordinal);
                foreach (var stub in cycle)
                {
                    if (localOwnerByStub.TryGetValue(stub, out var info) && reportedRegistries.Add(info.Registry.FullTypeName))
                    {
                        result.Add(new DeferredRegistryDiagnostic(
                            DeferredRegistryDiagnosticKind.InvalidEntityReplacement,
                            IsConfigLocation: false,
                            info.Registry.FullTypeName,
                            $"Cyclic [ReplaceEntity] mapping detected: {chain}."));
                    }
                }
            }
        }

        return new EquatableArray<DeferredRegistryDiagnostic>(result.ToImmutable());
    }

    private static Dictionary<string, Dictionary<string, bool>> BuildEntitiesByGroup(
        EquatableArray<EquatableArray<LocalDiscoveredEntity>> referencedEntries,
        EquatableArray<EntityGroupEntry> localDefault,
        EquatableArray<EntityGroupEntry> localGrouped,
        HashSet<string> activeGroups)
    {
        var map = new Dictionary<string, Dictionary<string, bool>>(activeGroups.Count, StringComparer.Ordinal);

        void AddLocal(EquatableArray<EntityGroupEntry> entries)
        {
            foreach (var entry in entries)
            {
                if (!activeGroups.Contains(entry.GroupFullName))
                {
                    continue;
                }

                if (!map.TryGetValue(entry.GroupFullName, out var dict))
                {
                    dict = new Dictionary<string, bool>(StringComparer.Ordinal);
                    map[entry.GroupFullName] = dict;
                }

                if (dict.TryGetValue(entry.EntityFullName, out var existing))
                {
                    dict[entry.EntityFullName] = existing && entry.IsReadOnly;
                }
                else
                {
                    dict[entry.EntityFullName] = entry.IsReadOnly;
                }
            }
        }

        AddLocal(localDefault);
        AddLocal(localGrouped);

        foreach (var asmEntries in referencedEntries)
        {
            foreach (var entry in asmEntries)
            {
                if (!activeGroups.Contains(entry.GroupFullName))
                {
                    continue;
                }

                if (!map.TryGetValue(entry.GroupFullName, out var dict))
                {
                    dict = new Dictionary<string, bool>(StringComparer.Ordinal);
                    map[entry.GroupFullName] = dict;
                }

                if (dict.TryGetValue(entry.FullTypeName, out var existing))
                {
                    dict[entry.FullTypeName] = existing && entry.MarkedReadOnly;
                }
                else
                {
                    dict[entry.FullTypeName] = entry.MarkedReadOnly;
                }
            }
        }

        return map;
    }

    private static void EmitRegistryPartial(SourceProductionContext spc, RegistryEmitModel reg)
    {
        var sb = new StringBuilder(Math.Max(256, reg.Entries.Length * 128));
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();

        var indent = string.Empty;
        if (!string.IsNullOrWhiteSpace(reg.Namespace))
        {
            sb.AppendLine($"namespace {reg.Namespace};");
            sb.AppendLine();
        }

        foreach (var outer in reg.ContainingTypeDeclarations)
        {
            sb.AppendLine($"{indent}{outer}");
            sb.AppendLine($"{indent}{{");
            indent += "    ";
        }

        sb.AppendLine($"{indent}partial class {reg.SimpleName}");
        sb.AppendLine($"{indent}{{");
        sb.AppendLine($"{indent}    void global::{GeneratorConstants.IEntityRegistryMetadataName}.Configure(");
        sb.AppendLine($"{indent}        global::{GeneratorConstants.IEntityRegistryBuilderMetadataName} registry)");
        sb.AppendLine($"{indent}    {{");

        foreach (var entry in reg.Entries)
        {
            var isReadOnlyLiteral = entry.IsReadOnly ? "true" : "false";
            if (entry.ConfigFullName is not null)
            {
                sb.AppendLine($"{indent}        registry.Map<{entry.EntityFullName}>(configClass: new {entry.ConfigFullName}(), isReadOnly: {isReadOnlyLiteral});");
            }
            else
            {
                sb.AppendLine($"{indent}        registry.Map<{entry.EntityFullName}>(isReadOnly: {isReadOnlyLiteral});");
            }
        }

        if (reg.HasPublicConfigure)
        {
            sb.AppendLine($"{indent}        Configure(registry);");
        }

        sb.AppendLine($"{indent}    }}");
        sb.AppendLine($"{indent}}}");

        for (var i = reg.ContainingTypeDeclarations.Length - 1; i >= 0; i--)
        {
            indent = indent.Substring(0, indent.Length - 4);
            sb.AppendLine($"{indent}}}");
        }

        spc.AddSource(reg.HintName, sb.ToString());
    }

    private static void EmitProjectAggregator(SourceProductionContext spc, AggregatorEmitModel model)
    {
        var sanitized = SharedRoslynHelpers.SanitizeAssemblyNameWithHash(model.AssemblyName);
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine($"namespace {GeneratorConstants.GeneratedNamespace};");
        sb.AppendLine();

        sb.AppendLine($"[global::{GeneratorConstants.EntityRegistryIndexAttributeMetadataName}(");
        for (var i = 0; i < model.ValidRegistryFullNames.Length; i++)
        {
            var suffix = i < model.ValidRegistryFullNames.Length - 1 ? "," : ")]";
            sb.AppendLine($"    typeof({model.ValidRegistryFullNames[i]}){suffix}");
        }

        sb.AppendLine($"public static class {GeneratorConstants.EntityRegistryIndexPrefix}{sanitized}");
        sb.AppendLine("{");
        sb.AppendLine("}");

        spc.AddSource("SharpPersistence.Migrator.EntityRegistryIndex.g.cs", sb.ToString());
    }

    private static void EmitRootExtension(SourceProductionContext spc, RootEmitModel model)
    {
        foreach (var message in model.DiagnosticMessages)
        {
            spc.ReportDiagnostic(Diagnostic.Create(
                GeneratorConstants.InvalidEntityReplacement,
                Location.None,
                message));
        }

        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine($"namespace {GeneratorConstants.GeneratedNamespace};");
        sb.AppendLine();
        sb.AppendLine("public static class GeneratedEntityRegistryExtensions");
        sb.AppendLine("{");
        sb.AppendLine("    public static global::SharpPersistence.Migrator.Configuration.DbMigratorOptionsBuilder AddGeneratedEntityRegistries(");
        sb.AppendLine("        this global::SharpPersistence.Migrator.Configuration.DbMigratorOptionsBuilder builder)");
        sb.AppendLine("    {");

        foreach (var regFullName in model.AllRegistryFullNames)
        {
            sb.AppendLine($"        builder.AddRegistry<{regFullName}>();");
        }

        if (model.Replacements.Length > 0)
        {
            sb.AppendLine("        builder.ReplaceEntityTypes(r =>");
            sb.AppendLine("        {");
            foreach (var rep in model.Replacements)
            {
                sb.AppendLine($"            r.Replace<{rep.StubFullTypeName}, {rep.OwnerFullTypeName}>();");
            }
            sb.AppendLine("        });");
        }

        sb.AppendLine("        return builder;");
        sb.AppendLine("    }");
        sb.AppendLine("}");

        spc.AddSource("SharpPersistence.Migrator.GeneratedEntityRegistries.g.cs", sb.ToString());
    }
}
