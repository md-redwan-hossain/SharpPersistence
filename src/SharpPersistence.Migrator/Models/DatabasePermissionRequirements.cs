namespace SharpPersistence.Migrator.Models;

internal readonly record struct QualifiedObjectName(string? Schema, string Name);

internal readonly record struct ForeignKeyReferenceRequirement(
    string? DependentSchema,
    string? PrincipalSchema,
    string PrincipalTable,
    string? ConstraintName);

internal readonly record struct ObjectGrantRequirement(
    string? ObjectSchema,
    string ObjectName,
    string Grantee,
    string Privilege);

internal sealed class DatabasePermissionRequirements
{
    public HashSet<string> SchemasToCreate { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> SchemasTouched { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> TableCreateSchemas { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<QualifiedObjectName> TableAlters { get; } = [];
    public HashSet<QualifiedObjectName> TableDrops { get; } = [];

    public HashSet<string> SequenceCreateSchemas { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> SequenceAlterSchemas { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> SequenceDropSchemas { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<QualifiedObjectName> IndexCreateTables { get; } = [];
    public HashSet<string> IndexDropSchemas { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> TypeSchemas { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> TypeCreateSchemas { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> TypeAlterSchemas { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> TypeDropSchemas { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> ViewCreateSchemas { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> ViewDropSchemas { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> ProcedureCreateSchemas { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> ProcedureAlterSchemas { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> ProcedureDropSchemas { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> TriggerCreateSchemas { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> TriggerAlterSchemas { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> TriggerDropSchemas { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> SynonymCreateSchemas { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> SynonymDropSchemas { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> DmlSelectSchemas { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> DmlInsertSchemas { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> DmlUpdateSchemas { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> DmlDeleteSchemas { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<QualifiedObjectName> DmlInsertTables { get; } = [];
    public HashSet<QualifiedObjectName> DmlUpdateTables { get; } = [];
    public HashSet<QualifiedObjectName> DmlDeleteTables { get; } = [];

    public HashSet<ForeignKeyReferenceRequirement> ForeignKeyReferences { get; } = [];
    public HashSet<ObjectGrantRequirement> ObjectGrants { get; } = [];
    public HashSet<string> Extensions { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Tablespaces { get; } = new(StringComparer.OrdinalIgnoreCase);

    public string? HistorySchema { get; init; }
    public string HistoryTableName { get; init; } = string.Empty;
    public bool RequiresHistoryTableCreation { get; init; }

    public bool HasAnyRequirements =>
        RequiresHistoryTableCreation ||
        SchemasToCreate.Count > 0 ||
        SchemasTouched.Count > 0 ||
        TableCreateSchemas.Count > 0 ||
        TableAlters.Count > 0 ||
        TableDrops.Count > 0 ||
        SequenceCreateSchemas.Count > 0 ||
        SequenceAlterSchemas.Count > 0 ||
        SequenceDropSchemas.Count > 0 ||
        IndexCreateTables.Count > 0 ||
        IndexDropSchemas.Count > 0 ||
        TypeSchemas.Count > 0 ||
        TypeCreateSchemas.Count > 0 ||
        TypeAlterSchemas.Count > 0 ||
        TypeDropSchemas.Count > 0 ||
        ViewCreateSchemas.Count > 0 ||
        ViewDropSchemas.Count > 0 ||
        ProcedureCreateSchemas.Count > 0 ||
        ProcedureAlterSchemas.Count > 0 ||
        ProcedureDropSchemas.Count > 0 ||
        TriggerCreateSchemas.Count > 0 ||
        TriggerAlterSchemas.Count > 0 ||
        TriggerDropSchemas.Count > 0 ||
        SynonymCreateSchemas.Count > 0 ||
        SynonymDropSchemas.Count > 0 ||
        DmlSelectSchemas.Count > 0 ||
        DmlInsertSchemas.Count > 0 ||
        DmlUpdateSchemas.Count > 0 ||
        DmlDeleteSchemas.Count > 0 ||
        ForeignKeyReferences.Count > 0 ||
        ObjectGrants.Count > 0 ||
        Extensions.Count > 0 ||
        Tablespaces.Count > 0;
}
