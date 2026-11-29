using MddBooster.Cli.Commands;
using MddBooster.Core.Ast;
using MddBooster.Core.Generation;
using MddBooster.Core.Semantic;

namespace MddBooster.Tests.Cli;

/// <summary>
/// <c>@persisted</c> asks for a derived field to be stored (M3L §4.4 · §4.5 · §4.6). A computed field is: it is a stored
/// generated column of its table, which the database keeps per row, and the views read it as a column. A lookup or a
/// rollup is not — neither database keeps a copy of another row's value current by itself — so it is computed when its
/// view is read, and the build says so (<c>MDD052</c>). <c>@indexed</c>, the word this generator once read for a stored
/// rollup, is not M3L and is refused (<c>MDD057</c>).
/// </summary>
[Collection(ConsoleCaptureCollection.Name)]
public sealed class PersistedDerivedFieldBuildTests
{
    // Project looks up Customer's stored computed column and rolls up Task — the shape SQL Server once refused with
    // Msg 4513 when a stored rollup made the view schema-bound.
    private const string Model = """
# Namespace: X

## Timestampable ::interface
- created_at: timestamp = now()
- updated_at: timestamp = now()

## Customer : Timestampable
- id: identifier @pk
- name: string(50) @not_null
- base_hours: decimal(6,2) @not_null
- planned_hours: decimal(8,2) @computed(`base_hours + base_hours`) @persisted

## Project : Timestampable
- id: identifier @pk
- customer_id: identifier @reference(Customer)!
- customer_planned: decimal(8,2) @lookup(customer_id.planned_hours) @persisted
- total_hours: decimal(12,2) @rollup(Task.project_id, sum(hours)) @persisted

## Task : Timestampable
- id: identifier @pk
- project_id: identifier @reference(Project)!
- hours: decimal(6,2) @not_null
""";

    private sealed record Output(string Root) : IDisposable
    {
        public string Read(params string[] path) => File.ReadAllText(Path.Combine([Root, .. path]));

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); } catch { /* best effort */ }
        }
    }

    private static Output Build(string dialect, string model = Model, int expectedExit = 0)
    {
        var root = Path.Combine(Path.GetTempPath(), $"mdd-persisted-{dialect}-{Guid.NewGuid():N}");
        var mddDir = Path.Combine(root, "mdd");
        Directory.CreateDirectory(mddDir);
        foreach (var d in new[] { "db", "entities" })
            Directory.CreateDirectory(Path.Combine(root, d));

        File.WriteAllText(Path.Combine(mddDir, "model.m3l.md"), model);
        File.WriteAllText(Path.Combine(mddDir, "mdd.json"), $$"""
{
  "sources": ["./model.m3l.md"],
  "targets": [
    { "type": "Sql", "dialect": "{{dialect}}", "projectPath": "../db", "emitSqlProj": false },
    { "type": "Model", "dialect": "{{dialect}}", "projectPath": "../entities", "namespace": "X.Entities", "dbContextName": "XDbContext" }
  ]
}
""");

        var output = new Output(root);
        Assert.Equal(expectedExit, new BuildCommand().Run(mddDir));
        return output;
    }

    [Fact]
    public void Sql_server_stores_a_persisted_computed_field_as_a_column_and_computes_the_others_on_read()
    {
        using var stderr = new ConsoleErrorCapture(this);
        using var o = Build("tsql");

        // The spelling SQL Server keeps (CONVERT, not CAST), so a schema compare that reads the definition back sees no
        // change; the field is declared without '?', so the column is NOT NULL like a stored field's.
        Assert.Contains("[PlannedHours] AS (CONVERT(DECIMAL(8,2), [BaseHours] + [BaseHours])) PERSISTED NOT NULL,",
            o.Read("db", "dbo", "Tables_gen", "Customer.sql"));
        var customerView = o.Read("db", "dbo", "Views_gen", "CustomerFullView.sql");
        Assert.Contains("b.[PlannedHours]", customerView);
        Assert.DoesNotContain("[BaseHours] + [BaseHours]", customerView);

        var view = o.Read("db", "dbo", "Views_gen", "ProjectFullView.sql");
        Assert.DoesNotContain("SCHEMABINDING", view);
        // The lookup reads the stored column from the table itself — no longer through the other model's view.
        Assert.Contains("LEFT JOIN [dbo].[Customer] AS j_customer_id", view);
        Assert.Contains("(SELECT ISNULL(SUM([Hours]), 0) FROM [dbo].[Task] WHERE [ProjectId] = b.[Id]) AS [TotalHours]", view);

        var notices = stderr.Text.Split('\n').Where(l => l.Contains("[MDD052]", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, notices.Count);
        Assert.Contains(notices, l => l.Contains("'Project.customer_planned'", StringComparison.Ordinal));
        Assert.Contains(notices, l => l.Contains("'Project.total_hours'", StringComparison.Ordinal));
    }

    [Fact]
    public void Postgres_stores_a_persisted_computed_field_as_a_generated_column_and_computes_the_others_on_read()
    {
        using var stderr = new ConsoleErrorCapture(this);
        using var o = Build("postgres");

        Assert.Contains("planned_hours numeric(8,2) GENERATED ALWAYS AS (CAST(base_hours + base_hours AS numeric(8,2))) STORED NOT NULL,",
            o.Read("db", "tables_gen", "customer.sql"));
        var customerView = o.Read("db", "views_gen", "customer_full_view.sql");
        Assert.Contains("b.planned_hours", customerView);
        Assert.DoesNotContain("base_hours + base_hours", customerView);
        var view = o.Read("db", "views_gen", "project_full_view.sql");
        Assert.Contains("total_hours", view);
        Assert.Contains("LEFT JOIN public.customer AS j_customer_id", view);
        Assert.Equal(2, stderr.Text.Split('\n').Count(l => l.Contains("[MDD052]", StringComparison.Ordinal)));
    }

    private const string KeptSpellingModel = """
# Namespace: X

## Timestampable ::interface
- created_at: timestamp = now()
- updated_at: timestamp = now()

## Visit : Timestampable
- id: identifier @pk
- name: string(50) @not_null
- nick: string(50)?
- started_on: date @not_null
- ended_on: date?
- start_year: integer @computed(`year(started_on)`) @persisted
- days: integer? @computed(`date_diff('day', started_on, ended_on)`) @persisted
- name_length: integer @computed(`length(name)`) @persisted
- label: string(50) @computed(`lower(name)`) @persisted @index
- alias: string(50)? @computed(`lower(nick)`) @persisted
""";

    /// <summary>
    /// SQL Server keeps a stored column's definition in its own spelling and infers its nullability; an SSDT publish
    /// compares the definition and re-created every such column, and its index, on each deployment until they matched
    /// (measured with SqlPackage against SQL Server 2022): <c>CONVERT</c> for every cast, <c>DATEPART</c> for
    /// <c>year</c> · <c>month</c> · <c>day</c>, and a written-out <c>NOT NULL</c> — none for a field declared with
    /// <c>?</c>.
    /// </summary>
    [Fact]
    public void Sql_server_writes_a_stored_column_the_way_the_database_keeps_it()
    {
        using var stderr = new ConsoleErrorCapture(this);
        using var o = Build("tsql", KeptSpellingModel);

        var table = o.Read("db", "dbo", "Tables_gen", "Visit.sql");
        Assert.Contains("[StartYear] AS (CONVERT(INT, DATEPART(YEAR, [StartedOn]))) PERSISTED NOT NULL,", table);
        Assert.Contains("[Days] AS (CONVERT(INT, DATEDIFF(DAY, [StartedOn], [EndedOn]))) PERSISTED,", table);
        Assert.Contains("[NameLength] AS (CONVERT(INT, (LEN(CONVERT(nvarchar(max), [Name]) + N'.') - 1))) PERSISTED NOT NULL,", table);
        Assert.Contains("[Label] AS (LOWER([Name])) PERSISTED NOT NULL,", table);
        Assert.Contains("[Alias] AS (LOWER([Nick])) PERSISTED", table);
        Assert.DoesNotContain("[Alias] AS (LOWER([Nick])) PERSISTED NOT NULL", table);
        Assert.DoesNotContain("CAST(", table);
        Assert.Contains("CREATE NONCLUSTERED INDEX [IX_Visit_Label] ON [dbo].[Visit] ([Label]);", table);
        Assert.DoesNotContain("[MDD052]", stderr.Text);
    }

    [Fact]
    public void Postgres_writes_a_declared_nullability_on_a_stored_column()
    {
        using var stderr = new ConsoleErrorCapture(this);
        using var o = Build("postgres", KeptSpellingModel);

        var table = o.Read("db", "tables_gen", "visit.sql");
        Assert.Contains("label varchar(50) GENERATED ALWAYS AS (lower(name)) STORED NOT NULL,", table);
        Assert.Contains("alias varchar(50) GENERATED ALWAYS AS (lower(nick)) STORED", table);
        Assert.DoesNotContain("alias varchar(50) GENERATED ALWAYS AS (lower(nick)) STORED NOT NULL", table);
    }

    /// <summary>
    /// What the database cannot keep as a stored column stops the build (<c>MDD058</c>) instead of failing the deployment:
    /// a value that changes while the row does not, or a field that is not in the row.
    /// </summary>
    [Theory]
    [InlineData("tsql", "date?", "today()", "today()")]
    [InlineData("postgres", "timestamp?", "now()", "now()")]
    [InlineData("tsql", "identifier?", "generate_uuid()", "generate_uuid()")]
    [InlineData("postgres", "integer?", "start_year + 1", "'start_year'")]
    [InlineData("tsql", "integer?", "start_year + 1", "'start_year'")]
    [InlineData("tsql", "integer?", "length(started_on)", "length() of a date or time")]
    [InlineData("postgres", "string(80)?", "concat(name, started_on)", "concat() of a value that is not text")]
    [InlineData("postgres", "integer?", "year(created_at)", "year() of a timestamp")]
    [InlineData("postgres", "timestamp?", "date_add(created_at, 1, 'day')", "date_add() of a timestamp")]
    [InlineData("tsql", "string(10)?", "CASE WHEN started_on > '2024-01-01' THEN 'late' ELSE 'early' END", "compared with a text literal")]
    [InlineData("tsql", "boolean?", "started_on BETWEEN '2024-01-01' AND '2024-12-31'", "compared with a text literal")]
    [InlineData("tsql", "boolean?", "created_at IN ('2024-01-01')", "compared with a text literal")]
    public void An_expression_that_cannot_be_a_stored_column_is_refused(string dialect, string type, string expression, string named)
    {
        using var stderr = new ConsoleErrorCapture(this);
        var model = KeptSpellingModel.Replace("- alias: string(50)? @computed(`lower(nick)`) @persisted",
            $"- alias: {type} @computed(`{expression}`) @persisted", StringComparison.Ordinal);
        using var o = Build(dialect, model, expectedExit: 3);

        var line = stderr.Text.Split('\n').Single(l => l.Contains("MDD058", StringComparison.Ordinal));
        Assert.Contains("'Visit.alias'", line);
        Assert.Contains(named, line);
    }

    [Fact]
    public void The_read_type_carries_no_claim_of_a_stored_rollup()
    {
        using var stderr = new ConsoleErrorCapture(this);
        using var o = Build("tsql");

        var ext = o.Read("entities", "Entity_gen", "ProjectExt.cs");
        var rollup = ext.Split('\n').Single(l => l.Contains("[Rollup(", StringComparison.Ordinal));
        Assert.EndsWith("\")]", rollup.TrimEnd());
        Assert.DoesNotContain("Indexed", ext);
    }

    [Fact]
    public void Indexed_is_refused_with_the_word_the_language_uses()
    {
        using var stderr = new ConsoleErrorCapture(this);
        using var o = Build("tsql", Model.Replace("sum(hours)) @persisted", "sum(hours)) @indexed", StringComparison.Ordinal),
            expectedExit: 3);

        var line = stderr.Text.Split('\n').Single(l => l.Contains("[MDD057]", StringComparison.Ordinal));
        Assert.Contains("'Project.total_hours'", line);
        Assert.Contains("@persisted", line);
    }

    /// <summary>
    /// PostgreSQL reads a text literal compared with a date once, when the column is defined — it keeps such a column (measured
    /// on PostgreSQL 16), where SQL Server refuses it. A view column is not stored, and reads it on either dialect.
    /// </summary>
    [Theory]
    [InlineData("postgres", "@persisted")]
    [InlineData("tsql", "")]
    public void A_date_compared_with_a_text_literal_is_kept_where_the_database_keeps_it(string dialect, string persisted)
    {
        using var stderr = new ConsoleErrorCapture(this);
        var model = KeptSpellingModel.Replace("- alias: string(50)? @computed(`lower(nick)`) @persisted",
            $"- alias: string(10) @computed(`CASE WHEN started_on > '2024-01-01' THEN 'late' ELSE 'early' END`) {persisted}",
            StringComparison.Ordinal);
        using var o = Build(dialect, model);
        Assert.DoesNotContain("MDD058", stderr.Text);
    }

    /// <summary>
    /// A rename moves what is stored under a name. A persisted computed field is a column of its table, so it is renamed
    /// like a stored field's — re-creating it under the new name would drop its index. A computed field that is not
    /// stored has no column, and no step.
    /// </summary>
    [Fact]
    public void A_rename_of_a_persisted_computed_field_is_a_column_step()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"mdd-persisted-rename-{Guid.NewGuid():N}.m3l.md");
        File.WriteAllText(tmp, """
# Namespace: X

## Customer
- id: identifier @pk
- base_hours: decimal(6,2) @not_null
- planned_hours: decimal(8,2) @computed(`base_hours + base_hours`) @persisted @renamed_from(plan_hours)
- doubled: decimal(8,2) @computed(`base_hours * 2`) @renamed_from(twice)
- note: string(20) @renamed_from(remark)
""");
        try
        {
            var steps = RenameSteps.Of(new InterfaceResolver(new M3lLoader().LoadFile(tmp)).ResolveAll());
            Assert.Equal(
                [("plan_hours", "planned_hours"), ("remark", "note")],
                steps.Select(s => (s.From, s.To)).OrderBy(p => p.From, StringComparer.Ordinal));
        }
        finally { File.Delete(tmp); }
    }
}
