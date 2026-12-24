using EntityWarden.Enums;

namespace EntityWarden.Models.Internals;

internal sealed record SqlRenderContext(
    SqlDialect Dialect,
    SqlIdentifierCase IdentifierCase,
    bool DelimitIdentifiers,
    string NestedSeparator,
    Func<string, string?>? ColumnNameResolver = null);
