using M3L.Native;

namespace MddBooster.Generators.Sql.Postgres;

/// <summary>
/// M3L 타입 → PostgreSQL 타입 매핑 (T-SQL <see cref="SqlTypeMapper"/>의 PG 대응).
/// 타입 이름은 pg_catalog 별칭 관용(소문자, <c>varchar</c>/<c>timestamptz</c>)을 따른다 —
/// 엔진이 저장하는 형태도 이 별칭이라, 카탈로그와 비교하는 도구에서 표기 차이가 diff 를 만들지 않는다.
/// </summary>
public static class PostgresTypeMapper
{
    /// <summary>
    /// 필드 타입 해석. enum이면 <see cref="EnumSqlConvention.ColumnLength"/> 폭의
    /// <c>varchar(n)</c>(저장값은 T-SQL 타깃과 동일한 snake_case 원문).
    /// </summary>
    public static string MapFieldType(
        string m3lType,
        IReadOnlyList<string>? parameters,
        IReadOnlyDictionary<string, EnumNode>? enumLookup)
    {
        if (enumLookup is not null && enumLookup.TryGetValue(m3lType, out var enumNode))
        {
            return $"varchar({EnumSqlConvention.ColumnLength(enumNode)})";
        }

        return Map(m3lType, parameters);
    }

    /// <summary>The column for a decimal's digits (<see cref="MddBooster.Core.Types.M3lPrimitives.DecimalDigitsOf"/>).</summary>
    private static string DecimalType(IReadOnlyList<string>? parameters)
    {
        var (precision, scale) = MddBooster.Core.Types.M3lPrimitives.DecimalDigitsOf(parameters);
        return $"numeric({precision},{scale})";
    }

    public static string Map(string m3lType, IReadOnlyList<string>? parameters)
    {
        if (string.IsNullOrWhiteSpace(m3lType))
        {
            throw new ArgumentException("m3lType이 비어 있습니다.", nameof(m3lType));
        }

        // Same table the other dialect reads — the implicit bound is a property
        // of the language, so a dialect only decides how to spell it, never how
        // wide it is.
        if (MddBooster.Core.Types.M3lPrimitives.ImplicitMaxLengthOf(m3lType) is { } implicitMax)
        {
            return $"varchar({implicitMax})";
        }

        var p0 = parameters is { Count: > 0 } ? parameters[0] : null;

        return m3lType switch
        {
            "identifier" => "uuid",
            "boolean" => "boolean",
            "integer" => "integer",
            "long" => "bigint",
            "short" => "smallint",
            // PG에는 1바이트 정수 타입이 없다 — smallint로 승격 (값 범위는 보존)
            "byte" => "smallint",
            "float" => "real",
            "double" => "double precision",
            "decimal" => DecimalType(parameters),
            "string" when p0 is not null => $"varchar({p0})",
            "string" => "text",
            "text" => "text",
            "date" => "date",
            "time" => "time",
            "timestamp" => "timestamptz",
            "datetime" => "timestamptz",
            // phone / email / url are handled above — their bound is implicit.
            "json" => "jsonb",
            // bytea는 길이 상한 개념이 없다 — binary(n)의 길이 인자는 DDL에서 소실 (문서화된 완화)
            "binary" => "bytea",
            // The xmin system column's type. The table renderer emits no column for a row version;
            // this names what the views project under the field's name.
            "rowversion" => "xid",
            // The writing transaction's 64-bit id, which does not wrap around; the table renderer gives the column the
            // default that fills it. pg_snapshot_xmin(pg_current_snapshot()) is the bound below which every value has
            // finished.
            "writesequence" => "xid8",
            _ => throw new NotSupportedException($"지원하지 않는 M3L 타입: '{m3lType}'"),
        };
    }
}
