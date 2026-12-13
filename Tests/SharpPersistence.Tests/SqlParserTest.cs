using System.Reflection;
using SharpPersistence;
using SharpPersistence.Parsers;
using Shouldly;

namespace SharpPersistence.Tests;

public class SqlParserTest
{
    private readonly IParsedSqlStorage _parsedSqlStorage = new SqlParser().ParseFromStorage();

    [Fact]
    public void ParseFromStorage_Should_Not_Be_Empty()
    {
        _parsedSqlStorage.ShouldNotBeEmpty();
    }

    [Fact]
    public void ParseFromStorage_Non_Existent_Unique_Tag_Should_Be_Null()
    {
        _parsedSqlStorage.TryGetParsedSql("demo", out var sql);
        sql.ShouldBeNull();
    }

    [Fact]
    public void ParseFromStorage_Existent_Unique_Tag_Should_Not_Be_Null()
    {
        _parsedSqlStorage.TryGetParsedSql("GetAllUsers", out var sql);
        sql.ShouldNotBeNull();
    }

    [Fact]
    public void ParseFromStorage_Existent_Unique_Tag_Should_Match()
    {
        const string sqlBody = """
                               SELECT *
                               FROM users
                               """;

        _parsedSqlStorage["GetAllUsers"].ShouldContainWithoutWhitespace(sqlBody);
    }

    [Fact]
    public void ParseFromStorage_Existent_Unique_Tag_Should_Contain_Given_String()
    {
        _parsedSqlStorage.TryGetParsedSql("GetActiveUsers", out var sql);

        sql.ShouldNotBeNull();
        sql.ShouldContainWithoutWhitespace("WHERE active = 1");
    }

    [Fact]
    public void ParseFromStorage_Should_Be_Case_Insensitive_For_Lookups()
    {
        // All variations should retrieve the same SQL
        _parsedSqlStorage.TryGetParsedSql("GetAllUsers", out var sql1);
        _parsedSqlStorage.TryGetParsedSql("getAllusers", out var sql2);
        _parsedSqlStorage.TryGetParsedSql("GETALLUSERS", out var sql3);

        sql1.ShouldNotBeNull();
        sql2.ShouldNotBeNull();
        sql3.ShouldNotBeNull();

        sql1.ShouldBe(sql2);
        sql2.ShouldBe(sql3);
    }

    [Fact]
    public void ParseFromStorage_Should_Detect_Case_Insensitive_Duplicates()
    {
        const string sqlWithDuplicates = """
                                         -- #start# mytesttag
                                         SELECT 2
                                         -- #end# mytesttag

                                         -- #start# MyTestTag
                                         SELECT 1
                                         -- #end# MyTestTag
                                         """;

        var exception = Should.Throw<InvalidOperationException>(() =>
        {
            new SqlParser().ParseFromString(sqlWithDuplicates);
        });

        exception.Message.ShouldContain("Duplicate tag 'mytesttag' found");
    }

    [Fact]
    public void ParseFromStorage_Should_Preserve_Original_Casing_In_Error_Messages()
    {
        const string sqlWithError = """
                                    -- #start# MySpecialTag
                                    SELECT 1
                                    -- Missing end tag with original casing
                                    """;

        var exception = Should.Throw<InvalidOperationException>(() =>
        {
            new SqlParser().ParseFromString(sqlWithError);
        });

        // Error message should show "MySpecialTag"
        exception.Message.ShouldContain("MySpecialTag");
    }

    [Fact]
    public void ParseFromStorage_Case_Insensitive_Duplicate_Should_Show_Second_Tag_Casing()
    {
        const string sqlWithDuplicates = """
                                         -- #start# FirstCasing
                                         SELECT 1
                                         -- #end# FirstCasing

                                         -- #start# FIRSTCASING
                                         SELECT 2
                                         -- #end# FIRSTCASING
                                         """;

        var exception = Should.Throw<InvalidOperationException>(() =>
        {
            new SqlParser().ParseFromString(sqlWithDuplicates);
        });

        // Should show the casing of the duplicate (second occurrence)
        exception.Message.ShouldContain("FIRSTCASING");
        exception.Message.ShouldContain("Duplicate tag");
    }

    [Fact]
    public void ParsedSqlStorage_Should_Throw_When_Mutated_After_Freeze()
    {
        var storage = new SqlParser().ParseFromString("""
            -- #start# Tag1
            SELECT 1
            -- #end# Tag1
            """);

        var tryAdd = storage.GetType().GetMethod("TryAdd", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        tryAdd.ShouldNotBeNull();

        var ex = Should.Throw<TargetInvocationException>(() => tryAdd.Invoke(storage, ["Tag2", "SELECT 2"]));
        ex.InnerException.ShouldBeOfType<InvalidOperationException>();
    }

    [Fact]
    public void ParseFromString_Should_Ignore_CommentMarkers_Inside_Literals_And_Recover_Overlapping_Tags()
    {
        const string sqlWithLiteralMarkers = """
                                             -- #start# LiteralQuery
                                             SELECT '/* not a comment' AS a, '-- #end# Fake' AS b
                                             -- #end# LiteralQuery
                                             """;

        var parsed = new SqlParser().ParseFromString(sqlWithLiteralMarkers);
        parsed["LiteralQuery"].ShouldContain("SELECT '/* not a comment' AS a");

        const string overlappingSql = """
                                      -- #start# Outer
                                      SELECT 1;
                                      -- #start# Inner
                                      SELECT 2;
                                      -- #end# Outer
                                      -- #end# Inner
                                      """;

        var ex = Should.Throw<InvalidOperationException>(() => new SqlParser().ParseFromString(overlappingSql));
        ex.Message.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void ParseFromString_HandlesBom_ApostropheInQuotedIdentifier_AndBracesInOverlapTag()
    {
        const string bomAndQuotedIdent = "\uFEFF-- #start# QuotedIdentQuery\nSELECT \"col'name\" FROM \"tbl'1\";\n-- #end# QuotedIdentQuery";
        var parsed = new SqlParser().ParseFromString(bomAndQuotedIdent);
        parsed["QuotedIdentQuery"].ShouldContain("\"col'name\"");

        const string braceOverlap = "-- #start# {outer}\nSELECT 1;\n-- #start# inner\nSELECT 2;\n-- #end# {outer}\n-- #end# inner";
        var ex = Should.Throw<InvalidOperationException>(() => new SqlParser().ParseFromString(braceOverlap));
        ex.Message.ShouldContain("{outer}");
    }

    [Fact]
    public void ParseFromString_HandlesBracketsContainingQuotedStringsAndMultilineArrays()
    {
        const string sql = """
            -- #start# PostgresJsonSubscript
            SELECT payload['a]b'] FROM events;
            -- #end# PostgresJsonSubscript

            -- #start# MultilineArray
            SELECT ARRAY[
                'first]item',
                'second]item'
            ];
            -- #end# MultilineArray
            """;

        var parsed = new SqlParser().ParseFromString(sql);
        parsed["PostgresJsonSubscript"].ShouldContain("payload['a]b']");
        parsed["MultilineArray"].ShouldContain("'second]item'");
    }

    [Fact]
    public void ParseFromString_HandlesOracleQQuotesPostgresEscapeStringsAndSqlServerBrackets()
    {
        const string sql = """
            -- #start# OracleQQuote
            SELECT q'[It's fine -- #end# Fake]' AS a, nq'(Also 'ok')' AS b FROM dual;
            -- #end# OracleQQuote

            -- #start# PostgresEscapeString
            SELECT E'It\'s fine -- #end# Fake' AS a, e'Line\\\'s end' AS b;
            -- #end# PostgresEscapeString

            -- #start# SqlServerBrackets
            SELECT [col[1], [col[1]]], [can't] FROM [dbo].[items];
            -- #end# SqlServerBrackets
            """;

        var parsed = new SqlParser().ParseFromString(sql);
        parsed.Count().ShouldBe(3);
        parsed["OracleQQuote"].ShouldContain("q'[It's fine -- #end# Fake]'");
        parsed["PostgresEscapeString"].ShouldContain(@"E'It\'s fine -- #end# Fake'");
        parsed["SqlServerBrackets"].ShouldContain("[col[1], [col[1]]], [can't]");
    }

    [Fact]
    public void ParseFromString_HandlesDoubleDollarOracleIdentifiers_AndPostgresArrayWithWhitespace()
    {
        const string sql = """
            -- #start# OracleDollarIdent
            SELECT SYS$USERS$TEMP, A$B$C FROM dual;
            -- #end# OracleDollarIdent

            -- #start# PostgresArrayWithSpace
            SELECT ARRAY ['a]b', 'c]d'];
            -- #end# PostgresArrayWithSpace

            -- #start# TrailingQuery
            SELECT 1;
            -- #end# TrailingQuery
            """;

        var parsed = new SqlParser().ParseFromString(sql);
        parsed.Count().ShouldBe(3);
        parsed["OracleDollarIdent"].ShouldContain("SYS$USERS$TEMP");
        parsed["PostgresArrayWithSpace"].ShouldContain("ARRAY ['a]b', 'c]d']");
        parsed["TrailingQuery"].ShouldContain("SELECT 1;");
    }

    [Fact]
    public void ParseFromString_HandlesQuotesInsideBrackets_AndNonNestedBlockCommentsForOracle()
    {
        const string sql = """
            -- #start# BracketLiterals
            SELECT arr["a]b"], ARRAY[$$x]y$$], arr[N'p]q'] FROM t;
            -- #end# BracketLiterals

            -- #start# OracleNonNestedComment
            /* outer /* inner */
            SELECT 42 FROM dual;
            -- #end# OracleNonNestedComment

            -- #start# AfterComment
            SELECT 99;
            -- #end# AfterComment
            """;

        var parsed = new SqlParser().ParseFromString(sql);
        parsed.Count().ShouldBe(3);
        parsed["BracketLiterals"].ShouldContain("ARRAY[$$x]y$$]");
        parsed["OracleNonNestedComment"].ShouldContain("SELECT 42 FROM dual;");
        parsed["AfterComment"].ShouldContain("SELECT 99;");
    }

    [Fact]
    public void ParseFromString_StripsTrailingLineCommentsOnStartAndEndTags()
    {
        const string sql = """
            -- #start# GetUsers -- main query
            SELECT id, name FROM users;
            -- #end# GetUsers -- end of query
            """;

        var parsed = new SqlParser().ParseFromString(sql);
        parsed.Count().ShouldBe(1);
        parsed["GetUsers"].ShouldContain("SELECT id, name FROM users;");
    }

    [Fact]
    public void ParseFromString_HandlesPostgresUnicodeStringInsideArrayBrackets_AndOptionalNestedBlockComments()
    {
        const string sql = """
            -- #start# UnicodeArray
            SELECT ARRAY[U&'hello]world\0021', U&'second'] AS items;
            -- #end# UnicodeArray

            -- #start# NestedCommentQuery
            /* outer
               /* inner
            -- #end# NestedCommentQuery
               */
            still commented out
            */
            SELECT 123;
            -- #end# NestedCommentQuery
            """;

        var parsed = new SqlParser().ParseFromString(sql, allowNestedBlockComments: true);
        parsed.Count().ShouldBe(2);
        parsed["UnicodeArray"].ShouldContain("ARRAY[U&'hello]world\\0021', U&'second']");
        parsed["NestedCommentQuery"].ShouldContain("SELECT 123;");
    }
}