namespace EntityWarden;

[Obsolete("Use EntityWarden.SqlIdentifierCase instead.")]
public enum SqlNamingConvention : byte
{
    PascalCase,
    LowerSnakeCase,
    UpperSnakeCase
}