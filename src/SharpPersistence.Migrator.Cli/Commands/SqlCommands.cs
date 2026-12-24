using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Spectre.Console;
using Spectre.Console.Cli;

namespace SharpPersistence.Migrator.Cli;

internal sealed partial class SqlMigratorUserSettings : CliSettingsBase
{
    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_$#]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex OracleIdentifierRegex();

    internal static bool IsValidOracleIdentifier(string value) =>
        !string.IsNullOrEmpty(value) && OracleIdentifierRegex().IsMatch(value);

    [CommandOption("-d|--dialect <DIALECT>")]
    [Description("Target SQL dialect (required; currently only 'oracle' is supported).")]
    public string Dialect { get; init; } = string.Empty;

    [CommandOption("-u|--user <USER>")]
    [Description("Dedicated migrator username to create (default: DB_MIGRATOR for Oracle).")]
    public string? User { get; init; }

    [CommandOption("-p|--password <PASSWORD>")]
    [Description("Optional password for the migrator user. Generates a random 24-character secure password when omitted.")]
    public string? Password { get; init; }

    [CommandOption("-t|--tablespace <TABLESPACE>")]
    [Description("Default Oracle tablespace for the user (default: USERS).")]
    public string Tablespace { get; init; } = "USERS";

    public override ValidationResult Validate()
    {
        if (string.IsNullOrWhiteSpace(Dialect))
        {
            return ValidationResult.Error("Missing required option: --dialect <DIALECT> (currently only 'oracle' is supported).");
        }

        var d = Dialect.Trim();
        if (!d.Equals("oracle", StringComparison.OrdinalIgnoreCase))
        {
            return ValidationResult.Error($"Unsupported --dialect '{Dialect}'. Currently only 'oracle' is supported.");
        }

        if (User is not null)
        {
            if (string.IsNullOrWhiteSpace(User))
            {
                return ValidationResult.Error("Option --user cannot be empty or whitespace.");
            }

            if (!IsValidOracleIdentifier(User))
            {
                return ValidationResult.Error("Option --user must be a valid Oracle identifier matching ^[A-Za-z][A-Za-z0-9_$#]{0,127}$ (no quotes, semicolons, whitespace, or newlines).");
            }
        }

        if (string.IsNullOrWhiteSpace(Tablespace) || !IsValidOracleIdentifier(Tablespace))
        {
            return ValidationResult.Error("Option --tablespace must be a valid Oracle identifier matching ^[A-Za-z][A-Za-z0-9_$#]{0,127}$ (no quotes, semicolons, whitespace, or newlines).");
        }

        if (Password is not null && string.IsNullOrWhiteSpace(Password))
        {
            return ValidationResult.Error("Option --password cannot be empty or whitespace.");
        }

        if (Password is not null && (Password.Contains('"') || Password.Contains('\r') || Password.Contains('\n')))
        {
            return ValidationResult.Error("""Option --password cannot contain double quotes (") or newline characters.""");
        }

        return ValidationResult.Success();
    }
}

internal sealed class SqlMigratorUserCommand : Command<SqlMigratorUserSettings>
{
    private const string UpperChars = "ABCDEFGHJKLMNPQRSTUVWXYZ";
    private const string LowerChars = "abcdefghijkmnopqrstuvwxyz";
    private const string DigitChars = "23456789";
    private const string SymbolChars = "!#%^&*-_=+";
    private const string AllPasswordChars = UpperChars + LowerChars + DigitChars + SymbolChars;

    public override int Execute(CommandContext context, SqlMigratorUserSettings settings, CancellationToken cancellationToken)
    {
        var user = string.IsNullOrWhiteSpace(settings.User) ? "DB_MIGRATOR" : settings.User;
        var password = string.IsNullOrEmpty(settings.Password) ? GenerateSecurePassword() : settings.Password;
        var sql = BuildOracleSql(user, password, settings.Tablespace);

        Console.WriteLine(sql);
        return 0;
    }

    internal static string GenerateSecurePassword(int length = 24)
    {
        if (length < 12)
        {
            throw new ArgumentOutOfRangeException(nameof(length), "Password length must be at least 12 characters.");
        }

        var chars = new char[length];
        chars[0] = UpperChars[RandomNumberGenerator.GetInt32(UpperChars.Length)];
        chars[1] = LowerChars[RandomNumberGenerator.GetInt32(LowerChars.Length)];
        chars[2] = DigitChars[RandomNumberGenerator.GetInt32(DigitChars.Length)];
        chars[3] = SymbolChars[RandomNumberGenerator.GetInt32(SymbolChars.Length)];

        for (var i = 4; i < length; i++)
        {
            chars[i] = AllPasswordChars[RandomNumberGenerator.GetInt32(AllPasswordChars.Length)];
        }

        // Fisher-Yates shuffle with CSPRNG
        for (var i = length - 1; i > 0; i--)
        {
            var j = RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }

        return new string(chars);
    }

    internal static string BuildOracleSql(string rawUser, string password, string? tablespace)
    {
        var user = rawUser.Trim().ToUpperInvariant();
        if (!SqlMigratorUserSettings.IsValidOracleIdentifier(user))
        {
            throw new ArgumentException("Oracle username must match ^[A-Za-z][A-Za-z0-9_$#]{0,127}$.", nameof(rawUser));
        }

        var ts = string.IsNullOrWhiteSpace(tablespace)
            ? "USERS"
            : tablespace.Trim().ToUpperInvariant();
        if (!SqlMigratorUserSettings.IsValidOracleIdentifier(ts))
        {
            throw new ArgumentException("Oracle tablespace must match ^[A-Za-z][A-Za-z0-9_$#]{0,127}$.", nameof(tablespace));
        }

        var escapedPwd = password.Replace("\"", "\"\"", StringComparison.Ordinal);

        var sb = new StringBuilder();
        sb.AppendLine("-- Run once as SYS / SYSTEM / DBA");
        sb.AppendLine($"""CREATE USER "{user}" IDENTIFIED BY "{escapedPwd}" """);
        sb.AppendLine($"""    DEFAULT TABLESPACE "{ts}" """);
        sb.AppendLine($"""    QUOTA UNLIMITED ON "{ts}";""");
        sb.AppendLine();
        sb.AppendLine($"""GRANT CREATE SESSION TO "{user}";""");
        sb.AppendLine();
        sb.AppendLine("-- Core table, index, and sequence DDL");
        sb.AppendLine($"""GRANT CREATE ANY TABLE, ALTER ANY TABLE, DROP ANY TABLE TO "{user}";""");
        sb.AppendLine($"""GRANT CREATE ANY INDEX, ALTER ANY INDEX, DROP ANY INDEX TO "{user}";""");
        sb.AppendLine($"""GRANT CREATE ANY SEQUENCE, ALTER ANY SEQUENCE, DROP ANY SEQUENCE, SELECT ANY SEQUENCE TO "{user}";""");
        sb.AppendLine();
        sb.AppendLine("-- Other common migration object types");
        sb.AppendLine($"""GRANT CREATE ANY VIEW, DROP ANY VIEW TO "{user}";""");
        sb.AppendLine($"""GRANT CREATE ANY PROCEDURE, ALTER ANY PROCEDURE, DROP ANY PROCEDURE TO "{user}";""");
        sb.AppendLine($"""GRANT CREATE ANY TRIGGER, ALTER ANY TRIGGER, DROP ANY TRIGGER TO "{user}";""");
        sb.AppendLine($"""GRANT CREATE ANY TYPE, ALTER ANY TYPE, DROP ANY TYPE TO "{user}";""");
        sb.AppendLine($"""GRANT CREATE ANY SYNONYM, DROP ANY SYNONYM TO "{user}";""");
        sb.AppendLine();
        sb.AppendLine("-- Data changes inside migrations (INSERT/UPDATE/DELETE seed data)");
        sb.AppendLine($"""GRANT SELECT ANY TABLE, INSERT ANY TABLE, UPDATE ANY TABLE, DELETE ANY TABLE TO "{user}";""");
        sb.AppendLine();
        sb.AppendLine("-- COMMENT ON and executing procedures/functions across schemas");
        sb.AppendLine($"""GRANT COMMENT ANY TABLE TO "{user}";""");
        sb.AppendLine($"""GRANT EXECUTE ANY PROCEDURE TO "{user}";""");
        sb.AppendLine();
        sb.AppendLine("-- Cross-schema FK REFERENCES grants emitted by migrations");
        sb.AppendLine($"""GRANT GRANT ANY OBJECT PRIVILEGE TO "{user}";""");
        sb.AppendLine();
        sb.AppendLine("-- Migration locking, compatibility checks, and cross-schema privilege verification");
        sb.AppendLine($"""GRANT EXECUTE ON SYS.DBMS_LOCK TO "{user}";""");
        sb.AppendLine($"""GRANT SELECT ON SYS.V_$PARAMETER TO "{user}";""");
        sb.AppendLine($"""GRANT SELECT ON SYS.DBA_TAB_PRIVS TO "{user}";""");
        sb.AppendLine();
        sb.AppendLine("-- Optional: uncomment only if migrations auto-create new schemas (Oracle users)");
        sb.AppendLine($"""-- GRANT CREATE USER, ALTER USER TO "{user}";""");

        return sb.ToString().TrimEnd();
    }
}

internal sealed class SqlCrudUserSettings : CliSettingsBase
{
    [CommandOption("-d|--dialect <DIALECT>")]
    [Description("Target SQL dialect (required; currently only 'oracle' is supported).")]
    public string Dialect { get; init; } = string.Empty;

    [CommandOption("-u|--user <USER>")]
    [Description("Dedicated runtime CRUD username to create (default: APP_USER for Oracle).")]
    public string? User { get; init; }

    [CommandOption("-p|--password <PASSWORD>")]
    [Description("Optional password for the CRUD user. Generates a random 24-character secure password when omitted.")]
    public string? Password { get; init; }

    public override ValidationResult Validate()
    {
        if (string.IsNullOrWhiteSpace(Dialect))
        {
            return ValidationResult.Error("Missing required option: --dialect <DIALECT> (currently only 'oracle' is supported).");
        }

        var d = Dialect.Trim();
        if (!d.Equals("oracle", StringComparison.OrdinalIgnoreCase))
        {
            return ValidationResult.Error($"Unsupported --dialect '{Dialect}'. Currently only 'oracle' is supported.");
        }

        if (User is not null)
        {
            if (string.IsNullOrWhiteSpace(User))
            {
                return ValidationResult.Error("Option --user cannot be empty or whitespace.");
            }

            if (!SqlMigratorUserSettings.IsValidOracleIdentifier(User))
            {
                return ValidationResult.Error("Option --user must be a valid Oracle identifier matching ^[A-Za-z][A-Za-z0-9_$#]{0,127}$ (no quotes, semicolons, whitespace, or newlines).");
            }
        }

        if (Password is not null && string.IsNullOrWhiteSpace(Password))
        {
            return ValidationResult.Error("Option --password cannot be empty or whitespace.");
        }

        if (Password is not null && (Password.Contains('"') || Password.Contains('\r') || Password.Contains('\n')))
        {
            return ValidationResult.Error("""Option --password cannot contain double quotes (") or newline characters.""");
        }

        return ValidationResult.Success();
    }
}

internal sealed class SqlCrudUserCommand : Command<SqlCrudUserSettings>
{
    public override int Execute(CommandContext context, SqlCrudUserSettings settings, CancellationToken cancellationToken)
    {
        var user = string.IsNullOrWhiteSpace(settings.User) ? "APP_USER" : settings.User;
        var password = string.IsNullOrEmpty(settings.Password)
            ? SqlMigratorUserCommand.GenerateSecurePassword()
            : settings.Password;
        var sql = BuildOracleSql(user, password);

        Console.WriteLine(sql);
        return 0;
    }

    internal static string BuildOracleSql(string rawUser, string password)
    {
        var user = rawUser.Trim().ToUpperInvariant();
        if (!SqlMigratorUserSettings.IsValidOracleIdentifier(user))
        {
            throw new ArgumentException("Oracle username must match ^[A-Za-z][A-Za-z0-9_$#]{0,127}$.", nameof(rawUser));
        }

        var escapedPwd = password.Replace("\"", "\"\"", StringComparison.Ordinal);

        var sb = new StringBuilder();
        sb.AppendLine("-- Run once as SYS / SYSTEM / DBA");
        sb.AppendLine($"""CREATE USER "{user}" IDENTIFIED BY "{escapedPwd}";""");
        sb.AppendLine();
        sb.AppendLine($"""GRANT CREATE SESSION TO "{user}";""");
        sb.AppendLine();
        sb.AppendLine("-- Global CRUD across all schemas (tables, views, materialized views), zero DDL (no CREATE / ALTER / DROP / TRUNCATE)");
        sb.AppendLine($"""GRANT SELECT ANY TABLE, INSERT ANY TABLE, UPDATE ANY TABLE, DELETE ANY TABLE TO "{user}";""");
        sb.AppendLine($"""GRANT SELECT ANY SEQUENCE TO "{user}";""");
        sb.AppendLine($"""GRANT EXECUTE ANY PROCEDURE TO "{user}";""");
        sb.AppendLine($"""GRANT EXECUTE ANY TYPE TO "{user}";""");

        return sb.ToString().TrimEnd();
    }
}
