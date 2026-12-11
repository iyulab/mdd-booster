using MddBooster.Core.Naming;
namespace MddBooster.Generators.TypeScript;

/// <summary>
/// Maps M3L primitive type names to their TypeScript equivalents.
/// Parallels <c>CSharpTypeMapper</c> in the Model generator but targets the
/// TypeScript type system — e.g. <c>integer</c> → <c>number</c>,
/// <c>identifier</c> → <c>string</c> (UUID).
/// </summary>
public static class TypeScriptTypeMapper
{
    /// <summary>
    /// Returns the TypeScript type for a field. If the M3L type name matches a
    /// known enum, returns the PascalCase enum type name (imported from enums_gen).
    /// Otherwise delegates to <see cref="Map"/> for primitives.
    /// </summary>
    public static string MapFieldType(string m3lType, IReadOnlySet<string>? knownEnumNames)
    {
        if (string.IsNullOrWhiteSpace(m3lType))
            throw new ArgumentException("m3lType is empty.", nameof(m3lType));

        if (knownEnumNames is not null && knownEnumNames.Contains(m3lType))
            return NameCasing.ToPascalCase(m3lType);

        return Map(m3lType);
    }

    /// <summary>
    /// The member type of a field without its own <c>| null</c> — the mapped type, or for an array field (<c>T[]</c>)
    /// <c>T[]</c>, <c>(T | null)[]</c> when the elements are nullable (<c>T?[]</c>). The caller appends the field's own
    /// <c> | null</c> (<c>T[]?</c> → <c>T[] | null</c>) as it does for any type.
    /// </summary>
    public static string PropertyType(M3L.Native.FieldNode field, IReadOnlySet<string>? knownEnumNames)
    {
        ArgumentNullException.ThrowIfNull(field);
        var mapped = MapFieldType(field.Type!, knownEnumNames);
        if (!field.Array) return mapped;
        return field.ArrayItemNullable ? $"({mapped} | null)[]" : $"{mapped}[]";
    }

    public static string Map(string m3lType)
    {
        if (string.IsNullOrWhiteSpace(m3lType))
            throw new ArgumentException("m3lType is empty.", nameof(m3lType));

        // strip params — e.g. "string(30)" → "string"
        var baseType = m3lType.Contains('(') ? m3lType[..m3lType.IndexOf('(')] : m3lType;

        return baseType switch
        {
            "identifier" => "string",
            "boolean" => "boolean",
            "integer" => "number",
            "long" => "number",
            "short" => "number",
            "byte" => "number",
            "float" => "number",
            "double" => "number",
            "decimal" => "number",
            "string" => "string",
            "text" => "string",
            "date" => "string",
            "time" => "string",
            "timestamp" => "string",
            "datetime" => "string",
            "phone" => "string",
            "email" => "string",
            "url" => "string",
            "json" => "string",
            "binary" => "string",
            // Opaque, and its wire shape follows the database the server runs on: SQL Server's
            // row version serializes as a base64 string, PostgreSQL's (xmin) as a number. A client
            // compares it for equality or, better, sends the entity's ETag back — never computes.
            "rowversion" => "string | number",
            // A number on both databases (the server reads it as an unsigned 64-bit integer); a client keeps the last one
            // it read and asks for what came after.
            "writesequence" => "number",
            _ => throw new NotSupportedException($"Unsupported M3L type: '{m3lType}'"),
        };
    }

}
