namespace EntityWarden.Enums;

[Obsolete("Use EntityWarden.Enums.SqlDialect instead.")]
public enum Rdbms : byte
{
    PostgreSql = 1,
    MySql = 2,
    SqlServer = 3,
    Oracle = 4
}