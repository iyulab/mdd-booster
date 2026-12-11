using MddBooster.Core.Naming;
namespace MddBooster.Generators.Model;

/// <summary>
/// Maps M3L primitive type names to their C# equivalents used in generated
/// entity code. Parallels <c>SqlTypeMapper</c> in the SQL generator but
/// targets the CLR type system — e.g. <c>string(30)</c> in M3L becomes the SQL
/// <c>NVARCHAR(30)</c> and the C# <c>string</c>.
/// </summary>
/// <remarks>
/// The semantic string types (<c>phone</c>/<c>email</c>/<c>url</c>) are
/// intentionally mapped to plain <c>string</c> rather than to a dedicated
/// value-object struct. A struct would be the more expressive C# type, but
/// <c>ODataConventionModelBuilder</c> cannot register one as an EDM complex
/// type, and an entity carrying one fails to serialize — the connection resets
/// rather than returning an error, which is a poor thing to hand a consumer.
/// The bound each type carries still reaches the column and the entity's
/// validation attribute; format validation is left to the application layer.
/// The obstacle is specific to the OData serialization boundary, so a data
/// layer is free to convert these values on the way to storage.
/// </remarks>
public static class CSharpTypeMapper
{
    /// <summary>
    /// Returns the C# type name for an M3L primitive. Parameters (e.g.
    /// string length) are intentionally ignored — they influence SQL shape
    /// but not the C# type.
    /// </summary>
    /// <param name="m3lType">The M3L primitive name (e.g. "string", "integer").</param>
    /// <returns>A C# type literal suitable for emission into a field declaration.</returns>
    /// <summary>
    /// Resolves the C# type for a field. If the M3L type name matches a
    /// known enum, returns the PascalCase enum type name (unqualified — the
    /// caller ensures the generated enum lives in the same namespace).
    /// Otherwise delegates to <see cref="Map"/> for primitives.
    /// </summary>
    /// <param name="postgres">
    /// Whether the entities map to PostgreSQL. Only <c>rowversion</c> depends on it — see
    /// <see cref="Map"/>.
    /// </param>
    public static string MapFieldType(string m3lType, IReadOnlySet<string>? knownEnumNames, bool postgres = false)
    {
        if (string.IsNullOrWhiteSpace(m3lType))
            throw new ArgumentException("m3lType is empty.", nameof(m3lType));

        if (knownEnumNames is not null && knownEnumNames.Contains(m3lType))
        {
            return NameCasing.ToPascalCase(m3lType);
        }

        return Map(m3lType, postgres);
    }

    /// <summary>
    /// The property type of a field without its own nullability marker — the mapped type, or for an array field
    /// (<c>T[]</c>) a <c>List&lt;T&gt;</c> of it, <c>List&lt;T?&gt;</c> when the elements are nullable (<c>T?[]</c>).
    /// </summary>
    /// <remarks>
    /// <c>List&lt;T&gt;</c>: the type EF Core maps as a primitive collection by convention on both providers — JSON text on
    /// SQL Server, a native array on PostgreSQL, the two storages the Sql target emits. The caller appends the field's own
    /// <c>?</c> (<c>T[]?</c> → <c>List&lt;T&gt;?</c>) as it does for any type.
    /// </remarks>
    public static string PropertyType(M3L.Native.FieldNode field, IReadOnlySet<string>? knownEnumNames, bool postgres = false)
    {
        ArgumentNullException.ThrowIfNull(field);
        var mapped = MapFieldType(field.Type!, knownEnumNames, postgres);
        return field.Array ? $"List<{mapped}{(field.ArrayItemNullable ? "?" : "")}>" : mapped;
    }

    /// <summary>The initializer of a non-nullable array property: an empty list, so a write body that leaves it out stores
    /// an empty list rather than failing the column's NOT NULL.</summary>
    public const string ArrayInitializer = " = [];";

    /// <remarks>
    /// <c>rowversion</c> is the one type whose CLR shape depends on the database: SQL Server keeps
    /// the row version in a <c>rowversion</c> column EF reads as <c>byte[]</c>, while PostgreSQL has
    /// no such column and EF (Npgsql) maps a <c>uint</c> row version to the <c>xmin</c> system
    /// column instead. Every other type maps the same way for both.
    /// </remarks>
    public static string Map(string m3lType, bool postgres = false)
    {
        if (string.IsNullOrWhiteSpace(m3lType))
            throw new ArgumentException("m3lType is empty.", nameof(m3lType));

        return m3lType switch
        {
            "identifier" => "Guid",
            "boolean" => "bool",
            "integer" => "int",
            "long" => "long",
            "short" => "short",
            "byte" => "byte",
            "float" => "float",
            "double" => "double",
            "decimal" => "decimal",
            "string" => "string",
            "text" => "string",
            "date" => "DateOnly",
            "time" => "TimeOnly",
            "timestamp" => "DateTimeOffset",
            "datetime" => "DateTimeOffset",
            // phone/email/url → plain string: ODataConventionModelBuilder cannot register
            // value object structs as EDM complex types, causing connection-reset on serialization.
            "phone" => "string",
            "email" => "string",
            "url" => "string",
            "json" => "string",
            "binary" => "byte[]",
            "rowversion" => postgres ? "uint" : "byte[]",
            // One shape on both databases, because a reader compares it. long, not ulong: OData has no unsigned type and
            // reads a ulong as Edm.Int64 through a cast, which PostgreSQL has none of for xid8 and which keeps SQL Server
            // from seeking the column's index. EF reads SQL Server's rowversion as a big-endian long, whose order is the
            // column's, and Npgsql reads xid8 as long; neither engine hands out values past long's range.
            "writesequence" => "long",
            _ => throw new NotSupportedException($"Unsupported M3L type: '{m3lType}'"),
        };
    }

    /// <summary>
    /// Returns <c>true</c> if the M3L type maps to a value type (including
    /// structs and value object records). Used by the renderer to decide
    /// whether a non-nullable field needs an explicit <c>= default!</c>
    /// initializer.
    /// </summary>
    public static bool IsValueType(string m3lType) => m3lType switch
    {
        "identifier" or "boolean" or "integer" or "long" or "short" or "byte"
            or "float" or "double" or "decimal"
            or "date" or "time" or "timestamp" or "datetime" or "writesequence" => true,
        // phone/email/url now map to string (reference type)
        "phone" or "email" or "url" => false,
        _ => false,
    };

    /// <summary>
    /// Returns the initializer suffix to append immediately after a property's
    /// <c>{ get; set; }</c> block. For non-nullable reference types we emit
    /// a default expression to satisfy nullable-reference analysis; value
    /// types produce an empty string because the auto-property block closes
    /// itself and appending <c>;</c> would be a syntax error.
    /// </summary>
    public static string DefaultInitializer(string m3lType, bool postgres = false) => m3lType switch
    {
        "binary" => " = Array.Empty<byte>();",
        "rowversion" => postgres ? string.Empty : " = Array.Empty<byte>();",
        _ when IsReferenceType(m3lType) => " = string.Empty;",
        _ => string.Empty,
    };

    /// <summary>
    /// Whether the M3L type maps to a C# <em>reference</em> type. This is the set
    /// for which a non-nullable declaration needs an explicit initializer — and,
    /// identically, the set for which <c>[Required]</c> carries meaning: value
    /// types (numbers, temporals, <c>Guid</c>, enums) are already non-null in the
    /// CLR, so <c>RequiredAttribute</c> always passes and adds only noise.
    /// Both consumers read this one definition rather than keeping copies.
    /// </summary>
    /// <remarks>
    /// Not the inverse of <see cref="IsValueType"/>: that predicate answers a
    /// narrower question (M3L primitives that are structs) and returns
    /// <c>false</c> for unknown names such as enum types.
    /// </remarks>
    public static bool IsReferenceType(string m3lType) => m3lType switch
    {
        "string" or "text" or "json" or "phone" or "email" or "url" or "binary" => true,
        _ => false,
    };

}
