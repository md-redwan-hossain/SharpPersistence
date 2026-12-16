namespace SharpPersistence.Migrator.Models;

public enum DataPreflightCheckKind
{
    AddNotNullColumnWithoutDefault,
    SetColumnNotNull,
    ShrinkColumnLength,
    NarrowNumericType,
    AddUniqueConstraint
}

public sealed class DataPreflightCheck
{
    public required DataPreflightCheckKind Kind { get; init; }
    public required string ScriptName { get; init; }
    public required int StatementNumber { get; init; }
    public required string? Schema { get; init; }
    public required string TableName { get; init; }
    public required IReadOnlyList<string> ColumnNames { get; init; }
    public required int? TargetMaxLength { get; init; }
    public required bool TargetLengthIsBytes { get; init; }
    public required decimal? TargetMinValue { get; init; }
    public required decimal? TargetMaxValue { get; init; }
    public required decimal? TargetAbsExclusiveLimit { get; init; }
    public required string TargetTypeLabel { get; init; }
    public required bool HasPriorDataModificationOnTable { get; init; }

    public string FormatTarget()
    {
        var qualifiedTable = string.IsNullOrWhiteSpace(Schema)
            ? TableName
            : $"{Schema}.{TableName}";
        return ColumnNames.Count switch
        {
            0 => qualifiedTable,
            1 => $"{qualifiedTable}.{ColumnNames[0]}",
            _ => $"{qualifiedTable}({string.Join(", ", ColumnNames)})"
        };
    }
}
