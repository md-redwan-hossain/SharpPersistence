namespace SharpPersistence.Migrator;

/// <summary>
/// Publicly exposed convention constants and default paths used by SharpPersistence.Migrator.
/// </summary>
public static class DbMigratorConsts
{
    /// <summary>
    /// Name of the migration history table created in the target database.
    /// </summary>
    public const string HistoryTableName = "__db_migrator_logs";

    /// <summary>
    /// Default base directory for migration artifacts relative to the project root.
    /// </summary>
    public const string BaseDirectory = "DbMigrator";

    /// <summary>
    /// Default subdirectory name for generated SQL migration scripts under <see cref="BaseDirectory"/>.
    /// </summary>
    public const string ScriptsDirectoryName = "Scripts";

    /// <summary>
    /// Default subdirectory name for schema snapshots under <see cref="BaseDirectory"/>.
    /// </summary>
    public const string SnapshotsDirectoryName = "Snapshots";

    /// <summary>
    /// File name of the primary migration execution runlist JSONC stored in the scripts directory.
    /// </summary>
    public const string RunlistFileName = "db-migrator-runlist.jsonc";

    /// <summary>
    /// File name of the optional user-maintained runlist overrides JSONC stored in the scripts directory
    /// (plain <c>.json</c> is also accepted).
    /// </summary>
    public const string RunlistOverridesFileName = "db-migrator-runlist.overrides.jsonc";

    /// <summary>
    /// File suffix for companion dev-time undo SQL scripts (e.g. <c>&lt;id&gt;_&lt;ts&gt;_&lt;name&gt;.undo.sql</c>).
    /// </summary>
    public const string UndoScriptSuffix = ".undo.sql";

    /// <summary>
    /// Subdirectory name under <see cref="SnapshotsDirectoryName"/> storing per-script undo snapshot patches.
    /// </summary>
    public const string UndoSnapshotsDirectoryName = "_undo";

    /// <summary>
    /// Lock and crash-recovery file name stored under <see cref="BaseDirectory"/> during an undo operation.
    /// </summary>
    public const string UndoLockFileName = ".undo.lock";

    /// <summary>
    /// Default relative path to the generated SQL migration scripts directory (<c>DbMigrator/Scripts</c>).
    /// </summary>
    public static readonly string ScriptsDirectory = Path.Combine(BaseDirectory, ScriptsDirectoryName);

    /// <summary>
    /// Default relative path to the schema snapshots directory (<c>DbMigrator/Snapshots</c>).
    /// </summary>
    public static readonly string SnapshotsDirectory = Path.Combine(BaseDirectory, SnapshotsDirectoryName);
}
