using M3L.Native;

namespace MddBooster.Generators.Sql;

/// <summary>
/// A field's column default in each dialect — one place for both SQL targets, so the table renderers and the build's
/// refusals read the same rule.
/// </summary>
internal static class ColumnDefaults
{
    internal static string? SqlServer(
        string raw, string m3lType,
        IReadOnlyDictionary<string, EnumNode>? enumLookup)
    {
        var trimmed = raw.Trim();

        // boolean
        if (m3lType == "boolean")
        {
            return trimmed switch
            {
                "true" => "1",
                "false" => "0",
                _ => null,
            };
        }

        // now() / current_timestamp → SYSDATETIMEOFFSET() (matches DateTimeOffset in C#)
        if (string.Equals(trimmed, "now()", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "current_timestamp", StringComparison.OrdinalIgnoreCase))
        {
            return "SYSDATETIMEOFFSET()";
        }

        // 숫자 리터럴 (decimal/integer 등) — 모델 소스는 로케일이 없으므로 불변 문화로 읽는다
        // (`EntityPairRenderer.IsNumericLiteral` 이 세운 관례).
        if (double.TryParse(trimmed, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out _))
        {
            return trimmed;
        }

        // 문자열 리터럴 ("..." 형식 — m3l 파서가 quote를 보존한 경우)
        if (trimmed.Length >= 2 && trimmed.StartsWith('"') && trimmed.EndsWith('"'))
        {
            var inner = trimmed.Substring(1, trimmed.Length - 2).Replace("'", "''");
            return $"N'{inner}'";
        }

        // enum 타입 default — m3l 파서가 quote를 제거한 채 raw value를 반환하므로
        // (예: `row_type: OrderItemRowType = "product"` → DefaultValue="product"),
        // enum 컬럼은 별도 분기로 N'value' 직 emit. SSDT가 NOT NULL 컬럼 추가 시
        // 기존 행에 default를 채울 수 있게 함 (Msg 515 회피).
        if (enumLookup is not null && enumLookup.ContainsKey(m3lType))
        {
            var inner = trimmed.Replace("'", "''");
            return $"N'{inner}'";
        }

        // string/text 타입의 quote 없는 raw default도 동일 정책
        if (m3lType == "string" || m3lType == "text"
            || m3lType.StartsWith("string(", StringComparison.OrdinalIgnoreCase))
        {
            var inner = trimmed.Replace("'", "''");
            return $"N'{inner}'";
        }

        return null;
    }

    internal static string? PostgreSql(
        string raw, string m3lType, IReadOnlyDictionary<string, EnumNode>? enumLookup)
    {
        var trimmed = raw.Trim();

        if (m3lType == "boolean")
        {
            return trimmed switch
            {
                "true" => "true",
                "false" => "false",
                _ => null,
            };
        }

        if (string.Equals(trimmed, "now()", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "current_timestamp", StringComparison.OrdinalIgnoreCase))
        {
            return "now()";
        }

        // 숫자 리터럴 — tsql 쪽과 같은 이유로 불변 문화로 읽는다.
        if (double.TryParse(trimmed, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out _))
        {
            return trimmed;
        }

        if (trimmed.Length >= 2 && trimmed.StartsWith('"') && trimmed.EndsWith('"'))
        {
            return PostgresAnsiLiteral(trimmed.Substring(1, trimmed.Length - 2));
        }

        // enum·string 계열의 quote 없는 raw default — T-SQL 경로와 같은 정책, 리터럴만 ANSI
        if (enumLookup is not null && enumLookup.ContainsKey(m3lType))
        {
            return PostgresAnsiLiteral(trimmed);
        }
        if (m3lType == "string" || m3lType == "text"
            || m3lType.StartsWith("string(", StringComparison.OrdinalIgnoreCase))
        {
            return PostgresAnsiLiteral(trimmed);
        }

        return null;
    }

    private static string PostgresAnsiLiteral(string value) =>
        "'" + value.Replace("'", "''") + "'";
}
