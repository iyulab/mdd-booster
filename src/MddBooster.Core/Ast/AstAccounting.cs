using System.Text.Json;
using M3L.Native;

namespace MddBooster.Core.Ast;

/// <summary>
/// 로더 회계 — "파싱된 모든 요소는 소비되거나 경고된다". 생성 파이프라인은
/// Models/Enums/Interfaces 와 standalone <c>::view</c>(<see cref="MddBooster.Core.Semantic.ViewResolver"/>)를
/// 소비하므로, 그 밖의 AST 요소(<c>::flow</c>, extension, 그리고 어떤 타깃도 읽지 않는 <c>### 섹션</c>)는
/// 여기서 열거해 호출자가 경고로 가시화한다. 섹션 중 소비되는 것은 <c>### Indexes</c> 하나뿐이다.
/// 뷰가 «생성되지 않는» 경우(Sql 타깃 없음·생성하지 않는 모양)는 빌드가 따로 말한다.
/// <para>
/// 속성(attribute)은 열린 어휘라 모르는 이름에는 침묵한다 — 저자의 custom 속성은 합법이다. 명세가 뜻을 정했는데
/// 이 생성기가 읽지 않는 것(<see cref="FieldAttributes.UnreadOnFields"/> · <see cref="FieldAttributes.UnreadOnModels"/>)과
/// 사용자 프레임워크 속성(<c>`[X]`</c>, 명세 §2.5.6)은 이름 댄다: 적은 사람은 그 뜻이 산출물에 닿는다고 믿는다. enum 헤더의 부모 목록(<c>## X ::enum : Base</c>)도 대상이 아니다: 파서가
/// 부모의 값을 자식의 <c>Values</c> 로 합쳐 주므로(명세 §3.1.6) 모든 타깃이 상속 멤버를 이미
/// 읽고 있다.
/// </para>
/// </summary>
public static class AstAccounting
{
    private static string FrameworkAttributeText(CustomAttribute attr) =>
        !string.IsNullOrWhiteSpace(attr.Raw) ? attr.Raw.Trim()
        : $"[{attr.Content}]";

    /// <summary>생성 파이프라인이 소비하지 않는 요소들의 표시명 목록.</summary>
    public static IReadOnlyList<string> ListUnconsumed(M3lAst ast)
    {
        ArgumentNullException.ThrowIfNull(ast);

        var unconsumed = new List<string>();
        unconsumed.AddRange(ast.Flows.Select(f => $"::flow {f.Name}"));
        unconsumed.AddRange(ast.Extensions.Keys.Select(k => $"extension {k}"));

        // A header's display label — `## Customer(고객)` — names the thing itself. A model's and a view's is the
        // [Display] of the classes written for it. An interface is written as no class, and [Display] may not stand
        // on an enum type, so theirs is said here rather than dropped without a word.
        unconsumed.AddRange(ast.Interfaces
            .Where(m => !string.IsNullOrWhiteSpace(m.Label))
            .Select(m => $"{m.Name}: 머리 라벨 ({m.Label})"));
        unconsumed.AddRange(ast.Enums
            .Where(e => !string.IsNullOrWhiteSpace(e.Label))
            .Select(e => $"{e.Name} ::enum: 머리 라벨 ({e.Label})"));

        // A `### Name` the language does not define lands in Sections.Custom as
        // unstructured entries, and no target can read it — the reader gets the
        // same silence the standalone view used to get. The sections the language
        // does define are left out of this: whether a target *should* consume one
        // is a feature question, not a name nobody can act on.
        var modelsByName = ast.Models.GroupBy(m => m.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var model in ast.Models)
        {
            var sections = model.Sections;
            if (sections is null) continue;

            // `### Indexes` is read in full. `### Behaviors` and `### Metadata` are read by nothing — the
            // same model generated with and without them produces byte-identical output across every
            // target (Sql in both dialects, Model, Api, TypeScript; measured).
            // A `### Relations` entry — under the section or written among the fields (§3.2.4) — is read for the navigation names it declares and its on_delete
            // (RelationDeclarations); what it says beyond that — a reverse collection, a many-to-many, load,
            // order_by — no target generates, and each is named.
            unconsumed.AddRange(Semantic.RelationDeclarations.Unread(model, modelsByName));
            if (sections.Behaviors?.Count > 0) unconsumed.Add($"{model.Name}: ### Behaviors");
            if (sections.Metadata?.Count > 0) unconsumed.Add($"{model.Name}: ### Metadata");

            if (sections.Custom is null) continue;
            unconsumed.AddRange(sections.Custom.Keys.Select(k => $"{model.Name}: ### {k}"));
        }

        // Attributes the language defines and no target reads: whoever writes @check expects the database to hold it.
        // A field taken from an interface is reported once, where it is written.
        var named = new HashSet<(string?, int, int, string)>();
        foreach (var owner in ast.Interfaces.Concat(ast.Models))
        {
            unconsumed.AddRange((owner.Attributes ?? [])
                .Where(a => FieldAttributes.UnreadOnModels.ContainsKey(a.Name))
                .Select(a => $"{owner.Name}: @{a.Name} — {FieldAttributes.UnreadOnModels[a.Name]}"));
            foreach (var field in owner.Fields)
                foreach (var attr in field.Attributes)
                {
                    if (!FieldAttributes.UnreadOnFields.TryGetValue(attr.Name, out var consequence)) continue;
                    // `updated_at: timestamp = now() @on_update(now())` is how a stamp is written, not a referential action.
                    if (attr.Name.Equals("on_update", StringComparison.OrdinalIgnoreCase) && !FieldAttributes.Has(field, "reference")) continue;
                    if (!named.Add((field.Loc.File, field.Loc.Line, field.Loc.Col, attr.Name))) continue;
                    unconsumed.Add($"{owner.Name}.{field.Name}: @{attr.Name} — {consequence}");
                }
        }

        // Custom framework attributes (§2.5.6) are "processed by implementation-specific parsers", and
        // this implementation processes none: the generator owns how a model becomes C#, SQL and
        // TypeScript, and a raw platform attribute would bypass that mapping (and the portability of
        // the model across targets). Parsed and preserved, then dropped by every target — so it is
        // reported here instead of disappearing. The intent usually has M3L vocabulary already
        // (a row version is the `rowversion` type).
        // The parser copies an interface's fields into each model that takes it, location and all —
        // interfaces go first and a declaration is reported once, where it is written.
        var reported = new HashSet<(string?, int, int, string)>();
        foreach (var owner in ast.Interfaces.Concat(ast.Models))
            foreach (var field in owner.Fields)
                foreach (var attr in field.FrameworkAttrs ?? [])
                {
                    var text = FrameworkAttributeText(attr);
                    if (!reported.Add((field.Loc.File, field.Loc.Line, field.Loc.Col, text))) continue;
                    unconsumed.Add($"{owner.Name}.{field.Name}: 프레임워크 속성 {text} (명세 §2.5.6 — 어떤 타깃도 읽지 않는다)");
                }

        return unconsumed;
    }
}
