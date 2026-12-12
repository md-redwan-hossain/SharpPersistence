namespace SharpPersistence.Abstractions.Attributes;

/// <summary>
/// Excludes an EF Core <c>IEntityTypeConfiguration&lt;T&gt;</c> class from assembly scanning when using
/// <c>ModelBuilderExtensions.ApplyScannedConfigurationsFromAssembly</c> or
/// <c>ModelBuilderExtensions.ApplyScannedConfigurationsFromAssemblies</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class HideFromDbContextAssemblyScanAttribute : Attribute;
