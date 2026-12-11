namespace SharpPersistence.Migrator.Models;

internal sealed record AdaptationReport(
    string Dialect,
    IReadOnlyList<AdaptedTableReport> Tables,
    IReadOnlyList<OtherSchemaTables> OtherTablesBySchema);

internal sealed record AdaptedTableReport(
    string RegistryName,
    string EntityName,
    string Schema,
    string TableName,
    string QualifiedName,
    IReadOnlyList<AdaptedColumnMismatch> ColumnMismatches,
    IReadOnlyList<AdaptedUnmappedColumn> UnmappedColumns,
    IReadOnlyList<AdaptedConstraintSuggestion> ConstraintSuggestions,
    string? LiveTableName = null,
    bool IsTableNameCaseMismatch = false)
{
    public bool IsAligned =>
        !IsTableNameCaseMismatch &&
        ColumnMismatches.Count == 0 &&
        UnmappedColumns.Count == 0 &&
        ConstraintSuggestions.Count == 0;
}

internal sealed record AdaptedColumnMismatch(
    string PropertyName,
    string ColumnName,
    string CSharpSqlType,
    bool CSharpIsNullable,
    string LiveSqlType,
    bool LiveIsNullable,
    bool IsTypeMismatch,
    bool IsNullabilityMismatch,
    string ConfigSnippet,
    string? LiveColumnName = null,
    bool IsNameCaseMismatch = false);

internal sealed record AdaptedUnmappedColumn(
    string ColumnName,
    string SuggestedPropertyName,
    string LiveSqlType,
    bool LiveIsNullable,
    string PropertySnippet,
    string? ConfigSnippet);

internal sealed record AdaptedConstraintSuggestion(
    string Kind,
    string Name,
    string Summary,
    string? ConfigSnippet,
    string? Note);

internal sealed record OtherSchemaTables(
    string Schema,
    IReadOnlyList<string> TableNames);

internal sealed record OtherTableInspection(
    string Schema,
    string TableName,
    IReadOnlyList<OtherTableColumn> Columns,
    IReadOnlyList<OtherTableForeignKey> ForeignKeys,
    IReadOnlyList<OtherTableIndex> Indexes,
    IReadOnlyList<OtherTableCheckConstraint> CheckConstraints);

internal sealed record OtherTableColumn(
    string Name,
    string SqlType,
    bool IsNullable,
    bool IsPrimaryKey);

internal sealed record OtherTableForeignKey(
    string Name,
    IReadOnlyList<string> Columns,
    string PrincipalSchema,
    string PrincipalTable,
    IReadOnlyList<string> PrincipalColumns,
    string OnDelete,
    bool IsValidated);

internal sealed record OtherTableIndex(
    string Name,
    IReadOnlyList<string> Columns,
    bool IsUnique,
    bool HasExpressionKey);

internal sealed record OtherTableCheckConstraint(
    string Name,
    bool IsValidated);
