using EntityWarden.Diffing;

namespace EntityWarden.Abstractions;

internal interface ISqlDialectGenerator
{
    string GenerateSql(IReadOnlyList<SchemaOperation> operations);

    string GenerateSql(
        IReadOnlyList<SchemaOperation> operations,
        IReadOnlyDictionary<SchemaOperation, string>? leadingComments) =>
        GenerateSql(operations);
}
