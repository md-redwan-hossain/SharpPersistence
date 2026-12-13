using SharpPersistence;
using SharpPersistence.ValueObjects;
using SharpPersistence.Parsers.Internals;

namespace SharpPersistence.Parsers;

public class SqlParser
{
    private const string DefaultDirectoryName = "sharp_persistence_sql_files";

    public IParsedSqlStorage ParseFromStorage(string directoryName = DefaultDirectoryName,
        bool throwIfDirectoryNotExists = false,
        bool allowNestedBlockComments = false,
        bool allowBackslashEscapes = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryName);
        var parser = new SqlParserEngine();
        var validationErrors = new List<string>();

        var sqlFiles = LoadFromDirectory(directoryName, throwIfDirectoryNotExists, validationErrors);
        foreach (var sqlFile in sqlFiles)
        {
            parser.Parse(sqlFile.Content, sqlFile.FileName, allowNestedBlockComments, allowBackslashEscapes);
        }

        ThrowExceptionIfErrorsExist(validationErrors, parser.ValidationErrors);
        parser.ParsedSqlStatements.Freeze();
        return parser.ParsedSqlStatements;
    }

    public IParsedSqlStorage ParseFromString(
        string sqlContent,
        bool allowNestedBlockComments = false,
        bool allowBackslashEscapes = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sqlContent);
        var parser = new SqlParserEngine();

        parser.Parse(sqlContent, "sql from string", allowNestedBlockComments, allowBackslashEscapes);
        ThrowExceptionIfErrorsExist([], parser.ValidationErrors);
        parser.ParsedSqlStatements.Freeze();
        return parser.ParsedSqlStatements;
    }

    private static IEnumerable<SqlFile> LoadFromDirectory(
        string directoryName,
        bool throwIfDirectoryNotExists,
        List<string> validationErrors)
    {
        ArgumentNullException.ThrowIfNull(directoryName);

        var path = Path.IsPathRooted(directoryName)
            ? directoryName
            : Path.Combine(AppContext.BaseDirectory, directoryName);

        if (Directory.Exists(path))
        {
            return GetSqlFiles(path);
        }

        if (throwIfDirectoryNotExists)
        {
            validationErrors.Add($"{directoryName}: error: No such directory exists.");
        }

        return [];
    }

    private static IEnumerable<SqlFile> GetSqlFiles(string directoryName)
    {
        var files = Directory.GetFiles(directoryName, "*.sql", SearchOption.AllDirectories)
            .OrderBy(f => f, StringComparer.Ordinal);
        foreach (var file in files)
        {
            yield return new SqlFile
            {
                FileName = Path.GetRelativePath(directoryName, file),
                Content = File.ReadAllText(file)
            };
        }
    }

    private static void ThrowExceptionIfErrorsExist(
        IReadOnlyList<string> validationErrors,
        IReadOnlyList<string> parserErrors)
    {
        List<string> allErrors = [];

        if (validationErrors.Count > 0)
        {
            allErrors.AddRange(validationErrors);
        }

        if (parserErrors.Count > 0)
        {
            allErrors.AddRange(parserErrors);
        }

        if (allErrors.Count > 0)
        {
            var combinedMessage = string.Join(Environment.NewLine, allErrors);
            throw new InvalidOperationException(combinedMessage);
        }
    }
}