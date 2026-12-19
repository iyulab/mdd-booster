using MddBooster.Cli.Commands;
using MddBooster.Core.Ast;

namespace MddBooster.Tests.Cli;

/// <summary>
/// An attribute the language defines and no target reads is named by the build. The list is measured: the same model
/// built with and without each attribute has to produce the same files, so an attribute a target starts to read fails
/// here until it leaves the list.
/// </summary>
[Collection(ConsoleCaptureCollection.Name)]
public class UnreadAttributesTests
{
    private static string Document(string field = "", string reference = "", string model = "") => $"""
        # Namespace: silent

        ## Owner
        - id: identifier @pk @generated
        - created_at: timestamp = now()
        - updated_at: timestamp = now() @on_update(now())

        ## Item {model}
        - id: identifier @pk @generated
        - code: string(20) {field}
        - owner_id: identifier @reference(Owner) {reference}
        - created_at: timestamp = now()
        - updated_at: timestamp = now() @on_update(now())
        """;

    public static TheoryData<string, string> OnFields => new()
    {
        { "check", "@check(\"code <> ''\")" },
        { "required", "@required" },
        { "description", "@description(\"A code\")" },
        { "on_update", "@on_update(cascade)" },
        { "min_length", "@min_length(3)" },
        { "max_length", "@max_length(9)" },
        { "pattern", "@pattern(\"[A-Z]+\")" },
        { "validate", "@validate(email)" },
        { "if", "@if(\"code\")" },
        { "visible", "\n  - visible: code" },
    };

    public static TheoryData<string, string> OnModels => new()
    {
        { "check", "@check(\"code <> ''\")" },
        { "ledger", "@ledger" },
        { "behavior", "@behavior(created, notify)" },
        { "public", "@public" },
        { "private", "@private" },
        { "meta", "@meta(\"k\", \"v\")" },
    };

    [Theory, MemberData(nameof(OnFields))]
    public void A_field_attribute_no_target_reads_changes_nothing_and_is_named(string name, string written)
    {
        var document = name == "on_update" ? Document(reference: written) : Document(field: written);
        AssertUnreadAndNamed(document, name == "on_update" ? "Item.owner_id: @on_update" : $"Item.code: @{name}");
    }

    /// <summary>Where the type takes null, @required does not turn it off.</summary>
    [Fact]
    public void Required_does_not_make_a_nullable_field_refuse_null() =>
        AssertUnreadAndNamed(Document().Replace("string(20)", "string(20)? @required"), "Item.code: @required", Document().Replace("string(20)", "string(20)?"));

    [Theory, MemberData(nameof(OnModels))]
    public void A_model_attribute_no_target_reads_changes_nothing_and_is_named(string name, string written) =>
        AssertUnreadAndNamed(Document(model: written), $"Item: @{name}");

    [Fact]
    public void Every_listed_attribute_is_measured()
    {
        Assert.Equal(FieldAttributes.UnreadOnFields.Keys.Order(), OnFields.Select(r => (string)r[0]!).Order());
        Assert.Equal(FieldAttributes.UnreadOnModels.Keys.Order(), OnModels.Select(r => (string)r[0]!).Order());
    }

    /// <summary>Read attributes, the update stamp and an author's own attribute are not reported.</summary>
    [Fact]
    public void An_attribute_that_is_read_or_not_the_languages_is_not_named()
    {
        var (_, output) = Build(Document(field: "@unique @immutable @acme_tag(1)", reference: "@on_delete(cascade)"));
        Assert.DoesNotContain("Item.code", output);
        Assert.DoesNotContain("on_update", output);
        Assert.DoesNotContain("on_delete", output);
    }

    /// <summary>A field taken from an interface by several models is named once, where it is written.</summary>
    [Fact]
    public void An_interfaces_attribute_is_named_once()
    {
        var (_, output) = Build("""
            # Namespace: silent

            ## Coded ::interface
            - id: identifier @pk @generated
            - code: string(20) @pattern("[A-Z]+")
            - created_at: timestamp = now()
            - updated_at: timestamp = now() @on_update(now())

            ## A : Coded

            ## B : Coded
            """);
        Assert.Equal(1, output.Split("@pattern").Length - 1);
        Assert.Contains("Coded.code: @pattern", output);
    }

    private static void AssertUnreadAndNamed(string document, string entry, string? without = null)
    {
        var (plain, _) = Build(without ?? Document());
        var (files, output) = Build(document);
        Assert.NotEmpty(files);
        Assert.Equal(plain, files);
        Assert.Contains(entry, output);
    }

    private static (SortedDictionary<string, string> Files, string Output) Build(string document)
    {
        var root = Path.Combine(Path.GetTempPath(), $"mdd-unread-{Guid.NewGuid():N}");
        var mdd = Path.Combine(root, "mdd");
        Directory.CreateDirectory(mdd);
        Directory.CreateDirectory(Path.Combine(root, "src"));
        File.WriteAllText(Path.Combine(mdd, "tables.m3l.md"), document);
        File.WriteAllText(Path.Combine(mdd, "mdd.json"), """
            {
              "sources": ["./tables.m3l.md"],
              "targets": [
                { "type": "Sql", "projectPath": "../src/sql", "emitSqlProj": false },
                { "type": "Sql", "dialect": "postgres", "projectPath": "../src/pg", "emitSqlProj": false },
                { "type": "Model", "projectPath": "../src/ent", "namespace": "S.Entities", "dbContextName": "SDbContext" },
                { "type": "Api", "projectPath": "../src/api", "namespace": "S.Server" },
                { "type": "TypeScript", "outputPath": "../src/ui/types", "formsOutputPath": "../src/ui/forms", "formLayoutImport": "../layout", "formControlsImport": "../controls", "formSelectOptionsImport": "../options" }
              ]
            }
            """);
        var (stdout, stderr) = (Console.Out, Console.Error);
        using var captured = new StringWriter();
        try
        {
            Console.SetOut(captured);
            Console.SetError(captured);
            Assert.Equal(0, new BuildCommand().Run(mdd));
            var src = Path.Combine(root, "src");
            return (new(Directory.GetFiles(src, "*", SearchOption.AllDirectories)
                .ToDictionary(f => Path.GetRelativePath(src, f), File.ReadAllText)), captured.ToString());
        }
        finally
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }
}
