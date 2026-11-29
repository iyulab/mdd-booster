using M3L.Native;
using MddBooster.Core.Naming;
using MddBooster.Generators.Sql.Postgres;

namespace MddBooster.Generators.Sql;

/// <summary>
/// A computed field the model asks to be stored (<c>@computed(…) @persisted</c>, M3L §4.4) as a column of its table:
/// the database computes it from the row and keeps it, on every write — so it always holds what reading the expression
/// would give, which is the promise a view column made. The views read it like any other column of the table.
/// <para>
/// The column is <c>NOT NULL</c> when the field is declared without <c>?</c>, as a stored field's column is: a row whose
/// expression gives no value is refused when it is written, rather than kept as a value the model says cannot occur. A
/// field declared with <c>?</c> carries no nullability, and the database infers one. What the expression may contain is
/// checked before anything is written (<c>MDD058</c>, <see cref="ExpressionRefusals"/>).
/// </para>
/// <para>
/// SQL Server keeps the definition in its own spelling and infers the column's nullability, and a schema compare that
/// reads the definition (an SSDT publish) sees any difference as a change and re-creates the column on every deployment.
/// The text is therefore written the way the database keeps it — <c>CONVERT</c>, <c>DATEPART</c>
/// (<see cref="SqlServerExpressions.RenderValue"/>) — and a declared nullability is written out. A text field declared
/// with <c>?</c> whose expression can never be null (<c>concat</c>, a <c>CASE</c> of literals) is the case left over:
/// the database infers <c>NOT NULL</c>, the declaration says nullable, and such a compare re-creates it.
/// </para>
/// </summary>
internal static class StoredComputedColumns
{
    /// <summary><c>[Col] AS (&lt;expression&gt;) PERSISTED [NOT NULL]</c>.</summary>
    internal static string SqlServer(FieldNode field)
    {
        var selected = Select(field, SqlDialect.SqlServer);
        return $"[{NameCasing.ToPascalCase(field.Name)}] AS ({SqlServerExpressions.RenderValue(selected, SqlServerExpressions.OwnColumn, field)}) PERSISTED{NotNull(field)}";
    }

    /// <summary><c>col &lt;type&gt; GENERATED ALWAYS AS (&lt;expression&gt;) STORED [NOT NULL]</c>.</summary>
    internal static string Postgres(FieldNode field, ResolvedModel model, string postgresType)
    {
        var selected = Select(field, SqlDialect.PostgreSql);
        var scope = ExpressionScopes.ModelComputed(model, field);
        var value = PostgresExpressions.RenderValue(selected, column => column, field,
            fieldType: name => scope(name).Field?.Type, stored: true);
        return $"{field.Name} {postgresType} GENERATED ALWAYS AS ({value}) STORED{NotNull(field)}";
    }

    private static string NotNull(FieldNode field) => field.Nullable ? string.Empty : " NOT NULL";

    private static SelectedExpression Select(FieldNode field, SqlDialect dialect)
        => ExpressionSelection.Select(field.Computed, dialect)
           ?? throw new InvalidOperationException(
               $"Stored computed field '{field.Name}' has no expression for {dialect} (MDD036 — refused before rendering).");
}
