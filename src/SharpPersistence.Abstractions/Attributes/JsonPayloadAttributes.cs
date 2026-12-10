using System.ComponentModel;

namespace SharpPersistence.Abstractions.Attributes;

/// <summary>
/// Marks a type for compile-time JSON payload discovery.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false, AllowMultiple = false)]
public sealed class JsonPayloadAttribute : Attribute;

/// <summary>
/// Registers an external or BCL type for compile-time JSON payload discovery.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class RegisterJsonPayloadAttribute<T> : Attribute;

/// <summary>
/// Generates a <c>public static void BindAll()</c> method on a <c>static partial</c> class
/// that invokes its <c>private static void Bind&lt;T&gt;()</c> method for every discovered JSON payload type.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class GenerateJsonPayloadBindingsAttribute : Attribute;

/// <summary>
/// Generates a <c>public static void BindAll(TContext context)</c> method on a <c>static partial</c> class
/// that invokes its <c>private static void Bind&lt;T&gt;(TContext context)</c> method for every discovered JSON payload type.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class GenerateJsonPayloadBindingsAttribute<TContext> : Attribute;

/// <summary>
/// Disables compile-time JSON payload discovery and index generation in this assembly.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = false)]
public sealed class DisableJsonPayloadDiscoveryAttribute : Attribute;

/// <summary>
/// Records discovered JSON payload types on a compiler-generated index class.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class JsonPayloadIndexAttribute(params Type[] payloadTypes) : Attribute
{
    public Type[] PayloadTypes { get; } = payloadTypes;
}
