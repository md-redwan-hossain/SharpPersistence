using SharpPersistence.Enums;
using Shouldly;

namespace SharpPersistence.Tests;

public class SqlCheckConstraintBuilderTests
{
    private enum TestStatus
    {
        Draft = 1,
        Active = 2,
        Archived = 3
    }

    private enum LargeStatus : long
    {
        Huge = 5_000_000_000L
    }

    private enum UnsignedLargeStatus : ulong
    {
        Maxed = 10_000_000_000UL
    }

    private sealed class AppPolicy
    {
        public int IsOverrideAllowed { get; set; }
        public int IsOverridable { get; set; }
        public string Code { get; set; } = string.Empty;
        public bool IsActive { get; set; }
    }

    private sealed class InvoiceLine
    {
        public decimal UnitPrice { get; set; }
        public decimal Discount { get; set; }
        public int Quantity { get; set; }
        public decimal Balance { get; set; }
        public decimal Remaining { get; set; }
        public decimal Tax { get; set; }
    }

    private sealed class Address
    {
        public string Country { get; set; } = string.Empty;
    }

    private sealed class Shipment
    {
        public TestStatus Status { get; set; }
        public DateTime? DispatchedAt { get; set; }
        public string BillingCountry { get; set; } = string.Empty;
        public string ShippingCountry { get; set; } = string.Empty;
        public Address Address { get; set; } = new();
    }

    private sealed class BillingPeriod
    {
        public DateOnly StartDate { get; set; }
        public DateOnly EndDate { get; set; }
        public DateOnly? OptionalStartDate { get; set; }
        public DateOnly? OptionalEndDate { get; set; }
        public bool IsPartialPeriod { get; set; }
    }

    private static SqlCheckConstraintBuilder CreateBuilder(
        SqlDialect dialect = SqlDialect.PostgreSql,
        bool delimitIdentifiers = true) => new()
        {
            Dialect = dialect,
            IdentifierCase = SqlIdentifierCase.LowerSnakeCase,
            DelimitIdentifiers = delimitIdentifiers
        };

    [Theory]
    [InlineData(true, """CASE WHEN "is_override_allowed" = 0 THEN "is_overridable" = 0 ELSE 1 END""")]
    [InlineData(false, "CASE WHEN is_override_allowed = 0 THEN is_overridable = 0 ELSE 1 END")]
    public void Case_WithNumericElse_GeneratesExpectedSql(bool delimitIdentifiers, string expected)
    {
        var cc = CreateBuilder(delimitIdentifiers: delimitIdentifiers);
        var policy = cc.For<AppPolicy>();

        cc.Case()
            .When(policy.Column(x => x.IsOverrideAllowed).EqualTo(0))
            .Then(policy.Column(x => x.IsOverridable).EqualTo(0))
            .EndWithElse(1)
            .ShouldRender(expected);
    }

    [Theory]
    [InlineData(true, """
                      "is_override_allowed" = 0
                      """)]
    [InlineData(false, "is_override_allowed = 0")]
    public void ImplicitStringConversion_AssignsDirectlyToString(bool delimitIdentifiers, string expected)
    {
        var cc = CreateBuilder(delimitIdentifiers: delimitIdentifiers);
        var policy = cc.For<AppPolicy>();

        string sql = policy.Column(x => x.IsOverrideAllowed).EqualTo(0);

        sql.ShouldBe(expected);
    }

    [Theory]
    [InlineData(SqlDialect.PostgreSql, true, """length("code") BETWEEN 3 AND 50""")]
    [InlineData(SqlDialect.SqlServer, true, "LEN([code]) BETWEEN 3 AND 50")]
    [InlineData(SqlDialect.MySql, true, "CHAR_LENGTH(`code`) BETWEEN 3 AND 50")]
    [InlineData(SqlDialect.Oracle, true, """LENGTH("code") BETWEEN 3 AND 50""")]
    [InlineData(SqlDialect.Sqlite, true, """LENGTH("code") BETWEEN 3 AND 50""")]
    [InlineData(SqlDialect.PostgreSql, false, "length(code) BETWEEN 3 AND 50")]
    [InlineData(SqlDialect.SqlServer, false, "LEN(code) BETWEEN 3 AND 50")]
    [InlineData(SqlDialect.MySql, false, "CHAR_LENGTH(code) BETWEEN 3 AND 50")]
    [InlineData(SqlDialect.Oracle, false, "LENGTH(code) BETWEEN 3 AND 50")]
    [InlineData(SqlDialect.Sqlite, false, "LENGTH(code) BETWEEN 3 AND 50")]
    public void Length_Between_RespectsDialect(SqlDialect dialect, bool delimitIdentifiers, string expected)
    {
        var cc = CreateBuilder(dialect, delimitIdentifiers);
        var policy = cc.For<AppPolicy>();

        policy.Column(x => x.Code).Length().Between(3, 50).ShouldRender(expected);
    }

    [Theory]
    [InlineData(true, """("unit_price" - "discount") * "quantity" > 0""")]
    [InlineData(false, "(unit_price - discount) * quantity > 0")]
    public void Math_PreservesOperatorPrecedence(bool delimitIdentifiers, string expected)
    {
        var cc = CreateBuilder(delimitIdentifiers: delimitIdentifiers);
        var line = cc.For<InvoiceLine>();

        line.Column(x => x.UnitPrice)
            .Math()
            .Minus(x => x.Discount)
            .MultiplyBy(x => x.Quantity)
            .GreaterThan(0)
            .ShouldRender(expected);
    }

    [Theory]
    [InlineData(true, """
                      "balance" + "remaining" - "tax" = 50
                      """)]
    [InlineData(false, "balance + remaining - tax = 50")]
    public void Math_FlatAdditionAndSubtraction_AvoidsExtraParentheses(bool delimitIdentifiers, string expected)
    {
        var cc = CreateBuilder(delimitIdentifiers: delimitIdentifiers);
        var line = cc.For<InvoiceLine>();

        line.Column(x => x.Balance)
            .Math()
            .Plus(x => x.Remaining)
            .Minus(x => x.Tax)
            .EqualTo(50)
            .ShouldRender(expected);
    }

    [Theory]
    [InlineData(true, """
                      "status" IN (1, 2)
                      """, """
                           "status" NOT IN (3)
                           """)]
    [InlineData(false, "status IN (1, 2)", "status NOT IN (3)")]
    public void In_And_NotIn_WithEnums_GenerateIntegerList(
        bool delimitIdentifiers,
        string expectedIn,
        string expectedNotIn)
    {
        var cc = CreateBuilder(delimitIdentifiers: delimitIdentifiers);
        var shipment = cc.For<Shipment>();

        shipment.Column(x => x.Status).In(TestStatus.Draft, TestStatus.Active)
            .ShouldRender(expectedIn);

        shipment.Column(x => x.Status).NotIn(TestStatus.Archived)
            .ShouldRender(expectedNotIn);
    }

    [Theory]
    [InlineData(true, """("status" <> 2 OR "dispatched_at" IS NOT NULL)""", """
                                                                            "billing_country" = "shipping_country"
                                                                            """)]
    [InlineData(false, "(status <> 2 OR dispatched_at IS NOT NULL)", "billing_country = shipping_country")]
    public void Or_IsNotNull_And_EqualToColumn_GenerateExpectedSql(
        bool delimitIdentifiers,
        string expectedOr,
        string expectedColEq)
    {
        var cc = CreateBuilder(delimitIdentifiers: delimitIdentifiers);
        var shipment = cc.For<Shipment>();

        cc.Or(
            shipment.Column(x => x.Status).NotEqualTo(TestStatus.Active),
            shipment.Column(x => x.DispatchedAt).IsNotNull()
        ).ShouldRender(expectedOr);

        shipment.Column(x => x.BillingCountry).EqualTo(x => x.ShippingCountry)
            .ShouldRender(expectedColEq);
    }

    [Theory]
    [InlineData(true, """length("address_country") = 2""", """length("address__country") = 2""")]
    [InlineData(false, "length(address_country) = 2", "length(address__country) = 2")]
    public void NestedColumn_SupportsDefaultAndCustomSeparator(
        bool delimitIdentifiers,
        string expectedDefault,
        string expectedCustom)
    {
        var cc = CreateBuilder(delimitIdentifiers: delimitIdentifiers);
        var shipment = cc.For<Shipment>();

        var customCc = new SqlCheckConstraintBuilder
        {
            Dialect = SqlDialect.PostgreSql,
            IdentifierCase = SqlIdentifierCase.LowerSnakeCase,
            DelimitIdentifiers = delimitIdentifiers,
            NestedSeparator = "__"
        };

        var customShipment = customCc.For<Shipment>();

        shipment.NestedColumn(x => x.Address.Country).Length().EqualTo(2)
            .ShouldRender(expectedDefault);

        customShipment.NestedColumn(x => x.Address.Country).Length().EqualTo(2)
            .ShouldRender(expectedCustom);

        customShipment.Column(x => x.BillingCountry).EqualTo(customShipment.NestedColumn(x => x.Address.Country))
            .ShouldRender(delimitIdentifiers
                ? """
                  "billing_country" = "address__country"
                  """
                : "billing_country = address__country");
    }

    [Fact]
    public void WithDelimiter_And_WithoutDelimiter_OverrideBuilderDefault()
    {
        var cc = CreateBuilder(delimitIdentifiers: true);
        var policy = cc.For<AppPolicy>();

        policy.Column(x => x.Code).WithoutDelimiter().Length().EqualTo(5)
            .ShouldRender("length(code) = 5");

        var undelimitedCc = CreateBuilder(delimitIdentifiers: false);
        undelimitedCc.For<AppPolicy>().Column(x => x.Code).WithDelimiter().Length().EqualTo(5)
            .ShouldRender("""length("code") = 5""");
    }

    [Fact]
    public void Column_WithNestedExpression_ThrowsArgumentException()
    {
        var cc = CreateBuilder(delimitIdentifiers: false);
        var shipment = cc.For<Shipment>();

        Should.Throw<ArgumentException>(() => shipment.Column(x => x.Address.Country));
        Should.Throw<ArgumentException>(() => shipment.Column(x => x.BillingCountry).EqualTo(x => x.Address.Country));
    }

    [Theory]
    [InlineData(true, """
                      "is_active" = TRUE
                      """, """
                           "tenant_id" IS NOT NULL
                           """)]
    [InlineData(false, "is_active = TRUE", "tenant_id IS NOT NULL")]
    public void Boolean_And_RawStringColumnFallback_GenerateExpectedSql(
        bool delimitIdentifiers,
        string expectedBool,
        string expectedFallback)
    {
        var cc = CreateBuilder(delimitIdentifiers: delimitIdentifiers);
        var policy = cc.For<AppPolicy>();

        policy.Column(x => x.IsActive).EqualTo(true).ShouldRender(expectedBool);
        cc.RawColumn<Guid>("tenant_id").IsNotNull().ShouldRender(expectedFallback);
    }

    [Theory]
    [InlineData(true, "[is_active] = 1", "[is_active] = 0")]
    [InlineData(false, "is_active = 1", "is_active = 0")]
    public void SqlServer_Boolean_GeneratesBitLiterals(
        bool delimitIdentifiers,
        string expectedTrue,
        string expectedFalse)
    {
        var cc = CreateBuilder(SqlDialect.SqlServer, delimitIdentifiers);
        var policy = cc.For<AppPolicy>();

        policy.Column(x => x.IsActive).EqualTo(true).ShouldRender(expectedTrue);
        policy.Column(x => x.IsActive).EqualTo(false).ShouldRender(expectedFalse);
    }

    [Fact]
    public void EqualToNull_And_NotEqualToNull_GenerateIsNullAndIsNotNull()
    {
        var cc = CreateBuilder(delimitIdentifiers: false);
        var shipment = cc.For<Shipment>();

        shipment.Column(x => x.DispatchedAt).EqualTo(null).ShouldRender("dispatched_at IS NULL");
        shipment.Column(x => x.DispatchedAt).NotEqualTo(null).ShouldRender("dispatched_at IS NOT NULL");
    }

    [Fact]
    public void TemporalLiterals_AreFormattedAsQuotedIsoStrings()
    {
        var cc = CreateBuilder(delimitIdentifiers: false);
        var shipment = cc.For<Shipment>();

        shipment.Column(x => x.DispatchedAt)
            .GreaterThanOrEqual(new DateTime(2026, 1, 15, 8, 30, 0))
            .ShouldRender("dispatched_at >= '2026-01-15 08:30:00'");

        cc.RawColumn<DateOnly>("start_date")
            .GreaterThan(new DateOnly(2026, 1, 1))
            .ShouldRender("start_date > '2026-01-01'");
    }

    [Fact]
    public void TypedShadowColumn_SupportsLengthAndMath()
    {
        var cc = CreateBuilder(delimitIdentifiers: false);

        cc.RawColumn<string>("code").Length().EqualTo(5).ShouldRender("length(code) = 5");
        cc.RawColumn<decimal>("price").Math().GreaterThan(0).ShouldRender("price > 0");
    }

    [Fact]
    public void Math_ColumnComparison_GeneratesExpectedSql()
    {
        var cc = CreateBuilder(delimitIdentifiers: false);
        var line = cc.For<InvoiceLine>();

        line.Column(x => x.UnitPrice)
            .Math()
            .Minus(x => x.Discount)
            .GreaterThan(x => x.Tax)
            .ShouldRender("unit_price - discount > tax");
    }

    [Fact]
    public void In_WithNullElement_ThrowsArgumentException()
    {
        var cc = CreateBuilder(delimitIdentifiers: false);
        var policy = cc.For<AppPolicy>();

        Should.Throw<ArgumentException>(() => policy.Column(x => x.Code).In("A", null!));
    }

    [Fact]
    public void StringHelpers_Like_Trim_Lower_Upper_GenerateExpectedSql()
    {
        var cc = CreateBuilder(delimitIdentifiers: false);
        var policy = cc.For<AppPolicy>();

        policy.Column(x => x.Code).Like("POL-%").ShouldRender("code LIKE 'POL-%'");
        policy.Column(x => x.Code).NotLike("% %").ShouldRender("code NOT LIKE '% %'");
        policy.Column(x => x.Code).Trim().Length().GreaterThan(0).ShouldRender("length(TRIM(code)) > 0");
        policy.Column(x => x.Code).Lower().EqualTo("abc").ShouldRender("LOWER(code) = 'abc'");
        policy.Column(x => x.Code).Upper().EqualTo("ABC").ShouldRender("UPPER(code) = 'ABC'");
    }

    [Theory]
    [InlineData(SqlDialect.PostgreSql, "length(TRIM(code)) > 0")]
    [InlineData(SqlDialect.SqlServer, "LEN(TRIM(code)) > 0")]
    [InlineData(SqlDialect.MySql, "CHAR_LENGTH(TRIM(code)) > 0")]
    [InlineData(SqlDialect.Sqlite, "LENGTH(TRIM(code)) > 0")]
    public void Trim_Length_GreaterThanZero_RespectsDialect(SqlDialect dialect, string expected)
    {
        var cc = CreateBuilder(dialect, delimitIdentifiers: false);
        var policy = cc.For<AppPolicy>();

        policy.Column(x => x.Code).Trim().Length().GreaterThan(0).ShouldRender(expected);
    }

    [Fact]
    public void Trim_IsNotNull_ForOracle_GeneratesExpectedSql()
    {
        var cc = CreateBuilder(SqlDialect.Oracle, delimitIdentifiers: false);
        var policy = cc.For<AppPolicy>();

        policy.Column(x => x.Code).Trim().IsNotNull().ShouldRender("TRIM(code) IS NOT NULL");
    }

    [Fact]
    public void Coalesce_BetweenColumns_And_CaseRange_GenerateExpectedSql()
    {
        var cc = CreateBuilder(delimitIdentifiers: false);
        var line = cc.For<InvoiceLine>();

        line.Column(x => x.Discount).Coalesce(0).LessThanOrEqual(x => x.UnitPrice)
            .ShouldRender("COALESCE(discount, 0) <= unit_price");

        line.Column(x => x.Discount).Between(x => x.Tax, x => x.UnitPrice)
            .ShouldRender("discount BETWEEN tax AND unit_price");

        cc.Case()
            .When(line.Column(x => x.Quantity).GreaterThan(10))
            .Then(1)
            .EndWithElse(0)
            .ShouldRender("CASE WHEN quantity > 10 THEN 1 ELSE 0 END");
    }

    [Fact]
    public void Abs_OnMath_GeneratesExpectedSql()
    {
        var cc = CreateBuilder(delimitIdentifiers: false);
        var line = cc.For<InvoiceLine>();

        line.Column(x => x.Balance)
            .Math()
            .Minus(x => x.Remaining)
            .Abs()
            .LessThanOrEqual(0.01m)
            .ShouldRender("ABS(balance - remaining) <= 0.01");
    }

    [Fact]
    public void RawPredicate_ComposesInAndAndCase()
    {
        var cc = CreateBuilder(delimitIdentifiers: false);
        var policy = cc.For<AppPolicy>();

        cc.And(
            policy.Column(x => x.IsActive).EqualTo(true),
            cc.RawPredicate("code ~ '^[A-Z0-9_]+$'")
        ).ShouldRender("(is_active = TRUE AND code ~ '^[A-Z0-9_]+$')");

        cc.Case()
            .When(cc.RawPredicate("is_override_allowed = 0"))
            .Then(1)
            .EndWithElse(0)
            .ShouldRender("CASE WHEN is_override_allowed = 0 THEN 1 ELSE 0 END");
    }

    [Fact]
    public void EnumAsString_And_EnumAsNumeric_FormatEnumLiterals()
    {
        var cc = CreateBuilder(delimitIdentifiers: false);
        var shipment = cc.For<Shipment>();

        shipment.Column(x => x.Status).EnumAsString().In(TestStatus.Draft, TestStatus.Active)
            .ShouldRender("status IN ('Draft', 'Active')");

        shipment.Column(x => x.Status).EnumAsString().EqualTo(TestStatus.Archived)
            .ShouldRender("status = 'Archived'");

        shipment.Column(x => x.Status).EnumAsString().EnumAsNumeric().In(TestStatus.Draft, TestStatus.Active)
            .ShouldRender("status IN (1, 2)");
    }

    [Fact]
    public void RawColumn_And_RawColumnComparisons_IgnoreIdentifierCase()
    {
        var cc = new SqlCheckConstraintBuilder
        {
            Dialect = SqlDialect.PostgreSql,
            IdentifierCase = SqlIdentifierCase.UpperSnakeCase,
            DelimitIdentifiers = true
        };

        var policy = cc.For<AppPolicy>();

        cc.RawColumn<string>("myCustom_Col").IsNotNull()
            .ShouldRender("""
                          "myCustom_Col" IS NOT NULL
                          """);

        policy.Column(x => x.Code).EqualToRawColumn("usr_Email")
            .ShouldRender("""
                          "CODE" = "usr_Email"
                          """);
    }

    [Fact]
    public void Coalesce_WithFallbackColumn_GeneratesExpectedSql()
    {
        var cc = CreateBuilder(delimitIdentifiers: false);
        var line = cc.For<InvoiceLine>();

        line.Column(x => x.Discount).Coalesce(x => x.Tax).LessThanOrEqual(x => x.UnitPrice)
            .ShouldRender("COALESCE(discount, tax) <= unit_price");
    }

    [Theory]
    [InlineData(SqlDialect.PostgreSql, true, """(NOT ("is_override_allowed" = FALSE) OR "is_overridable" = FALSE)""")]
    [InlineData(SqlDialect.Oracle, true, """(NOT ("is_override_allowed" = 0) OR "is_overridable" = 0)""")]
    [InlineData(SqlDialect.SqlServer, true, "(NOT ([is_override_allowed] = 0) OR [is_overridable] = 0)")]
    public void If_Then_GeneratesImplicationPredicate(SqlDialect dialect, bool delimitIdentifiers, string expected)
    {
        var cc = CreateBuilder(dialect, delimitIdentifiers);
        var policy = cc.For<AppPolicy>();

        if (dialect == SqlDialect.Oracle)
        {
            cc.If(policy.Column(x => x.IsOverrideAllowed).EqualTo(0))
                .Then(policy.Column(x => x.IsOverridable).EqualTo(0))
                .ShouldRender(expected);
        }
        else
        {
            cc.If(policy.Column(x => x.IsActive).EqualTo(false))
                .Then(policy.Column(x => x.IsActive).EqualTo(false))
                .ShouldRender(expected.Replace("is_override_allowed", "is_active")
                    .Replace("is_overridable", "is_active"));
        }
    }

    [Fact]
    public void GenericSqlCheckConstraintBuilder_ComposesColumnsIfAndCase()
    {
        var cc = new SqlCheckConstraintBuilder<InvoiceLine>
        {
            Dialect = SqlDialect.PostgreSql,
            IdentifierCase = SqlIdentifierCase.LowerSnakeCase,
            DelimitIdentifiers = true
        };

        cc.If(cc.Column(x => x.Discount).GreaterThan(0))
            .Then(cc.Column(x => x.UnitPrice).GreaterThan(0))
            .ShouldRender("""(NOT ("discount" > 0) OR "unit_price" > 0)""");

        cc.Column(x => x.Discount).LessThanOrEqual(
            cc.Case()
                .When(cc.Column(x => x.UnitPrice).GreaterThan(100)).Then(50)
                .EndWithElse(10))
            .ShouldRender("""
                          "discount" <= (CASE WHEN "unit_price" > 100 THEN 50 ELSE 10 END)
                          """);

        cc.Case()
            .When(cc.Column(x => x.UnitPrice).GreaterThan(0)).Then(1)
            .EndWithElse(0)
            .EqualTo(1)
            .ShouldRender("""(CASE WHEN "unit_price" > 0 THEN 1 ELSE 0 END) = 1""");
    }

    [Fact]
    public void ColumnRawPredicate_SupportsPostfixAndFormattedLambda()
    {
        var pg = new SqlCheckConstraintBuilder<AppPolicy>
        {
            Dialect = SqlDialect.PostgreSql,
            IdentifierCase = SqlIdentifierCase.LowerSnakeCase,
            DelimitIdentifiers = true
        };

        pg.Column(x => x.Code).RawPredicate("~ '^ORD-[0-9]+$'")
            .ShouldRender("""
                          "code" ~ '^ORD-[0-9]+$'
                          """);

        var oracle = new SqlCheckConstraintBuilder<AppPolicy>
        {
            Dialect = SqlDialect.Oracle,
            IdentifierCase = SqlIdentifierCase.UpperSnakeCase,
            DelimitIdentifiers = true
        };

        oracle.Column(x => x.Code).RawPredicate(col => $"REGEXP_LIKE({col}, '^ORD-[0-9]+$')")
            .ShouldRender("""REGEXP_LIKE("CODE", '^ORD-[0-9]+$')""");
    }

    [Theory]
    [InlineData(true, "\"is_active\" = 1", "\"is_active\" = 0")]
    [InlineData(false, "is_active = 1", "is_active = 0")]
    public void Oracle_Boolean_GeneratesNumericLiterals(
        bool delimitIdentifiers,
        string expectedTrue,
        string expectedFalse)
    {
        var cc = CreateBuilder(SqlDialect.Oracle, delimitIdentifiers);
        var policy = cc.For<AppPolicy>();

        policy.Column(x => x.IsActive).EqualTo(true).ShouldRender(expectedTrue);
        policy.Column(x => x.IsActive).EqualTo(false).ShouldRender(expectedFalse);
    }

    [Fact]
    public void LargeInt64AndUInt64Enums_DoNotOverflow()
    {
        var cc = CreateBuilder(SqlDialect.PostgreSql, delimitIdentifiers: false);

        cc.RawColumn<LargeStatus>("status").EqualTo(LargeStatus.Huge)
            .ShouldRender("status = 5000000000");

        cc.RawColumn<UnsignedLargeStatus>("u_status").EqualTo(UnsignedLargeStatus.Maxed)
            .ShouldRender("u_status = 10000000000");
    }

    [Fact]
    public void EdgeCases_MySqlBackslash_TimeSpan_EnumRange_NestedPredicates_AndNonFiniteFloats()
    {
        var mysql = CreateBuilder(SqlDialect.MySql, delimitIdentifiers: false);
        mysql.RawColumn<string>("path").EqualTo(@"C:\temp\'x")
            .ShouldRender(@"path = 'C:\\temp\\''x'");

        var pg = CreateBuilder(SqlDialect.PostgreSql, delimitIdentifiers: false);
        pg.RawColumn<TimeSpan>("timeout").GreaterThan(TimeSpan.FromMinutes(5))
            .ShouldRender("timeout > '00:05:00'");

        pg.RawColumn<TestStatus>("status").EnumAsString().Between(TestStatus.Draft, TestStatus.Active)
            .ShouldRender("status BETWEEN 'Draft' AND 'Active'");

        pg.RawColumn<bool>("flag").IsNull().EqualTo(false)
            .ShouldRender("(flag IS NULL) = FALSE");

        Should.Throw<ArgumentOutOfRangeException>(() =>
            ((string)pg.RawColumn<double>("score").GreaterThan(double.NaN)));

        // Right-hand Divide / Modulo parenthesization preserves non-associative precedence
        var line = pg.For<InvoiceLine>();
        line.Column(x => x.UnitPrice)
            .Math()
            .MultiplyBy(line.Column(x => x.Tax).Math().DivideBy(x => x.Quantity))
            .GreaterThan(0m)
            .ShouldRender("unit_price * (tax / quantity) > 0");

        // Uninitialized numeric node and invalid dialect fail fast
        Should.Throw<ArgumentException>(() => line.Column(x => x.Quantity).Math().GreaterThan(default(SqlNumericValue)));
        var badDialectBuilder = new SqlCheckConstraintBuilder<InvoiceLine>
        {
            Dialect = (SqlDialect)250,
            IdentifierCase = SqlIdentifierCase.LowerSnakeCase,
            DelimitIdentifiers = true
        };
        Should.Throw<ArgumentOutOfRangeException>(() => (string)badDialectBuilder.Column(x => x.Quantity).GreaterThan(0));
    }

    [Fact]
    public void ExpressionComparisons_And_ReusedCaseBranches_RenderValidSqlInsteadOfQuotedLiterals()
    {
        var cc = CreateBuilder(delimitIdentifiers: true);
        var policy = cc.For<AppPolicy>();

        var expr1 = cc.Case().When(policy.Column(x => x.IsOverrideAllowed).EqualTo(1)).Then(1).EndWithElse(0);
        var expr2 = cc.Case().When(policy.Column(x => x.IsOverridable).EqualTo(1)).Then(1).EndWithElse(0);
        var strCase = cc.Case().When(policy.Column(x => x.IsActive).EqualTo(true)).Then("'ACTIVE'").EndWithElse("'INACTIVE'");

        expr1.EqualTo(expr2).ShouldRender(
            """(CASE WHEN "is_override_allowed" = 1 THEN 1 ELSE 0 END) = (CASE WHEN "is_overridable" = 1 THEN 1 ELSE 0 END)""");
        expr1.GreaterThan(expr2).ShouldRender(
            """(CASE WHEN "is_override_allowed" = 1 THEN 1 ELSE 0 END) > (CASE WHEN "is_overridable" = 1 THEN 1 ELSE 0 END)""");
        policy.Column(x => x.Code).EqualTo(strCase).ShouldRender(
            """ "code" = (CASE WHEN "is_active" = TRUE THEN '''ACTIVE''' ELSE '''INACTIVE''' END)""".TrimStart());

        // Reusing a partial Case() branch must not leak across sibling branches
        var shared = cc.Case().When(policy.Column(x => x.IsOverrideAllowed).EqualTo(1)).Then(1);
        var branchA = shared.When(policy.Column(x => x.IsOverridable).EqualTo(1)).Then(2).EndWithElse(0);
        var branchB = shared.When(policy.Column(x => x.IsActive).EqualTo(true)).Then(3).EndWithElse(0);
        ((string)branchA).ShouldContain("THEN 2");
        ((string)branchB).ShouldContain("THEN 3");
        ((string)branchB).ShouldNotContain("THEN 2");
    }

    private sealed class HalfEntity { public Half Score { get; set; } }

    [Fact]
    public void SqlCheckRenderer_RejectsUnsafeUnquotedColumns_NullBytes_AndNonFiniteHalf()
    {
        var unquoted = CreateBuilder(delimitIdentifiers: false);
        var uPolicy = unquoted.For<AppPolicy>();

        Should.Throw<ArgumentException>(() => (string)unquoted.RawColumn<int>("amount >= 0) OR (1=1 --").GreaterThan(0));
        Should.Throw<ArgumentException>(() => (string)uPolicy.Column(x => x.Code).EqualTo("bad\0str"));

        var quoted = CreateBuilder(delimitIdentifiers: true);
        var half = quoted.For<HalfEntity>();
        ((string)half.Column(x => x.Score).GreaterThan((Half)1.5)).ShouldBe("\"score\" > 1.5");
        Should.Throw<ArgumentOutOfRangeException>(() => (string)half.Column(x => x.Score).GreaterThan(Half.NaN));
    }

    private sealed class DurationEntity { public TimeSpan Offset { get; set; } }

    [Fact]
    public void SqlCheckRenderer_PostgresNegativeMultiDayTimeSpan_SignsBothDaysAndTimePart()
    {
        var pg = CreateBuilder(SqlDialect.PostgreSql, delimitIdentifiers: true);
        var entity = pg.For<DurationEntity>();
        ((string)entity.Column(x => x.Offset).GreaterThan(TimeSpan.FromHours(-25)))
            .ShouldBe("\"offset\" > '-1 -01:00:00'");
        ((string)entity.Column(x => x.Offset).GreaterThan(TimeSpan.FromHours(25)))
            .ShouldBe("\"offset\" > '1 01:00:00'");
    }

    [Fact]
    public void SqlCheckRenderer_TurkishLocale_UsesInvariantPascalAndCamelCase()
    {
        var original = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("tr-TR");
            var pascalBuilder = new SqlCheckConstraintBuilder
            {
                Dialect = SqlDialect.PostgreSql,
                IdentifierCase = SqlIdentifierCase.PascalCase,
                DelimitIdentifiers = true
            };
            var camelBuilder = new SqlCheckConstraintBuilder
            {
                Dialect = SqlDialect.PostgreSql,
                IdentifierCase = SqlIdentifierCase.CamelCase,
                DelimitIdentifiers = true
            };

            ((string)pascalBuilder.For<AppPolicy>().Column(x => x.IsActive).EqualTo(true)).ShouldBe("\"IsActive\" = TRUE");
            ((string)camelBuilder.For<AppPolicy>().Column(x => x.IsActive).EqualTo(true)).ShouldBe("\"isActive\" = TRUE");
#pragma warning disable CS0618
            new SharpPersistence.Generators.SqlCheckConstraintGenerator(Rdbms.PostgreSql, SqlNamingConvention.PascalCase)
                .EqualTo("is_active", true).ShouldBe("\"IsActive\" = TRUE");
#pragma warning restore CS0618
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void LegacySqlCheckConstraintGenerator_ValidatesUnquotedIdentifiers_AndUsesNumericBooleansOnOracleAndSqlServer()
    {
#pragma warning disable CS0618
        var oracle = new SharpPersistence.Generators.SqlCheckConstraintGenerator(Rdbms.Oracle, SqlNamingConvention.PascalCase);
        var sqlServer = new SharpPersistence.Generators.SqlCheckConstraintGenerator(Rdbms.SqlServer, SqlNamingConvention.PascalCase);

        oracle.EqualTo("is_active", true).ShouldBe("\"IsActive\" = 1");
        oracle.NotEqualTo("is_active", false).ShouldBe("\"IsActive\" <> 0");
        sqlServer.EqualTo("is_active", true).ShouldBe("[IsActive] = 1");

        Should.Throw<ArgumentException>(() =>
            oracle.EqualTo("id = 1 OR 1=1 --", true, delimitLeftOperand: false));
#pragma warning restore CS0618
    }

    [Theory]
    [InlineData("orders.updated_at_utc")]
    [InlineData("public.orders.updated_at_utc")]
    public void Builder_UnquotedDottedColumnIdentifiers_AreAllowed(string identifier)
    {
        var builder = CreateBuilder(delimitIdentifiers: false);
        builder.RawColumn<string>(identifier).IsNull().ShouldRender($"{identifier} IS NULL");
    }

    [Theory]
    [InlineData(".updated_at_utc")]
    [InlineData("orders.")]
    [InlineData("orders..updated_at_utc")]
    [InlineData("orders.1updated_at_utc")]
    [InlineData("orders.updated_at_utc; DROP TABLE orders")]
    public void Builder_UnquotedMalformedDottedColumnIdentifiers_Throw(string identifier)
    {
        var builder = CreateBuilder(delimitIdentifiers: false);
        Should.Throw<ArgumentException>(() => (string)builder.RawColumn<string>(identifier).IsNull());
    }

    [Theory]
    [InlineData(SqlDialect.PostgreSql, false, "end_date - start_date < 364")]
    [InlineData(SqlDialect.PostgreSql, true, "\"end_date\" - \"start_date\" < 364")]
    [InlineData(SqlDialect.Oracle, false, "end_date - start_date < 364")]
    [InlineData(SqlDialect.SqlServer, false, "DATEDIFF(day, start_date, end_date) < 364")]
    [InlineData(SqlDialect.MySql, false, "DATEDIFF(end_date, start_date) < 364")]
    [InlineData(SqlDialect.Sqlite, false, "(julianday(end_date) - julianday(start_date)) < 364")]
    public void DateOnlyMinus_AllDialects_GeneratesExpectedSql(SqlDialect dialect, bool delimitIdentifiers, string expected)
    {
        var cc = CreateBuilder(dialect, delimitIdentifiers);
        var e = cc.For<BillingPeriod>();

        e.Column(x => x.EndDate).Minus(x => x.StartDate).LessThan(364).ShouldRender(expected);
    }

    [Fact]
    public void DateOnlyMinus_NullableAndColumnBuilderOverloads_GenerateExpectedSql()
    {
        var cc = CreateBuilder(SqlDialect.PostgreSql, delimitIdentifiers: false);
        var e = cc.For<BillingPeriod>();

        e.Column(x => x.EndDate).Minus(x => x.OptionalStartDate).GreaterThanOrEqual(0)
            .ShouldRender("end_date - optional_start_date >= 0");
        e.Column(x => x.OptionalEndDate).Minus(x => x.StartDate).EqualTo(30)
            .ShouldRender("optional_end_date - start_date = 30");
        e.Column(x => x.OptionalEndDate).Minus(x => x.OptionalStartDate).Between(1, 365)
            .ShouldRender("optional_end_date - optional_start_date BETWEEN 1 AND 365");

        e.Column(x => x.EndDate).Minus(e.Column(x => x.StartDate)).EqualTo(364)
            .ShouldRender("end_date - start_date = 364");
        e.Column(x => x.EndDate).Minus(e.Column(x => x.OptionalStartDate)).EqualTo(364)
            .ShouldRender("end_date - optional_start_date = 364");
        e.Column(x => x.OptionalEndDate).Minus(e.Column(x => x.StartDate)).EqualTo(364)
            .ShouldRender("optional_end_date - start_date = 364");
        e.Column(x => x.OptionalEndDate).Minus(e.Column(x => x.OptionalStartDate)).EqualTo(364)
            .ShouldRender("optional_end_date - optional_start_date = 364");

        cc.RawColumn<DateOnly>("period_end").Minus(cc.RawColumn<DateOnly>("period_start")).LessThan(366)
            .ShouldRender("period_end - period_start < 366");
    }

    [Theory]
    [InlineData(SqlDialect.PostgreSql, "(end_date - start_date) + 1 >= 365", "(end_date - start_date) * 2 < 730")]
    [InlineData(SqlDialect.Oracle, "(end_date - start_date) + 1 >= 365", "(end_date - start_date) * 2 < 730")]
    [InlineData(SqlDialect.SqlServer, "DATEDIFF(day, start_date, end_date) + 1 >= 365", "DATEDIFF(day, start_date, end_date) * 2 < 730")]
    [InlineData(SqlDialect.MySql, "DATEDIFF(end_date, start_date) + 1 >= 365", "DATEDIFF(end_date, start_date) * 2 < 730")]
    [InlineData(SqlDialect.Sqlite, "(julianday(end_date) - julianday(start_date)) + 1 >= 365", "(julianday(end_date) - julianday(start_date)) * 2 < 730")]
    public void DateOnlyMinus_ChainedArithmetic_WrapsOnlyWhenNeeded(
        SqlDialect dialect,
        string expectedPlus,
        string expectedMultiply)
    {
        var cc = CreateBuilder(dialect, delimitIdentifiers: false);
        var e = cc.For<BillingPeriod>();
        var daySpan = e.Column(x => x.EndDate).Minus(x => x.StartDate);

        daySpan.Plus(1).GreaterThanOrEqual(365).ShouldRender(expectedPlus);
        daySpan.MultiplyBy(2).LessThan(730).ShouldRender(expectedMultiply);
    }

    [Fact]
    public void DateOnlyMinus_ComposedInPartialPeriodConstraint_GeneratesExpectedSql()
    {
        var cc = CreateBuilder(SqlDialect.PostgreSql, delimitIdentifiers: false);
        var e = cc.For<BillingPeriod>();
        var daySpan = e.Column(x => x.EndDate).Minus(x => x.StartDate);

        var sql = cc.Or(
            cc.And(
                e.Column(x => x.IsPartialPeriod).EqualTo(true),
                daySpan.LessThan(364)),
            cc.And(
                e.Column(x => x.IsPartialPeriod).EqualTo(false),
                cc.Or(
                    daySpan.EqualTo(364),
                    daySpan.EqualTo(365))));

        sql.ShouldRender(
            "((is_partial_period = TRUE AND end_date - start_date < 364) OR (is_partial_period = FALSE AND (end_date - start_date = 364 OR end_date - start_date = 365)))");
    }
}

internal static class SqlBuiltExpressionTestExtensions
{
    public static void ShouldRender(this SqlBuiltExpression expression, string expected)
        => ((string)expression).ShouldBe(expected);
}