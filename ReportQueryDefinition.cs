using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace PageManager;

internal static class ReportQueryDefinition
{
    private const string TableSection = "TableQuerySQL";
    private const int DefinitionLimit = 1_000_000;
    private static readonly Regex QueryPart = new(@"\AQuery[1-9]?\z");

    internal static (string Text, bool Configured) Project(string source, bool tableScope)
    {
        var document = Parse(source);
        var table = FindTable(document);
        if (tableScope)
        {
            if (table is null) return (Template("report"), false);
            return (Write(new XDocument(new XElement("root", new XElement(table))), format: true), true);
        }

        var hasPageNodes = document.Root!.Elements().Any(node => node.Name != TableSection);
        if (table is null && hasPageNodes) return (source, true);
        table?.Remove();
        if (!hasPageNodes)
            document.Root.Add(new XText("\n  "), new XElement(Parse(Template("page")).Root!.Elements().Single()), new XText("\n"));
        return (Write(document), hasPageNodes);
    }

    internal static string Merge(string scope, string input, string? existing)
    {
        var edit = Parse(input);
        if (scope == "tree")
        {
            ValidateQuerySection(edit, "TreeQuerySQL");
            return input;
        }

        var previous = existing is null ? null : Parse(existing);
        var oldTable = previous is null ? null : FindTable(previous);
        if (scope == "report")
        {
            var table = ValidateQuerySection(edit, TableSection);
            if (edit.Root!.Elements().Count() != 1 || edit.Root.HasAttributes)
                throw new InvalidDataException("表格入口仅接受 root 下的 TableQuerySQL 节点。");
            if (previous is null) return input;

            var changed = new XElement(table);
            if (oldTable is null) previous.Root!.Add(new XText("\n  "), changed, new XText("\n"));
            else oldTable.ReplaceWith(changed);
            return Write(previous);
        }

        if (edit.Root!.Elements().Any(node => node.Name.LocalName == TableSection))
            throw new InvalidDataException("请在表格控件入口维护 TableQuerySQL。");
        if (edit.Root.Elements().GroupBy(node => node.Name.LocalName).Any(group => group.Count() > 1))
            throw new InvalidDataException("页面查询节点名称不能重复。");
        if (oldTable is null) return input;

        var oldIndex = oldTable.ElementsBeforeSelf().Count();
        var preserved = new XElement(oldTable);
        var following = edit.Root.Elements().ElementAtOrDefault(oldIndex);
        if (following is null) edit.Root.Add(new XText("\n  "), preserved, new XText("\n"));
        else following.AddBeforeSelf(preserved, new XText("\n  "));
        if (edit.Declaration is null && previous!.Declaration is not null)
            edit.Declaration = new XDeclaration(previous.Declaration);
        return Write(edit);
    }

    internal static string Template(string scope)
    {
        var name = scope switch { "tree" => "TreeQuerySQL", "page" => "PageJSValueSQL", _ => TableSection };
        var sections = scope == "report" ? "\n    <Order><![CDATA[\n    ]]></Order>\n    <Count><![CDATA[\n    ]]></Count>" : "";
        return $"""
            <?xml version="1.0" encoding="GB2312"?>
            <root>
              <{name}>
                <Before><![CDATA[
                ]]></Before>
                <Query><![CDATA[
                ]]></Query>{sections}
              </{name}>
            </root>
            """;
    }

    private static XElement ValidateQuerySection(XDocument document, string name)
    {
        var sections = document.Root!.Elements(name).ToArray();
        if (sections.Length != 1)
            throw new InvalidDataException($"XML 需要一个 <{name}> 节点。");
        var nodes = sections[0].Elements().ToArray();
        if (!nodes.Any(node => QueryPart.IsMatch(node.Name.LocalName) && !string.IsNullOrWhiteSpace(node.Value)))
            throw new InvalidDataException("请在 Query 或 Query1–Query9 中填写查询语句。");
        if (nodes.GroupBy(node => node.Name.LocalName).Any(group => group.Count() > 1))
            throw new InvalidDataException("查询段名称不能重复。");
        return sections[0];
    }

    private static XElement? FindTable(XDocument document)
    {
        var nodes = document.Root!.Elements(TableSection).ToArray();
        if (nodes.Length > 1) throw new InvalidDataException("数据库查询定义存在多个 TableQuerySQL 节点。");
        return nodes.SingleOrDefault();
    }

    private static XDocument Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > DefinitionLimit)
            throw new InvalidDataException("请填写有效的查询 XML（最多 100 万字符）。");
        using var input = new StringReader(text);
        using var reader = XmlReader.Create(input, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            MaxCharactersInDocument = DefinitionLimit,
            XmlResolver = null
        });
        var document = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        if (document.Root?.Name != "root") throw new InvalidDataException("XML 需要一个 <root> 根节点。");
        return document;
    }

    private static string Write(XDocument document, bool format = false)
    {
        var text = document.ToString(format ? SaveOptions.None : SaveOptions.DisableFormatting);
        return document.Declaration is null ? text : document.Declaration + "\n" + text;
    }
}
