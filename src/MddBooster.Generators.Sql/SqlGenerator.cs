using MddBooster.Core.Generation;
using M3L.Native;
using MddBooster.Core.Naming;
using MddBooster.Core.Semantic;

namespace MddBooster.Generators.Sql;

public sealed class SqlGenerator : IArtifactGenerator
{
    private readonly SqlGeneratorOptions _options;

    public SqlGenerator(SqlGeneratorOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public string Name => "sql";

    /// <summary>
    /// The delete-path gate (SQL Server error 1785), views that would read each other, and — when the <c>.sqlproj</c> is to be patched —
    /// that there is exactly one to patch. Nothing is written.
    /// </summary>
    /// <remarks>
    /// The project file used to be looked up only after the table and view files were rewritten, so a
    /// missing one failed the build with this target — and every target before it — already rewritten.
    /// </remarks>
    public void Validate(GeneratorContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        RefuseCascadePaths(context);
        ExpressionRefusals.Refuse(context, SqlDialect.SqlServer);
        PlanViews(context);
        if (_options.EmitSqlProj)
            FindSqlProj(ResolveProjectRoot(context.WorkingDirectory));
        PreScriptWriter.ResolvePlacement(context.WorkingDirectory, _options.PreScriptsPath, ResolveProjectRoot(context.WorkingDirectory));
    }

    private static void RefuseCascadePaths(GeneratorContext context)
    {
        // Fail the build, not the deployment — and before any file is replaced, so the last good
        // output stays in place. PostgreSQL has no such limit; its generator does not ask.
        var cascade = CascadePathDetector.Detect(context.Models);
        if (cascade != null)
        {
            throw new GeneratorRefusalException(GeneratorRefusalKind.Model,
                $"SQL Server refuses these delete actions (error 1785): {cascade.Describe()}. " +
                "One delete may reach a table only once and may not come back to its own table; a CASCADE " +
                "(the key of an ::aspect) continues from the rows it deletes, a SET NULL " +
                "(@reference(X)?) ends at the rows it updates. Declare one of the SET NULL keys " +
                "@reference(X)! (NO ACTION) and clear the referencing rows in the application before " +
                "the delete. PostgreSQL has no such limit.");
        }
    }

    /// <summary>
    /// Plans every model's views, and refuses a set whose views would read each other. Two models can each redirect a
    /// JOIN or subquery to the other's FullView for independently valid reasons and still add up to a cycle neither
    /// one's own render step can see.
    /// </summary>
    /// <remarks>
    /// The derived (Lookup/Rollup/Computed) column names are collected over all models first, so a Lookup/Rollup
    /// elsewhere can tell whether the specific column it reads needs {Name}FullView or the base table suffices —
    /// redirecting on "target merely has a FullView" instead can chain two models into a cycle (SQL72009).
    /// </remarks>
    private static (List<ViewPlan> Plans, IReadOnlyDictionary<string, IReadOnlySet<string>> DerivedFields) PlanViews(GeneratorContext context)
    {
        var plans = context.Models.Select(new ViewPlanner().Plan).ToList();
        var derivedFieldsByModel = StandaloneViewSources.DerivedFieldsByModel(plans);
        if (FullViewCycleDetector.Detect(plans, derivedFieldsByModel, SqlDialect.SqlServer) is { } cycle)
        {
            throw new GeneratorRefusalException(GeneratorRefusalKind.Model,
                $"Circular FullView dependency detected: {FullViewCycleDetector.Describe(cycle)}. " +
                "SQL Server cannot deploy views that reference each other (SQL72009). This happens " +
                "when a chained Lookup passes through a derived (Lookup/Rollup/Computed) column on a " +
                "model that also Rollups an aggregate sourced from a derived column back on the " +
                "originating model. Break the cycle by reading the value through stored keys instead " +
                "of through the derived column — e.g. @lookup(order_id.customer_id.name) in place of " +
                "@lookup(order_id.customer_name): each hop of a multi-hop lookup joins a table, not a " +
                "FullView — or by sourcing the Rollup's aggregated field from a raw column.");
        }
        return (plans, derivedFieldsByModel);
    }

    public void Generate(GeneratorContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        RefuseCascadePaths(context);
        ExpressionRefusals.Refuse(context, SqlDialect.SqlServer);
        var (allPlans, derivedFieldsByModel) = PlanViews(context);

        var projectRoot = ResolveProjectRoot(context.WorkingDirectory);
        var tablesGenDir = Path.Combine(projectRoot, "dbo", "Tables_gen");
        var viewsGenDir = Path.Combine(projectRoot, "dbo", "Views_gen");

        CleanSqlDir(tablesGenDir);
        CleanSqlDir(viewsGenDir);

        var enumLookup = context.Enums.ToDictionary(e => e.Name, StringComparer.Ordinal);
        // 1. Tables
        var tableFileNames = new List<string>();
        foreach (var model in context.GeneratedModels)
        {
            var sql = TableRenderer.Render(model, _options.Schema, enumLookup, _options.EmitEnumCheckConstraints, _options.EmitForeignKeyIndexes, context.Models);
            var fileName = $"{model.Name}.sql";
            File.WriteAllText(Path.Combine(tablesGenDir, fileName), sql);
            tableFileNames.Add(fileName);
        }

        // 2. Views
        var viewFileNames = new List<string>();

        foreach (var plan in allPlans)
        {
            // Every model is planned — a referenced one's derived columns decide what a generated view reads — but a
            // referenced model's views are its own build's.
            if (!plan.NeedsAnyView || context.References.Contains(plan.Model)) continue;

            if (plan.NeedsUdView)
            {
                var sql = UdViewRenderer.Render(plan.Model, _options.Schema);
                var fileName = $"{plan.Model.Name}UdView.sql";
                File.WriteAllText(Path.Combine(viewsGenDir, fileName), sql);
                viewFileNames.Add(fileName);
            }

            if (plan.NeedsFullView)
            {
                var sql = FullViewRenderer.Render(plan, _options.Schema, derivedFieldsByModel, context.Models);
                var fileName = $"{plan.Model.Name}FullView.sql";
                File.WriteAllText(Path.Combine(viewsGenDir, fileName), sql);
                viewFileNames.Add(fileName);
            }
        }

        // 2b. Standalone ::view — after the FullViews they may read, in dependency order.
        foreach (var view in context.GeneratedViews)
        {
            var sql = StandaloneViewRenderer.Render(view, _options.Schema, derivedFieldsByModel);
            var fileName = $"{view.Name}.sql";
            File.WriteAllText(Path.Combine(viewsGenDir, fileName), sql);
            viewFileNames.Add(fileName);
        }

        // 3. Post-deployment refresh script (Scripts_gen)
        // Scans Views_gen/ and Views/ to emit sp_refreshview for every view in dependency order.
        if (_options.EmitRefreshScript)
        {
            var scriptsGenDir = Path.Combine(projectRoot, "dbo", "Scripts_gen");
            if (!Directory.Exists(scriptsGenDir))
                Directory.CreateDirectory(scriptsGenDir);

            var viewsDir = Path.Combine(projectRoot, "dbo", "Views");
            var refreshScript = PostDeploymentScriptRenderer.Render(viewsGenDir, viewsDir);
            File.WriteAllText(
                Path.Combine(scriptsGenDir, "Script.PostDeployment.RefreshViews.sql"),
                refreshScript);
        }

        // 4. .sqlproj patch — tables + views + scripts_gen
        // When EmitSqlProj is false the consumer drives schema via a desired-state tool
        // and the .sqlproj is being retired, so we neither locate nor patch it.
        if (_options.EmitSqlProj)
        {
            var sqlProjPath = FindSqlProj(projectRoot);
            SqlProjPatcher.Patch(
                sqlProjPath,
                generatedFolderRelative: Path.Combine("dbo", "Tables_gen"),
                generatedFileNames: tableFileNames);
            if (viewFileNames.Count > 0)
            {
                SqlProjPatcher.Patch(
                    sqlProjPath,
                    generatedFolderRelative: Path.Combine("dbo", "Views_gen"),
                    generatedFileNames: viewFileNames);
            }
            // The Scripts_gen reference is only valid when the RefreshViews.sql was actually
            // emitted; otherwise it would dangle in the .sqlproj.
            if (_options.EmitRefreshScript)
            {
                SqlProjPatcher.Patch(
                    sqlProjPath,
                    generatedFolderRelative: Path.Combine("dbo", "Scripts_gen"),
                    generatedFileNames: ["Script.PostDeployment.RefreshViews.sql"],
                    itemType: "None");
            }
        }

        // 5. Declared renames, as run-once scripts for the stage before the schema comparison.
        PreScriptWriter.Emit(context, _options.PreScriptsPath, projectRoot, SqlDialect.SqlServer, _options.Schema, name => name);
    }

    private static void CleanSqlDir(string dir)
    {
        if (Directory.Exists(dir))
        {
            foreach (var file in Directory.GetFiles(dir, "*.sql"))
                File.Delete(file);
        }
        else
        {
            Directory.CreateDirectory(dir);
        }
    }

    private string ResolveProjectRoot(string workingDirectory)
        => ConfiguredPathResolver.Resolve(workingDirectory, _options.ProjectPath, "projectPath");

    private static string FindSqlProj(string projectRoot)
    {
        var candidates = Directory.Exists(projectRoot)
            ? Directory.GetFiles(projectRoot, "*.sqlproj", SearchOption.TopDirectoryOnly)
            : [];
        if (candidates.Length == 0)
        {
            throw new GeneratorRefusalException(GeneratorRefusalKind.Configuration,
                $"'{projectRoot}' 폴더에서 .sqlproj을 찾을 수 없습니다 — Sql 타깃은 기본으로 그 프로젝트 파일에 생성 파일을 등록합니다. "
                + "projectPath 를 .sqlproj 가 있는 폴더로 두거나, SSDT 프로젝트 없이 쓰려면(선언형 스키마 도구 등) 타깃에 \"emitSqlProj\": false 를 두십시오.");
        }
        if (candidates.Length > 1)
        {
            throw new GeneratorRefusalException(GeneratorRefusalKind.Configuration, $"'{projectRoot}' 폴더에 .sqlproj이 여러 개 있습니다: {string.Join(", ", candidates)}");
        }
        return candidates[0];
    }
}
