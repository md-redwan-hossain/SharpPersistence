using System.ComponentModel;
using System.Text;
using Spectre.Console;
using Spectre.Console.Cli;

namespace SharpPersistence.Migrator.Cli;

internal sealed class SqlInitUserSettings : CommandSettings
{
    [CommandOption("-u|--user <USER>")]
    [Description("Dedicated migrator username to create or grant privileges to.")]
    public string User { get; init; } = string.Empty;

    [CommandOption("-p|--password <PASSWORD>")]
    [Description("Optional password. When provided, includes CREATE USER; otherwise emits grants for an existing user.")]
    public string? Password { get; init; }

    [CommandOption("-t|--tablespace <TABLESPACE>")]
    [Description("Default Oracle tablespace for the user (default: USERS).")]
    public string Tablespace { get; init; } = "USERS";

    [CommandOption("-d|--dialect <DIALECT>")]
    [Description("Target SQL dialect: oracle (default) or postgres.")]
    public string Dialect { get; init; } = "oracle";

    public override ValidationResult Validate()
    {
        if (string.IsNullOrWhiteSpace(User))
        {
            return ValidationResult.Error("Missing required option: --user <USER>.");
        }

        var d = Dialect.Trim();
        if (!d.Equals("oracle", StringComparison.OrdinalIgnoreCase) &&
            !d.Equals("postgres", StringComparison.OrdinalIgnoreCase) &&
            !d.Equals("postgresql", StringComparison.OrdinalIgnoreCase))
        {
            return ValidationResult.Error($"Unsupported --dialect '{Dialect}'. Use 'oracle' or 'postgres'.");
        }

        return ValidationResult.Success();
    }
}

internal sealed class SqlInitUserCommand : Command<SqlInitUserSettings>
{
    public override int Execute(CommandContext context, SqlInitUserSettings settings)
    {
        var sql = settings.Dialect.Trim().Equals("oracle", StringComparison.OrdinalIgnoreCase)
            ? BuildOracleSql(settings.User, settings.Password, settings.Tablespace)
            : BuildPostgresSql(settings.User, settings.Password);

        Console.WriteLine(sql);
        return 0;
    }

    internal static string BuildOracleSql(string rawUser, string? password, string? tablespace)
    {
        var user = rawUser.Trim().ToUpperInvariant().Replace("\"", "\"\"", StringComparison.Ordinal);
        var ts = string.IsNullOrWhiteSpace(tablespace)
            ? "USERS"
            : tablespace.Trim().ToUpperInvariant().Replace("\"", "\"\"", StringComparison.Ordinal);

        var sb = new StringBuilder();
        sb.AppendLine("-- Run once as SYS / SYSTEM / DBA");

        if (!string.IsNullOrEmpty(password))
        {
            var escapedPwd = password.Replace("\"", "\"\"", StringComparison.Ordinal);
            sb.AppendLine($"""CREATE USER "{user}" IDENTIFIED BY "{escapedPwd}" """);
            sb.AppendLine($"""    DEFAULT TABLESPACE "{ts}" """);
            sb.AppendLine($"""    QUOTA UNLIMITED ON "{ts}";""");
        }
        else
        {
            sb.AppendLine($"""ALTER USER "{user}" QUOTA UNLIMITED ON "{ts}";""");
        }

        sb.AppendLine();
        sb.AppendLine($"""GRANT CREATE SESSION TO "{user}";""");
        sb.AppendLine();
        sb.AppendLine("-- DDL privileges");
        sb.AppendLine($"""GRANT CREATE ANY TABLE, ALTER ANY TABLE, DROP ANY TABLE TO "{user}";""");
        sb.AppendLine($"""GRANT CREATE ANY INDEX, DROP ANY INDEX TO "{user}";""");
        sb.AppendLine($"""GRANT CREATE ANY SEQUENCE, ALTER ANY SEQUENCE, DROP ANY SEQUENCE TO "{user}";""");
        sb.AppendLine();
        sb.AppendLine("-- Required to emit inline GRANT REFERENCES in migration scripts");
        sb.AppendLine($"""GRANT GRANT ANY OBJECT PRIVILEGE TO "{user}";""");
        sb.AppendLine();
        sb.AppendLine("-- Required for migration session locking & compatibility checks");
        sb.AppendLine($"""GRANT EXECUTE ON SYS.DBMS_LOCK TO "{user}";""");
        sb.AppendLine($"""GRANT SELECT ON SYS.V_$PARAMETER TO "{user}";""");

        return sb.ToString().TrimEnd();
    }

    internal static string BuildPostgresSql(string rawUser, string? password)
    {
        var rawTrimmed = rawUser.Trim();
        var quotedUser = rawTrimmed.Replace("\"", "\"\"", StringComparison.Ordinal);
        var literalUser = rawTrimmed.Replace("'", "''", StringComparison.Ordinal);
        var sb = new StringBuilder();
        sb.AppendLine("-- Run once as a superuser (e.g. postgres) against the target database");

        if (!string.IsNullOrEmpty(password))
        {
            var escapedPwd = password.Replace("'", "''", StringComparison.Ordinal);
            sb.AppendLine($"""CREATE ROLE "{quotedUser}" WITH LOGIN PASSWORD '{escapedPwd}';""");
        }

        sb.AppendLine($$"""DO $$ BEGIN EXECUTE format('GRANT CREATE ON DATABASE %I TO %I', current_database(), '{{literalUser}}'); END $$;""");
        sb.AppendLine($"""-- Note: for cross-schema DDL on tables owned by other roles, grant "{quotedUser}" membership in those owner roles or SUPERUSER.""");

        return sb.ToString().TrimEnd();
    }
}
