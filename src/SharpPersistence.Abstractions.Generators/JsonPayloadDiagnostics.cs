using Microsoft.CodeAnalysis;
using SharpPersistence.Abstractions.Generators.Constants;

namespace SharpPersistence.Abstractions.Generators;

internal static class JsonPayloadDiagnostics
{
    public static readonly DiagnosticDescriptor InvalidJsonPayloadType = new(
        id: JsonPayloadDiagnosticIds.InvalidJsonPayloadType,
        title: "Invalid JSON payload type",
        messageFormat: "Type '{0}' marked with [JsonPayload] or [RegisterJsonPayload<T>] must be a public, non-abstract, closed concrete type",
        category: JsonPayloadKnownNames.DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor InvalidBinderClass = new(
        id: JsonPayloadDiagnosticIds.InvalidBinderClass,
        title: "Invalid JSON payload binder class",
        messageFormat: "Type '{0}' marked with [GenerateJsonPayloadBindings] must be a non-generic static partial class",
        category: JsonPayloadKnownNames.DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor MissingOrInvalidBindMethod = new(
        id: JsonPayloadDiagnosticIds.MissingOrInvalidBindMethod,
        title: "Missing or invalid Bind<T> method",
        messageFormat: "Type '{0}' marked with [GenerateJsonPayloadBindings] must declare a static void {1} method without incompatible type constraints",
        category: JsonPayloadKnownNames.DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);
}
