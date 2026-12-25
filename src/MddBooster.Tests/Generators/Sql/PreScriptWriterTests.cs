using MddBooster.Core.Ast;
using MddBooster.Core.Generation;
using MddBooster.Core.Naming;
using MddBooster.Core.Semantic;
using MddBooster.Generators.Sql;

namespace MddBooster.Tests.Generators.Sql;

/// <summary>
/// A rename the model declares (<c>@renamed_from</c>) becomes a run-once script for a schema tool's stage before its
/// comparison — one file per step, oldest step first, never rewritten once written, and guarded so it does nothing
/// where the former name is gone.
/// </summary>
public sealed class PreScriptWriterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"mdd-pre-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private static IReadOnlyList<ResolvedModel> Load(string body)
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"mdd-ren-{Guid.NewGuid():N}.m3l.md");
        File.WriteAllText(tmp, "# Namespace: test\n\n" + body);
        try { return new InterfaceResolver(new M3lLoader().LoadFile(tmp)).ResolveAll(); }
        finally { File.Delete(tmp); }
    }

    private const string Model =
        "## CustomerOrder @renamed_from(SalesOrder)\n- id: identifier @pk @generated\n" +
        "- tier_code: string(20) @renamed_from(level, tier)\n- note: string(50)\n";

    [Fact]
    public void A_history_is_one_step_per_rename_table_first_oldest_first()
    {
        var steps = RenameSteps.Of(Load(Model));
        Assert.Equal(
            [
                (RenameSteps.Kind.Table, "SalesOrder", "CustomerOrder"),
                (RenameSteps.Kind.Column, "level", "tier"),
                (RenameSteps.Kind.Column, "tier", "tier_code"),
            ],
            steps.Select(s => (s.Kind, s.From, s.To)));
        Assert.All(steps, s => Assert.Equal("CustomerOrder", s.Model));
    }

    [Fact]
    public void Each_step_is_a_numbered_file_and_a_second_build_writes_nothing()
    {
        var writer = new PreScriptWriter(SqlDialect.PostgreSql, "public", n => PostgresIdentifiers.ToSnakeCase(n));
        var steps = RenameSteps.Of(Load(Model));
        Assert.Equal(
            ["V0001__rename_table_SalesOrder_to_CustomerOrder.sql", "V0002__rename_column_CustomerOrder_level_to_tier.sql",
             "V0003__rename_column_CustomerOrder_tier_to_tier_code.sql"],
            writer.Write(_dir, steps));
        var before = Directory.GetFiles(_dir).ToDictionary(f => f, File.ReadAllText);

        Assert.Empty(writer.Write(_dir, steps));
        Assert.Equal(before, Directory.GetFiles(_dir).ToDictionary(f => f, File.ReadAllText));
    }

    /// <summary>A rename declared later takes the next number after everything there, scripts written by hand included.</summary>
    [Fact]
    public void A_later_rename_is_appended_after_the_highest_number_in_the_directory()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "V0007__hand_written.sql"), "SELECT 1;");
        var writer = new PreScriptWriter(SqlDialect.SqlServer, "dbo", n => n);
        var written = writer.Write(_dir, RenameSteps.Of(Load("## Customer @renamed_from(Client)\n- id: identifier @pk\n")));
        Assert.Equal(["V0008__rename_table_Client_to_Customer.sql"], written);
    }

    [Fact]
    public void A_sql_server_script_renames_only_while_the_former_name_exists()
    {
        var writer = new PreScriptWriter(SqlDialect.SqlServer, "dbo", n => n);
        var steps = RenameSteps.Of(Load(Model));
        var table = writer.Render(steps[0]);
        Assert.Contains("IF OBJECT_ID(N'[dbo].[SalesOrder]', N'U') IS NOT NULL AND OBJECT_ID(N'[dbo].[CustomerOrder]', N'U') IS NULL", table);
        Assert.Contains("EXEC sp_rename N'[dbo].[SalesOrder]', N'CustomerOrder';", table);
        var column = writer.Render(steps[2]);
        Assert.Contains("COL_LENGTH(N'[dbo].[CustomerOrder]', N'Tier') IS NOT NULL AND COL_LENGTH(N'[dbo].[CustomerOrder]', N'TierCode') IS NULL", column);
        Assert.Contains("EXEC sp_rename N'[dbo].[CustomerOrder].[Tier]', N'TierCode', N'COLUMN';", column);
    }

    [Fact]
    public void A_postgres_script_renames_only_while_the_former_name_exists()
    {
        var writer = new PreScriptWriter(SqlDialect.PostgreSql, "public", n => PostgresIdentifiers.ToSnakeCase(n));
        var steps = RenameSteps.Of(Load(Model));
        var table = writer.Render(steps[0]);
        Assert.Contains("IF to_regclass('public.sales_order') IS NOT NULL AND to_regclass('public.customer_order') IS NULL THEN", table);
        Assert.Contains("ALTER TABLE public.sales_order RENAME TO customer_order;", table);
        Assert.Contains("ALTER TABLE public.customer_order RENAME COLUMN tier TO tier_code;", writer.Render(steps[2]));
    }

    /// <summary>
    /// The names this generator gave the table's constraints and indexes follow the table and the column — a table step
    /// renames the owner token under every name a column has had or has (a column renamed in the same change is still
    /// at its old name when the table step runs), and the column step then renames the column token.
    /// </summary>
    [Fact]
    public void Generated_constraint_and_index_names_follow_the_table_and_the_column()
    {
        const string model = "## CustomerOrder @renamed_from(SalesOrder)\n- id: identifier @pk @generated\n" +
                             "- order_code: string(20) @not_null @unique @renamed_from(code)\n";
        var steps = RenameSteps.Of(Load(model));

        var pg = new PreScriptWriter(SqlDialect.PostgreSql, "public", n => PostgresIdentifiers.ToSnakeCase(n));
        var postgresTable = pg.Render(steps[0]);
        Assert.Contains("ALTER TABLE public.customer_order RENAME CONSTRAINT pk_sales_order TO pk_customer_order;", postgresTable);
        Assert.Contains("ALTER TABLE public.customer_order RENAME CONSTRAINT uq_sales_order_code TO uq_customer_order_code;", postgresTable);
        Assert.Contains("ALTER INDEX public.ix_sales_order_code RENAME TO ix_customer_order_code;", postgresTable);
        Assert.Contains("ALTER TABLE public.customer_order RENAME CONSTRAINT uq_customer_order_code TO uq_customer_order_order_code;",
            pg.Render(steps[1]));

        var ts = new PreScriptWriter(SqlDialect.SqlServer, "dbo", n => n);
        var tsTable = ts.Render(steps[0]);
        Assert.Contains("EXEC sp_rename N'[dbo].[UK_SalesOrder_Code]', N'UK_CustomerOrder_Code', N'OBJECT';", tsTable);
        Assert.Contains("EXEC sp_rename N'[dbo].[CustomerOrder].[IX_SalesOrder_Code]', N'IX_CustomerOrder_Code', N'INDEX';", tsTable);
        Assert.DoesNotContain("PK_", tsTable); // T-SQL writes its primary and foreign keys unnamed
        Assert.Contains("EXEC sp_rename N'[dbo].[UK_CustomerOrder_Code]', N'UK_CustomerOrder_OrderCode', N'OBJECT';", ts.Render(steps[1]));
    }

    /// <summary>
    /// A name for an unnamed multi-column unique constraint or index carries the table and every column
    /// (<c>UK_CustomerOrder_CustomerCode_Seq</c>). The table step changes the owner token under every combination of the
    /// names its columns have had or have; a column step changes that column's token wherever it sits in the name. A
    /// name the model gives the index is never touched.
    /// </summary>
    [Fact]
    public void Multi_column_names_follow_the_table_and_each_column()
    {
        const string model = "## CustomerOrder @renamed_from(SalesOrder)\n- id: identifier @pk @generated\n" +
                             "- customer_code: string(20) @not_null @renamed_from(code)\n- seq: int @not_null\n\n" +
                             "### Indexes\n- @unique(customer_code, seq)\n- @index(seq, customer_code)\n" +
                             "- @unique(customer_code, seq, name: \"ux_fixed\")\n";
        var steps = RenameSteps.Of(Load(model));
        Assert.Equal(
            [(RenameSteps.Kind.Table, "SalesOrder"), (RenameSteps.Kind.Column, "code")],
            steps.Select(s => (s.Kind, s.From)));

        var pg = new PreScriptWriter(SqlDialect.PostgreSql, "public", n => PostgresIdentifiers.ToSnakeCase(n));
        var postgresTable = pg.Render(steps[0]);
        Assert.Contains("RENAME CONSTRAINT uq_sales_order_code_seq TO uq_customer_order_code_seq;", postgresTable);
        Assert.Contains("RENAME CONSTRAINT uq_sales_order_customer_code_seq TO uq_customer_order_customer_code_seq;", postgresTable);
        Assert.Contains("ALTER INDEX public.ix_sales_order_seq_code RENAME TO ix_customer_order_seq_code;", postgresTable);
        var postgresColumn = pg.Render(steps[1]);
        Assert.Contains("RENAME CONSTRAINT uq_customer_order_code_seq TO uq_customer_order_customer_code_seq;", postgresColumn);
        Assert.Contains("ALTER INDEX public.ix_customer_order_seq_code RENAME TO ix_customer_order_seq_customer_code;", postgresColumn);

        var ts = new PreScriptWriter(SqlDialect.SqlServer, "dbo", n => n);
        var tsTable = ts.Render(steps[0]);
        Assert.Contains("EXEC sp_rename N'[dbo].[UK_SalesOrder_Code_Seq]', N'UK_CustomerOrder_Code_Seq', N'OBJECT';", tsTable);
        Assert.Contains("EXEC sp_rename N'[dbo].[UK_SalesOrder_CustomerCode_Seq]', N'UK_CustomerOrder_CustomerCode_Seq', N'OBJECT';", tsTable);
        Assert.Contains("EXEC sp_rename N'[dbo].[CustomerOrder].[IX_SalesOrder_Seq_Code]', N'IX_CustomerOrder_Seq_Code', N'INDEX';", tsTable);
        var tsColumn = ts.Render(steps[1]);
        Assert.Contains("EXEC sp_rename N'[dbo].[UK_CustomerOrder_Code_Seq]', N'UK_CustomerOrder_CustomerCode_Seq', N'OBJECT';", tsColumn);
        Assert.Contains("EXEC sp_rename N'[dbo].[CustomerOrder].[IX_CustomerOrder_Seq_Code]', N'IX_CustomerOrder_Seq_CustomerCode', N'INDEX';", tsColumn);

        // The index the model names is the model's; the two statements above are the only ones that touch composites.
        foreach (var script in new[] { postgresTable, postgresColumn, tsTable, tsColumn })
            Assert.DoesNotContain("ux_fixed", script);
    }

    /// <summary>
    /// SQL Server refuses to rename what a schema-bound view depends on (Msg 15336) — an earlier version of this generator
    /// wrote one for a stored rollup, and a database may still hold one placed by hand. The T-SQL rename drops the views bound to the table first, inside the rename's
    /// guard; the declarative stage creates them again. PostgreSQL views follow a rename on their own.
    /// </summary>
    [Fact]
    public void A_sql_server_rename_first_drops_the_views_schema_bound_to_the_table()
    {
        var steps = RenameSteps.Of(Load(Model));
        var ts = new PreScriptWriter(SqlDialect.SqlServer, "dbo", n => n);
        foreach (var (step, table) in new[] { (steps[0], "[dbo].[SalesOrder]"), (steps[2], "[dbo].[CustomerOrder]") })
        {
            var script = ts.Render(step);
            Assert.Contains($"WHERE d.referenced_id = OBJECT_ID(N'{table}') AND d.is_schema_bound_reference = 1", script);
            Assert.True(script.IndexOf("IF @bound IS NOT NULL EXEC sys.sp_executesql @bound;", StringComparison.Ordinal)
                        < script.IndexOf("EXEC sp_rename", StringComparison.Ordinal), script);
        }
        var pg = new PreScriptWriter(SqlDialect.PostgreSql, "public", n => PostgresIdentifiers.ToSnakeCase(n));
        Assert.DoesNotContain("DROP VIEW", pg.Render(steps[0]));
    }

    /// <summary>
    /// SQL Server refuses to rename a column its table's CHECK constraints, computed columns or filtered indexes read. What
    /// the statements do is run on a server by <c>scripts/live-sql</c>; here, that they come before the rename and only for a column.
    /// </summary>
    [Fact]
    public void A_sql_server_column_rename_first_drops_what_reads_the_column()
    {
        var steps = RenameSteps.Of(Load(Model));
        var ts = new PreScriptWriter(SqlDialect.SqlServer, "dbo", n => n);

        var column = ts.Render(steps[2]);
        Assert.InRange(column.IndexOf("IF @drop <> N'' EXEC sys.sp_executesql @drop;", StringComparison.Ordinal),
            column.IndexOf("BEGIN", StringComparison.Ordinal), column.IndexOf("EXEC sp_rename", StringComparison.Ordinal));
        Assert.DoesNotContain("@drop", ts.Render(steps[0]));
    }

    [Fact]
    public void A_model_without_renames_has_no_steps()
        => Assert.Empty(RenameSteps.Of(Load("## Plain\n- id: identifier @pk\n- name: string(10)\n")));
}
