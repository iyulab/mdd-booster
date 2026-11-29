using MddBooster.Cli.Commands;
using MddBooster.Core.Ast;
using MddBooster.Core.Generation;
using MddBooster.Core.Semantic;

namespace MddBooster.Tests.Cli;

/// <summary>
/// <c>@persisted</c> asks for a derived field to be stored (M3L §4.4 · §4.5 · §4.6), and this generator stores none:
/// on either dialect a computed, lookup or rollup field is computed when its view is read, exactly as without the
/// attribute — and the build says so (<c>MDD052</c>), since the attribute is valid M3L and nothing else would.
/// <c>@indexed</c>, the word this generator once read for a stored rollup, is not M3L and is refused (<c>MDD057</c>).
/// </summary>
[Collection(ConsoleCaptureCollection.Name)]
public sealed class PersistedDerivedFieldBuildTests
{
    // Project's FullView reads Customer's FullView (a lookup of a derived column) — the shape SQL Server once refused
    // with Msg 4513 when a stored rollup made the view schema-bound.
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
    public void Sql_server_computes_every_persisted_derived_field_on_read_and_says_so_for_each()
    {
        using var stderr = new ConsoleErrorCapture(this);
        using var o = Build("tsql");

        // Nothing is stored: the table has no column for the computed field, and the views compute all three.
        Assert.DoesNotContain("PlannedHours", o.Read("db", "dbo", "Tables_gen", "Customer.sql"));
        Assert.Contains("AS [PlannedHours]", o.Read("db", "dbo", "Views_gen", "CustomerFullView.sql"));
        var view = o.Read("db", "dbo", "Views_gen", "ProjectFullView.sql");
        Assert.DoesNotContain("SCHEMABINDING", view);
        Assert.Contains("LEFT JOIN [dbo].[CustomerFullView]", view);
        Assert.Contains("(SELECT ISNULL(SUM([Hours]), 0) FROM [dbo].[Task] WHERE [ProjectId] = b.[Id]) AS [TotalHours]", view);

        foreach (var field in new[] { "Customer.planned_hours", "Project.customer_planned", "Project.total_hours" })
            Assert.Contains($"[MDD052] ", stderr.Text.Split('\n').Single(l => l.Contains($"'{field}'", StringComparison.Ordinal)));
    }

    [Fact]
    public void Postgres_computes_every_persisted_derived_field_on_read()
    {
        using var stderr = new ConsoleErrorCapture(this);
        using var o = Build("postgres");

        Assert.DoesNotContain("planned_hours", o.Read("db", "tables_gen", "customer.sql"));
        Assert.Contains("AS planned_hours", o.Read("db", "views_gen", "customer_full_view.sql"));
        var view = o.Read("db", "views_gen", "project_full_view.sql");
        Assert.Contains("total_hours", view);
        Assert.Contains("customer_full_view", view);
        Assert.Equal(3, stderr.Text.Split('\n').Count(l => l.Contains("[MDD052]", StringComparison.Ordinal)));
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
    /// A rename moves what is stored under a name. A persisted computed field is a view column here, so a column step
    /// for it would rename a column the table does not have — the view is defined again under the new name instead.
    /// </summary>
    [Fact]
    public void A_rename_of_a_persisted_computed_field_is_no_column_step()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"mdd-persisted-rename-{Guid.NewGuid():N}.m3l.md");
        File.WriteAllText(tmp, """
# Namespace: X

## Customer
- id: identifier @pk
- base_hours: decimal(6,2) @not_null
- planned_hours: decimal(8,2) @computed(`base_hours + base_hours`) @persisted @renamed_from(plan_hours)
- note: string(20) @renamed_from(remark)
""");
        try
        {
            var steps = RenameSteps.Of(new InterfaceResolver(new M3lLoader().LoadFile(tmp)).ResolveAll());
            var step = Assert.Single(steps);
            Assert.Equal(("remark", "note"), (step.From, step.To));
        }
        finally { File.Delete(tmp); }
    }
}
