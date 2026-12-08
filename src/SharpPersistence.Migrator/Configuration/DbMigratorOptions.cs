using System.Data.Common;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Configuration;

internal sealed record PropertyConventionRule(ModelCreationPhase Phase, Type TargetClrType, Action<ColumnBuilder> Configure);

internal sealed record EntityConventionRule(ModelCreationPhase Phase, Action<TableDefinition> Apply);

internal sealed class DbMigratorOptions
{
    public SqlDialect Dialect { get; internal set; }
    public SqlIdentifierCase IdentifierCase { get; internal set; }
    public bool PluralizeTableNames { get; internal set; }
    public IReadOnlyList<Func<TableNameContext, string>> TableNameConventions { get; internal set; } = [];
    public Func<IServiceProvider, DbConnection>? ConnectionFactory { get; internal set; }
    public string? HistorySchema { get; internal set; }
    public string? RootPath { get; internal set; }
    public int CommandTimeoutSeconds { get; internal set; } = 300;
    public IReadOnlyList<IEntityRegistry> Registries { get; internal set; } = [];
    public IReadOnlyList<PropertyConventionRule> PropertyConventions { get; internal set; } = [];
    public IReadOnlyList<EntityConventionRule> EntityConventions { get; internal set; } = [];
    public IReadOnlyDictionary<Type, Type> EntityReplacements { get; internal set; } = new Dictionary<Type, Type>();
    public SqlExpressionBuilderOptions SqlExpressionOptions { get; } = new();
    public MigrationExecutionOptions Execution { get; } = new();
    public Func<IServiceProvider, bool>? AllowMigrationUndoPredicate { get; internal set; }

    public PostgresMigratorOptions PostgreSql { get; } = new();
    public OracleMigratorOptions Oracle { get; } = new();

    internal void OverrideRootPath(string rootPath) => RootPath = rootPath;

    public bool IsMigrationUndoAllowed(IServiceProvider serviceProvider) =>
        AllowMigrationUndoPredicate is not null && AllowMigrationUndoPredicate(serviceProvider);

    internal DbMigratorModel BuildModel()
    {
        var schema = SchemaScanner.ScanRegistries(
            Dialect,
            IdentifierCase,
            PropertyConventions,
            PostgreSql.Enums,
            SqlExpressionOptions,
            PluralizeTableNames,
            EntityConventions,
            TableNameConventions,
            EntityReplacements,
            [.. Registries]);
        schema.Dialect = Dialect;
        schema.Extensions = PostgreSql.Extensions.Count > 0 ? [.. PostgreSql.Extensions] : null;
        schema.Enums = PostgreSql.Enums.Count > 0 ? [.. PostgreSql.Enums] : null;
        return schema;
    }
}

internal sealed class PostgresMigratorOptions
{
    public IReadOnlyList<PostgresExtensionSchema> Extensions { get; internal set; } = [];
    public IReadOnlyList<PostgresEnumSchema> Enums { get; internal set; } = [];
}

internal sealed class OracleMigratorOptions
{
    public OracleDbCompatibility Compatibility { get; internal set; } = OracleDbCompatibility.Oracle19;
    public bool EmitReferenceGrants { get; internal set; } = true;
}