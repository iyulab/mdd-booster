using M3L.Native;
using MddBooster.Core.Ast;

namespace MddBooster.Core.Semantic;

/// <summary>
/// One rule a model states about its rows — <c>@check("…")</c> on a field or on the model (M3L §10.8.1) — which the
/// SQL targets write as a CHECK constraint of the table. The bounds of a numeric field (<c>@min</c>, <c>@max</c>) are one too.
/// </summary>
/// <param name="Expression">The condition as written, or <see langword="null"/> when the attribute gives none.</param>
/// <param name="Name">The constraint's name (<c>name: "…"</c>), or <see langword="null"/> to have it derived.</param>
/// <param name="Columns">
/// The fields a derived name is made of, as an index's is: the field the rule is written on, or — for a rule written on
/// the model — the fields it reads, in the order it reads them.
/// </param>
/// <param name="Problem">Why the attribute's arguments cannot be read, or <see langword="null"/>.</param>
/// <param name="Subject">Where the rule is written, for a message.</param>
/// <param name="Loc">Where that is in the source.</param>
public sealed record CheckRule(
    string? Expression, string? Name, IReadOnlyList<string> Columns, string? Problem, string Subject, SourceLocation? Loc)
{
    /// <summary>What states the rule, as the author wrote it — for a message.</summary>
    public string Attribute { get; init; } = CheckAttribute;

    /// <summary>Whether the author can name the constraint where the rule is written: <c>@min</c> and <c>@max</c> take a number and nothing else.</summary>
    public bool TakesName => Attribute == CheckAttribute;

    private const string CheckAttribute = "@check";
}

/// <summary>Reads the rules of a model, in the order they are written: the fields' first (each one's bounds before its <c>@check</c>s), then the model's.</summary>
public static class CheckRules
{
    public static IReadOnlyList<CheckRule> Of(ResolvedModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var rules = new List<CheckRule>();
        foreach (var field in model.Fields)
        {
            var subject = $"'{model.Name}.{field.Name}'";
            if (field.Kind == FieldKind.Stored && FieldAttributes.Bounds(field) is var (min, max)) rules.Add(OfBounds(field, min, max, subject));
            foreach (var attribute in field.Attributes.Where(IsCheck)) rules.Add(Read(attribute, field.Name, subject, field.Loc));
        }
        rules.AddRange(OfHeader(model));
        return rules;
    }

    /// <summary>The rules written on the model itself, which — unlike a field's — a model that inherits it does not take.</summary>
    public static IEnumerable<CheckRule> OfHeader(ResolvedModel model) =>
        (model.Source.Attributes ?? []).Where(IsCheck).Select(a => Read(a, null, $"'{model.Name}'", model.Source.Loc));

    /// <summary>
    /// One constraint for both bounds. Its derived name says «range», so that it leaves the field's own name to a <c>@check</c>
    /// written beside it.
    /// </summary>
    private static CheckRule OfBounds(FieldNode field, double? min, double? max, string subject)
    {
        var parts = new List<string>();
        if (min is { } low) parts.Add($"{field.Name} >= {Literal(low)}");
        if (max is { } high) parts.Add($"{field.Name} <= {Literal(high)}");
        return new CheckRule(string.Join(" AND ", parts), null, [field.Name, "range"], null, subject, field.Loc)
        {
            Attribute = string.Join(" · ", new[] { min is null ? null : "@min", max is null ? null : "@max" }.OfType<string>()),
        };

        // Plain digits: an expression has no exponent form.
        static string Literal(double value) => value.ToString("0.#################", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static bool IsCheck(FieldAttribute attribute) => attribute.Name.Equals("check", StringComparison.OrdinalIgnoreCase);

    private static CheckRule Read(FieldAttribute attribute, string? field, string subject, SourceLocation? loc)
    {
        string? expression = null, name = null, problem = null;
        foreach (var argument in FieldAttributes.StringArgs(attribute.Args) ?? [])
        {
            if (NameOf(argument) is { } given) name = given;
            else if (expression is null) expression = argument.Trim();
            else problem ??= $"'{argument.Trim()}' 은(는) 식도 name: 도 아니다 — 식은 하나의 따옴표 안에 적는다(@check(\"…\", name: \"…\"))";
        }
        if (string.IsNullOrEmpty(expression)) problem ??= "식이 없다 — @check(\"…\")";
        IReadOnlyList<string> columns = field is not null ? [field]
            : expression is null ? [] : PortableExpression.FieldNames(expression);
        return new CheckRule(expression, name, columns, problem, subject, loc);
    }

    // The parser hands a named argument over as it is written: `name: "qty_positive"`.
    private static string? NameOf(string argument)
    {
        var text = argument.TrimStart();
        if (!text.StartsWith("name", StringComparison.Ordinal)) return null;
        var rest = text["name".Length..].TrimStart();
        return rest.StartsWith(':') ? rest[1..].Trim().Trim('"', '\'') : null;
    }
}
