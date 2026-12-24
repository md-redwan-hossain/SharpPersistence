using EntityWarden.Services;

namespace EntityWarden;

public static class SqlIdentifierCaseExtensions
{
    public static string Transform(this SqlIdentifierCase namingConvention, string identifier) =>
        NamingFormatter.Format(identifier, namingConvention);
}
