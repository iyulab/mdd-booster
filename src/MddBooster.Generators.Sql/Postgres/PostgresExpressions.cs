using M3L.Native;
using MddBooster.Core.Ast;
using MddBooster.Core.Semantic;

namespace MddBooster.Generators.Sql.Postgres;

/// <summary>
/// How an M3L expression reaches PostgreSQL: the one declared for <c>postgresql</c> as written, the portable one translated
/// (M3L §10.7). What the dialect cannot have stops the build before this is asked (<see cref="ExpressionRefusals"/>).
/// </summary>
internal static class PostgresExpressions
{
    /// <summary>
    /// The PostgreSQL text for <paramref name="selected"/>. Callers render only after
    /// <see cref="ExpressionRefusals.Violations"/> came back empty, so an untranslatable portable expression here is a
    /// programming error, not a model one.
    /// </summary>
    /// <param name="fieldType">The M3L type of a field a reference names — what a stored column's text joins need.</param>
    /// <param name="stored">The expression defines a stored column (<see cref="PortableExpression.Translate"/>).</param>
    internal static string Render(SelectedExpression selected, Func<string, string> column,
        Func<string, string?>? fieldType = null, bool stored = false)
    {
        if (selected.IsRaw) return selected.Text;
        var result = PortableExpression.Translate(selected.Text, SqlDialect.PostgreSql, column, fieldType: fieldType, stored: stored);
        return result.Sql ?? throw new InvalidOperationException(
            $"Untranslatable expression reached the PostgreSQL renderer: {selected.Text}");
    }

    /// <summary>
    /// The PostgreSQL text for <paramref name="selected"/> as the value of <paramref name="field"/>: a portable expression
    /// is cast to the type the field declares (<see cref="ComputedValues"/>). A platform expression is the author's, as
    /// written.
    /// </summary>
    internal static string RenderValue(SelectedExpression selected, Func<string, string> column, FieldNode field,
        Func<string, string?>? fieldType = null, bool stored = false)
    {
        var sql = Render(selected, column, fieldType, stored);
        if (selected.IsRaw || !ComputedValues.IsCast(field)) return sql;
        var type = PostgresTypeMapper.Map(field.Type!, FieldAttributes.StringArgs(field.Params));
        // PostgreSQL's cast to an integer rounds; SQL Server's truncates toward zero — truncate first, so both agree.
        return ComputedValues.IsIntegral(field)
            ? $"CAST(trunc(({sql})::numeric) AS {type})"
            : $"CAST({sql} AS {type})";
    }
}
