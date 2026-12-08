using System.Data.Common;
using SharpPersistence.Enums;
using SharpPersistence.Migrator.Abstractions;
using SharpPersistence.Migrator.Builders;
using SharpPersistence.Migrator.Enums;
using SharpPersistence.Migrator.Models;
using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Migrator.Configuration;

public class DbMigratorOptionsBuilder
{
    internal sealed class BuilderState
    {
        public DbMigratorOptions Options { get; } = new();
        public List<IEntityRegistry> Registries { get; } = [];
        public List<PropertyConventionRule> PropertyConventions { get; } = [];
        public List<EntityConventionRule> EntityConventions { get; } = [];
        public List<Func<TableNameContext, string>> TableNameConventions { get; } = [];
        public Dictionary<Type, Type> EntityReplacements { get; } = [];
        public List<PostgresExtensionSchema> Extensions { get; } = [];
        public List<(Type EnumType, string? Name, string? Schema)> EnumRegistrations { get; } = [];
        public bool DialectConfigured { get; set; }
        public bool IdentifierCaseExplicitlySet { get; set; }
        public bool HistorySchemaExplicitlySet { get; set; }
    }

    internal BuilderState State { get; }

    internal DbMigratorOptionsBuilder()
    {
        State = new BuilderState();
    }

    internal DbMigratorOptionsBuilder(BuilderState state)
    {
        State = state;
    }

    public DbMigratorOptionsBuilder UseNamingConvention(SqlIdentifierCase namingConvention)
    {
        State.Options.IdentifierCase = namingConvention;
        State.IdentifierCaseExplicitlySet = true;
        return this;
    }

    public DbMigratorOptionsBuilder PluralizeTableNames(bool pluralize = true)
    {
        State.Options.PluralizeTableNames = pluralize;
        return this;
    }

    public DbMigratorOptionsBuilder MapTableNames(Func<TableNameContext, string> mapper)
    {
        ArgumentNullException.ThrowIfNull(mapper);
        State.TableNameConventions.Add(mapper);
        return this;
    }

    public DbMigratorOptionsBuilder UseHistorySchema(string schema)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        State.Options.HistorySchema = schema.Trim();
        State.HistorySchemaExplicitlySet = true;
        return this;
    }

    internal DbMigratorOptionsBuilder UseRootPath(string rootPath)
    {
        State.Options.RootPath = rootPath;
        return this;
    }

    public DbMigratorOptionsBuilder UseCommandTimeout(int seconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(seconds);
        State.Options.CommandTimeoutSeconds = seconds;
        return this;
    }

    public DbMigratorOptionsBuilder ConfigureProperties<TProperty>(
        ModelCreationPhase phase,
        Action<ColumnBuilder> configure)
    {
        if (!Enum.IsDefined(phase))
        {
            throw new ArgumentOutOfRangeException(nameof(phase), phase, "Invalid ModelCreationPhase value.");
        }

        ArgumentNullException.ThrowIfNull(configure);
        State.PropertyConventions.Add(new PropertyConventionRule(phase, typeof(TProperty), configure));
        return this;
    }

    public DbMigratorOptionsBuilder ConfigureEntities(
        ModelCreationPhase phase,
        Action<EntityBuilder> configure)
    {
        if (!Enum.IsDefined(phase))
        {
            throw new ArgumentOutOfRangeException(nameof(phase), phase, "Invalid ModelCreationPhase value.");
        }

        ArgumentNullException.ThrowIfNull(configure);
        State.EntityConventions.Add(new EntityConventionRule(
            phase,
            tableDef => configure(new EntityBuilder(tableDef))));
        return this;
    }

    public DbMigratorOptionsBuilder ReplaceEntityTypes(Action<EntityTypeReplacementBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(new EntityTypeReplacementBuilder(State.EntityReplacements));
        return this;
    }

    public DbMigratorOptionsBuilder ConfigureSqlExpressionBuilder(
        Action<SqlExpressionBuilderOptionsBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(new SqlExpressionBuilderOptionsBuilder(State.Options.SqlExpressionOptions));
        return this;
    }

    public DbMigratorOptionsBuilder ConfigureMigrationExecution(Action<MigrationExecutionOptionsBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(new MigrationExecutionOptionsBuilder(State.Options.Execution));
        return this;
    }

    public DbMigratorOptionsBuilder AllowMigrationUndoIf(Func<bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        State.Options.AllowMigrationUndoPredicate = _ => predicate();
        return this;
    }

    public DbMigratorOptionsBuilder AllowMigrationUndoIf(Func<IServiceProvider, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        State.Options.AllowMigrationUndoPredicate = predicate;
        return this;
    }

    public DbMigratorOptionsBuilder AddRegistry<TRegistry>()
        where TRegistry : class, IEntityRegistry, new()
    {
        State.Registries.Add(new TRegistry());
        return this;
    }

    internal DbMigratorOptionsBuilder AddRegistry(IEntityRegistry registry)
    {
        State.Registries.Add(registry);
        return this;
    }

    internal DbMigratorOptions Build()
    {
        if (!State.DialectConfigured)
        {
            throw new InvalidOperationException(
                "No database provider configured. Call a provider method such as UsePostgreSql(...) or UseOracle(...) inside AddDbMigrator.");
        }

        if (State.Options.Execution.LockWaitTimeout is { } lockTimeout &&
            State.Options.Execution.StatementTimeout is { } stmtTimeout &&
            lockTimeout >= stmtTimeout)
        {
            throw new InvalidOperationException(
                $"LockWaitTimeout ({lockTimeout}) must be strictly less than StatementTimeout ({stmtTimeout}).");
        }

        var identifierCase = State.Options.IdentifierCase;

        State.Options.Registries = State.Registries
            .GroupBy(r => r.GetType())
            .Select(g => g.First())
            .ToList();
        State.Options.PropertyConventions = [.. State.PropertyConventions];
        State.Options.EntityConventions = [.. State.EntityConventions];
        State.Options.TableNameConventions = [.. State.TableNameConventions];
        State.Options.EntityReplacements = new Dictionary<Type, Type>(State.EntityReplacements);
        State.Options.PostgreSql.Extensions = State.Extensions
            .GroupBy(e => e.Name, StringComparer.Ordinal)
            .Select(g => g.Last())
            .OrderBy(e => e.Name, StringComparer.Ordinal)
            .ToList();
        State.Options.PostgreSql.Enums = State.EnumRegistrations
            .GroupBy(e => e.EnumType)
            .Select(g => g.Last())
            .Select(e => new PostgresEnumSchema
            {
                Name = e.Name ?? NamingFormatter.Format(e.EnumType.Name, identifierCase),
                Schema = e.Schema,
                ClrTypeName = e.EnumType.FullName ?? e.EnumType.Name,
                Labels = Enum.GetNames(e.EnumType)
                    .Select(l => NamingFormatter.Format(l, identifierCase))
                    .ToList()
            })
            .OrderBy(e => e.QualifiedName, StringComparer.Ordinal)
            .ToList();
        return State.Options;
    }
}
