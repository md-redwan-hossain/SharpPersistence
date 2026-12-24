namespace EntityWarden;

/// <summary>
/// Options controlling <see cref="IDbMigrator.MigrateAsync"/> execution.
/// </summary>
public sealed class MigrateOptions
{
    public bool DryRun { get; set; }

    public bool SkipPermissionCheck { get; set; }

    public bool SkipDataCheck { get; set; }

    public int? Steps { get; set; }

    public Guid? ToScriptId { get; set; }
}

/// <summary>
/// Options controlling <see cref="IDbMigrator.UndoAsync"/> execution.
/// </summary>
public sealed class UndoOptions
{
    public string? RegistryName { get; set; }

    public int? Steps { get; set; }

    public Guid? ToScriptId { get; set; }

    public bool DryRun { get; set; }

    public bool Resume { get; set; }

    public bool Offline { get; set; }
}
