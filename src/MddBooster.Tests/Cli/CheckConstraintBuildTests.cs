using MddBooster.Cli.Commands;

namespace MddBooster.Tests.Cli;

/// <summary>
/// <c>@check("…")</c> (M3L §10.8.1), on a field or on the model, is a CHECK constraint of the table in both dialects. A rule
/// that cannot be one stops the build (<c>MDD061</c>), and so does a constraint name the database cannot take (<c>MDD062</c>)
/// — neither is left out with a warning, because the author would believe the database holds the rule.
/// </summary>
[Collection(ConsoleCaptureCollection.Name)]
public sealed class CheckConstraintBuildTests
{
    private const string Model = """
        # Namespace: X

        ## Period ::interface
        - starts_on: date
        - ends_on: date? @check("ends_on IS NULL OR ends_on >= starts_on")

        ## Campaign : Period @check("budget > 0 OR is_free") @check("spent <= budget", name: "ck_spent")
        - id: identifier @pk @generated
        - budget: decimal(12,2) @check("budget >= 0", name: "ck_budget_sign")
        - spent: decimal(12,2) @internal
        - is_free: boolean = false
        - total: decimal(12,2) @computed("budget * 2") @persisted
        - code: string(20)
          - check: "length(code) BETWEEN 2 AND 8"

        ## Contest : Period @check("NOT (is_open AND ends_on IS NULL)", name: "ck_open_ends")
        - id: identifier @pk @generated
        - is_open: boolean = false
        - @check("length(name) > 0")
        - name: string(50)
        """;

    [Fact]
    public void A_check_is_a_constraint_of_the_table_in_both_dialects()
    {
        var (exit, output, files) = Build(Model);
        Assert.True(exit == 0, output);
        Assert.DoesNotContain("@check", output);

        var sqlServer = files["Campaign.sql"];
        // An inherited rule belongs to each table that takes the field, under that table's name.
        Assert.Contains("CONSTRAINT [CK_Campaign_EndsOn] CHECK ([EndsOn] IS NULL OR [EndsOn] >= [StartsOn])", sqlServer);
        Assert.Contains("CONSTRAINT [CK_Contest_EndsOn] CHECK ([EndsOn] IS NULL OR [EndsOn] >= [StartsOn])", files["Contest.sql"]);
        Assert.Contains("CONSTRAINT [ck_budget_sign] CHECK ([Budget] >= 0)", sqlServer);
        // A rule in the model's own lines is the same as one in its heading, parentheses and all.
        Assert.Contains("CONSTRAINT [ck_open_ends] CHECK (NOT (", files["Contest.sql"]);
        Assert.Contains("CONSTRAINT [CK_Contest_Name] CHECK (", files["Contest.sql"]);
        // A rule on the model is named after the fields it reads.
        Assert.Contains("CONSTRAINT [CK_Campaign_Budget_IsFree] CHECK ([Budget] > 0 OR [IsFree] = 1)", sqlServer);
        // The table has the column of a field kept off the read surface.
        Assert.Contains("CONSTRAINT [ck_spent] CHECK ([Spent] <= [Budget])", sqlServer);
        Assert.Contains("CONSTRAINT [CK_Campaign_Code] CHECK ((LEN(CONVERT(nvarchar(max), [Code]) + N'.') - 1) >= 2 AND ", sqlServer);

        Assert.Contains("CONSTRAINT ck_open_ends CHECK (NOT (is_open AND ends_on IS NULL))", files["contest.sql"]);
        Assert.Contains("CONSTRAINT ck_contest_name CHECK (length(name) > 0)", files["contest.sql"]);
        var postgres = files["campaign.sql"];
        Assert.Contains("CONSTRAINT ck_campaign_ends_on CHECK (ends_on IS NULL OR ends_on >= starts_on)", postgres);
        Assert.Contains("CONSTRAINT ck_campaign_budget_is_free CHECK (budget > 0 OR is_free)", postgres);
        Assert.Contains("CONSTRAINT ck_spent CHECK (spent <= budget)", postgres);
        Assert.Contains("CONSTRAINT ck_campaign_code CHECK (length(code) BETWEEN 2 AND 8)", postgres);
    }

    [Theory]
    [InlineData("@check(\"nope > 0\")", "'nope' is not a field of Row")]
    [InlineData("@check(\"owner_name <> ''\")", "'owner_name' (a check reads what the table stores")]
    [InlineData("@check(\"sum_all > 0\")", "'sum_all' (a check reads what the table stores")]
    [InlineData("@check(\"Owner.name <> ''\")", "a check reads its own row's fields")]
    [InlineData("@check(\"tags IS NOT NULL\")", "a list")]
    [InlineData("@check(\"day <= today()\")", "today() in a check")]
    [InlineData("@check(\"qty\")", "'qty' is not a condition")]
    [InlineData("@check(\"len(note) > 0\")", "function len()")]
    [InlineData("@check(name: \"x\")", "식이 없다")]
    [InlineData("@check(\"qty > 0\", \"qty < 9\")", "식도 name: 도 아니다")]
    public void A_rule_that_cannot_be_a_constraint_stops_the_build(string check, string why)
    {
        var (exit, output, files) = Build(Row(check));
        Assert.Equal(3, exit);
        Assert.Contains("MDD061", output);
        Assert.Contains(why, output);
        Assert.Empty(files);
    }

    [Fact]
    public void A_check_reads_a_stored_computed_field() =>
        Assert.Contains("CONSTRAINT [CK_Row_Qty] CHECK ([Doubled] < 100)", Build(Row("@check(\"doubled < 100\")")).Files["Row.sql"]);

    [Theory]
    [InlineData("@check(\"qty > 0\", name: \"no good\")", "영문자·숫자·밑줄만")]
    [InlineData("@check(\"qty > 0\") @check(\"qty < 9\")", "이미 쓰는 이름")]                       // both derived from qty
    [InlineData("@check(\"qty > 0\", name: \"ck_a\") @check(\"qty < 9\", name: \"CK_A\")", "이미 쓰는 이름")]
    [InlineData("@check(\"qty > 0\", name: \"ix_row_note\")", "이미 쓰는 이름")]                      // an index's
    [InlineData("@check(\"qty > 0\", name: \"ck_a234567890123456789012345678901234567890123456789012345678901234\")", "63바이트")]
    public void A_constraint_name_the_database_cannot_take_stops_the_build(string check, string why)
    {
        var (exit, output, files) = Build(Row(check));
        Assert.Equal(3, exit);
        Assert.Contains("MDD062", output);
        Assert.Contains(why, output);
        Assert.Empty(files);
    }

    /// <summary>The value list of an enum column may take the derived name — a target's option decides — so the rule is asked for its own.</summary>
    [Fact]
    public void A_check_on_an_enum_field_needs_a_name()
    {
        var unnamed = Build(Row("").Replace("- state: State", "- state: State @check(\"state <> 'closed' OR qty = 0\")"));
        Assert.Equal(3, unnamed.Exit);
        Assert.Contains("MDD062", unnamed.Output);
        var named = Build(Row("").Replace("- state: State", "- state: State @check(\"state <> 'closed' OR qty = 0\", name: \"ck_row_closed\")"));
        Assert.Contains("CONSTRAINT [ck_row_closed] CHECK ([State] <> N'closed' OR [Qty] = 0)", named.Files["Row.sql"]);
        Assert.Contains("CONSTRAINT [CK_Row_State] CHECK", named.Files["Row.sql"]);
    }

    /// <summary>SQL Server's constraint names are the schema's, so a name given in an interface can go to one table only; PostgreSQL's are the table's.</summary>
    [Fact]
    public void A_name_given_in_an_interface_is_refused_where_two_tables_would_share_it()
    {
        var model = Model.Replace("ends_on >= starts_on\")", "ends_on >= starts_on\", name: \"ck_period\")");
        var (exit, output, _) = Build(model);
        Assert.Equal(3, exit);
        Assert.Contains("sqlserver", output);
        Assert.DoesNotContain("postgresql:", output);
        Assert.Equal(0, Build(model, "postgres").Exit);
    }

    /// <summary>Inheritance brings fields: a rule on a parent's field comes along, one on its header does not — and the build says so.</summary>
    [Fact]
    public void A_rule_on_a_parents_header_is_named_where_the_child_does_not_hold_to_it()
    {
        const string model = """
            # Namespace: X

            ## Base @check("n > 0")
            - id: identifier @pk @generated
            - n: integer @check("n < 100")

            ## Middle : Base @check("n > 0")

            ## Child : Middle
            - c: integer
            """;
        var (exit, output, files) = Build(model.Replace("n < 100\")", "n < 100\") @check(\"n <> 5\", name: \"ck_five\")"), "postgres");
        Assert.Equal(3, exit);   // both Base's rules are named after n
        Assert.Contains("MDD062", output);

        (exit, output, files) = Build(model.Replace("@check(\"n > 0\")", "@check(\"n > 0\", name: \"ck_positive\")"), "postgres");
        Assert.True(exit == 0, output);
        Assert.Contains("CHECK (n < 100)", files["child.sql"]);
        Assert.DoesNotContain("n > 0", files["child.sql"]);
        Assert.Contains("n > 0", files["middle.sql"]);
        Assert.Equal(2, output.Split("[MDD063]").Length - 1);      // Child, of Middle's rule and of Base's
        Assert.DoesNotContain("'Middle' 의 테이블", output);       // it states the rule itself
    }

    private static string Row(string check) => $$"""
        # Namespace: X

        ## Owner
        - id: identifier @pk @generated
        - name: string(20)
        - sum_all: integer @rollup(Row.owner_id, sum(qty))

        ## State ::enum
        - open
        - closed

        ## Row
        - id: identifier @pk @generated
        - owner_id: identifier @reference(Owner)
        - owner_name: string(20) @lookup(owner_id.name)
        - sum_all: integer @computed("qty * 3")
        - qty: integer {{check}}
        - doubled: integer @computed("qty * 2") @persisted
        - day: date
        - note: string(20) @index
        - tags: string[]
        - state: State
        """;

    private static (int Exit, string Output, Dictionary<string, string> Files) Build(string document, string? only = null)
    {
        var root = Path.Combine(Path.GetTempPath(), $"mdd-check-{Guid.NewGuid():N}");
        var mdd = Path.Combine(root, "mdd");
        Directory.CreateDirectory(mdd);
        File.WriteAllText(Path.Combine(mdd, "tables.m3l.md"), document);
        var targets = new[] { "tsql", "postgres" }.Where(d => only is null || d == only).Select(d =>
            $$"""{ "type": "Sql", "dialect": "{{d}}", "projectPath": "../out/{{d}}", "emitSqlProj": false, "emitEnumCheckConstraints": true }""");
        File.WriteAllText(Path.Combine(mdd, "mdd.json"), $$"""{ "sources": ["./tables.m3l.md"], "targets": [ {{string.Join(", ", targets)}} ] }""");
        var (stdout, stderr) = (Console.Out, Console.Error);
        using var captured = new StringWriter();
        try
        {
            Console.SetOut(captured);
            Console.SetError(captured);
            var exit = new BuildCommand().Run(mdd);
            var output = Path.Combine(root, "out");
            var files = !Directory.Exists(output) ? [] : Directory.GetFiles(output, "*.sql", SearchOption.AllDirectories)
                .Where(f => Path.GetDirectoryName(f)!.Contains("ables_gen", StringComparison.Ordinal))
                .ToDictionary(f => Path.GetFileName(f)!, File.ReadAllText, StringComparer.Ordinal);
            return (exit, captured.ToString(), files);
        }
        finally
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }
}
