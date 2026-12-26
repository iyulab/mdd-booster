using M3L.Native;
using MddBooster.Core.Types;
using MddBooster.Core.Naming;

namespace MddBooster.Core.Semantic;

/// <summary>
/// Lightweight semantic checks that run before code generation. These catch
/// the kind of cross-entity mistakes that M3L.Native's syntactic parser lets
/// through: dangling <c>@reference</c> targets, enum names that resolve to
/// neither a model nor an enum, rollup/lookup pointing at non-existent
/// entities. The analyzer never throws — it accumulates diagnostics and the
/// caller (typically <c>BuildCommand</c>) decides whether to abort.
/// </summary>
/// <remarks>
/// Current scope: field type checks, reference integrity, enum resolution,
/// lookup-path and rollup-target checks, binding checks, attribute-name typo
/// detection, and the extension rules for <c>::extend</c> blocks and models
/// that name a base. Deeper checks (rollup aggregate compatibility, circular
/// inheritance) are reserved for later so this stays a focused, fast pass.
/// </remarks>
public sealed class SemanticAnalyzer
{
    private readonly IReadOnlyList<ResolvedModel> _models;
    private readonly IReadOnlyList<EnumNode> _enums;
    private readonly HashSet<string> _modelNames;
    private readonly HashSet<string> _enumNames;
    private readonly IReadOnlyList<SqlDialect> _dialects;

    /// <param name="dialects">
    /// The SQL dialects this build writes object names in — a Sql target's, and a Model target's (it repeats index
    /// names in <c>HasDatabaseName</c>). Name checks that depend on a dialect's spelling or limits run only for these:
    /// a collision in output nobody produces is a false alarm. <see langword="null"/> checks both.
    /// </param>
    public SemanticAnalyzer(IReadOnlyList<ResolvedModel> models, IReadOnlyList<EnumNode> enums,
        IReadOnlyCollection<SqlDialect>? dialects = null)
    {
        _models = models ?? throw new ArgumentNullException(nameof(models));
        _enums = enums ?? throw new ArgumentNullException(nameof(enums));
        _dialects = dialects is null ? [SqlDialect.SqlServer, SqlDialect.PostgreSql] : dialects.Distinct().ToList();
        _modelNames = new HashSet<string>(models.Select(m => m.Name), StringComparer.Ordinal);
        _enumNames = new HashSet<string>(enums.Select(e => e.Name), StringComparer.Ordinal);
    }

    public IReadOnlyList<SemanticDiagnostic> Analyze()
    {
        var diagnostics = new List<SemanticDiagnostic>();

        foreach (var model in _models)
        {
            CheckCompositePrimaryKey(model, diagnostics);
            foreach (var field in model.Fields)
            {
                CheckFieldType(model, field, diagnostics);
                CheckReferenceTarget(model, field, diagnostics);
                CheckForeignKeyColumn(model, field, diagnostics);
                CheckSetNullOnRequiredKey(model, field, diagnostics);
                CheckLookupPath(model, field, diagnostics);
                CheckRollupTarget(model, field, diagnostics);
                CheckBinding(model, field, diagnostics);
                CheckAttributeTypos(model, field, diagnostics);
                CheckRowVersionUse(model, field, diagnostics);
                CheckSystemDeclaration(model, field, diagnostics);
                CheckLegacyLabel(model, field, diagnostics);
                CheckPersistedDerivation(model, field, diagnostics);
            }
        }

        ExtensionRules.Check(_models, diagnostics);
        AspectRules.Check(_models, diagnostics);
        CheckManyToOneNavigationNames(diagnostics);
        CheckRelationDeclarations(diagnostics);
        CheckUnnamedNavigations(diagnostics);
        CheckSearchableReferences(diagnostics);
        CheckFullTextIndexes(diagnostics);
        CheckIndexConditions(diagnostics);
        CheckDeclaredIndexNames(diagnostics);
        CheckGeneratedIndexNames(diagnostics);
        CheckUnreadIndexItems(diagnostics);
        CheckConstraintNames(diagnostics);
        CheckRulesOfParents(diagnostics);

        return diagnostics;
    }

    /// <summary>
    /// <c>MDD055</c> (error): a model declares more than one primary-key column (<c>@primary(1)</c> + <c>@primary(2)</c>).
    /// No target produces a composite key — the runtime entity base class carries a single <c>Id</c> — so the input is
    /// refused here, once, for every target and both SQL dialects. Left to the generators it came out three ways: the
    /// Model target threw, SQL Server repeated an inline <c>PRIMARY KEY</c> on each column, and PostgreSQL kept the first
    /// column and silently dropped the rest.
    /// </summary>
    private static void CheckCompositePrimaryKey(ResolvedModel model, List<SemanticDiagnostic> diagnostics)
    {
        var keyFields = model.Fields.Where(f => Ast.FieldAttributes.Has(f, "pk")).ToList();
        if (keyFields.Count < 2) return;
        diagnostics.Add(new SemanticDiagnostic(
            "MDD055",
            $"'{model.Name}' 의 기본키가 열 {keyFields.Count}개({string.Join(", ", keyFields.Select(f => f.Name))})다 — " +
            "복합 기본키는 어느 타깃도 생성하지 않는다(런타임 엔티티 기반 클래스의 키는 하나뿐이다). " +
            "하나의 `identifier` 기본키로 모델링하고, 열 짝의 유일성은 복합 `@unique(열, 열)` 로 지킨다.",
            keyFields[0].Loc,
            SemanticSeverity.Error));
    }

    /// <summary>
    /// <c>MDD052</c> (warning): a lookup or a rollup asks to be stored (<c>@persisted</c>, M3L §4.5 · §4.6), and this
    /// generator does not store it: the value is computed when the view is read. The language leaves keeping such a copy
    /// current to the implementation, and neither database keeps one current by itself — so nothing is stored rather
    /// than a copy that goes stale, and the build says so, since nothing else would.
    /// <para>
    /// <c>MDD057</c> (error): <c>@indexed</c>, a word this generator once read for a stored rollup, is not M3L. The
    /// language's word is <c>@persisted</c> (an index is <c>@index</c>); keeping both would teach two names for one intent.
    /// </para>
    /// </summary>
    private static void CheckPersistedDerivation(ResolvedModel model, FieldNode field, List<SemanticDiagnostic> diagnostics)
    {
        if (Ast.FieldAttributes.Has(field, "indexed"))
            diagnostics.Add(new SemanticDiagnostic(
                "MDD057",
                $"'{model.Name}.{field.Name}' 의 `@indexed` 는 M3L 속성이 아니다 — 파생 칸을 저장하려면 `@persisted`(M3L §10.8), " +
                "색인이면 `@index` 로 적는다.",
                field.Loc));

        if (field.Kind is not (FieldKind.Lookup or FieldKind.Rollup) || !Ast.FieldAttributes.Has(field, "persisted")) return;
        var kind = field.Kind == FieldKind.Rollup ? "롤업" : "lookup";
        diagnostics.Add(new SemanticDiagnostic(
            "MDD052",
            $"'{model.Name}.{field.Name}' 의 `@persisted` 는 저장하지 않는다 — 이 {kind}은 뷰를 읽을 때 계산된다. " +
            "저장본을 최신으로 유지하는 일은 구현 층의 몫이고(M3L §4.5 · §4.6.7) 두 데이터베이스 어느 쪽도 그것을 스스로 유지하지 않는다.",
            field.Loc,
            SemanticSeverity.Warning));
    }

    /// <summary>
    /// <c>MDD047</c> (warning): a field names its display label with <c>@label(…)</c>, this generator's own attribute,
    /// where the specification has a form for it — <c>- name(Label): type</c>. Still read for now; the label in
    /// parentheses wins when both are written.
    /// </summary>
    private static void CheckLegacyLabel(ResolvedModel model, FieldNode field, List<SemanticDiagnostic> diagnostics)
    {
        if (Ast.FieldAttributes.FirstArg(field, "label") is not { } legacy) return;
        var conflict = !string.IsNullOrWhiteSpace(field.Label) && field.Label != legacy
            ? $" 괄호 라벨 '{field.Label}' 이 함께 있어 그것을 쓴다 — '{legacy}' 는 쓰이지 않는다."
            : "";
        diagnostics.Add(new SemanticDiagnostic(
            "MDD047",
            $"'{model.Name}.{field.Name}' 의 `@label(…)` 은 명세에 없는 이 생성기의 옛 어휘다 — 명세의 표시 라벨 " +
            $"`- {field.Name}({field.Label ?? legacy}): …` 로 옮기십시오. 다음 마이너 판부터 `@label` 은 읽지 않는다.{conflict}",
            field.Loc,
            SemanticSeverity.Warning));
    }

    /// <summary>
    /// <c>MDD043</c> (warning): an <c>### Indexes</c> item that names no columns — no <c>fields:</c>, an empty one, or
    /// a directive without columns. No index can be generated from it, and nothing else would say so.
    /// </summary>
    private void CheckUnreadIndexItems(List<SemanticDiagnostic> diagnostics)
    {
        foreach (var model in _models)
        {
            foreach (var name in SectionIndexParser.Unread(model))
            {
                diagnostics.Add(new SemanticDiagnostic(
                    "MDD043",
                    $"'{model.Name}' ### Indexes 항목 '{name}' 이(가) 열을 하나도 말하지 않는다 — 인덱스를 만들지 않는다. " +
                    "`- fields: [열, …]` 를 더하거나 `- {name}: @index(열, …)` 로 쓴다.",
                    model.Source.Loc,
                    SemanticSeverity.Warning));
            }
        }
    }

    /// <summary>
    /// <c>MDD042</c>: a name the model gives an index — an <c>### Indexes</c> item's name, or a directive's
    /// <c>name: "…"</c> — that cannot be the database object's name: not a plain identifier (it is written into the
    /// generated SQL as it is), or the same as another declared name in the build (case-insensitively: SQL Server's
    /// constraint names and PostgreSQL's index names are unique across the schema, not within one table), or a name a
    /// generator gives another index in a dialect this build writes. One longer than a built dialect holds is
    /// <c>MDD044</c>.
    /// </summary>
    private void CheckDeclaredIndexNames(List<SemanticDiagnostic> diagnostics)
    {
        var generated = _dialects.ToDictionary(d => d, d => GeneratedIndexNames(d)
            .GroupBy(n => n.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Owner, StringComparer.OrdinalIgnoreCase));
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in _models)
        {
            foreach (var entry in SectionIndexParser.Parse(model))
            {
                if (entry.Name is not { } name) continue;

                if (!PlainIdentifier.IsMatch(name))
                {
                    diagnostics.Add(new SemanticDiagnostic(
                        "MDD042",
                        $"'{model.Name}' 인덱스 이름 \"{name}\" 은(는) 데이터베이스 이름으로 쓸 수 없다 — 영문자·숫자·밑줄만, " +
                        "숫자로 시작하지 않게.",
                        model.Source.Loc));
                }
                else if (_dialects.Contains(SqlDialect.PostgreSql) && Naming.PostgresIdentifiers.Check(name) is { } postgresViolation)
                {
                    // The PostgreSQL generator writes a declared name unquoted and refuses, at generation time, one it
                    // cannot write that way. The same gate is asked here so the build says it with its diagnostics.
                    diagnostics.Add(new SemanticDiagnostic(
                        "MDD042",
                        $"'{model.Name}' 인덱스 이름을 PostgreSQL 이 쓸 수 없다 — {postgresViolation}.",
                        model.Source.Loc));
                }
                else if (seen.TryGetValue(name, out var first))
                {
                    diagnostics.Add(new SemanticDiagnostic(
                        "MDD042",
                        $"'{model.Name}' 인덱스 이름 \"{name}\" 을(를) '{first}' 이(가) 이미 쓴다 — 인덱스·제약 이름은 " +
                        "스키마 안에서 유일해야 한다.",
                        model.Source.Loc));
                }
                else if (_dialects.Select(d => generated[d].GetValueOrDefault(name)).FirstOrDefault(o => o is not null) is { } owner)
                {
                    diagnostics.Add(new SemanticDiagnostic(
                        "MDD042",
                        $"'{model.Name}' 인덱스 이름 \"{name}\" 은(는) '{owner}' 의 다른 인덱스가 생성되는 이름이다 — 인덱스·제약 " +
                        "이름은 스키마 안에서 유일해야 한다. 다른 이름을 준다.",
                        model.Source.Loc));
                }
                else
                {
                    seen[name] = model.Name;
                    // PostgreSQL's limit is part of its gate above; SQL Server's is the one left to say.
                    if (_dialects.Contains(SqlDialect.SqlServer) && Limit(SqlDialect.SqlServer, name) is { } limit)
                        diagnostics.Add(new SemanticDiagnostic(
                            "MDD044",
                            $"'{model.Name}' 인덱스 이름 \"{name}\" 은(는) {limit} — 더 짧은 이름을 준다.",
                            model.Source.Loc));
                }
            }
        }
    }

    /// <summary>
    /// The names generated for indexes the model does not name, in each dialect this build writes:
    /// <c>MDD045</c> when two coincide — PostgreSQL joins columns with the underscore a column name may itself contain,
    /// so <c>(a, b)</c> and <c>a_b</c> are both <c>ix_part_a_b</c>, and index names are schema-wide — and <c>MDD044</c>
    /// when one is longer than the dialect holds (SQL Server refuses the object; PostgreSQL would cut the name short and
    /// the EF model's <c>HasDatabaseName</c> would name an index that does not exist). Both are fixed the same way:
    /// name the index in <c>### Indexes</c>. Truncating or suffixing here would invent a name the model never said.
    /// </summary>
    private void CheckGeneratedIndexNames(List<SemanticDiagnostic> diagnostics)
    {
        foreach (var dialect in _dialects)
        {
            foreach (var group in GeneratedIndexNames(dialect).GroupBy(n => n.Name, StringComparer.OrdinalIgnoreCase))
            {
                var first = group.First();
                var at = _models.First(m => m.Name == first.Owner).Source.Loc;
                if (group.Count() > 1)
                {
                    diagnostics.Add(new SemanticDiagnostic(
                        "MDD045",
                        $"{dialect.PlatformName()}: 이름 없는 인덱스 {group.Count()}개가 같은 이름 \"{first.Name}\" 으로 생성된다 " +
                        $"({string.Join(", ", group.Select(n => $"'{n.Owner}' ({string.Join(", ", n.Columns)})"))}) — 인덱스 이름은 " +
                        "스키마 안에서 유일해야 한다. `### Indexes` 에서 한쪽에 이름을 준다.",
                        at));
                }
                if (Limit(dialect, first.Name) is { } limit)
                {
                    diagnostics.Add(new SemanticDiagnostic(
                        "MDD044",
                        $"'{first.Owner}' ({string.Join(", ", first.Columns)}) 의 생성 인덱스 이름 \"{first.Name}\" 은(는) {limit} — " +
                        "`### Indexes` 에서 더 짧은 이름을 준다.",
                        at));
                }
            }
        }
    }

    /// <summary>
    /// <c>MDD063</c>: a model takes the fields of a parent model, and not the rules the parent's header states over them.
    /// Inheritance brings fields, with what is written on them, and no declaration of the model itself (M3L §3.4) — so the
    /// table of the child does not hold to such a <c>@check</c>, which is worth saying since the parent reads as if it did.
    /// A child that states the same rule itself has nothing to be told.
    /// </summary>
    private void CheckRulesOfParents(List<SemanticDiagnostic> diagnostics)
    {
        foreach (var model in _models)
        {
            var own = CheckRules.OfHeader(model).Select(r => r.Expression).ToHashSet(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal) { model.Name };
            var parents = new Queue<string>(model.Source.Inherits ?? []);
            while (parents.TryDequeue(out var name))
            {
                if (!seen.Add(name) || _models.FirstOrDefault(m => m.Name == name) is not { } parent) continue;
                foreach (var grandparent in parent.Source.Inherits ?? []) parents.Enqueue(grandparent);
                foreach (var rule in CheckRules.OfHeader(parent).Where(r => !own.Contains(r.Expression)))
                    diagnostics.Add(new SemanticDiagnostic(
                        "MDD063",
                        $"'{model.Name}' 의 테이블에는 부모 '{parent.Name}' 의 머리에 적은 @check(\"{rule.Expression}\") 이 걸리지 않는다 — 상속은 필드와 " +
                        "거기 적은 것만 가져온다. 자식도 지켜야 하는 규칙이면 부모의 필드에 적거나 자식의 머리에도 적는다.",
                        model.Source.Loc,
                        SemanticSeverity.Warning));
            }
        }
    }

    /// <summary>
    /// <c>MDD062</c>: the name of a <c>@check</c>'s constraint — declared (<c>name: "…"</c>) or derived from the fields, as an
    /// index's is — that the database cannot take: not a plain identifier, longer than the dialect holds, or already the
    /// name of another object. SQL Server's constraint names are unique across the schema (a rule named in an interface
    /// comes to every model that takes it), PostgreSQL's within the table. Nothing is numbered or cut here: the message
    /// asks for a name.
    /// </summary>
    /// <remarks>
    /// The column of an enum or a list field may have a CHECK of its own under the derived name (a target's option decides),
    /// so an unnamed rule on such a field is asked for a name whatever the option says: the model reads the same in every build.
    /// </remarks>
    private void CheckConstraintNames(List<SemanticDiagnostic> diagnostics)
    {
        foreach (var dialect in _dialects)
        {
            var postgres = dialect == SqlDialect.PostgreSql;
            string Derived(ResolvedModel model, IReadOnlyList<string> fields) => postgres
                ? Naming.GeneratedObjectNames.For(true, Naming.GeneratedObjectNames.Kind.Check, Naming.PostgresIdentifiers.ToSnakeCase(model.Name), fields)
                : Naming.GeneratedObjectNames.For(false, Naming.GeneratedObjectNames.Kind.Check, model.Name, fields.Select(Naming.NameCasing.ToPascalCase));

            var taken = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var model in _models)
            {
                if (postgres) taken.Clear();
                foreach (var (name, owner, columns) in GeneratedIndexNames(dialect).Where(n => !postgres || n.Owner == model.Name))
                    taken.TryAdd(name, $"'{owner}' ({string.Join(", ", columns)}) 의 인덱스");
                foreach (var named in _models.Where(m => !postgres || m == model))
                    foreach (var entry in SectionIndexParser.Parse(named).Where(e => e.Name is not null))
                        taken.TryAdd(entry.Name!, $"'{named.Name}' 의 인덱스");
                foreach (var field in model.Fields.Where(f => f.Kind == FieldKind.Stored && (f.Array || f.Type is not null && _enumNames.Contains(f.Type))))
                    taken.TryAdd(Derived(model, [field.Name]), $"'{model.Name}.{field.Name}' 의 값 목록 · 배열 제약");

                foreach (var rule in CheckRules.Of(model))
                {
                    if (rule.Problem is not null) continue;   // MDD061 says it
                    var name = rule.Name ?? Derived(model, rule.Columns);
                    var why = !PlainIdentifier.IsMatch(name) ? "영문자·숫자·밑줄만, 숫자로 시작하지 않게 적는다"
                        : rule.Name is not null && postgres && Naming.PostgresIdentifiers.Check(name) is { } violation ? violation
                        : Limit(dialect, name) is { } limit ? limit
                        : taken.TryGetValue(name, out var first) ? $"{first}이(가) 이미 쓰는 이름이다"
                        : null;
                    taken.TryAdd(name, $"{rule.Subject} 의 {rule.Attribute}");
                    if (why is null) continue;
                    diagnostics.Add(new SemanticDiagnostic(
                        "MDD062",
                        $"{dialect.PlatformName()}: {rule.Subject} {rule.Attribute} 의 제약 이름 \"{name}\" 을(를) 쓸 수 없다 — {why}. " +
                        (!rule.TakesName ? "모델이나 칸의 이름을 줄이거나, 범위를 `@check(\"…\", name: \"…\")` 로 적는다."
                            : rule.Name is null ? "`name: \"…\"` 으로 이름을 준다." : "다른 이름을 주거나, 이름을 지워 모델과 칸에서 짓게 한다."),
                        rule.Loc));
                }
            }
        }
    }

    private static string? Limit(SqlDialect dialect, string name) => dialect switch
    {
        SqlDialect.SqlServer when name.Length > 128 =>
            $"{name.Length}자로 SQL Server 식별자 한계 128자를 넘는다",
        SqlDialect.PostgreSql when System.Text.Encoding.UTF8.GetByteCount(name) > 63 =>
            $"{System.Text.Encoding.UTF8.GetByteCount(name)}바이트로 PostgreSQL 식별자 한계 63바이트를 넘는다",
        _ => null,
    };

    /// <summary>
    /// The names the generators give the indexes and unique constraints the model does not name — field-level
    /// <c>@unique</c>/<c>@index</c> and unnamed <c>### Indexes</c> entries — in <paramref name="dialect"/>'s form, one per index, with the model each
    /// belongs to. A declared name is checked against these: a name the model gives one index that a generator gives
    /// another collides at deployment. Primary-key, foreign-key and check constraints are left out — whether a
    /// generator writes them depends on the target's options and the model's relations, which this pass does not see;
    /// a declared name of that shape is rare and the deployment reports it.
    /// </summary>
    private List<(string Name, string Owner, IReadOnlyList<string> Columns)> GeneratedIndexNames(SqlDialect dialect)
    {
        var postgres = dialect == SqlDialect.PostgreSql;
        var names = new List<(string Name, string Owner, IReadOnlyList<string> Columns)>();
        void Add(ResolvedModel model, Naming.GeneratedObjectNames.Kind kind, IReadOnlyList<string> fields)
        {
            var name = postgres
                ? Naming.GeneratedObjectNames.For(true, kind, Naming.PostgresIdentifiers.ToSnakeCase(model.Name), fields)
                : Naming.GeneratedObjectNames.For(false, kind, model.Name, fields.Select(Naming.NameCasing.ToPascalCase));
            names.Add((name, model.Name, fields));
        }

        foreach (var model in _models)
        {
            foreach (var field in model.Fields.Where(f => f.Kind == FieldKind.Stored && !Ast.FieldAttributes.Has(f, "pk")))
            {
                if (Ast.FieldAttributes.Has(field, "unique")) Add(model, Naming.GeneratedObjectNames.Kind.Unique, [field.Name]);
                else if (Ast.FieldAttributes.Has(field, "index")) Add(model, Naming.GeneratedObjectNames.Kind.Index, [field.Name]);
            }
            foreach (var entry in SectionIndexParser.Parse(model).Where(e => e.Name is null))
            {
                Add(model, entry.IsUnique ? Naming.GeneratedObjectNames.Kind.Unique : Naming.GeneratedObjectNames.Kind.Index, entry.Columns);
            }
        }
        return names;
    }

    private static readonly System.Text.RegularExpressions.Regex PlainIdentifier =
        new("^[A-Za-z_][A-Za-z0-9_]*$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// <c>MDD041</c> (warning): an index declared <c>fulltext: true</c>. Neither SQL target generates a full-text
    /// index — SQL Server's needs a catalog and a key index, PostgreSQL's a text-search expression — so the entry is
    /// emitted as the ordinary index on the same columns. Said out loud, because an ordinary index does not answer the
    /// word searches the declaration was written for.
    /// </summary>
    private void CheckFullTextIndexes(List<SemanticDiagnostic> diagnostics)
    {
        foreach (var model in _models)
        {
            foreach (var entry in SectionIndexParser.Parse(model).Where(e => e.FullText))
            {
                diagnostics.Add(new SemanticDiagnostic(
                    "MDD041",
                    $"'{model.Name}' @index({string.Join(", ", entry.Columns)}, fulltext: true): 이 생성기는 전문(full-text) " +
                    "인덱스를 만들지 않는다 — 같은 열의 일반 인덱스로 낸다. 단어 검색이 필요하면 전문 인덱스는 " +
                    "생성물 밖(배포 스크립트)에서 만든다.",
                    model.Source.Loc,
                    SemanticSeverity.Warning));
            }
        }
    }

    /// <summary>
    /// <c>MDD056</c>: an index condition (<c>where:</c>, M3L §3.3.5) this generator cannot put on an index. It names a
    /// field that is not a stored column of the table (a relation path, <c>$parent</c>, a derived field, no such field);
    /// it is outside the portable subset; it is not the conjunction of field-constant comparisons both SQL dialects index
    /// the same way (<see cref="IndexConditions.Unindexable"/>); or it is on a full-text index, which takes no condition.
    /// Emitting it anyway would either fail at deploy or create a different index than the one declared.
    /// </summary>
    private void CheckIndexConditions(List<SemanticDiagnostic> diagnostics)
    {
        foreach (var model in _models)
        {
            foreach (var entry in SectionIndexParser.Parse(model).Where(e => e.Where is not null))
            {
                var where = entry.Where!;
                var subject = $"'{model.Name}' @{(entry.IsUnique ? "unique" : "index")}({string.Join(", ", entry.Columns)}, where: \"{where}\")";
                string? why = null;
                if (entry.FullText)
                {
                    why = "전문(full-text) 인덱스는 조건을 받지 않는다 — fulltext 또는 where 중 하나를 뺀다";
                }
                else
                {
                    var outOfScope = new List<string>();
                    var result = PortableExpression.Translate(where, SqlDialect.SqlServer, c => c, condition: true,
                        outOfScope: name =>
                        {
                            var reason = StoredColumnProblem(model, name);
                            if (reason is not null) outOfScope.Add(reason);
                            return reason;
                        });
                    if (outOfScope.Count > 0)
                        why = string.Join("; ", outOfScope.Distinct());
                    else if (result.Sql is null)
                        why = $"이식 가능한 식(M3L 명세 §10.7)이 아니다({string.Join(", ", result.Unsupported)})";
                    else if (IndexConditions.Unindexable(where) is { } shape)
                        why = $"인덱스 조건은 «필드 비교 상수» 를 AND 로 이은 것이다 — {shape}";
                }
                if (why is null) continue;
                diagnostics.Add(new SemanticDiagnostic("MDD056", $"{subject}: {why}", model.Source.Loc));
            }
        }
    }

    // Why an index condition cannot name `name` — or null when it is a stored column of the model's table.
    private static string? StoredColumnProblem(ResolvedModel model, string name)
    {
        if (name.Contains('.') || name.StartsWith('$'))
            return $"'{name}' (an index condition reads its own table's fields, by name)";
        var field = model.Fields.FirstOrDefault(f => f.Name == name);
        if (field is null) return $"'{name}' is not a field of {model.Name}";
        if (field.Kind != FieldKind.Stored) return $"'{name}' is a derived field, not a stored column";
        return null;
    }

    /// <summary>
    /// <c>MDD034</c> (warning): a reference key declared <c>@searchable</c> whose read type has no
    /// navigation for it. The declaration lands on the navigation when there is one
    /// (<see cref="Generation.SearchableReferences"/>); without one it stays on the key, which is not
    /// text and matches no search term — and, being a declaration, still narrows the type's search to
    /// the declared properties. Search cannot follow that reference, and that is said here rather than
    /// discovered as an empty result.
    /// </summary>
    private void CheckSearchableReferences(List<SemanticDiagnostic> diagnostics)
    {
        var oneToOne = Generation.OneToOneRelationships.Describe(_models);
        var manyToOne = Generation.ManyToOneNavigations.Describe(_models, oneToOne);
        var known = _models.Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var model in _models)
        {
            var navigated = Generation.SearchableReferences.ReadNavigatedKeys(model.Name, oneToOne, manyToOne);
            foreach (var field in model.Fields)
            {
                if (field.Kind != FieldKind.Stored || !Generation.SearchableReferences.IsSearchableReference(field)) continue;
                // Not on the read type at all, or pointing outside the set (reported where references are checked).
                if (Generation.EntitySurface.IsFieldInternal(field) || Ast.FieldAttributes.Has(field, "pk")) continue;
                var target = Ast.FieldAttributes.FirstArg(field, "reference")!;
                if (!known.Contains(target) || navigated.Contains(field.Name)) continue;

                var why = Generation.ManyToOneNavigations.IsNavigableKey(model.Source, field)
                    ? "navigation 이 이름 충돌로 생성되지 않았다(MDD027)"
                    : "navigation 이름이 없다(MDD049)";
                diagnostics.Add(new SemanticDiagnostic(
                    "MDD034",
                    $"'{model.Name}.{field.Name}' @searchable @reference({target}): 읽기 타입에 이 키의 navigation 이 없다({why}) — " +
                    "$search 가 참조 대상의 텍스트를 따라가지 못한다. 선언은 키에 남지만 키는 텍스트가 아니라 어떤 낱말에도 매칭하지 않는다.",
                    field.Loc,
                    SemanticSeverity.Warning));
            }
        }
    }

    /// <summary>
    /// <c>MDD050</c>: a <c>### Relations</c> entry (or <c>@relation</c>) this generator cannot name a navigation from —
    /// a reverse entry without its key, or a declared name that is already a member. An entry that contradicts the
    /// model's <c>@reference</c> keys is the parser's error (<c>M3L-E010</c>) and stops the build before this runs.
    /// </summary>
    private void CheckRelationDeclarations(List<SemanticDiagnostic> diagnostics)
    {
        foreach (var model in _models)
        {
            foreach (var (entry, problem) in RelationDeclarations.Problems(model))
                diagnostics.Add(new SemanticDiagnostic(
                    "MDD050",
                    $"'{model.Name}' ### Relations '{entry.Raw}': {problem}.",
                    entry.Loc ?? model.Source.Loc));

            // A declared forward name that is a member already: the generated class would not compile.
            foreach (var field in model.Fields.Where(f => f.Kind == FieldKind.Stored))
            {
                if (RelationDeclarations.ForwardName(model.Source, field) is not { } name) continue;
                if (model.Fields.FirstOrDefault(f => NameCasing.ToPascalCase(f.Name) == name) is not { } clash) continue;
                diagnostics.Add(new SemanticDiagnostic(
                    "MDD050",
                    $"'{model.Name}.{field.Name}': ### Relations 가 navigation 이름으로 '{name}' 을 주었는데 필드 '{clash.Name}' 의 속성 이름과 같다 — 다른 이름을 준다.",
                    field.Loc));
            }
        }
    }

    /// <summary>
    /// <c>MDD049</c> (warning): a reference key whose navigation has no name, so none is generated — a key not named
    /// <c>xxx_id</c> (its own name is the key property's) and a self-referencing one-to-one (its reverse side would land
    /// on the type it starts from, with nothing to derive a name from). The generator does not invent a name; without
    /// the navigation, <c>$expand</c> cannot follow the key and EF cannot order the inserts of a parent and child saved
    /// together. <c>### Relations</c> supplies the name.
    /// </summary>
    private void CheckUnnamedNavigations(List<SemanticDiagnostic> diagnostics)
    {
        var known = _models.Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var model in _models)
        {
            var aspectKey = model.AspectBase is { } b ? AspectNaming.KeyFieldName(b) : null;
            foreach (var field in model.Fields.Where(f => f.Kind == FieldKind.Stored && f.Name != aspectKey))
            {
                if (Ast.FieldAttributes.FirstArg(field, "reference") is not { } target || !known.Contains(target)) continue;
                if (Generation.ManyToOneNavigations.NavigationName(model.Source, field) is null)
                {
                    diagnostics.Add(new SemanticDiagnostic(
                        "MDD049",
                        $"'{model.Name}.{field.Name}' @reference({target}): 키 이름이 '_id' 로 끝나지 않아 navigation 이름이 없다 — " +
                        "navigation 을 생성하지 않는다($expand 불가, EF 는 부모 · 자식을 함께 저장할 때 순서를 추론하지 못한다). " +
                        $"`### Relations` 에 `- >이름` 과 `- from: {field.Name}` 으로 이름을 준다.",
                        field.Loc,
                        SemanticSeverity.Warning));
                    continue;
                }
                var oneToOne = Ast.FieldAttributes.Has(field, "unique") || Ast.FieldAttributes.Has(field, "pk");
                if (oneToOne && target == model.Name
                    && RelationDeclarations.ReverseName(model.Source, model.Name, field.Name) is null)
                    diagnostics.Add(new SemanticDiagnostic(
                        "MDD049",
                        $"'{model.Name}.{field.Name}' @reference({target}) @unique: 자기참조 1:1 의 역방향에 이름이 없다 — 이 관계의 navigation 을 " +
                        "생성하지 않는다. `### Relations` 에 `- <이름` 과 `- target: " + model.Name + "." + field.Name + "` 으로 역방향 이름을 준다.",
                        field.Loc,
                        SemanticSeverity.Warning));
            }
        }
    }

    /// <summary>
    /// <c>MDD027</c> (warning): a reference key whose read-type navigation would take a name the read
    /// type already uses — a declared field (typically a lookup spelled like the key without
    /// <c>_id</c>) or a one-to-one navigation. The declared member keeps the name and the navigation is
    /// not generated, so <c>$expand</c> cannot follow that key; saying so is the difference between a
    /// missing navigation and a silently missing one.
    /// </summary>
    private void CheckManyToOneNavigationNames(List<SemanticDiagnostic> diagnostics)
    {
        var oneToOne = Generation.OneToOneRelationships.Describe(_models);
        foreach (var n in Generation.ManyToOneNavigations.Describe(_models, oneToOne))
        {
            if (n.CollidesWith is null) continue;
            var field = _models.First(m => m.Name == n.DependentModel).Fields.First(f => f.Name == n.ForeignKeyField);
            diagnostics.Add(new SemanticDiagnostic(
                "MDD027",
                $"'{n.DependentModel}.{n.ForeignKeyField}' @reference({n.TargetModel}): 읽기 타입 navigation '{n.Name}' 이 " +
                $"이미 있는 멤버({n.CollidesWith})와 이름이 같아 생성하지 않는다 — 이 키로는 $expand 할 수 없다. " +
                "그 멤버의 이름을 바꾸면 navigation 이 생긴다.",
                field.Loc,
                SemanticSeverity.Warning));
        }

        // The same rule for a declared reverse collection, on the side that declares it.
        var manyToOne = Generation.ManyToOneNavigations.Describe(_models, oneToOne);
        foreach (var c in Generation.ReverseCollections.Describe(_models, oneToOne, manyToOne))
        {
            if (c.CollidesWith is null) continue;
            var principal = _models.First(m => m.Name == c.PrincipalModel);
            var entry = RelationDeclarations.Of(principal.Source)
                .First(e => e is { Direction: "from" } && e.Target == c.DependentModel && e.Key == c.ForeignKeyField);
            diagnostics.Add(new SemanticDiagnostic(
                "MDD027",
                $"'{c.PrincipalModel}' ### Relations '{entry.Raw}': 읽기 타입 컬렉션 '{c.Name}' 이 이미 있는 멤버({c.CollidesWith})와 " +
                "이름이 같아 생성하지 않는다 — 이 관계로는 $expand 할 수 없다. 항목의 이름을 바꾸면 컬렉션이 생긴다.",
                entry.Loc ?? principal.Source.Loc,
                SemanticSeverity.Warning));
        }
    }

    private void CheckLookupPath(ResolvedModel model, FieldNode field, List<SemanticDiagnostic> diagnostics)
    {
        if (field.Kind != FieldKind.Lookup || field.Lookup is null) return;
        var path = field.Lookup.Path;
        if (string.IsNullOrWhiteSpace(path)) return;

        var walk = LookupPath.Walk(model, path, _models);
        var at = walk.FailedAt?.Name;
        var segment = walk.FailedSegment;
        // A failure past the first hop names the model it happened on — in a two-hop path the
        // second key is looked up on the model the first one references, not on this one.
        var where = walk.Hops.Count == 0 ? "동일 모델" : $"'{at}'";

        switch (walk.Failure)
        {
            case LookupPathFailure.Malformed:
                diagnostics.Add(new SemanticDiagnostic(
                    "MDD003",
                    $"'{model.Name}.{field.Name}' @lookup 경로 '{path}'가 'fk.column' 형태가 아닙니다.",
                    field.Loc));
                break;
            case LookupPathFailure.MissingFK:
                diagnostics.Add(new SemanticDiagnostic(
                    "MDD004",
                    $"'{model.Name}.{field.Name}' @lookup({path}): {where}에 FK 필드 '{segment}'가 존재하지 않습니다.",
                    field.Loc));
                break;
            case LookupPathFailure.NoReference:
                diagnostics.Add(new SemanticDiagnostic(
                    "MDD005",
                    $"'{model.Name}.{field.Name}' @lookup({path}): FK 필드 '{(walk.Hops.Count == 0 ? segment : $"{at}.{segment}")}'에 @reference(Target) 속성이 없습니다.",
                    field.Loc));
                break;
            case LookupPathFailure.MissingColumn:
                diagnostics.Add(new SemanticDiagnostic(
                    "MDD006",
                    $"'{model.Name}.{field.Name}' @lookup({path}): 대상 엔티티 '{at}'에 필드 '{segment}'가 존재하지 않습니다.",
                    field.Loc));
                break;
            // UnknownTarget: the reference itself is reported where references are checked.
        }

        // MDD048 — a lookup whose column is a list. The FullView would join the list column in under a field declared
        // as one value: on PostgreSQL a scalar property over an array column, on SQL Server JSON text read as the
        // element type. A list-valued lookup is not generated either (derived arrays are refused), so the pair is.
        if (walk.Failure == LookupPathFailure.None && walk.Column is { Array: true } column)
        {
            diagnostics.Add(new SemanticDiagnostic(
                "MDD048",
                $"'{model.Name}.{field.Name}' @lookup({path}): 대상 칸 '{walk.Target?.Name}.{column.Name}' 은 배열이다 — " +
                "lookup 은 값 하나를 읽고, 배열을 읽는 lookup 은 이 생성기가 아직 내지 않는다. 그 모델을 직접 읽거나(`$expand`) 값 하나인 칸을 가리키세요.",
                field.Loc));
        }
    }

    /// <summary>
    /// A row version that cannot do its job. <c>MDD025</c> (warning): marked <c>@internal</c>, it
    /// drops out of the read type — the surface the ETag is built from — so the set stops offering
    /// conditional writes at all. <c>MDD026</c>: a lookup reading another model's row version; the
    /// value identifies a version of that row and says nothing about this one, and on PostgreSQL the
    /// version is a system column a join cannot read under the field's name.
    /// </summary>
    private void CheckRowVersionUse(ResolvedModel model, FieldNode field, List<SemanticDiagnostic> diagnostics)
    {
        if (field.Kind == FieldKind.Stored && M3lPrimitives.IsRowVersion(field)
            && MddBooster.Core.Generation.EntitySurface.IsFieldInternal(field))
        {
            diagnostics.Add(new SemanticDiagnostic(
                "MDD025",
                $"'{model.Name}.{field.Name}': @internal 행 버전(rowversion)은 읽기 타입에서 빠져 이 셋이 ETag 를 내지 않는다 — " +
                "If-Match 조건부 쓰기가 사라진다. 행 버전을 노출하거나, 동시성 검사를 원치 않으면 필드를 지우세요.",
                field.Loc,
                SemanticSeverity.Warning));
        }

        if (field.Kind == FieldKind.Lookup
            && LookupTarget.Resolve(model, field, _models) is { } target
            && M3lPrimitives.IsRowVersion(target))
        {
            var owner = LookupPath.Walk(model, field.Lookup!.Path, _models).Target?.Name ?? "?";
            diagnostics.Add(new SemanticDiagnostic(
                "MDD026",
                $"'{model.Name}.{field.Name}' @lookup({field.Lookup.Path}): '{owner}.{target.Name}' 는 그 행의 버전(rowversion)이다 — " +
                "다른 행이 읽어 쓸 값이 아니다(PostgreSQL 에서는 조인으로 읽을 열도 없다). 그 행의 동시성은 그 행의 ETag 로 다루세요.",
                field.Loc));
        }
    }

    /// <summary>
    /// A field <c>@system</c> that says nothing, or says the opposite of another declaration. <c>MDD039</c> (warning): on a
    /// field no caller could write anyway — a lookup, a rollup, a computed value, a row version — so the declaration
    /// changes nothing and the author's intent (someone's code writes this) has no column to land on. <c>MDD040</c>:
    /// together with <c>@immutable</c>, which says a caller supplies the value once; the two answer «who supplies it»
    /// differently, and the generator would otherwise pick one without saying so.
    /// </summary>
    private static void CheckSystemDeclaration(ResolvedModel model, FieldNode field, List<SemanticDiagnostic> diagnostics)
    {
        if (!Generation.FieldAuthorship.IsDeclaredSystem(field)) return;

        var noCallerWrites = field.Kind != FieldKind.Stored
            ? $"{field.Kind.ToString().ToLowerInvariant()} 칸은 저장되지 않는다"
            : M3lPrimitives.IsRowVersion(field) ? "행 버전(rowversion)은 엔진이 쓴다"
            : M3lPrimitives.IsWriteSequence(field) ? "쓰기 순번(writesequence)은 엔진이 쓴다" : null;
        if (noCallerWrites is not null)
        {
            diagnostics.Add(new SemanticDiagnostic(
                "MDD039",
                $"'{model.Name}.{field.Name}': @system 은 아무것도 바꾸지 않는다 — {noCallerWrites}. 호출자가 쓸 수 없는 칸이라 쓰기 제외가 " +
                "이미 성립한다. 애플리케이션 코드가 쓰는 값이면 그 값을 담을 저장 칸에 @system 을 두세요.",
                field.Loc,
                SemanticSeverity.Warning));
        }

        if (Ast.FieldAttributes.Has(field, "immutable"))
        {
            diagnostics.Add(new SemanticDiagnostic(
                "MDD040",
                $"'{model.Name}.{field.Name}': @system 과 @immutable 이 함께 있다 — @system 은 «애플리케이션 코드만 쓴다», @immutable 은 " +
                "«호출자가 생성 때 한 번 준다»로 누가 값을 대는지를 다르게 말한다. 하나만 두세요.",
                field.Loc));
        }
    }

    private void CheckRollupTarget(ResolvedModel model, FieldNode field, List<SemanticDiagnostic> diagnostics)
    {
        if (field.Kind != FieldKind.Rollup || field.Rollup is null) return;
        var target = field.Rollup.Target;
        var fk = field.Rollup.Fk;
        if (string.IsNullOrEmpty(target))
        {
            diagnostics.Add(new SemanticDiagnostic(
                "MDD007",
                $"'{model.Name}.{field.Name}' @rollup에 Target이 없습니다.",
                field.Loc));
            return;
        }
        if (!_modelNames.Contains(target))
        {
            diagnostics.Add(new SemanticDiagnostic(
                "MDD008",
                $"'{model.Name}.{field.Name}' @rollup({target}.{fk}): 대상 엔티티 '{target}'가 존재하지 않습니다.",
                field.Loc));
            return;
        }
        if (!string.IsNullOrEmpty(fk))
        {
            var targetModel = _models.First(m => m.Name == target);
            if (!targetModel.Fields.Any(f => f.Name == fk))
            {
                diagnostics.Add(new SemanticDiagnostic(
                    "MDD009",
                    $"'{model.Name}.{field.Name}' @rollup({target}.{fk}): 대상 엔티티에 FK 필드 '{fk}'가 존재하지 않습니다.",
                    field.Loc));
            }
        }

        // MDD048 — an aggregate over a list column (`sum(tags)`): SUM/MIN/MAX/AVG over JSON text or an array is
        // not the aggregate of its elements, and neither engine reads it as one. Counting rows needs no column.
        var aggregated = field.Rollup.Field;
        if (!string.IsNullOrEmpty(aggregated)
            && _models.FirstOrDefault(m => m.Name == target)?.Fields.FirstOrDefault(f => f.Name == aggregated) is { Array: true })
        {
            diagnostics.Add(new SemanticDiagnostic(
                "MDD048",
                $"'{model.Name}.{field.Name}' @rollup({target}.{fk}, {field.Rollup.Aggregate}({aggregated})): '{target}.{aggregated}' 은 배열이다 — " +
                "배열 칸의 집계는 원소의 집계가 아니라서 이 생성기가 내지 않는다. 행을 세거나(`count`) 원소를 별도 모델로 나누세요.",
                field.Loc));
        }
    }

    private void CheckBinding(ResolvedModel model, FieldNode field, List<SemanticDiagnostic> diagnostics)
    {
        if (field.Binding is null) return;

        var b = field.Binding;
        if (!_modelNames.Contains(b.Entity))
        {
            diagnostics.Add(new SemanticDiagnostic(
                "MDD010",
                $"'{model.Name}.{field.Name}' # {b.Entity}.{b.Column}: 대상 엔티티 '{b.Entity}'가 존재하지 않습니다.",
                field.Loc));
            return;
        }

        var targetModel = _models.First(m => m.Name == b.Entity);
        // Entity name: case-sensitive (m3l entity names are always PascalCase, stored as-is).
        // Column name: case-insensitive (binding syntax uses PascalCase "Key" but m3l AST stores snake_case "key").
        if (!targetModel.Fields.Any(f =>
                string.Equals(f.Name, b.Column, StringComparison.OrdinalIgnoreCase) &&
                f.Kind == FieldKind.Stored))
        {
            diagnostics.Add(new SemanticDiagnostic(
                "MDD011",
                $"'{model.Name}.{field.Name}' # {b.Entity}.{b.Column}: 대상 엔티티에 저장 필드 '{b.Column}'가 없습니다.",
                field.Loc));
        }
    }

    private void CheckFieldType(ResolvedModel model, FieldNode field, List<SemanticDiagnostic> diagnostics)
    {
        var type = field.Type;
        if (string.IsNullOrWhiteSpace(type)) return;

        // MDD048 — a shape the language defines and no target generates. An array is generated for the elements
        // M3lPrimitives.ArrayElementTypes names; every other array is refused here, by the exact combination, because
        // before arrays were generated at all one reached every target as its element type with nothing said.
        if (field.Array)
        {
            if (UnsupportedArrayParts(model, field) is { Count: > 0 } parts)
                diagnostics.Add(UnsupportedArray(model, field, parts));
            return;
        }
        if (SpecShapes.Contains(type))
        {
            diagnostics.Add(UnsupportedShape(model, field, type switch
            {
                "enum" => "필드 안에 값을 적는 인라인 `enum`",
                "map" => "`map<K, V>`",
                _ => "하위 필드를 갖는 `object`",
            }));
            return;
        }

        if (M3lPrimitives.Contains(type)) return;
        if (_enumNames.Contains(type)) return;
        // Some derived fields (lookup/rollup) may carry the source model's
        // type name — that's still a valid enum/primitive match above, so
        // anything reaching here is unresolved.
        if (field.Kind is FieldKind.Lookup or FieldKind.Rollup or FieldKind.Computed)
        {
            // Derived fields use primitive types in practice (string, integer, decimal);
            // a foreign model name would be an unusual pattern we don't currently support.
            if (_modelNames.Contains(type)) return;
        }

        diagnostics.Add(new SemanticDiagnostic(
            "MDD001",
            $"'{model.Name}.{field.Name}' 필드의 타입 '{type}'을 해석할 수 없습니다. primitive/enum/model 중 어느 것과도 매칭되지 않습니다.",
            field.Loc));
    }

    /// <summary>Field types the specification defines as shapes rather than names — the parser carries their parts.</summary>
    private static readonly HashSet<string> SpecShapes = new(StringComparer.Ordinal) { "enum", "map", "object" };

    private static SemanticDiagnostic UnsupportedShape(ResolvedModel model, FieldNode field, string shape) => new(
        "MDD048",
        $"'{model.Name}.{field.Name}': {shape} 은 명세가 정의하는 형이지만 이 생성기는 아직 생성하지 않는다 — " +
        "그대로 두면 어느 타깃도 그 모양을 낼 수 없다. 별도 모델과 `@reference` 로 나누거나(`object`), " +
        "최상위 `::enum` 으로 옮기거나(인라인 enum), 직렬화한 문자열 칸(`text`)으로 둔다.",
        field.Loc);

    /// <summary>
    /// What keeps an array field from being generated — each part names the combination and what to write instead. Empty
    /// when the array is generated: an element from <see cref="M3lPrimitives.ArrayElementTypes"/> without a bound of its
    /// own, on a stored field that carries none of the attributes whose meaning on a list is not decided.
    /// </summary>
    /// <remarks>
    /// Every part is collected rather than the first one, so a field with two problems is fixed in one pass, and the
    /// field still gets exactly one <c>MDD048</c>.
    /// </remarks>
    private List<string> UnsupportedArrayParts(ResolvedModel model, FieldNode field)
    {
        var type = field.Type!;
        var parts = new List<string>();
        var parameters = Ast.FieldAttributes.TypeParams(field);

        if (_enumNames.Contains(type))
        {
            // A list of enum members is generated: each element is stored by its wire name, as a single enum is.
        }
        else if (M3lPrimitives.ImplicitMaxLengthOf(type) is not null)
        {
            parts.Add($"원소가 의미 형 `{type}` 이다 — 그 형의 목록은 아직 생성하지 않는다. 길이를 적은 `string(n)[]` 으로 두거나 " +
                      "별도 모델과 `@reference` 로 나눈다");
        }
        else if (!M3lPrimitives.ArrayElementTypes.Contains(type)
                 || (type is not ("decimal" or "string") && parameters is { Count: > 0 }))
        {
            parts.Add($"원소 형 `{ElementSpelling(type, parameters)}` 은 배열 원소로 생성하지 않는다 — 받는 원소: " +
                      "`string` · `string(n)` · `text` · `integer` · `long` · `short` · `boolean` · `decimal(p,s)` · `float` · " +
                      "`double` · `identifier` · `date` · `timestamp`");
        }

        if (field.Kind != FieldKind.Stored)
            parts.Add("파생 필드(lookup · rollup · computed)다 — 파생 값은 목록으로 내지 않는다. 원소 형 하나로 선언한다");
        if (Ast.FieldAttributes.Has(field, "reference"))
            parts.Add("`@reference` 와 함께 쓴다 — 키의 목록은 외래 키가 될 수 없다. 두 모델을 잇는 연결 모델로 나눈다");

        var keyed = new[] { "pk", "unique", "index" }.Where(a => Ast.FieldAttributes.Has(field, a)).ToList();
        if (SectionIndexParser.Parse(model).Any(e => e.Columns.Contains(field.Name, StringComparer.Ordinal)))
            keyed.Add("### Indexes");
        if (keyed.Count > 0)
            parts.Add($"{string.Join(" · ", keyed.Select(k => k.StartsWith('#') ? $"`{k}` 항목" : $"`@{k}`"))} 이(가) 이 칸을 키로 쓴다 — " +
                      "목록 칸의 키·인덱스는 뜻이 정해지지 않았다(SQL Server 는 그 칸에 인덱스를 걸 수도 없다). 지운다");

        if (Ast.FieldAttributes.Has(field, "searchable"))
            parts.Add("`@searchable` 이다 — 목록의 자유 검색은 뜻이 정해지지 않았다. 지운다");
        if (Ast.FieldAttributes.Has(field, "min") || Ast.FieldAttributes.Has(field, "max"))
            parts.Add("`@min` · `@max` 가 있다 — 원소의 범위인지 목록의 개수인지 정해지지 않았다. 지운다");
        if (!string.IsNullOrEmpty(Ast.FieldAttributes.EffectiveDefault(field)))
            parts.Add("기본값이 있다 — 목록의 기본값 표기는 정해지지 않았다. 지우면 nullable 이 아닌 목록은 빈 목록으로 시작한다");

        return parts;
    }

    private static string ElementSpelling(string type, IReadOnlyList<string>? parameters) =>
        parameters is { Count: > 0 } ? $"{type}({string.Join(",", parameters)})" : type;

    private static SemanticDiagnostic UnsupportedArray(ResolvedModel model, FieldNode field, IReadOnlyList<string> parts)
    {
        var spelled = ElementSpelling(field.Type!, Ast.FieldAttributes.TypeParams(field))
            + (field.ArrayItemNullable ? "?" : "") + "[]" + (field.Nullable ? "?" : "");
        return new SemanticDiagnostic(
            "MDD048",
            $"'{model.Name}.{field.Name}': 배열 `{spelled}` 의 이 조합은 아직 생성하지 않는다 — {string.Join("; ", parts)}.",
            field.Loc);
    }

    /// <summary>
    /// <c>MDD023</c> — <c>@reference(X)?</c> (SET NULL) on a key that cannot hold NULL. The
    /// database refuses the constraint (SQL Server: at creation; PostgreSQL: on the first delete),
    /// so the build stops here instead (M3L §8.4.1: SET NULL "requires nullable field").
    /// </summary>
    private static void CheckSetNullOnRequiredKey(ResolvedModel model, FieldNode field, List<SemanticDiagnostic> diagnostics)
    {
        // MDD046 — an on_delete the rule cannot read, or one that contradicts the symbol.
        if (OnDeleteRule.Problem(model, field) is { } problem)
        {
            diagnostics.Add(new SemanticDiagnostic("MDD046", $"'{model.Name}.{field.Name}': {problem}", field.Loc));
            return;
        }
        if (field.Nullable || OnDeleteRule.For(model, field) != ReferentialAction.SetNull) return;
        diagnostics.Add(new SemanticDiagnostic(
            "MDD023",
            $"'{model.Name}.{field.Name}' 의 SET NULL(@reference(…)? 또는 on_delete: set_null)은 삭제 시 NULL 로 두라는 뜻인데 이 키는 NULL 을 허용하지 않습니다. " +
            "필드를 nullable(`identifier?`)로 하거나 다른 동작(`!` NO ACTION · `!!` RESTRICT)을 쓰십시오.",
            field.Loc));
    }

    /// <summary>
    /// <c>MDD060</c> (error): an <c>@fk(Model.field)</c> that names something other than the target's primary key — another
    /// column, a column it does not have, or a model other than the field's own <c>@reference</c>. Every output joins a key
    /// to the target's primary key, so such a key would be generated against a column the model did not name.
    /// </summary>
    private void CheckForeignKeyColumn(ResolvedModel model, FieldNode field, List<SemanticDiagnostic> diagnostics)
    {
        if (Ast.FieldAttributes.FirstArg(field, "fk") is not { Length: > 0 } written) return;
        if (Ast.FieldAttributes.FirstArg(field, "reference") is not { } target) return;
        if (_models.FirstOrDefault(m => m.Name == target) is not { } principal) return; // MDD002 · MDD012 report the target

        var dot = written.LastIndexOf('.');
        var named = dot > 0 ? written[..dot] : written;
        var column = dot > 0 ? written[(dot + 1)..] : null;
        var sameModel = named[(named.LastIndexOf('.') + 1)..] == target
                        || (field.ReferenceQualifiedName is { } resolved && resolved[(resolved.LastIndexOf('.') + 1)..] == target
                            && field.Attributes.FindIndex(a => a.Name == "fk") < field.Attributes.FindIndex(a => a.Name == "reference"));
        var key = principal.Fields.FirstOrDefault(f => Ast.FieldAttributes.Has(f, "pk"))?.Name;
        if (sameModel && column is not null && column == key) return;

        diagnostics.Add(new SemanticDiagnostic(
            "MDD060",
            $"'{model.Name}.{field.Name}' 필드의 @fk({written}) 는 생성할 수 없습니다 — 이 생성기의 외래 키는 대상 모델의 기본키를 가리킵니다. " +
            $"@fk({target}.{key}) 또는 @reference({target}) 로 적으십시오.",
            field.Loc));
    }

    private void CheckReferenceTarget(ResolvedModel model, FieldNode field, List<SemanticDiagnostic> diagnostics)
    {
        var refAttr = Ast.FieldAttributes.Find(field, "reference");
        if (refAttr?.Args is null || refAttr.Args.Count == 0) return;

        var target = refAttr.Args[0].ValueKind == System.Text.Json.JsonValueKind.String
            ? refAttr.Args[0].GetString()
            : refAttr.Args[0].GetRawText();

        if (string.IsNullOrEmpty(target)) return;
        if (_modelNames.Contains(target)) return;

        // A model name never contains a colon, so a target that does is naming a
        // scheme (M3L §5.2, external://…) — specified by the language, not read by
        // this generator. Reporting that as a missing entity sends the reader
        // hunting for a typo in a name that was never meant to be one.
        var colon = target.IndexOf(':');
        if (colon > 0)
        {
            var scheme = target[..colon];
            diagnostics.Add(new SemanticDiagnostic(
                "MDD012",
                $"'{model.Name}.{field.Name}' 필드의 @reference 대상이 '{scheme}' 스킴을 사용합니다. " +
                "이 생성기는 스킴이 붙은 참조를 해석하지 않습니다 — 대상은 이 빌드가 로드한 모델 이름이어야 합니다. " +
                "이 빌드가 소유하지 않은 테이블을 가리키려면 @reference 없이 컬럼만 선언하십시오(외래 키·내비게이션은 생성되지 않습니다).",
                field.Loc));
            return;
        }

        diagnostics.Add(new SemanticDiagnostic(
            "MDD002",
            $"'{model.Name}.{field.Name}' 필드의 @reference({target}) 대상 엔티티가 존재하지 않습니다.",
            field.Loc));
    }

    /// <summary>
    /// MDD018 — 오타 의심 속성 경고. 스펙 §10.8은 카탈로그 밖 속성을 custom으로
    /// 허용하므로, 알려진 어휘(<see cref="Ast.FieldAttributes.KnownNames"/>)와
    /// 편집거리 ≤2로 가까운 이름만 Warning으로 보고한다 (합법 custom은 침묵).
    /// </summary>
    private static void CheckAttributeTypos(ResolvedModel model, FieldNode field, List<SemanticDiagnostic> diagnostics)
    {
        foreach (var attr in field.Attributes)
        {
            var name = attr.Name;
            if (string.IsNullOrEmpty(name) || Ast.FieldAttributes.KnownNames.Contains(name)) continue;

            var suggestion = Naming.EditDistance.Nearest(name, Ast.FieldAttributes.KnownNames, maxDistance: 2);
            if (suggestion is null) continue;

            diagnostics.Add(new SemanticDiagnostic(
                "MDD018",
                $"'{model.Name}.{field.Name}'의 속성 '@{name}'은 알려진 속성이 아닙니다 — '@{suggestion}'의 오타일 수 있습니다. " +
                "(의도한 custom 속성이라면 무시해도 됩니다)",
                field.Loc,
                SemanticSeverity.Warning));
        }
    }
}

public enum SemanticSeverity
{
    Warning,
    Error,
}

public sealed record SemanticDiagnostic(
    string Code,
    string Message,
    SourceLocation? Location,
    SemanticSeverity Severity = SemanticSeverity.Error)
{
    public string Format()
    {
        var loc = Location is null
            ? string.Empty
            : $" {Location.File}:{Location.Line}:{Location.Col}";
        return $"[{Code}]{loc} {Message}";
    }
}
