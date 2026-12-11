namespace MddBooster.Core.Types;

/// <summary>
/// Canonical list of M3L primitive type names shared across every generator.
/// Adding a new primitive requires touching this list once and then teaching
/// each generator's type mapper how to render it.
/// </summary>
/// <remarks>
/// Keep this in lock-step with <c>SqlTypeMapper.Map</c> in
/// <c>MddBooster.Generators.Sql</c> and <c>CSharpTypeMapper.Map</c> in
/// <c>MddBooster.Generators.Model</c>. Any primitive present in those mappers
/// but missing here will be mis-classified as an unknown type (enum/model
/// reference) by the semantic analyzer.
/// </remarks>
public static class M3lPrimitives
{
    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        "identifier",
        "boolean",
        "integer", "long", "short", "byte",
        "float", "double", "decimal",
        "string", "text",
        "date", "time", "timestamp", "datetime",
        "phone", "email", "url",
        "json", "binary",
        "rowversion", "writesequence",
    };

    /// <summary>
    /// The row version the database engine maintains (specification §10.4.1) — the one primitive
    /// whose storage differs by dialect: a <c>rowversion</c> column on SQL Server, the <c>xmin</c>
    /// system column on PostgreSQL (no column of its own).
    /// </summary>
    public const string RowVersion = "rowversion";

    /// <summary>Whether <paramref name="field"/> is the model's row version.</summary>
    public static bool IsRowVersion(M3L.Native.FieldNode field) =>
        string.Equals(field.Type, RowVersion, StringComparison.Ordinal);

    /// <summary>
    /// The position of the transaction that wrote the row, assigned by the database engine and ordered
    /// (specification §10.4.1) — for append-only rows a reader reads on from. A real column on both
    /// dialects: SQL Server's <c>rowversion</c>, PostgreSQL's <c>xid8</c> defaulting to the writing
    /// transaction's id.
    /// </summary>
    public const string WriteSequence = "writesequence";

    /// <summary>Whether <paramref name="field"/> is the model's write sequence.</summary>
    public static bool IsWriteSequence(M3L.Native.FieldNode field) =>
        string.Equals(field.Type, WriteSequence, StringComparison.Ordinal);

    public static bool Contains(string? typeName) =>
        typeName is not null && All.Contains(typeName);

    /// <summary>
    /// The element types an array field (<c>T[]</c>, specification §2.4.3) is generated for. <c>string</c> only without a
    /// length and <c>decimal</c> with its digits — the analyzer checks the parameters, this set names the types.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The set is the elements both dialects can store with the same meaning: SQL Server keeps the list as JSON text, where
    /// nothing below the column can be constrained, and PostgreSQL keeps a native array of the element's own type. A bound
    /// on the element is kept per element where a single value keeps it: <c>string(n)</c> and <c>decimal(p,s)</c> by the
    /// runtime's element attributes, an enum's members (accepted beside this set — an enum is no primitive) by the
    /// runtime's wire-name conversion. The semantic types with an implicit length (<c>email</c>, <c>phone</c>,
    /// <c>url</c>) stay refused.
    /// </para>
    /// <para>
    /// <c>byte</c>, <c>time</c> and <c>datetime</c> are left out on purpose rather than by omission: each maps to a
    /// different type per dialect or per target (<c>byte</c> is widened on PostgreSQL), and a list of them has not been
    /// measured end to end. The analyzer refuses every other element (<c>MDD048</c>), so the generators map an array's
    /// element with the ordinary type mappers and never meet one outside this set.
    /// </para>
    /// </remarks>
    public static readonly IReadOnlySet<string> ArrayElementTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "string", "text",
        "integer", "long", "short",
        "boolean",
        "decimal", "float", "double",
        "identifier",
        "date", "timestamp",
    };

    /// <summary>
    /// The length ceiling a semantic type carries without one being written down.
    /// <c>email</c> is bounded even though no <c>(n)</c> appears in the
    /// declaration, because the language defines it as a bounded string.
    /// Types absent from this table are unbounded or carry their bound as an
    /// explicit type parameter.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>These numbers are not this generator's to choose.</b> The language
    /// specification fixes them (§10.4.2 Semantic Types), and the parser does
    /// not perform the expansion — it reports the semantic type name unchanged,
    /// leaving every consumer to carry the table itself. So this is a mirror of
    /// a value defined elsewhere, and each entry is checked against the
    /// specification rather than chosen here.
    /// </para>
    /// <para>
    /// <b>Why one table and not one per target.</b> The bound has to reach the
    /// column, the entity's validation attribute, and the generated form. Three
    /// copies of a number that must agree is the shape of a defect that only
    /// appears once one copy is edited — which is exactly how the explicit and
    /// implicit cases came to disagree in the first place: the column got its
    /// bound from the type, the entity got its bound from the type
    /// <em>parameter</em>, and nothing carried an implicit bound to the entity
    /// at all.
    /// </para>
    /// <para>
    /// <b>Deviation — <c>phone</c>.</b> The specification says 20; this table
    /// says 30, which is the value already in use. Narrowing a column is not a
    /// change a generator can make safely on a consumer's behalf: stored values
    /// longer than the new bound make the migration fail or truncate, and the
    /// generator cannot see the stored data. The deviation is recorded rather
    /// than silently kept, and it is wider than the specification, so a value
    /// the specification permits is never rejected.
    /// </para>
    /// </remarks>
    public static readonly IReadOnlyDictionary<string, int> ImplicitMaxLength =
        new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["email"] = 320,
            ["url"] = 2048,
            ["phone"] = 30,   // specification says 20 — see remarks
        };

    /// <summary>
    /// The implicit length ceiling for <paramref name="typeName"/>, or null when
    /// the type carries no bound of its own.
    /// </summary>
    public static int? ImplicitMaxLengthOf(string? typeName) =>
        typeName is not null && ImplicitMaxLength.TryGetValue(typeName, out var n) ? n : null;

    /// <summary>
    /// The digits a <c>decimal</c> field keeps: <c>decimal(p,s)</c> as written, <c>decimal(p)</c> as <c>(p, 0)</c>, a bare
    /// <c>decimal</c> as <c>(18, 2)</c>. One rule every target reads — the SQL column, the C# validation guarding writes to
    /// it, the form's step — so a column and the rule in front of it cannot disagree.
    /// </summary>
    /// <param name="parameters">The type's parameters as written (<c>FieldAttributes.TypeParams</c>), or null.</param>
    public static (int Precision, int Scale) DecimalDigitsOf(IReadOnlyList<string>? parameters)
    {
        const int DefaultPrecision = 18, DefaultScale = 2;
        static int? Int(string s) => int.TryParse(s, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : null;
        if (parameters is not { Count: > 0 } || Int(parameters[0]) is not { } precision) return (DefaultPrecision, DefaultScale);
        return (precision, parameters.Count > 1 && Int(parameters[1]) is { } scale ? scale : 0);
    }
}
