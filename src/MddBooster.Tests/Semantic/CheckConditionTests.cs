using MddBooster.Core.Semantic;

namespace MddBooster.Tests.Semantic;

/// <summary>
/// A CHECK constraint's condition in each dialect. The SQL Server expectations are the shapes that server keeps — read back
/// from <c>sys.check_constraints</c> on SQL Server 2022 and compared with a second deployment that found nothing to change.
/// </summary>
public class CheckConditionTests
{
    private static readonly Dictionary<string, string> Types = new()
    {
        ["qty"] = "integer", ["price"] = "decimal", ["code"] = "string", ["active"] = "boolean", ["starts"] = "date", ["at"] = "timestamp",
    };

    private static PortableExpression.Result Translate(string expression, SqlDialect dialect) =>
        PortableExpression.TranslateCheck(expression, dialect,
            dialect == SqlDialect.SqlServer ? c => $"[{c}]" : c => c, fieldType: Types.GetValueOrDefault);

    [Theory]
    [InlineData("qty > 0", "[qty] > 0")]
    [InlineData("qty IN (1, 2, 3)", "[qty] = 3 OR [qty] = 2 OR [qty] = 1")]
    [InlineData("qty in (1)", "[qty] = 1")]
    [InlineData("code NOT IN ('a', 'b')", "NOT ([code] = N'b' OR [code] = N'a')")]
    [InlineData("qty NOT IN (1)", "NOT [qty] = 1")]
    [InlineData("qty BETWEEN 1 AND 5", "[qty] >= 1 AND [qty] <= 5")]
    [InlineData("qty NOT BETWEEN 1 AND 5", "NOT ([qty] >= 1 AND [qty] <= 5)")]
    [InlineData("qty BETWEEN 1 AND 5 AND price > 0", "[qty] >= 1 AND [qty] <= 5 AND [price] > 0")]
    [InlineData("qty BETWEEN 1 AND 5 OR price > 0", "([qty] >= 1 AND [qty] <= 5) OR [price] > 0")]
    [InlineData("price > 0 AND qty IN (1, 2)", "[price] > 0 AND ([qty] = 2 OR [qty] = 1)")]
    [InlineData("qty + 1 IN (1, 2)", "[qty] + 1 = 2 OR [qty] + 1 = 1")]
    [InlineData("NOT (qty = 0)", "NOT [qty] = 0")]
    [InlineData("NOT ((qty = 0 AND price = 0))", "NOT ([qty] = 0 AND [price] = 0)")]
    [InlineData("NOT (NOT qty = 0)", "[qty] = 0")]
    [InlineData("NOT (code NOT LIKE 'A%')", "[code] LIKE N'A%'")]
    [InlineData("code NOT LIKE 'A%'", "NOT [code] LIKE N'A%'")]
    [InlineData("starts IS NOT NULL OR (qty > 0)", "[starts] IS NOT NULL OR [qty] > 0")]
    [InlineData("active", "[active] = 1")]
    [InlineData("NOT active OR qty > 0", "NOT [active] = 1 OR [qty] > 0")]
    [InlineData("active = true", "[active] = 1")]
    [InlineData("true", "1 = 1")]
    [InlineData("NOT coalesce(active, false)", "NOT COALESCE([active], 0) = 1")]
    [InlineData("CASE WHEN qty IN (1, 2) THEN price ELSE 0 END >= 0", "CASE WHEN [qty] = 2 OR [qty] = 1 THEN [price] ELSE 0 END >= 0")]
    [InlineData("CASE WHEN active THEN true ELSE false END", "CASE WHEN [active] = 1 THEN 1 ELSE 0 END = 1")]
    [InlineData("CASE qty WHEN 1 THEN price ELSE 1 END > 0", "CASE [qty] WHEN 1 THEN [price] ELSE 1 END > 0")]
    [InlineData("price > CASE WHEN qty BETWEEN 1 AND 5 THEN 1 ELSE 0 END AND qty > 0", "[price] > CASE WHEN [qty] >= 1 AND [qty] <= 5 THEN 1 ELSE 0 END AND [qty] > 0")]
    [InlineData("starts >= '2020-01-01'", "[starts] >= N'2020-01-01'")]
    public void Sql_server_gets_the_condition_in_the_shape_it_keeps(string expression, string expected)
    {
        var result = Translate(expression, SqlDialect.SqlServer);
        Assert.Empty(result.Unsupported);
        Assert.Equal(expected, result.Sql);
    }

    [Theory]
    [InlineData("qty IN (1, 2, 3)", "qty IN (1, 2, 3)")]
    [InlineData("NOT (qty BETWEEN 1 AND 5)", "NOT (qty BETWEEN 1 AND 5)")]
    [InlineData("active AND code LIKE 'A%'", "active AND code LIKE 'A%'")]
    [InlineData("concat(code, qty) <> ''", "concat(code, qty) <> ''")]
    [InlineData("starts >= '2020-01-01'", "starts >= '2020-01-01'")]
    public void PostgreSql_gets_the_condition_as_the_model_wrote_it(string expression, string expected)
    {
        var result = Translate(expression, SqlDialect.PostgreSql);
        Assert.Empty(result.Unsupported);
        Assert.Equal(expected, result.Sql);
    }

    [Theory]
    [InlineData("qty + 1", "is not a condition")]
    [InlineData("(qty)", "'qty' is not a condition (it is a integer field)")]
    [InlineData("qty > 0 AND", "a condition is missing")]
    [InlineData("qty > 0 OR ()", "empty ( )")]
    [InlineData("qty > 0 AND price", "'price' is not a condition")]
    [InlineData("starts <= today()", "today() in a check")]
    [InlineData("at > now()", "now() in a check")]
    [InlineData("len(code) > 0", "function len()")]
    [InlineData("[Qty] > 0", "bracketed identifier")]
    public void What_is_no_lasting_condition_is_reported_in_both_dialects(string expression, string why)
    {
        foreach (var dialect in new[] { SqlDialect.SqlServer, SqlDialect.PostgreSql })
        {
            var result = Translate(expression, dialect);
            Assert.Null(result.Sql);
            Assert.Contains(result.Unsupported, u => u.Contains(why, StringComparison.Ordinal));
        }
    }

    /// <summary>PostgreSQL has boolean values, so a comparison is one; SQL Server's CASE cannot yield it — in a computed field either.</summary>
    [Fact]
    public void A_comparison_as_the_value_of_a_case_is_reported_for_sql_server_only()
    {
        const string expression = "CASE WHEN active THEN (qty > 0) ELSE qty = 0 END";
        Assert.Contains("value of a CASE", Assert.Single(Translate(expression, SqlDialect.SqlServer).Unsupported));
        Assert.Contains("value of a CASE", Assert.Single(PortableExpression.Translate(expression, SqlDialect.SqlServer, c => c, booleanResult: true).Unsupported));
        Assert.Equal(expression, Translate(expression, SqlDialect.PostgreSql).Sql);
    }

    [Fact]
    public void A_date_part_read_in_the_sessions_time_zone_is_reported_for_PostgreSql_only()
    {
        Assert.Contains("time zone", Assert.Single(Translate("year(at) >= 2000", SqlDialect.PostgreSql).Unsupported));
        Assert.Equal("DATEPART(YEAR, [at]) >= 2000", Translate("year(at) >= 2000", SqlDialect.SqlServer).Sql);
        Assert.NotNull(Translate("year(starts) >= 2000", SqlDialect.PostgreSql).Sql);
    }
}
