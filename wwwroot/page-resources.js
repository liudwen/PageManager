"use strict";

const byId = id => document.getElementById(id);
const manager = byId("resource-manager");
const form = byId("resource-form");
const dialog = byId("resource-dialog");
const status = byId("resource-status");
const errorLabel = byId("resource-error");
const pageQuery = new URLSearchParams(location.search);
const number = pageQuery.get("number");
const endpoint = new URL(manager.dataset.url, location.href);
endpoint.search = pageQuery;
for (const id of ["resource-back", "resource-preview"]) {
    const link = byId(id);
    const url = new URL(link.href);
    url.search = pageQuery;
    link.href = url;
}

const types = { 1: "外链 JavaScript", 2: "外链 CSS", 3: "内联 JavaScript", 4: "内联 CSS" };
let resources = [];
let original = null;
let busy = false;

function element(tag, text = "", className = "") {
    const node = document.createElement(tag);
    node.textContent = text;
    node.className = className;
    return node;
}

async function request(options) {
    const response = await fetch(endpoint, options);
    const result = response.headers.get("content-type")?.includes("application/json") ? await response.json() : null;
    if (!response.ok || !result) throw Error(result?.message || "请求未完成，请重试。");
    return result;
}

function isInline(type) {
    return type === 3 || type === 4;
}

function resourceText(resource) {
    if (!isInline(resource.type)) return resource.path || "未配置文件路径";
    const firstLine = resource.content.trim().split(/\r?\n/, 1)[0];
    return firstLine.length > 90 ? `${firstLine.slice(0, 90)}…` : firstLine || "未填写内联代码";
}

function render(message = "") {
    const query = byId("resource-search").value.trim().toLowerCase();
    const type = Number(byId("resource-type-filter").value);
    const matches = resources.filter(row =>
        (!type || row.type === type) &&
        [row.id, row.path, row.minPath].some(value => value.toLowerCase().includes(query)));
    const list = byId("resource-list");
    list.replaceChildren();
    const summary = !resources.length ? "此页面暂无扩展资源。"
        : !matches.length ? "没有符合条件的资源。"
        : matches.length === resources.length ? `共 ${resources.length} 项资源` : `${matches.length} / ${resources.length} 项资源`;
    status.textContent = [message, summary].filter(Boolean).join(" ");
    if (!matches.length) return;

    const table = element("table");
    table.setAttribute("aria-label", "页面资源列表");
    const header = element("thead");
    const headings = element("tr");
    for (const name of ["资源编号", "类型", "加载位置", "路径或代码", "停用标记", "操作"]) {
        const column = element("th", name);
        column.scope = "col";
        headings.append(column);
    }
    header.append(headings);
    const body = element("tbody");
    for (const resource of matches) {
        const row = element("tr");
        const position = element("td");
        const label = resource.placement === 1 ? "页头" : resource.placement === 0 ? "正文" : `位置 ${resource.placement}`;
        position.append(element("span", label, "resource-position"));
        const file = element("td", resourceText(resource), "resource-file");
        const mark = element("td", resource.stopped ? "已标记" : "—", resource.stopped ? "resource-marked" : "");
        const operation = element("td");
        const edit = element("button", "编辑");
        edit.type = "button";
        edit.setAttribute("aria-label", `编辑 ${resource.id}`);
        edit.addEventListener("click", () => openEditor(resource));
        operation.append(edit);
        row.append(element("td", resource.id), element("td", types[resource.type] ?? `类型 ${resource.type}`),
            position, file, mark, operation);
        body.append(row);
    }
    table.append(header, body);
    list.append(table);
}

async function load(message) {
    const response = await request();
    // The API returns IDs in database order. A stable sort groups page head before body.
    resources = response.resources.sort((left, right) => right.placement - left.placement);
    byId("resource-page-title").textContent = `${response.title || "未命名页面"} · 页面资源`;
    byId("resource-page-number").textContent = number;
    byId("resource-filter").hidden = false;
    byId("retry-resources").hidden = true;
    byId("add-resource").disabled = false;
    render(message);
}

function suggestId(placement) {
    const inSection = resources.filter(row => row.placement === placement);
    const used = new Set(resources.map(row => row.id.toLowerCase()));
    if (!inSection.length) {
        for (let order = 10; ; order += 10) {
            const id = `${number}_${order}`;
            if (id.length > 128) return "";
            if (!used.has(id.toLowerCase())) return id;
        }
    }
    const last = inSection.at(-1).id;
    const ending = /_(\d+)$/.exec(last);
    if (ending) {
        const incremented = String(Number(ending[1]) + 10);
        if (incremented.length === ending[1].length && incremented !== ending[1]) {
            const id = last.slice(0, -ending[1].length) + incremented;
            if (!used.has(id.toLowerCase())) return id;
        }
    }
    const id = `${last}_10`;
    return id.length <= 128 && !used.has(id.toLowerCase()) ? id : "";
}

function configureFields() {
    const inline = isInline(Number(form.elements.type.value));
    byId("resource-file-fields").hidden = inline;
    byId("resource-code-fields").hidden = !inline;
    form.elements.path.required = !inline;
    form.elements.content.required = inline;
}

function openEditor(row = null) {
    if (busy) return;
    original = row;
    const entry = row ?? { id: suggestId(0), type: 1, placement: 0, path: "", minPath: "", content: "", stopped: false };
    for (const name of ["id", "type", "placement", "path", "minPath", "content"])
        form.elements[name].value = String(entry[name]);
    form.elements.stopped.checked = entry.stopped;
    byId("resource-form-title").textContent = row ? "编辑页面资源" : "新建页面资源";
    byId("delete-resource").hidden = !row;
    errorLabel.hidden = true;
    configureFields();
    dialog.showModal();
}

function payload(action) {
    const content = form.elements.content.value;
    // The textarea normalizes line endings even when the user edits only resource metadata.
    const unchangedContent = original && original.content.replace(/\r\n?/g, "\n") === content;
    return {
        action, originalId: original?.id, version: original?.version,
        id: form.elements.id.value.trim(),
        type: Number(form.elements.type.value),
        placement: Number(form.elements.placement.value),
        path: form.elements.path.value,
        minPath: form.elements.minPath.value,
        content: unchangedContent ? original.content : content,
        stopped: form.elements.stopped.checked
    };
}

async function persist(action) {
    if (busy) return;
    const change = payload(action);
    const token = form.elements.__RequestVerificationToken.value;
    const controls = [...form.querySelectorAll("input:not([type=hidden]),select,textarea,button")];
    busy = true;
    for (const control of controls) control.disabled = true;
    errorLabel.hidden = true;
    try {
        await request({
            method: "POST",
            headers: { "Content-Type": "application/json", RequestVerificationToken: token },
            body: JSON.stringify(change)
        });
        dialog.close();
        try {
            await load(action === "delete" ? "已删除资源。" : "已保存资源。");
        } catch (error) {
            status.textContent = `更改已提交，重新读取失败。 ${error.message}`;
            byId("retry-resources").hidden = false;
        }
    } catch (error) {
        errorLabel.textContent = error.message;
        errorLabel.hidden = false;
    } finally {
        busy = false;
        for (const control of controls) control.disabled = false;
    }
}

byId("resource-search").addEventListener("input", () => render());
byId("resource-type-filter").addEventListener("change", () => render());
byId("add-resource").addEventListener("click", () => openEditor());
byId("resource-type").addEventListener("change", configureFields);
byId("close-resource").addEventListener("click", () => dialog.close());
dialog.addEventListener("cancel", event => { if (busy) event.preventDefault(); });
byId("delete-resource").addEventListener("click", () => {
    if (original && window.confirm(`删除资源「${original.id}」？此操作会移除此页面的资源引用。`)) persist("delete");
});
form.addEventListener("submit", event => {
    event.preventDefault();
    persist("save");
});

async function refresh() {
    try { await load(); }
    catch (error) {
        status.textContent = error.message;
        byId("retry-resources").hidden = false;
    }
}
byId("retry-resources").addEventListener("click", refresh);
refresh();
