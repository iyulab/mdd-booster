using System.Xml.Linq;

namespace MddBooster.Generators.Sql;

public static class SqlProjPatcher
{
    /// <summary>
    /// Registers the generated files of one folder in a SQL project, replacing whatever an earlier run registered there.
    /// An SDK-style project (<c>Microsoft.Build.Sql</c>) already builds every <c>**/*.sql</c> in its folder, so it gets no
    /// <c>Build</c> items — a second registration of the same file fails the build (NETSDK1022) — unless it turned that
    /// glob off with <c>EnableDefaultSqlItems</c>. Other item types (<c>None</c>) are written in every format; the SDK takes
    /// them out of the glob itself.
    /// </summary>
    public static void Patch(string sqlProjPath, string generatedFolderRelative, IEnumerable<string> generatedFileNames, string itemType = "Build")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sqlProjPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(generatedFolderRelative);
        ArgumentNullException.ThrowIfNull(generatedFileNames);
        ArgumentException.ThrowIfNullOrWhiteSpace(itemType);

        var targetEntries = generatedFileNames
            .Select(name => Path.Combine(generatedFolderRelative, name).Replace('/', '\\'))
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();

        var doc = XDocument.Load(sqlProjPath, LoadOptions.PreserveWhitespace);
        var root = doc.Root ?? throw new InvalidOperationException($"유효하지 않은 sqlproj: {sqlProjPath}");
        var ns = root.GetDefaultNamespace();

        // 1. 기존의 generatedFolderRelative 아래 해당 itemType Include 노드 전부 제거.
        //    각 요소의 직전 whitespace 텍스트 노드도 함께 제거하여 호출이
        //    거듭되어도 공백이 축적되지 않게 한다(idempotent).
        var managedBuildNodes = root.Descendants(ns + itemType)
            .Where(b =>
            {
                var include = (string?)b.Attribute("Include");
                return include is not null &&
                    include.Replace('/', '\\').StartsWith(generatedFolderRelative + "\\", StringComparison.OrdinalIgnoreCase);
            })
            .ToList();

        XElement? itemGroupToUse = null;
        foreach (var node in managedBuildNodes)
        {
            itemGroupToUse ??= node.Parent;
            if (node.PreviousNode is XText leadingWs
                && string.IsNullOrWhiteSpace(leadingWs.Value))
            {
                leadingWs.Remove();
            }
            node.Remove();
        }

        // An SDK-style project whose default glob already builds these files: registering them again is the error.
        if (itemType == "Build" && BuildsSqlFilesByDefault(root, ns))
            targetEntries.Clear();
        if (targetEntries.Count == 0)
        {
            doc.Save(sqlProjPath, SaveOptions.None);
            return;
        }

        // 2. 삽입할 ItemGroup 확보 (없으면 신규 생성)
        string? newGroupChildIndent = null;
        if (itemGroupToUse is null)
        {
            itemGroupToUse = root.Elements(ns + "ItemGroup").FirstOrDefault();
            if (itemGroupToUse is null)
            {
                // A new group on its own line, closing on its own line, before the project's closing tag.
                var rootIndent = DetectChildIndent(root) ?? "  ";
                newGroupChildIndent = rootIndent + rootIndent;
                itemGroupToUse = new XElement(ns + "ItemGroup", new XText(Environment.NewLine + rootIndent));
                if (root.LastNode is XText rootTail && string.IsNullOrWhiteSpace(rootTail.Value))
                    rootTail.AddBeforeSelf(new XText(Environment.NewLine + rootIndent), itemGroupToUse);
                else
                    root.Add(new XText(Environment.NewLine + rootIndent), itemGroupToUse, new XText(Environment.NewLine));
            }
        }

        // 3. 신규 엔트리 삽입 (정렬 순서로).
        //    LoadOptions.PreserveWhitespace + SaveOptions.None 은 기존 공백만
        //    보존할 뿐 새로 추가되는 요소 사이의 개행을 만들지 않는다. 사람이
        //    diff/리뷰할 수 있도록 각 요소 앞에 명시적으로 개행+들여쓰기
        //    텍스트 노드를 삽입한다. 들여쓰기는 ItemGroup의 기존 자식/꼬리
        //    공백에서 추정하며, 없으면 4-space 기본값.
        var indent = newGroupChildIndent ?? DetectChildIndent(itemGroupToUse) ?? "    ";
        var newline = Environment.NewLine;

        // ItemGroup 마지막 자식이 요소라면(공백 없음) 닫는 태그 직전 꼬리
        // 공백이 없는 상태. 그대로 끝에 Add 하면 새 노드가 마지막 요소와
        // 한 줄에 붙는다. 꼬리 텍스트가 이미 있으면(예: "\n  ") 그 앞에
        // 요소를 끼워 넣는다.
        var tailText = itemGroupToUse.LastNode as XText;
        foreach (var include in targetEntries)
        {
            var prefix = new XText(newline + indent);
            var element = new XElement(ns + itemType, new XAttribute("Include", include));
            if (tailText is not null)
            {
                tailText.AddBeforeSelf(prefix);
                tailText.AddBeforeSelf(element);
            }
            else
            {
                itemGroupToUse.Add(prefix);
                itemGroupToUse.Add(element);
            }
        }

        doc.Save(sqlProjPath, SaveOptions.None);
    }

    private const string SqlSdk = "Microsoft.Build.Sql";

    private static bool BuildsSqlFilesByDefault(XElement root, XNamespace ns)
    {
        static bool NamesSqlSdk(string? sdk) =>
            sdk is not null && sdk.Split(';').Any(s => s.Trim().Split('/')[0].Equals(SqlSdk, StringComparison.OrdinalIgnoreCase));

        var sdkStyle = NamesSqlSdk((string?)root.Attribute("Sdk"))
            || root.Elements(ns + "Sdk").Any(e => NamesSqlSdk((string?)e.Attribute("Name")))
            || root.Elements(ns + "Import").Any(e => NamesSqlSdk((string?)e.Attribute("Sdk")));
        if (!sdkStyle)
            return false;

        // The SDK sets EnableDefaultSqlItems to true unless the project set it; a project that set it to false lists its files.
        var setting = root.Descendants(ns + "EnableDefaultSqlItems").LastOrDefault();
        return setting is null || !setting.Value.Trim().Equals("false", StringComparison.OrdinalIgnoreCase);
    }

    private static string? DetectChildIndent(XElement itemGroup)
    {
        // 기존 자식 앞의 공백 텍스트 노드를 찾아 들여쓰기 문자열만 추출.
        foreach (var node in itemGroup.Nodes())
        {
            if (node is XText text)
            {
                var s = text.Value;
                var lastNewline = s.LastIndexOfAny(['\n', '\r']);
                if (lastNewline >= 0 && lastNewline + 1 < s.Length)
                {
                    var tail = s[(lastNewline + 1)..];
                    if (tail.Length > 0 && tail.All(char.IsWhiteSpace))
                        return tail;
                }
            }
        }
        return null;
    }
}
