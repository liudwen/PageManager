"use strict";

const queryGroupHelp = {
    root: ["文档根节点", "包含此功能编号的全部查询定义。description 属性通常记录这份配置的用途。"],
    TableQuerySQL: ["表格取数", "表格请求会读取此节点，按配置执行前置语句、数据查询、排序和总数统计。"],
    TreeQuerySQL: ["树节点取数", "树请求读取此节点。通常用 id 和 parentid 组织父子层级，用 name 显示节点文字。"],
    PageJSValueSQL: ["页面初始化", "页面打开时按页面编号查找这一段。结果的第一行会注入 pageJSValue，供页面脚本使用。"]
};
const queryPartHelp = {
    Before: ["前置处理", "主查询之前执行，可构造筛选条件。框架可把结果第一行的列名和值代入后续 SQL 的同名占位符。"],
    Query: ["主查询", "执行当前节点的主要 SQL。表格查询的结果用来填充列表，动作节点的结果由对应调用方处理。"],
    Order: ["排序", "指定表格的默认排序。分页时框架会将排序条件传给取数过程。"],
    Count: ["记录总数", "计算符合条件的总记录数，用于分页。过滤范围通常应与 Query 一致。"],
    With: ["公共表表达式", "在表格取数时向查询过程传入公共表表达式，供主查询和统计语句使用。"],
    After: ["后置处理", "部分框架调用在主查询之后读取这一段，执行时机取决于调用入口。"]
};
const queryAttributeHelp = {
    description: "节点用途",
    connectname: "数据库连接名",
    connectsuffix: "数据库连接后缀配置",
    isusetrans: "事务配置"
};
const runtimeQueryTokens = {
    "@ORDERSQL@": "框架排序或分页占位",
    "@GENWHERE@": "框架高级筛选条件",
    "@1!NOENCRYPT@": "框架执行标记"
};

function queryElement(tag, className = "", text = "") {
    const element = document.createElement(tag);
    element.className = className;
    element.textContent = text;
    return element;
}

function parseQueryXml(source) {
    if (!source.trim() || /<!DOCTYPE\b/i.test(source)) return null;
    const xml = new DOMParser().parseFromString(source, "application/xml");
    if (xml.documentElement?.localName !== "root" || xml.getElementsByTagName("parsererror").length) return null;

    // Go through opening tags in the same order as the XML elements. CDATA, comments and
    // declarations are consumed whole so SQL text cannot create false jump targets.
    const offsets = [...source.matchAll(/<!--[\s\S]*?-->|<!\[CDATA\[[\s\S]*?\]\]>|<\?[\s\S]*?\?>|<([^\s<>=\/!?]+)(?:"[^"]*"|'[^']*'|[^"'<>])*>/g)]
        .filter(match => match[1]).map(match => match.index);
    let index = 0;
    function read(node, depth = 0) {
        const sourceOffset = offsets[index++];
        const children = depth < 25 ? [...node.children].map(child => read(child, depth + 1)) : [];
        if (depth === 25) index += node.getElementsByTagName("*").length;
        return {
            name: node.localName,
            text: node.textContent,
            offset: sourceOffset,
            description: node.getAttribute("description") ?? "",
            attributes: [...node.attributes].map(attr => [attr.name, attr.value]),
            children
        };
    }
    return read(xml.documentElement);
}

function describeQueryGroup(name) {
    if (Object.hasOwn(queryGroupHelp, name)) return queryGroupHelp[name];
    if (name.startsWith("ACT_")) return ["业务动作", "按动作名称由页面脚本或框架回调调用，具体行为由本段定义决定。"];
    return ["扩展节点", "此节点的调用时机由业务代码或相应的框架入口决定。"];
}

function describeQueryPart(name, groupName) {
    if (/^Query[1-9]$/.test(name))
        return ["分支查询", `当调用入口根据 Before 的结果选择 QueryNode=${name} 时，执行这一段。`];
    if (name === "Query" && groupName === "PageJSValueSQL")
        return ["初始化取值", "查询结果的第一行用来构造页面脚本可读取的 pageJSValue。"];
    if (name === "Query" && groupName === "TreeQuerySQL")
        return ["节点查询", "返回树节点行。id 是节点编号，parentid 指向父节点，name 是显示名称。"];
    return Object.hasOwn(queryPartHelp, name) ? queryPartHelp[name] : ["扩展查询段", "此段的作用取决于父节点对应的业务调用。"];
}

function stripSqlIndent(text) {
    const lines = text.replace(/\r\n?/g, "\n").split("\n");
    const start = lines.findIndex(line => line.trim());
    if (start < 0) return [];
    const block = lines.slice(start, lines.findLastIndex(line => line.trim()) + 1);
    const indent = block.reduce((minimum, line) => line.trim()
        ? Math.min(minimum, line.match(/^\s*/)[0].length) : minimum, Infinity);
    return block.map(line => line.slice(indent));
}

function highlightSql(lines) {
    const pre = queryElement("pre", "query-sql");
    pre.tabIndex = 0;
    pre.setAttribute("aria-label", "SQL 内容");
    const code = queryElement("code");
    pre.append(code);
    if (lines.length > 2000 || lines.some(line => line.length > 12000)) {
        code.textContent = lines.join("\n");
        return pre;
    }
    const tokens = /(--.*$|\/\*.*?\*\/)|(N?'(?:''|[^'])*')|(@(?:[12]!)?[\w!-]+@)|(\b(?:SELECT|FROM|WHERE|JOIN|LEFT|RIGHT|INNER|OUTER|ON|ORDER\s+BY|GROUP\s+BY|AS|AND|OR|IN|LIKE|NULL|NOT|COUNT|CASE|WHEN|THEN|ELSE|END|IF|BEGIN|DECLARE|SET|UPDATE|INSERT|DELETE|INTO|VALUES|WITH|ASC|DESC|EXISTS|UNION|TOP)\b)|(\b\d+(?:\.\d+)?\b)/gi;
    for (const line of lines) {
        const row = queryElement("span", "query-sql-line");
        let cursor = 0;
        for (const match of line.matchAll(tokens)) {
            if (match.index > cursor) row.append(document.createTextNode(line.slice(cursor, match.index)));
            const style = ["comment", "string", "parameter", "keyword", "number"].find((_, index) => match[index + 1]);
            row.append(queryElement("span", `sql-${style}`, match[0]));
            cursor = match.index + match[0].length;
        }
        if (cursor < line.length) row.append(document.createTextNode(line.slice(cursor)));
        code.append(row);
    }
    return pre;
}

function queryTokenDetails(sql) {
    const tokens = [...new Set(sql.match(/@(?:[12]!)?[\w!-]+@/g) ?? [])];
    if (!tokens.length) return null;
    const details = queryElement("details", "query-token-details");
    details.append(queryElement("summary", "", `占位符（${tokens.length}）`));
    const groups = new Map();
    for (const token of tokens) {
        const builtin = runtimeQueryTokens[token.toUpperCase()];
        const kind = builtin ? "框架标记" : token.startsWith("@1!") ? "系统上下文"
            : token.startsWith("@2!") ? "请求参数" : "段间占位符";
        if (!groups.has(kind)) groups.set(kind, []);
        groups.get(kind).push([token, builtin]);
    }
    for (const [name, entries] of groups) {
        const row = queryElement("div", "query-token-row");
        row.append(queryElement("strong", "", name));
        for (const [token, help] of entries) {
            const item = queryElement("code", "", token);
            if (help) item.title = help;
            row.append(item);
        }
        details.append(row);
    }
    return details;
}

function createQueryXmlView(locateSource) {
    const get = id => document.getElementById(id);
    const workspace = get("query-xml-workspace");
    const empty = get("query-xml-empty");
    const search = get("query-node-search");
    const directory = get("query-node-list");
    const sections = get("query-node-sections");
    const content = get("query-node-content");
    let root;
    let groupIndex;
    let sectionIndex;
    let activeNode;

    function renderDirectory() {
        directory.replaceChildren();
        const keyword = search.value.trim().normalize("NFKC").toLowerCase();
        for (const [index, group] of [root, ...root.children].entries()) {
            const label = describeQueryGroup(group.name)[0];
            const searchText = [group.name, group.description, label, ...group.children.map(child => child.name)].join(" ");
            if (!searchText.normalize("NFKC").toLowerCase().includes(keyword)) continue;
            const button = queryElement("button", "query-node-link");
            button.type = "button";
            button.dataset.index = index;
            button.setAttribute("aria-current", String(index === groupIndex));
            button.append(queryElement("code", "", group.name), queryElement("span", "", group.description || label));
            directory.append(button);
        }
        if (!directory.childElementCount) directory.append(queryElement("p", "query-no-nodes", "没有匹配的节点。"));
    }

    function renderDetail() {
        const group = groupIndex === 0 ? root : root.children[groupIndex - 1];
        const [label, help] = describeQueryGroup(group.name);
        const useChildren = groupIndex > 0 && group.children.length > 0;
        get("query-node-heading").textContent = `${group.name} · ${label}`;
        get("query-node-help").textContent = [group.description, help].filter(Boolean).join(" · ");
        sections.replaceChildren();
        sections.hidden = !useChildren;
        if (useChildren) {
            for (const [index, part] of group.children.entries()) {
                const [partLabel] = describeQueryPart(part.name, group.name);
                const button = queryElement("button", "", `${part.name} ${partLabel}`);
                button.type = "button";
                button.dataset.index = index;
                button.setAttribute("aria-pressed", String(index === sectionIndex));
                sections.append(button);
            }
        }
        const node = useChildren ? group.children[sectionIndex] : group;
        activeNode = node;
        get("query-locate-source").disabled = !Number.isInteger(node.offset);
        content.replaceChildren();
        const attributes = node.attributes.filter(([name]) => name !== "description");
        if (useChildren) {
            const [, explanation] = describeQueryPart(node.name, group.name);
            content.append(queryElement("p", "query-part-help", explanation));
            if (node.description)
                content.append(queryElement("p", "query-part-description", `原始说明：${node.description}`));
        }
        if (attributes.length) {
            const list = queryElement("dl", "query-attributes");
            for (const [name, value] of attributes) {
                const title = queryElement("dt", "", name);
                title.title = Object.hasOwn(queryAttributeHelp, name) ? queryAttributeHelp[name] : "XML 属性";
                list.append(title, queryElement("dd", "", value || "（空）"));
            }
            content.append(list);
        }
        if (groupIndex === 0) {
            content.append(queryElement("p", "query-part-description", `该定义包含 ${root.children.length} 个一级节点。`));
            return;
        }
        const lines = stripSqlIndent(node.text);
        content.append(lines.length ? highlightSql(lines) : queryElement("p", "query-no-sql", "此节点未配置 SQL 内容。"));
        const placeholders = queryTokenDetails(node.text);
        if (placeholders) content.append(placeholders);
    }

    function selectGroup(index) {
        groupIndex = index;
        const children = root.children[index - 1]?.children ?? [];
        sectionIndex = Math.max(0, children.findIndex(node => node.name === "Query"));
        renderDirectory();
        renderDetail();
    }

    search.addEventListener("input", () => { if (root) renderDirectory(); });
    directory.addEventListener("click", event => {
        const button = event.target.closest("[data-index]");
        if (!button) return;
        selectGroup(Number(button.dataset.index));
        directory.querySelector('[aria-current="true"]')?.focus({ preventScroll: true });
    });
    sections.addEventListener("click", event => {
        const button = event.target.closest("[data-index]");
        if (!button) return;
        sectionIndex = Number(button.dataset.index);
        renderDetail();
        sections.querySelector('[aria-pressed="true"]')?.focus({ preventScroll: true });
    });
    get("query-locate-source").addEventListener("click", () => {
        if (activeNode) locateSource(activeNode.offset, activeNode.name);
    });

    return {
        render(source, preferredGroup) {
            const lastGroup = root?.children[groupIndex - 1]?.name;
            const lastPart = activeNode?.name;
            root = parseQueryXml(source);
            workspace.hidden = !root;
            empty.hidden = Boolean(root);
            get("query-block-count").textContent = root ? `${root.children.length} 个查询节点` : "";
            if (!root) {
                empty.textContent = "当前 XML 无法解析，请切换到「原始 XML」检查结构。";
                return;
            }
            const group = root.children.findIndex(node => node.name === (lastGroup ?? preferredGroup));
            const initialIndex = group >= 0 ? group + 1 : root.children.length ? 1 : 0;
            selectGroup(initialIndex);
            if (lastGroup && root.children[initialIndex - 1]?.name === lastGroup) {
                const part = root.children[initialIndex - 1].children.findIndex(node => node.name === lastPart);
                if (part >= 0) {
                    sectionIndex = part;
                    renderDetail();
                }
            }
        }
    };
}
