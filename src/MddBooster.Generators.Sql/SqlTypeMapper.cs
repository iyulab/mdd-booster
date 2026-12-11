using M3L.Native;

namespace MddBooster.Generators.Sql;

public static class SqlTypeMapper
{
    /// <summary>
    /// Resolves the SQL column type for a field. If <paramref name="m3lType"/>
    /// matches a known enum's name, returns an <c>NVARCHAR(n)</c> sized by
    /// <see cref="EnumSqlConvention.ColumnLength"/> (최장 멤버, 하한 20);
    /// otherwise delegates to the primitive map.
    /// </summary>
    public static string MapFieldType(
        string m3lType,
        IReadOnlyList<string>? parameters,
        IReadOnlyDictionary<string, EnumNode>? enumLookup)
    {
        if (enumLookup is not null && enumLookup.TryGetValue(m3lType, out var enumNode))
        {
            return $"NVARCHAR({EnumSqlConvention.ColumnLength(enumNode)})";
        }

        return Map(m3lType, parameters);
    }

    /// <summary>The column for a decimal's digits (<see cref="MddBooster.Core.Types.M3lPrimitives.DecimalDigitsOf"/>).</summary>
    private static string DecimalType(IReadOnlyList<string>? parameters)
    {
        var (precision, scale) = MddBooster.Core.Types.M3lPrimitives.DecimalDigitsOf(parameters);
        return $"DECIMAL({precision},{scale})";
    }

    public static string Map(string m3lType, IReadOnlyList<string>? parameters)
    {
        if (string.IsNullOrWhiteSpace(m3lType))
        {
            throw new ArgumentException("m3lType이 비어 있습니다.", nameof(m3lType));
        }

        // A semantic type carries a length ceiling the declaration never spells
        // out. The number belongs to the language, not to this mapper, so it is
        // read from the one table that also feeds the other targets — a column
        // and the entity attribute validating writes to it cannot be allowed to
        // disagree about the same limit.
        if (MddBooster.Core.Types.M3lPrimitives.ImplicitMaxLengthOf(m3lType) is { } implicitMax)
        {
            return $"NVARCHAR({implicitMax})";
        }

        var p0 = parameters is { Count: > 0 } ? parameters[0] : null;

        return m3lType switch
        {
            "identifier" => "UNIQUEIDENTIFIER",
            "boolean" => "BIT",
            "integer" => "INT",
            "long" => "BIGINT",
            "short" => "SMALLINT",
            "byte" => "TINYINT",
            "float" => "REAL",
            "double" => "FLOAT",
            "decimal" => DecimalType(parameters),
            "string" when p0 is not null => $"NVARCHAR({p0})",
            "string" => "NVARCHAR(MAX)",
            "text" => "NVARCHAR(MAX)",
            "date" => "DATE",
            "time" => "TIME",
            "timestamp" => "DATETIMEOFFSET",
            "datetime" => "DATETIMEOFFSET",
            // phone / email / url are handled above — their bound is implicit.
            "json" => "NVARCHAR(MAX)",
            "binary" when p0 is not null => $"VARBINARY({p0})",
            "binary" => "VARBINARY(MAX)",
            // The engine sets the value on every write; the column is the row's version.
            "rowversion" => "ROWVERSION",
            // The same engine-set column, read for its order: a later writing transaction gets a larger value, and
            // MIN_ACTIVE_ROWVERSION() is the bound below which every value is committed. A table has one such column —
            // the model allows one write sequence and none beside a row version.
            "writesequence" => "ROWVERSION",
            _ => throw new NotSupportedException($"지원하지 않는 M3L 타입: '{m3lType}'"),
        };
    }
}
