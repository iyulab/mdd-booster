using MddBooster.Cli.Commands;
using MddBooster.Tests.TestSupport;

namespace MddBooster.Tests.Cli;

/// <summary>
/// <c>@fk(Model.field)</c> (M3L §10.8.2) declares the same key <c>@reference(Model)</c> does, with the target column
/// written out. It used to be a known word nothing read: the build passed and the foreign key, its index, the navigation
/// and the delete action were all missing.
/// </summary>
[Collection(ConsoleCaptureCollection.Name)]
public class ForeignKeyAttributeBuildTests
{
    private const string Head = """
        # Namespace: hello

        ## Timestampable ::interface
        - created_at: timestamp = now()
        - updated_at: timestamp = now() @on_update(now())

        ## Item : Timestampable
        - id: identifier @pk @generated
        - code: string(40) @not_null @unique

        ## StockCount : Timestampable
        - id: identifier @pk @generated

        """;

    private const string Lookup = "\n- item_code: string(40) @lookup(item_id.code)";

    private static (int Exit, Dictionary<string, string> Files, string Error) Build(string key)
    {
        var root = Path.Combine(Path.GetTempPath(), $"mdd-fk-{Guid.NewGuid():N}");
        var mdd = Directory.CreateDirectory(Path.Combine(root, "mdd")).FullName;
        try
        {
            File.WriteAllText(Path.Combine(mdd, "tables.m3l.md"), Head + key + "\n");
            File.WriteAllText(Path.Combine(mdd, "mdd.json"), """
                { "sources": ["./tables.m3l.md"], "targets": [
                  { "type": "Sql", "projectPath": "../db", "schema": "dbo", "emitSqlProj": false, "emitRefreshScript": false },
                  { "type": "Sql", "dialect": "postgres", "projectPath": "../pg", "emitSqlProj": false, "emitRefreshScript": false },
                  { "type": "Model", "projectPath": "../entities", "namespace": "App.Entities", "dbContextName": "AppDbContext" },
                  { "type": "TypeScript", "outputPath": "../ui/types", "formsOutputPath": "../ui/forms",
                    "formLayoutImport": "../layout", "formControlsImport": "../controls", "formSelectOptionsImport": "../options" } ] }
                """);
            using var error = new StringWriter();
            var before = Console.Error;
            Console.SetError(error);
            int exit;
            try { exit = new BuildCommand().Run(mdd); }
            finally { Console.SetError(before); }

            var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Where(f => !f.StartsWith(mdd, StringComparison.Ordinal))
                .ToDictionary(f => Path.GetRelativePath(root, f).Replace('\\', '/'), File.ReadAllText);
            return (exit, files, error.ToString());
        }
        finally { try { Directory.Delete(root, recursive: true); } catch (IOException) { } }
    }

    [Theory]
    [InlineData("identifier @fk(Item.id)", "identifier @reference(Item)")]
    [InlineData("identifier @fk(hello.Item.id)", "identifier @reference(hello.Item)")]
    [InlineData("identifier? @fk(Item.id)?", "identifier? @reference(Item)?")]
    [InlineData("identifier @fk(Item.id)!!", "identifier @reference(Item)!!")]
    public void A_key_written_with_fk_generates_what_the_same_reference_does(string fk, string reference)
    {
        var written = Build($"- item_id: {fk}{Lookup}");
        var same = Build($"- item_id: {reference}{Lookup}");

        Assert.True(written.Exit == 0, written.Error);
        Assert.Contains(same.Files, f => f.Value.Contains("FOREIGN KEY"));
        Assert.Equal(same.Files, written.Files);
    }

    [Theory]
    [InlineData("string(40) @fk(Item.code)")]
    [InlineData("identifier @fk(Item.nope)")]
    [InlineData("identifier @reference(StockCount) @fk(Item.id)")]
    public void A_key_this_generator_cannot_write_stops_the_build(string declaration)
    {
        var (exit, files, error) = Build($"- item_id: {declaration}");

        Assert.Equal(3, exit);
        Assert.Contains("MDD060", error);
        Assert.Empty(files);
    }
}
