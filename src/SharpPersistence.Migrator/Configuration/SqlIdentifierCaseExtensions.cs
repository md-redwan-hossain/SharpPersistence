using SharpPersistence.Migrator.Services;

namespace SharpPersistence.Enums;

public static class SqlIdentifierCaseExtensions
{
    public static string Transform(this SqlIdentifierCase namingConvention, string identifier) =>
        NamingFormatter.Format(identifier, namingConvention);
}
