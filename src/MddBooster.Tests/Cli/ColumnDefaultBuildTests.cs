using MddBooster.Cli.Commands;

namespace MddBooster.Tests.Cli;

/// <summary>
/// A field's default becomes its column's <c>DEFAULT</c> on both dialects, or the build stops: an expression default is
/// translated from the portable subset, and one that has no column form is refused — never a column without the default
/// the model declared.
/// </summary>
[Collection(ConsoleCaptureCollection.Name)]
public sealed class ColumnDefaultBuildTests
{
    private const string Header = """
# Namespace: X

## Timestampable ::interface
- created_at: timestamp = now()
- updated_at: timestamp = now()

""";

    private sealed record Output(string Root, int Exit) : IDisposable
    {
        public string Read(params string[] path) => File.ReadAllText(Path.Combine([Root, .. path]));

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); } catch { /* best effort */ }
        }
    }

    private static Output Build(string dialect, string models)
    {
        var root = Path.Combine(Path.GetTempPath(), $"mdd-default-{dialect}-{Guid.NewGuid():N}");
        var mddDir = Path.Combine(root, "mdd");
        Directory.CreateDirectory(mddDir);
        Directory.CreateDirectory(Path.Combine(root, "db"));
        File.WriteAllText(Path.Combine(mddDir, "model.m3l.md"), Header + models);
        File.WriteAllText(Path.Combine(mddDir, "mdd.json"), $$"""
{
  "sources": ["./model.m3l.md"],
  "targets": [ { "type": "Sql", "dialect": "{{dialect}}", "projectPath": "../db", "emitSqlProj": false } ]
}
""");
        return new Output(root, new BuildCommand().Run(mddDir));
    }

    private const string Portable = """
## Ticket : Timestampable
- id: identifier @pk @generated
- opened_on: date = today()
- token: identifier = generate_uuid()
- due_on: date = date_add(today(), 7, 'day')
- code: string(10) = `upper('new')`
""";

    [Fact]
    public void Sql_server_translates_a_portable_expression_default()
    {
        using var o = Build("tsql", Portable);
        Assert.Equal(0, o.Exit);

        var table = o.Read("db", "dbo", "Tables_gen", "Ticket.sql");
        Assert.Contains("[OpenedOn] DATE NOT NULL DEFAULT (CONVERT(date, SYSDATETIME()))", table);
        Assert.Contains("[Token] UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID()", table);
        Assert.Contains("[DueOn] DATE NOT NULL DEFAULT (DATEADD(", table);
        Assert.Contains("[Code] NVARCHAR(10) NOT NULL DEFAULT UPPER(N'new')", table);
    }

    [Fact]
    public void Postgres_translates_a_portable_expression_default()
    {
        using var o = Build("postgres", Portable);
        Assert.Equal(0, o.Exit);

        var table = o.Read("db", "tables_gen", "ticket.sql");
        Assert.Contains("opened_on date NOT NULL DEFAULT CURRENT_DATE", table);
        Assert.Contains("token uuid NOT NULL DEFAULT gen_random_uuid()", table);
        Assert.Contains("due_on date NOT NULL DEFAULT (", table);
        Assert.Contains("code varchar(10) NOT NULL DEFAULT upper('new')", table, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("tsql", "- seq: long = `pg_current_xact_id()::text::bigint`", "seq", "pg_current_xact_id")]
    [InlineData("postgres", "- seq: long = `pg_current_xact_id()::text::bigint`", "seq", "pg_current_xact_id")]
    [InlineData("postgres", "- weird: integer = foo(1)", "weird", "foo()")]
    [InlineData("tsql", "- total: decimal(10,2)\n- discounted: decimal(10,2) = `total * 0.9`", "discounted", "cannot read the row's fields")]
    [InlineData("postgres", "- flag: boolean = yes", "flag", "boolean")]
    public void A_default_with_no_column_form_stops_the_build_instead_of_vanishing(string dialect, string field, string name, string said)
    {
        using var stderr = new ConsoleErrorCapture(this);
        using var o = Build(dialect, $"## Ticket : Timestampable\n- id: identifier @pk @generated\n{field}\n");

        Assert.NotEqual(0, o.Exit);
        Assert.Contains("MDD059", stderr.Text);
        Assert.Contains($"'Ticket.{name}'", stderr.Text);
        Assert.Contains(said, stderr.Text);
    }
}
