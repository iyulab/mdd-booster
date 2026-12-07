using System.Text.RegularExpressions;
using MddBooster.Cli.Commands;

namespace MddBooster.Tests.Cli;

/// <summary>
/// An <c>::aspect</c> in a module file whose base lives in the base file, with the TypeScript target split by owner: the module's
/// output describes the aspect although the base is written to the other output.
/// </summary>
/// <remarks>
/// The description is read by screens that index a row with each field's <c>name</c> (and follow a lookup through <c>via</c>), so
/// every such name must be a property of the row type the same build writes. The shared key is the aspect's own key: the row
/// carries it as <c>Id</c>, which the row type inherits from <c>IyuEntity</c>.
/// </remarks>
[Collection(ConsoleCaptureCollection.Name)]
public class AspectDescriptionOwnerSplitBuildTests
{
    private const string Base = """
# Namespace: test.split

## Asset(자산)

- id: identifier @pk @generated
- code: string(20) "코드"
""";

    private const string Module = """
# Namespace: test.split
# Prefix: ops

## OpsAssetProfile ::aspect(Asset)

- grade: integer? "등급"
- replaces_id: identifier? @reference(Asset)
- replaces_code: string @lookup(replaces_id.code)
""";

    private (int Exit, string Stderr, string? Description, string? Entities) Build(string targetsJson, string outputDir)
    {
        var root = Path.Combine(Path.GetTempPath(), $"mdd-aspect-desc-{Guid.NewGuid():N}");
        var mddDir = Path.Combine(root, "mdd");
        Directory.CreateDirectory(mddDir);
        File.WriteAllText(Path.Combine(mddDir, "base.m3l.md"), Base);
        File.WriteAllText(Path.Combine(mddDir, "ops.m3l.md"), Module);
        File.WriteAllText(Path.Combine(mddDir, "mdd.json"),
            "{\n  \"sources\": [\"./base.m3l.md\", \"./ops.m3l.md\"],\n  \"targets\": [" + targetsJson + "]\n}");
        try
        {
            using var err = new ConsoleErrorCapture(this);
            var exit = new BuildCommand().Run(mddDir);
            return (exit, err.Text, Read("entity_description_gen.ts"), Read("entities_gen.ts"));
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }

        string? Read(string file)
        {
            var path = Path.Combine(root, outputDir, file);
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
    }

    [Fact]
    public void The_module_output_describes_the_shared_key_like_the_base_and_names_only_what_its_rows_carry()
    {
        var (exit, stderr, description, entities) = Build(
            """{ "type": "TypeScript", "outputPath": "../base-ts", "includeOwners": [""] }, """
            + """{ "type": "TypeScript", "outputPath": "../module-ts", "includeOwners": ["ops"] }""",
            "module-ts");

        Assert.True(exit == 0, stderr);
        Assert.NotNull(description);
        Assert.NotNull(entities);
        Assert.DoesNotContain("\n  Asset: {", description);
        Assert.Contains("{ name: 'Id', label: '자산', kind: 'reference', reference: 'Asset', readOnly: true }", description);
        // A lookup through a reference to the base, which this output does not write, borrows the base field's label.
        Assert.Contains("name: 'ReplacesCode', label: '코드'", description);
        Assert.Contains("via: 'ReplacesId'", description);

        var carried = Properties(entities!, "IyuEntity").Concat(Properties(entities!, "OpsAssetProfile")).ToHashSet();
        var named = Regex.Matches(description!, @"(?:name|via): '([^']+)'").Select(m => m.Groups[1].Value).Distinct().ToList();
        Assert.NotEmpty(named);
        Assert.All(named, name => Assert.Contains(name, carried));
    }

    /// <summary>The property names an interface in <c>entities_gen.ts</c> declares.</summary>
    private static IEnumerable<string> Properties(string entities, string interfaceName)
    {
        var start = entities.IndexOf($"export interface {interfaceName} ", StringComparison.Ordinal);
        Assert.True(start >= 0, $"no interface {interfaceName}");
        var end = entities.IndexOf("\n}", start, StringComparison.Ordinal);
        return Regex.Matches(entities[start..end], @"^\s+(\w+)\??:", RegexOptions.Multiline).Select(m => m.Groups[1].Value);
    }
}
