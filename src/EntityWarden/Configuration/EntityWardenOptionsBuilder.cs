using EntityWarden.Services;

namespace EntityWarden;

public class EntityWardenOptionsBuilder
{
    internal sealed class BuilderState
    {
        public EntityWardenOptions Options { get; } = new();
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

    internal EntityWardenOptionsBuilder()
    {
        State = new BuilderState();
    }

    internal EntityWardenOptionsBuilder(BuilderState state)
    {
        State = state;
    }

    public EntityWardenOptionsBuilder UseNamingConvention(SqlIdentifierCase namingConvention)
    {
        State.Options.IdentifierCase = namingConvention;
        State.IdentifierCaseExplicitlySet = true;
        return this;
    }

    public EntityWardenOptionsBuilder PluralizeTableNames(bool pluralize = true)
    {
        State.Options.PluralizeTableNames = pluralize;
        return this;
    }

    public EntityWardenOptionsBuilder MapTableNames(Func<TableNameContext, string> mapper)
    {
        ArgumentNullException.ThrowIfNull(mapper);
        State.TableNameConventions.Add(mapper);
        return this;
    }

    public EntityWardenOptionsBuilder UseHistorySchema(string schema)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        State.Options.HistorySchema = schema.Trim();
        State.HistorySchemaExplicitlySet = true;
        return this;
    }

    internal EntityWardenOptionsBuilder UseRootPath(string rootPath)
    {
        State.Options.RootPath = rootPath;
        return this;
    }

    public EntityWardenOptionsBuilder UseCommandTimeout(int seconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(seconds);
        State.Options.CommandTimeoutSeconds = seconds;
        return this;
    }

    public EntityWardenOptionsBuilder ConfigureProperties<TProperty>(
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

    public EntityWardenOptionsBuilder ConfigureEntities(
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

    public EntityWardenOptionsBuilder ReplaceEntityTypes(Action<EntityTypeReplacementBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(new EntityTypeReplacementBuilder(State.EntityReplacements));
        return this;
    }

    public EntityWardenOptionsBuilder ConfigureSqlExpressionBuilder(
        Action<SqlExpressionBuilderOptionsBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(new SqlExpressionBuilderOptionsBuilder(State.Options.SqlExpressionOptions));
        return this;
    }

    public EntityWardenOptionsBuilder ConfigureMigrationExecution(Action<MigrationExecutionOptionsBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(new MigrationExecutionOptionsBuilder(State.Options.Execution));
        return this;
    }

    public EntityWardenOptionsBuilder AllowMigrationUndoIf(Func<bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        State.Options.AllowMigrationUndoPredicate = _ => predicate();
        return this;
    }

    public EntityWardenOptionsBuilder AllowMigrationUndoIf(Func<IServiceProvider, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        State.Options.AllowMigrationUndoPredicate = predicate;
        return this;
    }

    public EntityWardenOptionsBuilder AddRegistry<TRegistry>()
        where TRegistry : class, IEntityRegistry, new()
    {
        State.Registries.Add(new TRegistry());
        return this;
    }

    internal EntityWardenOptionsBuilder AddRegistry(IEntityRegistry registry)
    {
        State.Registries.Add(registry);
        return this;
    }

    internal EntityWardenOptions Build()
    {
        if (!State.DialectConfigured)
        {
            throw new InvalidOperationException(
                "No database provider configured. Call a provider method such as UsePostgreSql(...) or UseOracle(...) inside AddEntityWarden.");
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
            .Select(e =>
            {
                var rawNames = Enum.GetNames(e.EnumType);
                var formattedLabels = new List<string>(rawNames.Length);
                var seen = new Dictionary<string, string>(rawNames.Length, StringComparer.Ordinal);
                foreach (var raw in rawNames)
                {
                    var formatted = NamingFormatter.TruncateIdentifier(
                        NamingFormatter.Format(raw, identifierCase),
                        SqlDialect.PostgreSql);
                    if (!seen.TryAdd(formatted, raw))
                    {
                        throw new InvalidOperationException(
                            $"PostgreSQL enum '{e.EnumType.FullName ?? e.EnumType.Name}' has duplicate formatted label '{formatted}' " +
                            $"produced by both '{seen[formatted]}' and '{raw}' under identifier case '{identifierCase}'.");
                    }

                    formattedLabels.Add(formatted);
                }

                return new PostgresEnumSchema
                {
                    Name = NamingFormatter.TruncateIdentifier(e.Name ?? NamingFormatter.Format(e.EnumType.Name, identifierCase), SqlDialect.PostgreSql),
                    Schema = e.Schema,
                    ClrTypeName = e.EnumType.FullName ?? e.EnumType.Name,
                    Labels = formattedLabels
                };
            })
            .OrderBy(e => e.QualifiedName, StringComparer.Ordinal)
            .ToList();

        var seenEnumsByName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pgEnum in State.Options.PostgreSql.Enums)
        {
            if (!seenEnumsByName.TryAdd(pgEnum.QualifiedName, pgEnum.ClrTypeName))
            {
                throw new InvalidOperationException(
                    $"Duplicate PostgreSQL enum '{pgEnum.QualifiedName}' registered by both '{seenEnumsByName[pgEnum.QualifiedName]}' and '{pgEnum.ClrTypeName}'. " +
                    $"Specify distinct enum names or schemas via HasPostgresEnum<TEnum>(name, schema).");
            }
        }
        return State.Options;
    }
}
