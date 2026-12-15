using SharpPersistence.Migrator.Cli;
using Shouldly;

namespace SharpPersistence.Migrator.Tests;

public sealed class CliHelpTests
{
    [Theory]
    [InlineData("--help")]
    [InlineData("generate", "--help")]
    [InlineData("migrate", "--help")]
    [InlineData("undo", "--help")]
    [InlineData("repair", "--help")]
    [InlineData("adapt", "--help")]
    [InlineData("status", "--help")]
    [InlineData("pending-scripts", "--help")]
    [InlineData("pending-model-changes", "--help")]
    [InlineData("ef", "--help")]
    [InlineData("ef", "translate-migrations", "--help")]
    [InlineData("ef", "translate-configs", "--help")]
    [InlineData("annotate-entities", "--help")]
    [InlineData("ef", "sync-history", "--help")]
    [InlineData("ef", "baseline", "--help")]
    [InlineData("runlist", "--help")]
    [InlineData("runlist", "show", "--help")]
    [InlineData("runlist", "sync", "--help")]
    [InlineData("sql", "--help")]
    [InlineData("sql", "migrator-user", "--help")]
    [InlineData("sql", "crud-user", "--help")]
    [InlineData("doctor", "--help")]
    [InlineData("config", "--help")]
    [InlineData("ui", "--help")]
    public async Task AllCommands_HelpFlag_ExitsZeroWithoutMarkupErrors(params string[] args)
    {
        var app = CliAppFactory.Create();
        var exitCode = await app.RunAsync(args, TestContext.Current.CancellationToken);
        exitCode.ShouldBe(0);
    }

    [Fact]
    public void SqlMigratorUserSettings_Validate_RequiresOracleDialect()
    {
        new SqlMigratorUserSettings().Validate().Successful.ShouldBeFalse();
        new SqlMigratorUserSettings { Dialect = "postgres" }.Validate().Successful.ShouldBeFalse();
        new SqlMigratorUserSettings { Dialect = "oracle" }.Validate().Successful.ShouldBeTrue();
        new SqlMigratorUserSettings { Dialect = "ORACLE" }.Validate().Successful.ShouldBeTrue();
        new SqlMigratorUserSettings { Dialect = "oracle", User = "   " }.Validate().Successful.ShouldBeFalse();
        new SqlMigratorUserSettings { Dialect = "oracle", Password = "   " }.Validate().Successful.ShouldBeFalse();
    }

    [Fact]
    public void SqlMigratorUserCommand_GenerateSecurePassword_MeetsStrengthAndSafetyConstraints()
    {
        var pwd1 = SqlMigratorUserCommand.GenerateSecurePassword();
        var pwd2 = SqlMigratorUserCommand.GenerateSecurePassword();

        pwd1.Length.ShouldBe(24);
        pwd1.ShouldNotBe(pwd2);
        pwd1.Any(char.IsUpper).ShouldBeTrue();
        pwd1.Any(char.IsLower).ShouldBeTrue();
        pwd1.Any(char.IsDigit).ShouldBeTrue();
        pwd1.Any(c => !char.IsLetterOrDigit(c)).ShouldBeTrue();
        pwd1.ShouldNotContain("\"");
        pwd1.ShouldNotContain("'");
        pwd1.ShouldNotContain("@");
        pwd1.ShouldNotContain(" ");
    }

    [Fact]
    public void SqlMigratorUserCommand_BuildOracleSql_EmitsExpectedUserAndGrants()
    {
        var sql = SqlMigratorUserCommand.BuildOracleSql("db_migrator", "TestPass#2026", "app_data");

        sql.ShouldContain("""CREATE USER "DB_MIGRATOR" IDENTIFIED BY "TestPass#2026" """);
        sql.ShouldContain("""DEFAULT TABLESPACE "APP_DATA" """);
        sql.ShouldContain("""QUOTA UNLIMITED ON "APP_DATA";""");
        sql.ShouldContain("""GRANT CREATE SESSION TO "DB_MIGRATOR";""");
        sql.ShouldContain("""GRANT CREATE ANY TABLE, ALTER ANY TABLE, DROP ANY TABLE TO "DB_MIGRATOR";""");
        sql.ShouldContain("""GRANT CREATE ANY VIEW, DROP ANY VIEW TO "DB_MIGRATOR";""");
        sql.ShouldContain("""GRANT SELECT ANY TABLE, INSERT ANY TABLE, UPDATE ANY TABLE, DELETE ANY TABLE TO "DB_MIGRATOR";""");
        sql.ShouldContain("""GRANT CREATE ANY SEQUENCE, ALTER ANY SEQUENCE, DROP ANY SEQUENCE, SELECT ANY SEQUENCE TO "DB_MIGRATOR";""");
        sql.ShouldContain("""GRANT COMMENT ANY TABLE TO "DB_MIGRATOR";""");
        sql.ShouldContain("""GRANT EXECUTE ANY PROCEDURE TO "DB_MIGRATOR";""");
        sql.ShouldContain("""GRANT GRANT ANY OBJECT PRIVILEGE TO "DB_MIGRATOR";""");
        sql.ShouldContain("""GRANT EXECUTE ON SYS.DBMS_LOCK TO "DB_MIGRATOR";""");
        sql.ShouldContain("""GRANT SELECT ON SYS.V_$PARAMETER TO "DB_MIGRATOR";""");
        sql.ShouldContain("""GRANT SELECT ON SYS.DBA_TAB_PRIVS TO "DB_MIGRATOR";""");
    }

    [Fact]
    public void SqlCrudUserSettings_Validate_RequiresOracleDialect()
    {
        new SqlCrudUserSettings().Validate().Successful.ShouldBeFalse();
        new SqlCrudUserSettings { Dialect = "postgres" }.Validate().Successful.ShouldBeFalse();
        new SqlCrudUserSettings { Dialect = "oracle" }.Validate().Successful.ShouldBeTrue();
        new SqlCrudUserSettings { Dialect = "oracle", User = "   " }.Validate().Successful.ShouldBeFalse();
        new SqlCrudUserSettings { Dialect = "oracle", Password = "   " }.Validate().Successful.ShouldBeFalse();
    }

    [Fact]
    public void SqlCrudUserCommand_BuildOracleSql_EmitsCrudOnlyWithoutDdl()
    {
        var sql = SqlCrudUserCommand.BuildOracleSql("app_user", "TestPass#2026");

        sql.ShouldContain("""CREATE USER "APP_USER" IDENTIFIED BY "TestPass#2026";""");
        sql.ShouldContain("""GRANT CREATE SESSION TO "APP_USER";""");
        sql.ShouldContain("""GRANT SELECT ANY TABLE, INSERT ANY TABLE, UPDATE ANY TABLE, DELETE ANY TABLE TO "APP_USER";""");
        sql.ShouldContain("""GRANT SELECT ANY SEQUENCE TO "APP_USER";""");
        sql.ShouldContain("""GRANT EXECUTE ANY PROCEDURE TO "APP_USER";""");
        sql.ShouldContain("""GRANT EXECUTE ANY TYPE TO "APP_USER";""");
        sql.ShouldNotContain("CREATE ANY", Case.Insensitive);
        sql.ShouldNotContain("ALTER ANY", Case.Insensitive);
        sql.ShouldNotContain("DROP ANY", Case.Insensitive);
    }

    [Theory]
    [InlineData("migrate", "--step", "1")]
    [InlineData("migrate", "--dryrun")]
    [InlineData("sql", "crud-user", "--dialect", "oracle", "--bogus")]
    public async Task AllCommands_UnknownOption_FailsFastUnderStrictParsing(params string[] args)
    {
        var app = CliAppFactory.Create();
        await Assert.ThrowsAsync<Spectre.Console.Cli.CommandParseException>(() => app.RunAsync(args, TestContext.Current.CancellationToken));
    }
}