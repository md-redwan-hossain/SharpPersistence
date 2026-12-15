using SharpPersistence.Enums;

namespace SharpPersistence.Migrator.Models;

internal enum DoctorSeverity
{
    Pass = 0,
    Info = 1,
    Warning = 2,
    Error = 3
}

internal sealed record DoctorCheckItem(
    DoctorSeverity Severity,
    string Message,
    string? Hint = null,
    string? EntityName = null,
    string? RegistryName = null,
    string? TableName = null,
    string? ColumnName = null,
    string? Expected = null,
    string? Actual = null,
    string? PropertyName = null,
    string? ScriptName = null,
    string? ScriptId = null);

internal sealed record DoctorRegistryReport(
    string RegistryName,
    int EntityCount,
    int ExcludedEntityCount,
    int ColumnCount,
    int ForeignKeyCount,
    int ConstraintCount,
    IReadOnlyList<DoctorCheckItem> Items)
{
    public bool HasErrors => Items.Any(i => i.Severity == DoctorSeverity.Error);
    public bool HasWarnings => Items.Any(i => i.Severity == DoctorSeverity.Warning);
}

internal sealed record InvalidRoutineErrorDetail(
    int Sequence,
    int Line,
    int Position,
    string Text);

internal sealed record InvalidRoutineItem(
    string Owner,
    string ObjectType,
    string ObjectName,
    bool IsUnqualifiedOwner,
    IReadOnlyList<InvalidRoutineErrorDetail> Errors,
    bool HasMoreErrors,
    string CompileHint)
{
    public bool HasCompileErrors => Errors.Count > 0;
}

internal sealed record InvalidRoutineSummary(
    int TotalCount,
    IReadOnlyDictionary<string, int> CountsByType,
    IReadOnlyList<string> ScannedSchemas)
{
    public static readonly InvalidRoutineSummary Empty = new(
        0,
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
        []);
}

internal sealed record InvalidRoutineQuery(
    int Offset = 0,
    int Limit = 50,
    string? ObjectType = null,
    string? Search = null,
    string? Schema = null);

internal sealed record InvalidRoutinePage(
    int TotalCount,
    int FilteredCount,
    int Offset,
    int Limit,
    IReadOnlyDictionary<string, int> CountsByType,
    IReadOnlyList<string> ScannedSchemas,
    IReadOnlyList<InvalidRoutineItem> Items)
{
    public static readonly InvalidRoutinePage Empty = new(
        0,
        0,
        0,
        50,
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
        [],
        []);
}

internal sealed record DoctorReport(
    SqlDialect Dialect,
    bool CheckedDatabase,
    IReadOnlyList<DoctorCheckItem> WiringChecks,
    IReadOnlyList<DoctorRegistryReport> RegistryReports,
    IReadOnlyList<DoctorCheckItem> CrossRegistryChecks,
    IReadOnlyList<DoctorCheckItem> MigrationCoverageChecks,
    IReadOnlyList<DoctorCheckItem> DatabaseChecks,
    InvalidRoutineSummary? InvalidRoutines = null)
{
    private IEnumerable<DoctorCheckItem> AllItems =>
        WiringChecks
            .Concat(RegistryReports.SelectMany(r => r.Items))
            .Concat(CrossRegistryChecks)
            .Concat(MigrationCoverageChecks)
            .Concat(DatabaseChecks);

    public int PassedCount => AllItems.Count(i => i.Severity == DoctorSeverity.Pass);
    public int InfoCount => AllItems.Count(i => i.Severity == DoctorSeverity.Info);
    public int WarningCount => AllItems.Count(i => i.Severity == DoctorSeverity.Warning);
    public int ErrorCount => AllItems.Count(i => i.Severity == DoctorSeverity.Error);
    public bool HasErrors => ErrorCount > 0;
}
