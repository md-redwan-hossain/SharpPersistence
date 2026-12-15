namespace SharpPersistence.Migrator.Models;

internal sealed record UndoMigrationPlanItem(
    Guid ScriptId,
    string RegistryName,
    string ScriptName,
    string SqlPath,
    string UndoSqlPath,
    string PatchPath,
    string SnapshotName,
    bool IsAppliedInDatabase,
    string UndoSql,
    IReadOnlyList<string> Warnings);

internal sealed record UndoMigrationPlan(
    string RegistryName,
    bool IsResume,
    IReadOnlyList<UndoMigrationPlanItem> Items);

public sealed record UndoMigrationResult(
    string RegistryName,
    IReadOnlyList<string> UndoneScripts,
    IReadOnlyList<string> Warnings);

internal sealed class UndoSnapshotPatch
{
    public string ScriptId { get; set; } = string.Empty;
    public string SnapshotName { get; set; } = string.Empty;
    public bool SnapshotExistedBefore { get; set; }
    public string? RenamedFromSnapshot { get; set; }
    public string GeneratedUpChecksum { get; set; } = string.Empty;
    public string? PostSnapshotChecksum { get; set; }
    public string? PairedDeferredScriptId { get; set; }
    public string? PreviousLastScriptId { get; set; }

    public List<string>? RemoveTables { get; set; }
    public List<TableSchema>? RestoreTables { get; set; }
    public List<string>? RemoveSequences { get; set; }
    public List<SequenceSchema>? RestoreSequences { get; set; }
    public List<string>? RemoveEnums { get; set; }
    public List<PostgresEnumSchema>? RestoreEnums { get; set; }
    public List<string>? RemoveExtensions { get; set; }
    public List<PostgresExtensionSchema>? RestoreExtensions { get; set; }
}

internal enum UndoLockStage
{
    DbPending,
    DbCommitted,
    SnapshotRestored,
    RunlistUpdated
}

internal sealed class UndoLockState
{
    public string ScriptId { get; set; } = string.Empty;
    public string Registry { get; set; } = string.Empty;
    public UndoLockStage Stage { get; set; } = UndoLockStage.DbPending;
    public string SqlPath { get; set; } = string.Empty;
    public string UndoSqlPath { get; set; } = string.Empty;
    public string PatchPath { get; set; } = string.Empty;
    public int ProcessId { get; set; }
    public DateTimeOffset StartedAtUtc { get; set; }
    public string? ExpectedRestoredSnapshotChecksum { get; set; }
    public bool ExpectedRestoredSnapshotDeleted { get; set; }
    public List<UndoQueuedStep>? RemainingSteps { get; set; }
}

internal sealed class UndoQueuedStep
{
    public string ScriptId { get; set; } = string.Empty;
    public string Registry { get; set; } = string.Empty;
    public string SqlPath { get; set; } = string.Empty;
    public string UndoSqlPath { get; set; } = string.Empty;
    public string PatchPath { get; set; } = string.Empty;
}
