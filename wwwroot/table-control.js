"use strict";

const byId = id => document.getElementById(id);
const manager = byId("table-manager");
const form = byId("config-form");
const dialog = byId("config-dialog");
const status = byId("table-status");
const action = byId("add-config");
const query = new URLSearchParams(location.search);
const endpoint = new URL(manager.dataset.url, location.href);
endpoint.search = query;
for (const id of ["back-structure", "table-preview", "table-query"]) {
    const link = byId(id);
    const target = new URL(link.href);
    target.search = id !== "table-preview" ? query
        : new URLSearchParams({ systemId: query.get("systemId"), number: query.get("number") });
    if (id === "table-query") target.searchParams.set("source", "table");
    link.href = target;
}

const sections = {
    table: { title: "表格设置", hint: "分页、选择方式和行操作由主配置提供。", fields: [
        "title", "pagesize", "selectmode", "shownumber", "autoselect", "showexport", "showselectall", "selectall"
    ] },
    columns: { title: "默认列", hint: "按表头行号和排序号显示。分组表头可留空绑定字段。", fields: [
        "orderno", "title", "field", "width", "align", "hide", "sort", "fixed"
    ] },
    overrides: { title: "列覆盖", hint: "覆盖按排序号应用在对应默认列上。删除覆盖后恢复默认列设置。", fields: [
        "orderno", "title", "field", "width", "align", "hide", "sort", "fixed"
    ] },
    filters: { title: "高级筛选", hint: "已有用户保存条件的筛选项可以停用。", fields: [
        "orderno", "title", "sfield", "ctype", "isstop"
    ] }
};
const names = {
    title: "标题", pagesize: "每页条数（0 关闭分页）", selectmode: "选择方式", shownumber: "显示行号",
    autoselect: "自动选中首行", showexport: "显示导出", selectall: "默认全选", showselectall: "显示全选入口",
    onclick: "单击行事件", ondblclick: "双击行事件", onrightclick: "右键事件",
    orderno: "排序号", field: "绑定字段", width: "列宽（像素）", align: "对齐方式", hide: "隐藏",
    sort: "允许排序", fixed: "固定位置", sfield: "排序字段", precison: "小数位数", rowno: "表头行号",
    rowspan: "跨行数", colspan: "跨列数", totalRow: "显示合计", rowmerge: "合并相同单元格",
    totaltext: "合计文字", templet: "渲染模板", titlestyle: "表头样式", titledes: "标题说明",
    ctype: "筛选控件类型", isstop: "停用", funcname: "功能名称", property: "扩展属性", sql: "选项来源"
};
const onOff = Object.entries({ 0: "关闭", 1: "启用" });
const choices = {
    selectmode: Object.entries({ 0: "无选择", 1: "单选", 2: "多选" }),
    align: [["left", "左对齐"], ["center", "居中"], ["right", "右对齐"]],
    fixed: [["", "不固定"], ["left", "固定在左侧"], ["right", "固定在右侧"]],
    ctype: ["1", "2", "3", "4", "5"].map(value => [value, `类型 ${value}`])
};
for (const name of ["shownumber", "autoselect", "showexport", "selectall", "showselectall",
    "hide", "sort", "totalRow", "rowmerge", "isstop"]) choices[name] = onOff;
choices.showexport = [["0", "关闭"], ["1", "模式 1"], ["2", "模式 2"], ["3", "模式 3"]];
const numeric = new Set(["pagesize", "orderno", "width", "precison", "rowno", "rowspan", "colspan"]);
const multiline = new Set(["property", "sql", "templet", "titlestyle", "titledes"]);
let section = "table";
let data;
let editRow;
let busy = false;

function make(tag, text = "") {
    const node = document.createElement(tag);
    node.textContent = text;
    return node;
}

async function request(options) {
    const response = await fetch(endpoint, options);
    const body = response.headers.get("content-type")?.includes("application/json") ? await response.json() : null;
    if (!response.ok || !body) throw Error(body?.message || "读取或保存失败，请重试。");
    return body;
}

function display(name, value) {
    if (name === "pagesize" && value === "0") return "关闭分页";
    return choices[name]?.find(([key]) => key === value)?.[1] ?? (value || "—");
}

function missingOverrides() {
    return data.columns.filter(column => !data.overrides.some(row => row.order === column.order));
}

function tableFacts() {
    const group = make("dl");
    group.className = "table-facts";
    const overrideValues = new Map(data.binding.property.split("^").filter(pair => pair.includes("="))
        .map(pair => [pair.slice(0, pair.indexOf("=")).trim(), pair.slice(pair.indexOf("=") + 1)]));
    for (const key of sections.table.fields) {
        const wrapper = make("div");
        const configured = display(key, data.table.values[key]);
        const effective = data.binding.type === 100 ? overrideValues.get(key) : undefined;
        const shown = data.binding.type === 101 && ["pagesize", "shownumber"].includes(key) ? "树表格不启用"
            : effective === undefined ? configured : `${display(key, effective)}（控件覆盖）`;
        wrapper.append(make("dt", names[key]),
            make("dd", shown));
        group.append(wrapper);
    }
    return group;
}

function renderRows() {
    const master = section === "overrides";
    const filter = section === "filters";
    const columns = filter
        ? ["排序号", "标题", "筛选字段", "控件类型", "状态"]
        : ["排序号", "表头行", "标题", "绑定字段", "列宽", "状态"];
    const body = make("tbody");
    const rows = [...data[section]];
    if (!filter) rows.sort((left, right) =>
        Number(left.values.rowno) - Number(right.values.rowno) || left.order - right.order);
    for (const entry of rows) {
        const value = entry.values;
        const overridden = !filter && data.overrides.some(row => row.order === entry.order);
        const missing = master && !data.columns.some(row => row.order === entry.order);
        const inactive = filter ? value.isstop === "1" : value.hide === "1";
        const state = filter ? (inactive ? "停用" : "启用") :
            missing ? "缺少默认列" : [inactive ? "隐藏" : "显示", overridden && !master ? "有覆盖" : ""].filter(Boolean).join(" · ");
        const cells = filter ? [entry.order, value.title, value.sfield, display("ctype", value.ctype), state]
            : [entry.order, value.rowno, value.title, value.field, value.width, state];
        const row = make("tr");
        if (inactive) row.className = "hidden-row";
        for (const cell of cells) row.append(make("td", cell || cell === 0 ? String(cell) : "—"));
        const edit = make("button", "编辑");
        edit.type = "button";
        edit.setAttribute("aria-label", `编辑 ${value.title || value.field || entry.order}`);
        edit.addEventListener("click", () => openConfig(entry));
        const actions = make("td");
        actions.append(edit);
        row.append(actions);
        body.append(row);
    }
    const header = make("thead");
    const headerRow = make("tr");
    for (const value of [...columns, "操作"]) {
        const cell = make("th", value);
        cell.scope = "col";
        headerRow.append(cell);
    }
    header.append(headerRow);
    const table = make("table");
    table.setAttribute("aria-label", sections[section].title);
    table.append(header, body);
    const scroll = make("div");
    scroll.className = "config-list";
    scroll.append(table);
    return scroll;
}

function render(message = "") {
    byId("table-tabs").hidden = !data.editable;
    byId("table-panel-head").hidden = !data.editable;
    byId("table-content").replaceChildren();
    if (!data.editable) {
        status.textContent = "此控件尚未绑定固定查询编号。请返回布局与控件，保存一个固定 FuncID 后再管理。";
        return;
    }
    for (const button of byId("table-tabs").querySelectorAll("button"))
        button.setAttribute("aria-pressed", String(button.dataset.section === section));
    byId("section-title").textContent = sections[section].title;
    byId("section-hint").textContent = sections[section].hint;
    action.textContent = section === "table" ? (data.table ? "编辑设置" : "创建主配置")
        : { columns: "＋ 新增列", overrides: "＋ 新建覆盖", filters: "＋ 新增筛选项" }[section];
    action.disabled = busy || (section !== "table" && !data.table) ||
        (section === "overrides" && !missingOverrides().length);
    if (section === "table" && data.table) byId("table-content").append(tableFacts());
    if (section !== "table" && data[section].length) byId("table-content").append(renderRows());
    const empty = { table: "此查询编号还没有表格主配置。", columns: "暂无默认列。", overrides: "暂无列覆盖。", filters: "暂无高级筛选项。" };
    const hint = section !== "table" && !data.table ? "请先创建表格主配置。"
        : section === "table" ? (!data.table ? empty.table : "")
        : !data[section].length ? empty[section] : `共 ${data[section].length} 项`;
    status.textContent = [message, hint].filter(Boolean).join(" ");
}

async function load(message) {
    data = await request();
    const binding = data.binding;
    byId("table-title").textContent = binding.label && binding.label !== "false" ? binding.label : binding.name || "表格配置";
    byId("table-location").textContent = `${binding.pageTitle} · ${binding.name || query.get("controlId")}`;
    byId("table-summary").hidden = false;
    byId("table-query").hidden = !data.editable;
    byId("function-id").textContent = binding.funcId || "未绑定";
    byId("table-type").textContent = binding.type === 101 ? "树表格" : "普通表格";
    byId("query-state").textContent = !data.editable ? "动态或未绑定" : data.hasQuery ? "已有启用的查询" : "未找到启用的查询";
    const shared = byId("shared-table");
    shared.hidden = !(data.uses > 1);
    shared.textContent = `此 FuncID 被 ${data.uses} 个表格控件引用，保存后会影响这些控件。`;
    byId("retry-table").hidden = true;
    render(message);
}

function showFields(values, lockedOrder = false) {
    const fields = byId("config-fields");
    const extra = byId("config-extra");
    fields.replaceChildren();
    extra.replaceChildren();
    const first = sections[section].fields;
    for (const key of [...first, ...Object.keys(values).filter(key => !first.includes(key))]) {
        const box = make("div");
        const label = make("label", key === "sfield" && section === "filters" ? "筛选字段" : names[key]);
        const input = make(choices[key] ? "select" : multiline.has(key) ? "textarea" : "input");
        input.name = key;
        input.id = `table-field-${key}`;
        label.htmlFor = input.id;
        if (choices[key]) {
            const options = choices[key];
            for (const [id, name] of options) input.add(new Option(name, id));
            if (!options.some(([id]) => id === values[key])) input.add(new Option(`当前值（${values[key]}）`, values[key]));
        }
        if (numeric.has(key)) {
            input.inputMode = "numeric";
            input.required = true;
            input.pattern = "-?[0-9]+";
        }
        if (section === "filters" && ["sfield", "title"].includes(key)) input.required = true;
        if (key === "orderno" && lockedOrder) input.readOnly = true;
        input.value = values[key];
        if (multiline.has(key)) box.className = "wide";
        box.append(label, input);
        (first.includes(key) ? fields : extra).append(box);
    }
    byId("config-advanced").hidden = !extra.childElementCount;
}

function nextOrder(rows) {
    let suggested = 10;
    const used = new Set(rows.map(row => row.order));
    while (used.has(suggested)) suggested += 10;
    return String(suggested);
}

function openConfig(row) {
    if (busy) return;
    editRow = row ?? null;
    byId("config-error").hidden = true;
    byId("config-advanced").open = false;
    byId("config-title").textContent = section === "table"
        ? (row ? "编辑表格设置" : "创建表格主配置")
        : `${row ? "编辑" : "新增"}${{ columns: "默认列", overrides: "列覆盖", filters: "筛选项" }[section]}`;
    byId("remove-config").hidden = !row || section === "table";
    const picker = byId("base-column-picker");
    picker.hidden = section !== "overrides" || Boolean(row);
    if (!picker.hidden) {
        const available = missingOverrides();
        if (!available.length) return;
        byId("base-column").replaceChildren(...available.map(column =>
            new Option(`${column.order} · ${column.values.title || column.values.field || "未命名列"}`, column.order)));
        showFields(available[0].values, true);
    } else {
        const values = { ...(row?.values ?? data.defaults[section]) };
        if (!row && section !== "table") values.orderno = nextOrder(data[section]);
        showFields(values, section === "overrides");
    }
    dialog.showModal();
}

async function persist(operation) {
    if (busy) return;
    const values = Object.fromEntries(new FormData(form));
    const token = values.__RequestVerificationToken;
    delete values.__RequestVerificationToken;
    busy = true;
    const save = byId("save-config");
    const cancel = byId("close-config");
    const remove = byId("remove-config");
    save.disabled = cancel.disabled = remove.disabled = true;
    byId("config-error").hidden = true;
    try {
        await request({
            method: "POST",
            headers: { "Content-Type": "application/json", RequestVerificationToken: token },
            body: JSON.stringify({
                section, action: operation, funcId: data.binding.funcId, order: editRow?.order,
                version: editRow?.version, values
            })
        });
        dialog.close();
        try { await load(operation === "delete" ? "已删除配置。" : "已保存配置。"); }
        catch (error) {
            status.textContent = `更改已提交，重新读取失败。 ${error.message}`;
            byId("retry-table").hidden = false;
        }
    } catch (error) {
        const message = byId("config-error");
        message.textContent = error.message;
        message.hidden = false;
    } finally {
        busy = false;
        save.disabled = cancel.disabled = remove.disabled = false;
        action.disabled = (section !== "table" && !data.table) ||
            (section === "overrides" && !missingOverrides().length);
    }
}

byId("table-tabs").addEventListener("click", event => {
    const button = event.target.closest("[data-section]");
    if (!button || busy) return;
    section = button.dataset.section;
    render();
});
byId("base-column").addEventListener("change", event => {
    const selected = data.columns.find(column => String(column.order) === event.target.value);
    if (selected) showFields(selected.values, true);
});
dialog.addEventListener("cancel", event => { if (busy) event.preventDefault(); });
action.addEventListener("click", () => openConfig(section === "table" ? data.table : null));
byId("close-config").addEventListener("click", () => dialog.close());
byId("remove-config").addEventListener("click", () => {
    const values = editRow?.values;
    if (values && window.confirm(`删除「${values.title || values.field || values.orderno}」？`)) persist("delete");
});
form.addEventListener("submit", event => {
    event.preventDefault();
    persist("save");
});

async function refresh() {
    try { await load(); }
    catch (error) {
        status.textContent = error.message;
        byId("retry-table").hidden = false;
    }
}
byId("retry-table").addEventListener("click", refresh);
refresh();
