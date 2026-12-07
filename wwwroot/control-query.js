"use strict";

const byId = id => document.getElementById(id);
const manager = byId("query-manager");
const form = byId("query-form");
const editor = byId("query-definition");
const status = byId("query-status");
const save = byId("save-query");
const reset = byId("reset-query");
const errorLabel = byId("query-error");
const retry = byId("retry-query");
const params = new URLSearchParams(location.search);
const endpoint = new URL(manager.dataset.url, location.href);
const context = new URLSearchParams({
    systemId: params.get("systemId"), number: params.get("number")
});
if (params.has("controlId")) context.set("controlId", params.get("controlId"));
endpoint.search = context;
const back = byId("query-back");
const fromTable = params.get("source") === "table";
const fromPage = !context.has("controlId");
const backUrl = new URL(fromPage ? back.dataset.manager : fromTable ? back.dataset.table : back.href, location.href);
backUrl.search = context;
back.href = backUrl;
if (fromTable) back.textContent = "← 表格配置";
if (fromPage) back.textContent = "← 页面管理器";
const ownerPageLink = byId("query-owner-page");
const ownerQuery = new URL(ownerPageLink.href, location.href);
const preview = byId("query-preview");
const previewUrl = new URL(preview.href, location.href);
previewUrl.search = new URLSearchParams({ systemId: params.get("systemId"), number: params.get("number") });
preview.href = previewUrl;

let data;
let original;
let busy = false;
let reloadRequired = false;
let viewMode = "outline";
const xmlView = createQueryXmlView((offset, name) => {
    showView("source");
    const line = editor.value.slice(0, offset).split("\n").length - 1;
    const lineHeight = parseFloat(getComputedStyle(editor).lineHeight) || 20;
    editor.focus();
    editor.setSelectionRange(offset, offset + name.length + 1);
    editor.scrollTop = Math.max(0, line * lineHeight - editor.clientHeight / 3);
});

async function request(options) {
    const response = await fetch(endpoint, options);
    const result = response.headers.get("content-type")?.includes("application/json") ? await response.json() : null;
    if (!response.ok || !result) throw Error(result?.message || "请求未完成，请重试。", { cause: response.status });
    return result;
}

function dirty() {
    return Boolean(original && !data.config?.locked && (
        form.elements.title.value !== original.title ||
        form.elements.stopped.checked !== original.stopped ||
        editor.value !== original.definition));
}

function updateActions() {
    const changed = dirty();
    byId("query-dirty").hidden = !changed;
    save.disabled = busy || reloadRequired || !changed;
    reset.disabled = busy || !changed;
}

function showView(view) {
    viewMode = view;
    const outline = view === "outline";
    byId("query-outline-view").hidden = !outline;
    byId("query-source-view").hidden = outline;
    byId("query-block-count").hidden = !outline;
    for (const button of byId("query-view-switch").querySelectorAll("button"))
        button.setAttribute("aria-pressed", String(button.dataset.view === view));
    if (outline) {
        const preferred = { tree: "TreeQuerySQL", page: "PageJSValueSQL", report: "TableQuerySQL" };
        xmlView.render(editor.value, preferred[data.binding.kind]);
    }
}

function setFields(values) {
    form.elements.title.value = values.title;
    form.elements.stopped.checked = values.stopped;
    editor.value = values.definition;
}

async function load(message = "") {
    data = await request();
    const binding = data.binding;
    const config = data.config;
    const tree = binding.kind === "tree";
    const page = binding.kind === "page";
    const table = binding.kind === "report";
    const controlName = binding.label && binding.label !== "false" ? binding.label : binding.name;
    byId("query-heading").textContent = tree ? "树控件查询" : page ? "页面查询" : "表格控件查询";
    byId("query-location").textContent = [binding.pageTitle, controlName || params.get("controlId")].filter(Boolean).join(" · ");
    byId("query-summary").hidden = false;
    byId("query-funcid").textContent = binding.funcId || "未绑定";
    byId("query-table").textContent = tree ? "sys_treesql" : "sys_reportsql";
    byId("query-binding-mode").textContent = page ? "页面编号（MCID）" : "控件查询编号（FuncID）";
    byId("query-record-state").textContent = !data.editable ? "动态或未绑定"
        : !config ? "尚未配置"
        : config.locked ? "已锁定"
        : [config.stopped ? "已标记停用" : "已配置", config.saveTime ? config.saveTime.replace("T", " ").slice(0, 19) : ""]
            .filter(Boolean).join(" · ");
    const shared = byId("query-shared");
    shared.hidden = !(data.references > 1);
    shared.textContent = page
        ? `此编号也被 ${data.references} 个表格控件引用。页面查询保存时会保留其表格取数节点。`
        : `此查询由 ${data.references} 个${tree ? "树" : "表格"}控件共用。修改会影响这些控件。`;
    ownerPageLink.hidden = !data.ownerPage;
    if (data.ownerPage) {
        const owner = data.ownerPage;
        const url = new URL(ownerQuery);
        url.search = new URLSearchParams({ systemId: owner.systemId, number: owner.number });
        ownerPageLink.href = url;
        ownerPageLink.textContent = `页面查询 · ${owner.title || owner.number}`;
    }
    byId("query-help").textContent = tree
        ? "按节点查看树查询和同一份 XML 中的其他定义。"
        : page ? "按 MCID 管理 PageJSValueSQL 和 ACT_* 等页面节点。"
        : "按控件 FuncID 管理 TableQuerySQL。页面初始化和业务动作在页面查询中维护。";
    byId("query-metadata-note").hidden = !(table && config);
    if (table && config && !data.ownerPage)
        byId("query-metadata-note").textContent = "标题和停用标记属于整条查询配置，此处可编辑表格取数节点。";
    else byId("query-metadata-note").textContent = "标题和停用标记属于整条查询配置，由页面查询入口维护。";
    retry.hidden = true;
    errorLabel.hidden = true;
    form.hidden = !data.editable;
    original = null;
    reloadRequired = false;
    if (!data.editable) {
        status.textContent = "请先在控件属性中保存固定的查询功能编号。";
        return;
    }
    setFields({ title: config?.title ?? (page ? binding.pageTitle : controlName) ?? "", stopped: config?.stopped ?? false, definition: data.definition });
    showView(data.hasScopeDefinition ? viewMode : "source");
    original = { title: form.elements.title.value, stopped: form.elements.stopped.checked, definition: editor.value };
    editor.readOnly = Boolean(config?.locked);
    updateMetadataAccess();
    save.hidden = reset.hidden = Boolean(config?.locked);
    updateActions();
    status.textContent = message || (config?.locked ? "此定义已锁定，可查看并复制。"
        : !data.hasScopeDefinition ? "当前范围尚无查询定义，可在原始 XML 中填写后保存。" : "");
}

function updateMetadataAccess() {
    const locked = Boolean(data.config?.locked);
    const sharedMetadata = data.binding.kind === "report" && Boolean(data.config);
    editor.readOnly = locked;
    form.elements.title.readOnly = form.elements.stopped.disabled = locked || sharedMetadata;
}

form.addEventListener("input", () => {
    errorLabel.hidden = true;
    updateActions();
});
byId("query-view-switch").addEventListener("click", event => {
    const button = event.target.closest("[data-view]");
    if (button) showView(button.dataset.view);
});
reset.addEventListener("click", () => {
    if (!original) return;
    setFields(original);
    showView(viewMode);
    errorLabel.hidden = true;
    updateActions();
});
form.addEventListener("submit", async event => {
    event.preventDefault();
    if (busy || reloadRequired || !dirty() || data.config?.locked) return;
    const config = data.config;
    const changedDefinition = !config || editor.value !== original.definition;
    const body = JSON.stringify({
        kind: data.binding.kind,
        funcId: data.binding.funcId,
        version: config?.version,
        title: form.elements.title.value,
        definition: changedDefinition ? editor.value : null,
        stopped: form.elements.stopped.checked
    });
    const token = form.elements.__RequestVerificationToken.value;
    busy = true;
    updateActions();
    errorLabel.hidden = true;
    editor.readOnly = form.elements.title.readOnly = form.elements.stopped.disabled = true;
    save.textContent = "正在保存…";
    try {
        await request({ method: "POST", headers: {
            "Content-Type": "application/json", RequestVerificationToken: token
        }, body });
        try { await load("查询已保存。原业务页面可能仍使用缓存，刷新运行缓存后可验证效果。"); }
        catch (error) {
            reloadRequired = true;
            retry.hidden = false;
            status.textContent = `已提交保存，重新读取失败。 ${error.message}`;
        }
    } catch (error) {
        if (error.cause === 409) retry.hidden = false;
        errorLabel.hidden = false;
        errorLabel.textContent = error.message;
    } finally {
        busy = false;
        updateMetadataAccess();
        save.textContent = "保存查询";
        updateActions();
    }
});

async function refresh() {
    if (busy || (dirty() && !window.confirm("重新加载会放弃未保存的修改。继续？"))) return;
    try { await load(); }
    catch (error) {
        status.textContent = error.message;
        retry.hidden = false;
    }
}
retry.addEventListener("click", refresh);
window.addEventListener("beforeunload", event => {
    if (dirty()) {
        event.preventDefault();
        event.returnValue = "";
    }
});
refresh();
