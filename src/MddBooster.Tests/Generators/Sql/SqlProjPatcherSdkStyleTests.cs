using MddBooster.Generators.Sql;

namespace MddBooster.Tests.Generators.Sql;

/// <summary>
/// An SDK-style SQL project (<c>Microsoft.Build.Sql</c>) already builds every <c>**/*.sql</c> under its folder.
/// Registering the generated files again as <c>Build</c> items makes the build fail with NETSDK1022, so the
/// patcher leaves them to the glob — unless the project turned the glob off.
/// </summary>
public class SqlProjPatcherSdkStyleTests
{
    private static string CreateTempSqlProj(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"mdd-sdk-{Guid.NewGuid():N}.sqlproj");
        File.WriteAllText(path, content);
        return path;
    }

    private static string Patched(string original, Action<string> patch)
    {
        var projPath = CreateTempSqlProj(original);
        try
        {
            patch(projPath);
            return File.ReadAllText(projPath);
        }
        finally
        {
            File.Delete(projPath);
        }
    }

    private const string SdkProject = """
<Project Sdk="Microsoft.Build.Sql/2.4.0">
  <PropertyGroup>
    <Name>Db</Name>
  </PropertyGroup>
</Project>
""";

    [Theory]
    [InlineData("""<Project Sdk="Microsoft.Build.Sql/2.4.0"></Project>""")]
    [InlineData("""<Project Sdk="Microsoft.Build.Sql"></Project>""")]
    [InlineData("""<Project><Sdk Name="Microsoft.Build.Sql" Version="2.4.0" /></Project>""")]
    [InlineData("""<Project><Import Project="Sdk.props" Sdk="Microsoft.Build.Sql" Version="2.4.0" /><Import Project="Sdk.targets" Sdk="Microsoft.Build.Sql" Version="2.4.0" /></Project>""")]
    public void An_sdk_style_project_gets_no_build_items_for_generated_files(string project)
    {
        var updated = Patched(project, p => SqlProjPatcher.Patch(p, @"dbo\Tables_gen", ["Customer.sql"]));

        Assert.DoesNotContain("Tables_gen", updated);
    }

    [Fact]
    public void Build_items_an_earlier_patch_wrote_into_an_sdk_style_project_are_removed()
    {
        var original = """
<Project Sdk="Microsoft.Build.Sql/2.4.0">
  <ItemGroup>
    <Build Include="dbo\Tables_gen\Customer.sql" />
    <Build Include="dbo\Tables\Handwritten.sql" />
  </ItemGroup>
</Project>
""";
        var updated = Patched(original, p => SqlProjPatcher.Patch(p, @"dbo\Tables_gen", ["Customer.sql"]));

        Assert.DoesNotContain("Tables_gen", updated);
        Assert.Contains(@"<Build Include=""dbo\Tables\Handwritten.sql"" />", updated); // not ours — kept
    }

    [Fact]
    public void The_refresh_script_is_still_registered_as_None_which_takes_it_out_of_the_glob()
    {
        var updated = Patched(SdkProject, p => SqlProjPatcher.Patch(
            p, @"dbo\Scripts_gen", ["Script.PostDeployment.RefreshViews.sql"], itemType: "None"));

        Assert.Contains(@"<None Include=""dbo\Scripts_gen\Script.PostDeployment.RefreshViews.sql"" />", updated);
    }

    [Fact]
    public void A_new_item_group_is_on_its_own_lines()
    {
        var updated = Patched(SdkProject, p => SqlProjPatcher.Patch(
            p, @"dbo\Scripts_gen", ["Script.PostDeployment.RefreshViews.sql"], itemType: "None"));
        var lines = updated.Replace("\r\n", "\n").Split('\n').Select(l => l.TrimEnd()).ToList();

        Assert.Contains("  <ItemGroup>", lines);
        Assert.Contains(@"    <None Include=""dbo\Scripts_gen\Script.PostDeployment.RefreshViews.sql"" />", lines);
        Assert.Contains("  </ItemGroup>", lines);
        Assert.Equal("</Project>", lines.Last(l => l.Length > 0));
    }

    [Fact]
    public void An_sdk_style_project_that_turned_the_glob_off_gets_explicit_build_items()
    {
        var original = """
<Project Sdk="Microsoft.Build.Sql/2.4.0">
  <PropertyGroup>
    <EnableDefaultSqlItems>False</EnableDefaultSqlItems>
  </PropertyGroup>
</Project>
""";
        var updated = Patched(original, p => SqlProjPatcher.Patch(p, @"dbo\Tables_gen", ["Customer.sql"]));

        Assert.Contains(@"<Build Include=""dbo\Tables_gen\Customer.sql"" />", updated);
    }

    [Fact]
    public void Patching_an_sdk_style_project_adds_no_empty_item_group_and_is_idempotent()
    {
        string first = "", second = "";
        Patched(SdkProject, p =>
        {
            SqlProjPatcher.Patch(p, @"dbo\Tables_gen", ["Customer.sql"]);
            first = File.ReadAllText(p);
            SqlProjPatcher.Patch(p, @"dbo\Tables_gen", ["Customer.sql"]);
            second = File.ReadAllText(p);
        });

        Assert.DoesNotContain("ItemGroup", first);
        Assert.Equal(first, second);
    }
}
