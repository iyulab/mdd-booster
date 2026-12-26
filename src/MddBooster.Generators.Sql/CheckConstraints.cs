using MddBooster.Core.Generation;
using MddBooster.Core.Naming;
using MddBooster.Core.Semantic;

namespace MddBooster.Generators.Sql;

/// <summary>
/// The rules a model states with <c>@check</c>, <c>@min</c> and <c>@max</c> (<see cref="CheckRules"/>) as CHECK constraints of its
/// table. Written whatever the target's options say: unlike an enum's list of values, which the model declares for other
/// reasons too, they say nothing but which rows are right.
/// </summary>
internal static class CheckConstraints
{
    /// <summary>The constraints of <paramref name="model"/>, in the order the rules are written.</summary>
    /// <param name="table">The table's name as the dialect writes it — what a derived constraint name starts with.</param>
    internal static IEnumerable<(string Name, string Condition)> Of(ResolvedModel model, SqlDialect dialect, string table)
    {
        foreach (var rule in CheckRules.Of(model))
        {
            var result = rule.Problem is null ? Translate(rule, model, dialect) : null;
            yield return (NameOf(rule, dialect, table), result?.Sql ?? throw new InvalidOperationException(
                $"A check that cannot be a constraint reached the renderer ({rule.Subject} — MDD061, refused before rendering)."));
        }
    }

    /// <summary>
    /// Why <paramref name="rule"/> cannot be a constraint in <paramref name="dialect"/> (<c>MDD061</c>), or <see langword="null"/>.
    /// </summary>
    internal static string? Refusal(CheckRule rule, ResolvedModel model, SqlDialect dialect)
        => rule.Problem ?? (Translate(rule, model, dialect) is { Sql: null } result ? string.Join(", ", result.Unsupported) : null);

    private static string NameOf(CheckRule rule, SqlDialect dialect, string table) => rule.Name ?? (dialect == SqlDialect.PostgreSql
        ? GeneratedObjectNames.For(true, GeneratedObjectNames.Kind.Check, table, rule.Columns)
        : GeneratedObjectNames.For(false, GeneratedObjectNames.Kind.Check, table, rule.Columns.Select(NameCasing.ToPascalCase)));

    private static PortableExpression.Result Translate(CheckRule rule, ResolvedModel model, SqlDialect dialect)
    {
        var scope = ExpressionScopes.TableRow(model);
        return PortableExpression.TranslateCheck(rule.Expression!, dialect,
            dialect == SqlDialect.SqlServer ? SqlServerExpressions.OwnColumn : column => column,
            fieldType: name => scope(name).Field?.Type,
            outOfScope: name => scope(name).Error);
    }
}
