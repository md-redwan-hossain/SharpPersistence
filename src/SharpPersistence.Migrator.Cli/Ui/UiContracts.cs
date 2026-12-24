namespace SharpPersistence.Migrator.Cli.Ui;

internal sealed record UiOverviewDto(
    string ProjectName,
    string StartupProjectPath,
    string Dialect,
    int TotalEntities,
    int RunlistScriptCount,
    string? RunlistError,
    IReadOnlyList<UiRegistrySummaryDto> Registries,
    IReadOnlyList<UiPostgresEnumDto> PostgresEnums,
    IReadOnlyList<UiSequenceDto> Sequences,
    string? ScanError = null);

internal sealed record UiRegistrySummaryDto(
    string Name,
    IReadOnlyList<UiTableSummaryDto> Tables,
    int TotalTableCount = 0,
    int RegularTableCount = 0,
    int ReadOnlyTableCount = 0,
    bool TablesLoaded = true);

internal sealed record UiTableSummaryDto(
    string RegistryName,
    string EntityName,
    string ShortEntityName,
    string TableName,
    string? Schema,
    string QualifiedName,
    bool ExcludeFromMigrations,
    int ColumnCount,
    int ForeignKeyCount,
    int IndexCount);

internal sealed record UiTableDetailDto(
    string RegistryName,
    string EntityName,
    string ShortEntityName,
    string TableName,
    string? Schema,
    string QualifiedName,
    string? Comment,
    bool ExcludeFromMigrations,
    bool IsUnlogged,
    string? Tablespace,
    IReadOnlyDictionary<string, string>? StorageParameters,
    UiPrimaryKeyDto? PrimaryKey,
    IReadOnlyList<UiColumnDto> Columns,
    IReadOnlyList<UiForeignKeyDto> ForeignKeys,
    IReadOnlyList<UiIndexDto> Indexes,
    IReadOnlyList<UiCheckConstraintDto> CheckConstraints,
    IReadOnlyList<UiExclusionConstraintDto> ExclusionConstraints);

internal sealed record UiErdDto(
    string? RegistryFilter,
    IReadOnlyList<UiErdNodeDto> Nodes,
    IReadOnlyList<UiErdEdgeDto> Edges,
    int? TotalMatchingNodes = null);

internal sealed record UiErdNodeDto(
    string Key,
    string RegistryName,
    string EntityName,
    string ShortEntityName,
    string QualifiedName,
    bool ExcludeFromMigrations,
    int TotalColumns,
    IReadOnlyList<UiErdColumnDto> Columns);

internal sealed record UiErdColumnDto(
    string ColumnName,
    string PropertyName,
    string SqlType,
    bool IsPrimaryKey,
    bool IsForeignKey,
    bool IsNullable);

internal sealed record UiErdEdgeDto(
    string Id,
    string FromKey,
    string ToKey,
    string Name,
    string OnDelete);

internal sealed record UiPrimaryKeyDto(
    string Name,
    IReadOnlyList<string> Columns);

internal sealed record UiColumnDto(
    string ColumnName,
    string PropertyName,
    string ClrTypeName,
    string SqlType,
    bool IsNullable,
    bool IsPrimaryKey,
    bool IsForeignKey,
    bool IsIdentity,
    bool IsOwnedColumn,
    bool IsConcurrencyToken,
    bool IsRowVersion,
    bool IsSystemColumn,
    int? MaxLength,
    int? Precision,
    int? Scale,
    string? DefaultValueSql,
    string? ComputedColumnSql,
    bool IsComputedStored,
    string? Comment);

internal sealed record UiForeignKeyDto(
    string Name,
    IReadOnlyList<string> DependentColumns,
    IReadOnlyList<string> DependentProperties,
    string PrincipalEntityName,
    string? PrincipalSchema,
    string PrincipalTable,
    string PrincipalQualifiedName,
    IReadOnlyList<string> PrincipalColumns,
    IReadOnlyList<string> PrincipalProperties,
    string OnDelete,
    bool IsCircular);

internal sealed record UiIndexDto(
    string Name,
    IReadOnlyList<string> Columns,
    IReadOnlyList<string> Properties,
    IReadOnlyList<bool>? IsDescending,
    bool IsUnique,
    string? FilterSql,
    IReadOnlyList<string>? IncludedColumns,
    IReadOnlyList<string>? IncludedProperties,
    IReadOnlyDictionary<string, string>? OperatorsByColumn,
    string? Method,
    string? Tablespace,
    IReadOnlyDictionary<string, string>? StorageParameters);

internal sealed record UiCheckConstraintDto(
    string Name,
    string Sql);

internal sealed record UiExclusionConstraintDto(
    string Name,
    string Method,
    IReadOnlyList<string> Elements,
    string? FilterSql);

internal sealed record UiPostgresEnumDto(
    string Name,
    string? Schema,
    IReadOnlyList<string> Labels);

internal sealed record UiSequenceDto(
    string Name,
    string? Schema,
    string ClrTypeName,
    long StartValue,
    int IncrementBy,
    long? MinValue,
    long? MaxValue,
    bool IsCyclic);

internal sealed record UiRunlistDto(
    string? Error,
    IReadOnlyList<UiRunlistScriptDto> Scripts,
    int TotalCount = 0,
    int FilteredCount = 0,
    int Offset = 0,
    int Limit = 0,
    IReadOnlyDictionary<string, int>? RegistryCounts = null);

internal sealed record UiRunlistScriptDto(
    int Order,
    string Id,
    string RegistryName,
    string ScriptName,
    bool IsOverridden,
    bool HasUndoSql = false);

internal sealed record UiMigrationStatusDto(
    int AppliedCount,
    int PendingCount,
    int ChecksumMismatchCount,
    IReadOnlyList<UiMigrationScriptStatusDto> Scripts,
    int TotalCount = 0,
    int FilteredCount = 0,
    int Offset = 0,
    int Limit = 0,
    IReadOnlyDictionary<string, int>? RegistryCounts = null);

internal sealed record UiMigrationScriptStatusDto(
    string Id,
    string RegistryName,
    string ScriptName,
    bool IsApplied,
    bool HasChecksumMismatch,
    DateTimeOffset? AppliedAt,
    int Order = 0,
    bool IsOverridden = false,
    bool HasUndoSql = false,
    string? StoredChecksumSha256 = null,
    string? CurrentChecksumSha256 = null,
    string? UpdateChecksumSql = null);

internal sealed record UiInvalidRoutineSummaryDto(
    int TotalCount,
    IReadOnlyDictionary<string, int> CountsByType,
    IReadOnlyList<string> ScannedSchemas);

internal sealed record UiInvalidRoutineErrorDto(
    int Sequence,
    int Line,
    int Position,
    string Text);

internal sealed record UiInvalidRoutineItemDto(
    string Owner,
    string ObjectType,
    string ObjectName,
    bool IsUnqualifiedOwner,
    bool HasCompileErrors,
    IReadOnlyList<UiInvalidRoutineErrorDto> Errors,
    bool HasMoreErrors,
    string CompileHint);

internal sealed record UiInvalidRoutinePageDto(
    int TotalCount,
    int FilteredCount,
    int Offset,
    int Limit,
    IReadOnlyDictionary<string, int> CountsByType,
    IReadOnlyList<string> ScannedSchemas,
    IReadOnlyList<UiInvalidRoutineItemDto> Items,
    string? Error = null);

internal sealed record UiDoctorDto(
    bool CheckedDatabase,
    int PassedCount,
    int InfoCount,
    int WarningCount,
    int ErrorCount,
    IReadOnlyList<UiDoctorItemDto> WiringChecks,
    IReadOnlyList<UiDoctorRegistryDto> RegistryReports,
    IReadOnlyList<UiDoctorItemDto> CrossRegistryChecks,
    IReadOnlyList<UiDoctorItemDto> MigrationCoverageChecks,
    IReadOnlyList<UiDoctorItemDto> DatabaseChecks,
    UiInvalidRoutineSummaryDto? InvalidRoutines = null);

internal sealed record UiDoctorRegistryDto(
    string RegistryName,
    int EntityCount,
    int ExcludedEntityCount,
    int ColumnCount,
    int ForeignKeyCount,
    int ConstraintCount,
    IReadOnlyList<UiDoctorItemDto> Items,
    int ErrorCount = 0,
    int WarningCount = 0,
    int InfoCount = 0,
    int TotalIssueCount = 0,
    int InvalidEntityCount = 0,
    int InvalidColumnCount = 0,
    int InvalidFkCount = 0,
    int InvalidConstraintCount = 0);

internal sealed record UiDoctorItemDto(
    string Severity,
    string Message,
    string? Hint,
    string? EntityName,
    string? RegistryName = null,
    string? TableName = null,
    string? ColumnName = null,
    string? Expected = null,
    string? Actual = null,
    string? PropertyName = null,
    string? ScriptName = null,
    string? ScriptId = null);

internal sealed record UiDependenciesDto(
    IReadOnlyList<UiDependencyNodeDto> Nodes,
    IReadOnlyList<UiDependencyEdgeDto> Edges,
    IReadOnlyList<UiEntityTypeReplacementDto> EntityTypeReplacements);

internal sealed record UiDependencyNodeDto(
    int Order,
    string RegistryName,
    int EntityCount,
    int ExcludedCount,
    IReadOnlyList<string> Schemas,
    int IncomingCount,
    int OutgoingCount);

internal sealed record UiDependencyEdgeDto(
    string Id,
    string FromRegistry,
    string ToRegistry,
    IReadOnlyList<UiDependencyFkDto> ForeignKeys);

internal sealed record UiDependencyFkDto(
    string ConstraintName,
    string FromEntity,
    string FromTable,
    IReadOnlyList<string> FromColumns,
    IReadOnlyList<string> FromProperties,
    string ToEntity,
    string ToTable,
    IReadOnlyList<string> ToColumns,
    IReadOnlyList<string> ToProperties,
    string OnDelete,
    bool IsCircular);

internal sealed record UiEntityTypeReplacementDto(
    string SourceEntity,
    string ShortSourceEntity,
    string TargetEntity,
    string ShortTargetEntity,
    string? TargetRegistry,
    string? TargetTable);

internal sealed record UiDryRunDto(
    int ChangedRegistryCount,
    int AddCount,
    int AlterCount,
    int DropCount,
    IReadOnlyList<UiDryRunRegistryDto> Registries);

internal sealed record UiDryRunRegistryDto(
    string RegistryName,
    bool HasChanges,
    bool HasDestructiveChanges,
    int AddCount,
    int AlterCount,
    int DropCount,
    IReadOnlyList<UiDryRunOperationDto> Operations,
    string SqlScript,
    string DeferredSqlScript,
    int TotalOperationCount = 0,
    int FilteredOperationCount = 0,
    int Offset = 0,
    int Limit = 0,
    bool SqlTruncated = false);

internal sealed record UiDryRunOperationDto(
    string Kind,
    string ObjectType,
    string Target,
    string Summary);

internal sealed record UiSearchResponseDto(
    string Query,
    IReadOnlyList<UiSearchHitDto> Hits);

internal sealed record UiSearchHitDto(
    string Kind,
    string Name,
    string Detail,
    string RegistryName,
    string EntityName,
    string ShortEntityName,
    string QualifiedName);


internal sealed record UiDdlStatementDto(
    int Index,
    string Action,
    string ObjectType,
    string? Schema,
    string? TableName,
    string ObjectName,
    string Target,
    string Sql,
    string? NewName = null);

internal sealed record UiScriptDdlsDto(
    string ScriptId,
    IReadOnlyList<UiDdlStatementDto> Statements,
    int TotalCount = 0,
    int FilteredCount = 0,
    int Offset = 0,
    int Limit = 0);

internal sealed record UiDdlCheckRequestDto(
    string Action,
    string ObjectType,
    string? Schema,
    string? TableName,
    string ObjectName,
    string Target);

internal sealed record UiDdlCheckResultDto(
    int? Index,
    string Target,
    bool Passed,
    bool ExistsInDb,
    string Detail,
    string? Error);

internal sealed record UiScriptLiveCheckDto(
    string ScriptId,
    bool Connected,
    bool? IsAppliedInHistory,
    long ElapsedMs,
    string? Error,
    IReadOnlyList<UiDdlCheckResultDto> Results);

internal sealed record UiRepairFileItemDto(
    string FileName,
    long SizeBytes,
    string ModifiedUtc);

internal sealed record UiRepairFilesDto(
    IReadOnlyList<UiRepairFileItemDto> Files);

internal sealed record UiRepairMissingObjectDto(
    string ScriptId,
    string RegistryName,
    string ScriptName,
    string DisplayMigrationName,
    string TimestampUtc,
    string ObjectType,
    string Target,
    string Sql);

internal sealed record UiRepairRegistryDto(
    string RegistryName,
    IReadOnlyList<UiRepairMissingObjectDto> MissingObjects,
    string RepairSql);

internal sealed record UiRepairScanDto(
    bool Connected,
    int AppliedScriptsScanned,
    int PendingScriptsCount,
    int SurvivingObjectsChecked,
    long ElapsedMs,
    string? Error,
    IReadOnlyList<string> InSyncRegistries,
    IReadOnlyList<UiRepairRegistryDto> RegistriesWithMissing,
    string CombinedRepairSql,
    int Offset = 0,
    int Limit = 50,
    int TotalMissingCount = 0,
    int FilteredMissingCount = 0,
    IReadOnlyDictionary<string, int>? MissingCountsByRegistry = null);

internal sealed record UiLiveDiffItemDto(
    string Category,
    string Severity,
    string Kind,
    string? Target,
    string? Expected,
    string? Actual,
    string Message);

internal sealed record UiTableLiveDiffDto(
    string RegistryName,
    string EntityName,
    string QualifiedName,
    bool ExcludeFromMigrations,
    bool Connected,
    bool TableExists,
    long ElapsedMs,
    string? Error,
    IReadOnlyList<UiLiveDiffItemDto> Items);

internal sealed record UiAdaptColumnMismatchDto(
    string PropertyName,
    string ColumnName,
    string CSharpSqlType,
    bool CSharpIsNullable,
    string LiveSqlType,
    bool LiveIsNullable,
    bool IsTypeMismatch,
    bool IsNullabilityMismatch,
    string ConfigSnippet);

internal sealed record UiAdaptUnmappedColumnDto(
    string ColumnName,
    string SuggestedPropertyName,
    string LiveSqlType,
    bool LiveIsNullable,
    string PropertySnippet,
    string? ConfigSnippet);

internal sealed record UiAdaptConstraintSuggestionDto(
    string Kind,
    string Name,
    string Summary,
    string? ConfigSnippet,
    string? Note);

internal sealed record UiAdaptTableDto(
    string RegistryName,
    string EntityName,
    string Schema,
    string TableName,
    string QualifiedName,
    bool IsAligned,
    IReadOnlyList<UiAdaptColumnMismatchDto> ColumnMismatches,
    IReadOnlyList<UiAdaptUnmappedColumnDto> UnmappedColumns,
    IReadOnlyList<UiAdaptConstraintSuggestionDto> ConstraintSuggestions);

internal sealed record UiAdaptOtherSchemaTablesDto(
    string Schema,
    IReadOnlyList<string> TableNames);

internal sealed record UiAdaptReportDto(
    bool Connected,
    string Dialect,
    long ElapsedMs,
    string? Error,
    IReadOnlyList<UiAdaptTableDto> Tables,
    IReadOnlyList<UiAdaptOtherSchemaTablesDto> OtherTablesBySchema,
    int Offset = 0,
    int Limit = 50,
    int TotalTables = 0,
    int FilteredTables = 0,
    int NeedsAlignmentCount = 0,
    int AlignedCount = 0,
    int TotalOtherTables = 0,
    int FilteredOtherTables = 0,
    IReadOnlyDictionary<string, int>? IssueTypeCounts = null);

internal sealed record UiDoctorColumnGroupDto(
    string ColumnName,
    string? PropertyName,
    IReadOnlyList<UiDoctorItemDto> Items);

internal sealed record UiDoctorEntityGroupDto(
    string EntityKey,
    string? TableName,
    IReadOnlyList<UiDoctorItemDto> TableItems,
    IReadOnlyList<UiDoctorColumnGroupDto> Columns,
    int TotalCount,
    bool HasError,
    bool HasWarning);

internal sealed record UiDoctorIssuesPageDto(
    string RegistryName,
    int Offset,
    int Limit,
    int TotalEntityGroups,
    int FilteredEntityGroups,
    int TotalIssueCount,
    IReadOnlyDictionary<string, int> SeverityCounts,
    IReadOnlyDictionary<string, int> IssueTypeCounts,
    IReadOnlyDictionary<string, int> LocationCounts,
    IReadOnlyList<UiDoctorItemDto> UngroupedItems,
    IReadOnlyList<UiDoctorEntityGroupDto> EntityGroups);

internal sealed record UiAdaptOtherTableColumnDto(
    string Name,
    string SqlType,
    bool IsNullable,
    bool IsPrimaryKey);

internal sealed record UiAdaptOtherTableForeignKeyDto(
    string Name,
    IReadOnlyList<string> Columns,
    string PrincipalSchema,
    string PrincipalTable,
    IReadOnlyList<string> PrincipalColumns,
    string OnDelete,
    bool IsValidated);

internal sealed record UiAdaptOtherTableIndexDto(
    string Name,
    IReadOnlyList<string> Columns,
    bool IsUnique,
    bool HasExpressionKey);

internal sealed record UiAdaptOtherTableCheckDto(
    string Name,
    bool IsValidated);

internal sealed record UiAdaptOtherTableInspectionDto(
    bool Connected,
    bool Found,
    string Schema,
    string TableName,
    long ElapsedMs,
    string? Error,
    IReadOnlyList<UiAdaptOtherTableColumnDto> Columns,
    IReadOnlyList<UiAdaptOtherTableForeignKeyDto> ForeignKeys,
    IReadOnlyList<UiAdaptOtherTableIndexDto> Indexes,
    IReadOnlyList<UiAdaptOtherTableCheckDto> CheckConstraints);

internal sealed record UiSqlIdempotentRequestDto
{
    public required string Sql { get; init; }
    public string? Dialect { get; init; }
}

internal sealed record UiSqlIdempotentStatementDto
{
    public required int Index { get; init; }
    public required string Action { get; init; }
    public required string ObjectType { get; init; }
    public required string Target { get; init; }
    public required string Status { get; init; }
    public required string? Reason { get; init; }
}

internal sealed record UiSqlIdempotentResponseDto
{
    public required string Dialect { get; init; }
    public required string OutputSql { get; init; }
    public required IReadOnlyList<UiSqlIdempotentStatementDto> Statements { get; init; }
    public required IReadOnlyList<string> Warnings { get; init; }
    public required int ConvertedCount { get; init; }
    public required int AlreadyIdempotentCount { get; init; }
    public required int ManualReviewCount { get; init; }
}
