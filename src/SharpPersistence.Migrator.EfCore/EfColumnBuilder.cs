using SharpPersistence.Migrator.Builders;

namespace SharpPersistence.Migrator.EfCore;

/// <summary>
/// Configures EF Core runtime-only column options that do not affect SQL DDL or migration snapshots.
/// </summary>
public readonly struct EfColumnBuilder
{
    private readonly ColumnDefinition? _definition;

    internal EfColumnBuilder(ColumnDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        _definition = definition;
    }

    /// <summary>
    /// Configures the property as an EF Core optimistic concurrency token.
    /// </summary>
    public EfColumnBuilder IsConcurrencyToken(bool concurrencyToken = true)
    {
        GetDefinition().IsConcurrencyToken = concurrencyToken;
        return this;
    }

    /// <summary>
    /// Configures the EF Core sentinel value that indicates the property is unset on insert
    /// so the database default or store-generated value is used.
    /// </summary>
    public EfColumnBuilder HasSentinel(object? value)
    {
        var definition = GetDefinition();
        definition.HasSentinel = true;
        definition.SentinelValue = value;
        return this;
    }

    private ColumnDefinition GetDefinition() =>
        _definition ?? throw new InvalidOperationException(
            $"Cannot configure an uninitialized {nameof(EfColumnBuilder)}. Access it through ColumnBuilder.Ef.");
}
