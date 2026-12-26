using M3L.Native;
using MddBooster.Core.Generation;
using MddBooster.Core.Semantic;

namespace MddBooster.Generators.Sql;

/// <summary>
/// The expressions a dialect's output would need and cannot have — one rule for both SQL targets, asked before either
/// writes a file. <c>MDD036</c>: the model declares an expression only for other platforms. <c>MDD037</c>: an expression
/// in a portable context uses something outside M3L's portable subset (§10.7), so it has no defined form in this dialect.
/// Emitting either unchanged would mean guessing the dialect the author had in mind.
/// </summary>
internal static class ExpressionRefusals
{
    /// <summary>
    /// Every refusal for <paramref name="dialect"/>, in model order. Field references are not resolved here; translation
    /// only needs to know whether every construct has a form in the dialect. Fields kept off the read surface are skipped
    /// — neither dialect's views carry them.
    /// </summary>
    internal static List<string> Violations(GeneratorContext context, SqlDialect dialect)
    {
        var product = dialect == SqlDialect.SqlServer ? "SQL Server" : "PostgreSQL";
        var platform = dialect.PlatformName();
        var violations = new List<string>();

        var modelsByName = context.Models.ToDictionary(m => m.Name, StringComparer.Ordinal);

        void Check(SelectedExpression? selected, bool declared, string where, IEnumerable<PlatformExpression> raw,
            Func<string, Resolved>? scope = null)
        {
            if (selected is null)
            {
                if (declared)
                    violations.Add($"MDD036: {where} — {product} 용 식이 없다(선언된 플랫폼: {string.Join(", ", raw.Select(r => r.Platform ?? "(없음)"))}). " +
                                   $"이식 가능한 식을 두거나 platform: \"{platform}\" 로 선언하라.");
                return;
            }
            if (selected.IsRaw) return;
            var result = PortableExpression.Translate(selected.Text, dialect, c => c,
                fieldType: scope is null ? null : name => scope(name).Field?.Type,
                outOfScope: scope is null ? null : name => scope(name).Error);
            if (result.Sql is null)
                violations.Add($"MDD037: {where} — \"{selected.Text}\" 은(는) 이식 가능한 식이 아니다({string.Join(", ", result.Unsupported)}). " +
                               $"부분집합(M3L 명세 §10.7)으로 다시 쓰거나, {product} 문법 그대로 두려면 @computed_raw(…, platform: \"{platform}\") / " +
                               $"where_raw(…, platform: \"{platform}\") 로 옮겨라.");
        }

        // MDD058: a stored computed column is computed by the database from the row alone, once per write — it reads the
        // row's stored fields only (neither database lets a generated column read another, and a lookup or a rollup is not
        // in the row), and only what this dialect keeps without the row changing (PortableExpression's stored refusals).
        void CheckStored(ResolvedModel model, FieldNode field, string expression)
        {
            var scope = ExpressionScopes.ModelComputed(model, field);
            var result = PortableExpression.Translate(expression, dialect, c => c,
                fieldType: name => scope(name).Field?.Type,
                outOfScope: name => scope(name) is { Field: { } f } && f.Kind != FieldKind.Stored
                    ? $"'{name}' (a stored column reads the row's stored fields only — '{name}' is a {f.Kind.ToString().ToLowerInvariant()} field)"
                    : scope(name).Error,
                stored: true);
            if (result.Sql is null)
                violations.Add($"MDD058: '{model.Name}.{field.Name}' @computed @persisted — \"{expression}\" 은(는) {product} 의 저장 열이 될 수 없다" +
                               $"({string.Join(", ", result.Unsupported)}). 식을 바꾸거나, 읽을 때 계산해도 되면 @persisted 를 지워라.");
        }

        foreach (var model in context.GeneratedModels)
        {
            foreach (var field in model.Fields.Where(f => !EntitySurface.IsFieldInternal(f)))
            {
                if (field.Computed is { } computed)
                {
                    var before = violations.Count;
                    var selected = ExpressionSelection.Select(computed, dialect);
                    Check(selected, declared: true,
                        $"'{model.Name}.{field.Name}' @computed", computed.Raw, ExpressionScopes.ModelComputed(model, field));
                    if (violations.Count == before && FieldAttributes.IsPersistedComputed(field) && selected is { IsRaw: false })
                        CheckStored(model, field, selected.Text);
                }
                if (field.Rollup is { } rollup)
                    Check(ExpressionSelection.Select(rollup.Where, rollup.WhereRaw, dialect),
                        declared: rollup.WhereRaw.Count > 0, $"'{model.Name}.{field.Name}' @rollup where", rollup.WhereRaw,
                        modelsByName.GetValueOrDefault(rollup.Target ?? string.Empty) is { } target
                            ? ExpressionScopes.RollupWhere(target, parent: model)
                            : null);
            }
        }
        // MDD059: a column default with no form in this dialect. Every stored field has a column, @internal ones too.
        var enumLookup = context.Enums.ToDictionary(e => e.Name, StringComparer.Ordinal);
        foreach (var model in context.GeneratedModels)
            foreach (var field in model.Fields.Where(f => f.Kind == FieldKind.Stored))
                if (ColumnDefaults.For(field, dialect, enumLookup).Refusal is { } refusal)
                    violations.Add($"MDD059: '{model.Name}.{field.Name}' 기본값 — {refusal}. {product} 열의 기본값이 될 수 없어 " +
                                   "열을 기본값 없이 내지 않고 멈춘다. 이식 가능한 식(M3L 명세 §10.7 — 리터럴 · today() · now() · generate_uuid() · " +
                                   "date_add …)으로 다시 쓰거나, 값을 애플리케이션이 채우게 기본값을 지워라.");

        // MDD061: a rule the model states with @check that this dialect's table cannot hold itself to.
        foreach (var model in context.GeneratedModels)
            foreach (var rule in CheckRules.Of(model))
                if (CheckConstraints.Refusal(rule, model, dialect) is { } refusal)
                    violations.Add($"MDD061: {rule.Subject} {rule.Attribute} — \"{rule.Expression}\" 은(는) {product} 의 CHECK 제약이 될 수 없다({refusal}). " +
                                   "그 행의 저장 칸만 읽는 이식 가능한 조건식(M3L 명세 §10.7)으로 다시 쓰거나, 데이터베이스가 지킬 규칙이 아니면 지워라.");

        foreach (var view in context.GeneratedViews)
        {
            Check(view.WhereFor(dialect), declared: view.WhereRaw.Count > 0, $"view '{view.Name}' where", view.WhereRaw,
                ExpressionScopes.ViewWhere(view));
            foreach (var c in view.Columns.OfType<ViewComputedColumn>())
                Check(ExpressionSelection.Select(c.Computed, dialect), declared: true,
                    $"view '{view.Name}.{c.Field.Name}' @computed", c.Computed.Raw, ExpressionScopes.ViewComputed(view, c));
            // A view's rollup filters like a model's: unchecked, a non-portable one reached the renderer as an exception,
            // and one declared only for another platform left this dialect's view counting every row.
            foreach (var c in view.Columns.OfType<ViewRollupColumn>())
                Check(ExpressionSelection.Select(c.Rollup.Where, c.Rollup.WhereRaw, dialect),
                    declared: c.Rollup.WhereRaw.Count > 0, $"view '{view.Name}.{c.Field.Name}' @rollup where", c.Rollup.WhereRaw,
                    ExpressionScopes.RollupWhere(c.Target, parent: view.From.Model));
        }
        return violations;
    }

    /// <summary>Stops the build with every refusal at once, before anything is written.</summary>
    internal static void Refuse(GeneratorContext context, SqlDialect dialect)
    {
        var violations = Violations(context, dialect);
        if (violations.Count > 0)
            throw new GeneratorRefusalException(GeneratorRefusalKind.Model, string.Join(Environment.NewLine, violations));
    }
}
