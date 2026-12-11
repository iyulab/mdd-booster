using System.Text.Json;
using M3L.Native;
using MddBooster.Core.Naming;
using MddBooster.Core.Semantic;

namespace MddBooster.Generators.Sql;

public static class ColumnRenderer
{
    /// <summary>
    /// The column an array field is stored in. The Model target names the same type in <c>HasColumnType</c>, so EF keeps
    /// querying this column as text even where a host's compatibility level would make it choose the <c>json</c> type.
    /// </summary>
    private const string ArrayColumnType = "NVARCHAR(MAX)";

    /// <param name="onDelete">
    /// 이 필드의 FK 가 선언한 삭제 동작(<see cref="OnDeleteRule"/>) — <see langword="null"/> 이면 절을 쓰지
    /// 않는다(DB 기본값). SQL Server 에는 <c>RESTRICT</c> 가 없다: 그 <c>NO ACTION</c> 은 제약을 즉시
    /// 검사하므로 같은 뜻이다.
    /// </param>
    /// <param name="referencedKey">
    /// <c>@reference</c> 필드가 가리키는 키 — <c>[schema].[Table]([PKColumn])</c>. 대상 모델을 아는 쪽
    /// (<see cref="TableRenderer"/>)이 해석해 넘긴다: 대상의 PK 가 <c>Id</c> 라는 보장이 없고
    /// (공유 PK 확장 · <c>code @pk</c>), 스키마는 설정값이다. 참조 필드인데 비어 있으면 예외.
    /// </param>
    public static string Render(
        FieldNode field,
        IReadOnlyDictionary<string, EnumNode>? enumLookup = null,
        ReferentialAction? onDelete = null,
        string? referencedKey = null)
    {
        ArgumentNullException.ThrowIfNull(field);

        var columnName = NameCasing.ToPascalCase(field.Name);
        var m3lType = field.Type ?? throw new InvalidOperationException(
            $"필드 '{field.Name}'에 타입이 없습니다.");
        var parameters = ExtractStringParams(field.Params);
        // An array is a JSON array in an unbounded text column — the storage EF Core gives a primitive collection on
        // SQL Server. Its element type reaches the column only through the CHECK TableRenderer adds (ISJSON); the
        // array's own nullability is the column's.
        var sqlType = field.Array
            ? ArrayColumnType
            : SqlTypeMapper.MapFieldType(m3lType, parameters, enumLookup);

        var nullability = field.Nullable ? "NULL" : "NOT NULL";

        var suffix = BuildSuffix(field, m3lType, columnName, enumLookup, onDelete, referencedKey);

        var core = $"[{columnName}] {sqlType} {nullability}";
        return string.IsNullOrEmpty(suffix) ? core : $"{core} {suffix}";
    }

    private static string BuildSuffix(FieldNode field, string m3lType, string columnName, IReadOnlyDictionary<string, EnumNode>? enumLookup, ReferentialAction? onDelete, string? referencedKey)
    {
        var parts = new List<string>();

        // PK + @generated 처리 (identifier 전제)
        var isPK = HasAttribute(field, "pk");
        var isGenerated = HasAttribute(field, "generated");
        if (isPK)
        {
            parts.Add("PRIMARY KEY");
            if (isGenerated && m3lType == "identifier")
            {
                parts.Add("DEFAULT NEWSEQUENTIALID()");
                return string.Join(" ", parts);
            }
        }

        // @reference(Target) → FOREIGN KEY REFERENCES
        var referenceTarget = GetAttributeFirstParam(field, "reference");
        if (!string.IsNullOrEmpty(referenceTarget))
        {
            if (string.IsNullOrEmpty(referencedKey))
                throw new ArgumentException(
                    $"필드 '{field.Name}'은(는) @reference({referenceTarget}) 인데 참조 키가 해석되지 않았습니다.",
                    nameof(referencedKey));
            parts.Add($"REFERENCES {referencedKey}"
                + onDelete switch
                {
                    ReferentialAction.Cascade => " ON DELETE CASCADE",
                    ReferentialAction.SetNull => " ON DELETE SET NULL",
                    ReferentialAction.NoAction or ReferentialAction.Restrict => " ON DELETE NO ACTION",
                    _ => "",
                });
        }

        // Enum CHECK 제약은 여기(inline)가 아니라 TableRenderer의 table-level 경로에서
        // opt-in(EmitEnumCheckConstraints, 기본 off)으로 방출된다. inline CHECK는 SSDT
        // dacpac이 서버 표현식과 매칭하지 못해 매번 Drop→Create를 유발하므로 금지.

        // 기본값 처리 — `= value` 구문 우선, 없으면 @default(value) 속성 (스펙 §10.8.1).
        var defaultValue = MddBooster.Core.Ast.FieldAttributes.EffectiveDefault(field);
        if (!string.IsNullOrEmpty(defaultValue))
        {
            var def = ColumnDefaults.SqlServer(defaultValue!, m3lType, enumLookup);
            if (def is not null)
            {
                parts.Add($"DEFAULT {def}");
            }
        }

        return string.Join(" ", parts);
    }

    private static bool HasAttribute(FieldNode field, string name)
        => MddBooster.Core.Ast.FieldAttributes.Has(field, name);

    private static string? GetAttributeFirstParam(FieldNode field, string name)
        => MddBooster.Core.Ast.FieldAttributes.FirstArg(field, name);

    private static IReadOnlyList<string>? ExtractStringParams(List<JsonElement>? paramsList)
        => MddBooster.Core.Ast.FieldAttributes.StringArgs(paramsList);
}
