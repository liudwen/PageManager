"use strict";

const byId = id => document.getElementById(id);
const designer = byId("designer");
const form = byId("node-form");
const canvas = byId("canvas");
const outline = byId("outline-list");
const fields = byId("node-fields");
const advanced = byId("advanced-fields");
const status = byId("designer-status");
const errorMessage = byId("node-error");
const deleteDialog = byId("confirm-delete");
const query = new URLSearchParams(location.search);
const context = new URLSearchParams({ systemId: query.get("systemId"), number: query.get("number") });
const endpoint = new URL(designer.dataset.url, location.href);
endpoint.search = context;
for (const id of ["back-to-pages", "runtime-preview"]) {
    const link = byId(id);
    const url = new URL(link.href);
    url.search = context;
    link.href = url;
}

const positions = { "-1": "标签页", 0: "中央", 1: "顶部", 2: "右侧", 3: "底部", 4: "左侧" };
const positionClass = { 0: "center", 1: "north", 2: "east", 3: "south", 4: "west" };
const positionOrder = ["1", "4", "0", "2", "3"];
const kinds = { layout: "布局", control: "控件" };
const controlTypes = {
    0: "自定义 HTML", 1: "单行文本", 2: "多行文本", 3: "普通下拉", 4: "日期与时间",
    5: "单选组", 6: "复选组", 7: "隐藏字段", 8: "参照选择", 9: "数字录入", 10: "文件上传",
    11: "按钮", 12: "按钮组", 13: "联动下拉", 14: "下拉表格", 15: "可输下拉", 16: "下拉树",
    17: "颜色选择", 18: "显示标签", 100: "普通表格", 101: "树表格", 102: "树",
    103: "工具栏", 104: "右键菜单", 105: "快捷查询", 106: "日期范围",
    107: "遮罩面板", 108: "快速筛选容器", 109: "字段分组", 110: "表格单元格"
};
const labels = {
    parentid: "父布局", orderno: "排序号", position: "位置", caption: "区域标题", split: "显示分隔条",
    toggle: "可折叠", style: "区域样式", splitstyle: "分隔条样式", property: "扩展属性",
    layid: "所属区域或容器", orderid: "排序号", ctype: "控件类型", ctrl: "控件名称", label: "显示标签",
    field: "绑定字段", width: "宽度或组件参数", labelwidth: "标签宽度", inputwidth: "输入区宽度",
    inputheight: "输入区高度", entityid: "数据实体编号", colid: "字段引用编号", alias: "别名",
    refctrl: "关联控件名称", issave: "参与保存", verify: "校验规则", value: "默认值",
    html: "HTML 内容", sql: "查询或选项定义", initjs: "初始化脚本或参数", onchange: "值变化处理",
    onkeyup: "按键处理", memo: "备注"
};
const basic = {
    layout: ["caption", "parentid", "position", "orderno", "split", "toggle"],
    control: ["label", "ctrl", "ctype", "layid", "orderid", "field", "width", "issave"]
};
const multiline = new Set(["style", "splitstyle", "property", "html", "sql", "initjs", "onchange", "onkeyup"]);
const switches = new Set(["split", "toggle", "issave"]);
const wideFields = new Set(["caption", "parentid", "layid", "ctrl", "label", "ctype", "refctrl"]);
const controlParents = new Set(["107", "108", "109"]);
const collator = new Intl.Collator("zh-CN", { numeric: true });
const compactScreen = window.matchMedia("(max-width: 830px)");
let page;
let draft;
let dragged;
let busy = false;
let filter = "all";
const tabSelections = new Map();

function element(tag, className = "", text = "") {
    const node = document.createElement(tag);
    node.className = className;
    node.textContent = text;
    return node;
}

function same(left, right) {
    return left.toLowerCase() === right.toLowerCase();
}

function title(node) {
    return node.kind === "layout" ? node.values.caption || positions[node.values.position] || "区域"
        : (node.values.label !== "false" && node.values.label) || node.values.ctrl || controlTypes[node.values.ctype] || "控件";
}

function kindLabel(node) {
    return node.kind === "layout" ? positions[node.values.position] || `位置 ${node.values.position}`
        : controlTypes[node.values.ctype] || `类型 ${node.values.ctype}`;
}

function isTab(node) {
    return node?.kind === "layout" && node.values.position === "-1";
}

function layoutOrder(node) {
    return /^-?\d+$/.test(node.values.orderno) ? BigInt(node.values.orderno) : 0n;
}

function nodeKey(node) {
    return `${node.kind}:${node.id ?? "new"}`;
}

function allNodes() {
    return [...page.layouts, ...page.controls];
}

function liveNodes() {
    const nodes = allNodes().filter(node => node !== draft?.original);
    if (draft) nodes.push(nestedTabConversion() ? draft.original : draft);
    return nodes.sort((left, right) => {
        if (left.kind !== right.kind) return left.kind === "layout" ? -1 : 1;
        // Layout order is numeric in SQL. Control order is stored and interpreted as text.
        if (left.kind !== "layout") return left.values.orderid.localeCompare(right.values.orderid);
        const difference = layoutOrder(left) - layoutOrder(right);
        return difference < 0n ? -1 : difference > 0n ? 1 : (left.id || "").localeCompare(right.id || "");
    });
}

function nestedTabConversion() {
    const original = draft?.original;
    return isTab(draft) && original && !isTab(original) && same(parentId(original), parentId(draft)) &&
        page.layouts.some(node => node !== original && !isTab(node) && same(parentId(node), parentId(original)));
}

function innerTabGroup(region) {
    const children = page.layouts.filter(node => same(parentId(node), region.id));
    return children.length > 0 && children.every(isTab);
}

function parentId(node) {
    return node.values[node.kind === "layout" ? "parentid" : "layid"];
}

function ancestorsOf(node, nodes) {
    const chain = [];
    const visited = new Set();
    while (node && !visited.has(node)) {
        chain.push(node);
        visited.add(node);
        const id = parentId(node);
        node = nodes.find(candidate => candidate.id && same(candidate.id, id)) ??
            nodes.find(candidate => candidate.id && candidate.kind === "control" &&
                candidate.values.ctype === "110" && id.toLowerCase().startsWith(candidate.id.toLowerCase() + "_") &&
                /^R[1-9]\d*C[1-9]\d*$/i.test(id.slice(candidate.id.length + 1)));
    }
    return chain;
}

function revealTabPath(node) {
    if (node === draft && nestedTabConversion()) node = draft.original;
    for (const ancestor of ancestorsOf(node, liveNodes())) {
        if (isTab(ancestor)) tabSelections.set(parentId(ancestor).toLowerCase(), nodeKey(ancestor));
    }
}

function cellIds(node, nodes) {
    if (node.values.ctype !== "110") return [];
    const ids = new Set(nodes.filter(child => child.kind === "control")
        .map(parentId).filter(id => id.toLowerCase().startsWith(node.id.toLowerCase() + "_")
            && /^R[1-9]\d*C[1-9]\d*$/i.test(id.slice(node.id.length + 1))));
    const parts = node.values.initjs.split(",");
    const [rows, columns] = parts.length === 1 ? [1, 1] : parts.map(Number);
    if (Number.isInteger(rows) && Number.isInteger(columns) && rows > 0 && columns > 0 && rows * columns <= 100) {
        for (let row = 1; row <= rows; row++) {
            for (let column = 1; column <= columns; column++) ids.add(`${node.id}_R${row}C${column}`);
        }
    }
    return [...ids].sort(collator.compare);
}

function dropTarget(target, id, accepts = () => true) {
    target.classList.add("drop-target");
    target.addEventListener("dragover", event => {
        if (!dragged || !accepts(dragged)) return;
        event.preventDefault();
        event.stopPropagation();
        event.dataTransfer.dropEffect = "move";
        target.classList.add("is-over");
    });
    target.addEventListener("dragleave", event => {
        if (!target.contains(event.relatedTarget)) target.classList.remove("is-over");
    });
    target.addEventListener("drop", event => {
        if (!dragged) return;
        event.preventDefault();
        event.stopPropagation();
        target.classList.remove("is-over");
        if (accepts(dragged)) {
            if (openDraft(dragged)) {
                draft.values[draft.kind === "layout" ? "parentid" : "layid"] = id;
                revealTabPath(draft);
                showInspector();
                status.textContent = "已调整位置，保存后生效。";
            }
        } else {
            status.textContent = "请将配置项拖到适用的布局区域或容器。";
        }
    });
}

function nodeButton(node, className, text) {
    const button = element("button", className);
    button.type = "button";
    button.dataset.nodeKey = nodeKey(node);
    button.setAttribute("aria-current", String(node === draft || (node === draft?.original && nestedTabConversion())));
    button.title = node.id ? `${text} · ${node.id}` : text;
    button.append(element("span", "node-name", text));
    button.addEventListener("click", () => {
        if (!openDraft(node)) return;
        if (compactScreen.matches) {
            showPane("inspector");
            byId("inspector-title").focus({ preventScroll: true });
        } else {
            const otherPanel = className === "outline-node" ? canvas : outline;
            otherPanel.querySelector('[aria-current="true"]')?.scrollIntoView({ block: "nearest", inline: "nearest" });
        }
    });
    if (node.id && !busy) {
        button.draggable = true;
        button.addEventListener("dragstart", event => {
            dragged = node.original ?? node;
            event.dataTransfer.effectAllowed = "move";
            event.dataTransfer.setData("text/plain", node.id);
        });
        button.addEventListener("dragend", () => {
            dragged = null;
            canvas.querySelectorAll(".is-over").forEach(target => target.classList.remove("is-over"));
        });
    }
    return button;
}

function renderDesign() {
    if (!page) return;
    const nodes = liveNodes();
    const visited = new Set();
    const keyword = byId("node-search").value.trim().toLowerCase();
    const active = document.activeElement;
    const focusedPanel = outline.contains(active) ? outline : canvas.contains(active) ? canvas : null;
    const key = active?.dataset.nodeKey;
    outline.replaceChildren();
    canvas.replaceChildren();
    renderCanvas(nodes, keyword, visited);
    if (focusedPanel && key) {
        focusedPanel.querySelector(`[data-node-key="${CSS.escape(key)}"]`)?.focus({ preventScroll: true });
    }
}

function renderCanvas(nodes, keyword, visited) {
    const root = element("div", "canvas-root");
    dropTarget(root, "0");
    canvas.append(root);
    const byParent = new Map();
    for (const node of nodes) {
        const key = parentId(node).toLowerCase();
        if (!byParent.has(key)) byParent.set(key, []);
        byParent.get(key).push(node);
    }

    function renderGroup(parent, destination, depth) {
        const children = (byParent.get(parent.toLowerCase()) || []).filter(node => !visited.has(node));
        const layouts = children.filter(node => node.kind === "layout");
        const controls = children.filter(node => node.kind === "control");
        if (isTab(layouts[0])) {
            renderTabs(parent, layouts, destination, depth);
        } else if (layouts.length) {
            const group = element("div", "canvas-group canvas-grid");
            destination.append(group);
            layouts.sort((left, right) =>
                positionOrder.indexOf(left.values.position) - positionOrder.indexOf(right.values.position));
            layouts.forEach(node => renderNode(node, group, depth));
        }
        if (controls.length) {
            const group = element("div", "control-grid");
            destination.append(group);
            controls.forEach(node => renderNode(node, group, depth));
        }
    }

    function renderTabs(parent, layouts, destination, depth) {
        const group = element("div", "canvas-tabs");
        const bar = element("div", "canvas-tab-bar");
        const list = element("div", "canvas-tab-list");
        list.setAttribute("role", "tablist");
        list.setAttribute("aria-label", "布局标签页");
        bar.append(list);
        const add = element("button", "canvas-tab-add", "＋ 标签页");
        add.type = "button";
        add.disabled = busy;
        add.addEventListener("click", () => newTab(parent));
        bar.append(add);
        group.append(bar);
        destination.append(group);
        const tabs = [];
        const panels = [];
        const groupKey = parent.toLowerCase();
        function activate(index, focus = false) {
            tabSelections.set(groupKey, nodeKey(layouts[index]));
            tabs.forEach((tab, current) => {
                const active = current === index;
                tab.setAttribute("aria-selected", String(active));
                tab.tabIndex = active ? 0 : -1;
                panels[current].hidden = !active;
            });
            if (focus) tabs[index].focus();
        }
        for (const [index, node] of layouts.entries()) {
            const tab = element("button", "canvas-tab");
            const tabId = `canvas-tab-${node.id ?? "draft"}`;
            tab.type = "button";
            tab.id = tabId;
            tab.setAttribute("role", "tab");
            tab.setAttribute("aria-controls", `${tabId}-panel`);
            tab.append(element("span", "node-name", title(node)));
            if (node.values.split === "1") tab.append(element("span", "canvas-tab-marker", "默认"));
            tab.addEventListener("click", () => activate(index));
            tab.addEventListener("keydown", event => {
                const last = layouts.length - 1;
                const next = { ArrowLeft: index > 0 ? index - 1 : last,
                    ArrowRight: index < last ? index + 1 : 0, Home: 0, End: last }[event.key];
                if (next === undefined) return;
                event.preventDefault();
                activate(next, true);
            });
            list.append(tab);
            tabs.push(tab);
            const panel = element("div", "canvas-tab-panel");
            panel.id = `${tabId}-panel`;
            panel.setAttribute("role", "tabpanel");
            panel.setAttribute("aria-labelledby", tabId);
            group.append(panel);
            panels.push(panel);
            renderNode(node, panel, depth);
        }
        const selected = layouts.findIndex(node => nodeKey(node) === tabSelections.get(groupKey));
        activate(selected >= 0 ? selected : Math.max(0, layouts.findIndex(node => node.values.split === "1")));
    }

    function renderNode(node, destination, depth) {
        if (visited.has(node)) return;
        visited.add(node);
        if ((filter === "all" || filter === node.kind) &&
            [title(node), node.id || "", node.values.ctrl || "", kindLabel(node)].some(value => value.toLowerCase().includes(keyword))) {
            const row = element("div", "outline-entry");
            row.style.setProperty("--depth", Math.min(depth, 5));
            const button = nodeButton(node, "outline-node", title(node));
            const icon = element("span", `node-symbol ${node.kind}`, isTab(node) ? "▤" : node.kind === "layout" ? "▦" : "·");
            icon.setAttribute("aria-hidden", "true");
            button.prepend(icon);
            button.append(element("span", "kind-label", kindLabel(node)));
            row.append(button);
            outline.append(row);
        }

        if (node.kind === "layout") {
            const region = element("section", `design-region ${positionClass[node.values.position] || "extra"}`);
            const heading = nodeButton(node, "region-title", title(node));
            heading.append(element("span", "kind-label", kindLabel(node)));
            region.append(heading);
            destination.append(region);
            if (node.id) {
                dropTarget(region, node.id);
                renderGroup(node.id, region, depth + 1);
            }
            return;
        }

        const control = element("div", "design-control");
        if (["107", "108", "109", "110"].includes(node.values.ctype) || (node.id && byParent.has(node.id.toLowerCase())))
            control.classList.add("is-container");
        const chip = nodeButton(node, "control-chip", title(node));
        chip.append(element("span", "kind-label", kindLabel(node)));
        control.append(chip);
        destination.append(control);
        if (!node.id) return;
        if (["107", "108", "109"].includes(node.values.ctype))
            dropTarget(control, node.id, item => item.kind === "control");
        renderGroup(node.id, control, depth + 1);
        for (const cell of cellIds(node, nodes)) {
            const box = element("div", "design-cell", cell.slice(node.id.length + 1));
            dropTarget(box, cell, item => item.kind === "control");
            renderGroup(cell, box, depth + 1);
            control.append(box);
        }
    }

    renderGroup("0", root, 0);
    const detached = nodes.filter(node => !visited.has(node));
    if (detached.length) {
        root.append(element("strong", "design-section-label", "未归入主布局的配置"));
        detached.forEach(node => renderNode(node, root, 0));
    }
    if (!nodes.length) root.append(element("p", "panel-empty", "空白页面，可新建布局区域或直接添加控件。"));
    if (!outline.children.length)
        outline.append(element("p", "panel-empty", keyword || filter !== "all" ? "没有匹配的配置项。" : "暂无配置项。"));
}

function choiceList(key) {
    if (key === "ctype") return Object.entries(controlTypes).map(([id, name]) => [id, `${id} · ${name}`]);
    if (key === "position") return Object.entries(positions);
    if (key === "split" && isTab(draft)) return [["0", "普通标签页"], ["1", "默认打开"]];
    if (switches.has(key)) return [["0", "关闭"], ["1", "启用"]];
    if (!["parentid", "layid"].includes(key)) return null;
    const nodes = allNodes().filter(node => node !== draft.original);
    const options = [["0", key === "layid" && !page.layouts.length ? "页面根层（直接放置控件）" : "页面根层"]];
    for (const node of nodes) {
        if (node.kind === "layout" || (key === "layid" && controlParents.has(node.values.ctype)))
            options.push([node.id, `${title(node)}（${node.id}）`]);
        if (key === "layid") {
            for (const cell of cellIds(node, nodes)) options.push([cell, `${title(node)} · ${cell.slice(node.id.length + 1)}`]);
        }
    }
    return options;
}

function showInspector() {
    form.hidden = !draft;
    byId("inspector-empty").hidden = Boolean(draft);
    errorMessage.hidden = true;
    if (draft) {
        byId("node-kind").textContent = draft.id ? kinds[draft.kind] : `新建${kinds[draft.kind]}`;
        byId("node-title").textContent = title(draft);
        byId("node-id").textContent = draft.id || "保存后生成编号";
        byId("delete-node").hidden = !draft.id;
        fields.replaceChildren();
        advanced.replaceChildren();
        const conversion = nestedTabConversion();
        const existingGroup = conversion && innerTabGroup(draft.original);
        const common = conversion ? ["position", "parentid", ...(existingGroup ? [] : ["caption"])]
            : hasManagedQuery() ? [...basic[draft.kind], "sql"] : basic[draft.kind];
        const keys = conversion ? common : [...common, ...Object.keys(draft.values).filter(key => !common.includes(key))];
        byId("advanced-settings").hidden = conversion;
        for (const key of keys) {
            if (key === "split" && initializesRootTabs()) continue;
            const binding = key === "sql" && hasManagedQuery();
            const holder = element("div", wideFields.has(key) || multiline.has(key) ? "field-wide" : "");
            const label = element("label", "", binding ? "查询功能编号（FuncID）"
                : key === "split" && isTab(draft) ? "默认打开"
                : key === "caption" && conversion ? "首个标签页标题" : labels[key]);
            const value = draft.values[key];
            const choices = choiceList(key);
            const input = element(choices ? "select" : multiline.has(key) && !binding ? "textarea" : "input");
            input.id = `field-${key}`;
            input.name = key;
            label.htmlFor = input.id;
            if (choices) {
                if (!choices.some(([id]) => id === value)) choices.push([value, `当前值（${value}）`]);
                for (const [id, labelText] of choices) input.add(new Option(labelText, id));
            }
            input.value = value;
            input.required = ["orderno", "orderid"].includes(key) || (!draft.id && isTab(draft) && key === "caption");
            if (key === "ctrl" && !draft.id) input.placeholder = "留空时自动生成";
            input.addEventListener("input", () => {
                draft.values[key] = input.value;
                byId("node-title").textContent = title(draft);
                updateEditState();
                updateTableLink();
            });
            input.addEventListener("change", () => {
                if (["ctype", "position", "parentid"].includes(key)) {
                    const advancedOpen = byId("advanced-settings").open;
                    revealTabPath(draft);
                    showInspector();
                    byId("advanced-settings").open = advancedOpen;
                    byId(`field-${key}`).focus({ preventScroll: true });
                } else {
                    if (key === "layid") revealTabPath(draft);
                    renderDesign();
                }
            });
            holder.append(label, input);
            (common.includes(key) ? fields : advanced).append(holder);
        }
    }
    updateEditState();
    updateTableLink();
    renderDesign();
}

function isTableControl() {
    return draft?.kind === "control" && ["100", "101"].includes(draft.values.ctype);
}

function hasManagedQuery() {
    return isTableControl() || (draft?.kind === "control" && draft.values.ctype === "102");
}

function updateTableLink() {
    const action = byId("table-config-action");
    const link = byId("table-config-link");
    const queryLink = byId("control-query-link");
    const hint = byId("table-config-hint");
    action.hidden = !hasManagedQuery();
    if (action.hidden) return;
    const savedBinding = draft.id && draft.original?.values.ctype === draft.values.ctype &&
        draft.original.values.sql === draft.values.sql;
    link.hidden = !savedBinding || !isTableControl();
    queryLink.hidden = !savedBinding;
    hint.hidden = Boolean(savedBinding);
    if (savedBinding) {
        for (const [element, path] of [[link, designer.dataset.table], [queryLink, designer.dataset.query]]) {
            const target = new URL(path, location.href);
            target.search = new URLSearchParams(context);
            target.searchParams.set("controlId", draft.id);
            element.href = target;
        }
        queryLink.textContent = isTableControl() ? "管理表格查询 ↗" : "管理树查询 ↗";
    }
}

function isDirty() {
    return Boolean(draft && (!draft.original || JSON.stringify(draft.values) !== JSON.stringify(draft.original.values)));
}

function updateEditState() {
    const indicator = byId("edit-state");
    indicator.hidden = !draft || (!busy && !isDirty());
    indicator.textContent = busy ? "正在保存…" : "未保存";
    const save = byId("save-node");
    save.disabled = busy || !isDirty();
    if (!busy) save.textContent = initializesRootTabs() ? "创建标签组"
        : nestedTabConversion() ? (innerTabGroup(draft.original) ? "打开已有标签组" : "转换为标签组") : "保存更改";
    updateTabProperties();
}

function updateTabProperties() {
    const panel = byId("tab-properties");
    panel.hidden = !isTab(draft);
    if (panel.hidden) return;
    const button = byId("set-default-tab");
    if (initializesRootTabs()) {
        byId("tab-state").textContent = "保存时会将原有控件放入默认打开的「原页面内容」，并创建当前标签页。";
        button.hidden = true;
        return;
    }
    if (nestedTabConversion()) {
        byId("tab-state").textContent = innerTabGroup(draft.original)
            ? "此区域已有标签组，继续会打开其中的标签页。"
            : "同层已有普通布局。转换将保留此区域及其位置，把原有内容放进首个标签页。";
        button.hidden = true;
        return;
    }
    const group = page.layouts.filter(node => isTab(node) && same(parentId(node), parentId(draft)));
    const defaults = group.filter(node => node.values.split === "1");
    byId("tab-state").textContent = !draft.id ? "同一父布局下的标签页按排序号排列。"
        : defaults.length > 1 ? "此组配置了多个默认项，可将当前标签页设为唯一默认项。"
        : defaults.length === 0 ? "此组尚未设置默认标签页。"
        : defaults[0].id === draft.id ? "当前标签页是默认打开项。" : "可将当前标签页设为默认打开项。";
    button.hidden = !draft.id || !isTab(draft.original) || (defaults.length === 1 && defaults[0].id === draft.id);
    button.disabled = busy || isDirty();
}

function showPane(pane) {
    designer.dataset.pane = pane;
    for (const button of byId("workspace-switch").querySelectorAll("button"))
        button.setAttribute("aria-pressed", String(button.dataset.pane === pane));
}

function canDiscard() {
    return !isDirty() || window.confirm("当前配置有未保存的修改，放弃这些修改？");
}

function openDraft(node) {
    if (busy) return false;
    if (node === draft || node === draft?.original) {
        revealTabPath(draft);
        renderDesign();
        return true;
    }
    if (!canDiscard()) return false;
    draft = { ...node, original: node, values: { ...node.values } };
    revealTabPath(draft);
    byId("advanced-settings").open = false;
    showInspector();
    form.querySelector(".inspector-body").scrollTop = 0;
    return true;
}

function rootHasDirectControls() {
    return page?.layouts.length === 0 && page.controls.some(node => parentId(node) === "0");
}

function initializesRootTabs() {
    return isTab(draft) && !draft.id && parentId(draft) === "0" && rootHasDirectControls();
}

function newTab(parent) {
    if (!page || busy) return;
    if (parent === undefined) {
        const selected = draft?.original;
        const chain = selected ? ancestorsOf(selected, allNodes()) : [];
        const layout = chain.find(node => node.kind === "layout");
        parent = layout ? (isTab(layout) ? parentId(layout) : layout.id)
            : page.layouts.find(isTab)?.values.parentid ?? "0";
    }
    const siblings = page.layouts.filter(node => same(parentId(node), parent));
    const initializeRoot = parent === "0" && rootHasDirectControls();
    if (siblings.some(node => !isTab(node)) ||
        (!initializeRoot && page.controls.some(node => same(parentId(node), parent)))) {
        status.textContent = "请选择空布局区域，或在已有的标签组中新增标签页。";
        if (compactScreen.matches) showPane("canvas");
        return;
    }
    if (!canDiscard()) return;
    const highest = siblings.reduce((max, node) => layoutOrder(node) > max ? layoutOrder(node) : max, 0n);
    const values = { ...page.defaults.layout, parentid: parent, position: "-1",
        orderno: String(highest + 10n), split: initializeRoot || siblings.some(node => node.values.split === "1") ? "0" : "1" };
    draft = { kind: "layout", id: null, values };
    revealTabPath(draft);
    byId("advanced-settings").open = false;
    if (compactScreen.matches) showPane("inspector");
    showInspector();
    form.querySelector(".inspector-body").scrollTop = 0;
    byId("field-caption").focus();
}

function suggestedControlName() {
    const names = new Set(page.controls.map(node => node.values.ctrl.toLowerCase()));
    let sequence = 1;
    while (names.has(`c_control_${sequence}`)) sequence++;
    return `c_Control_${sequence}`;
}

function newItem(kind, target) {
    if (!page || busy || !canDiscard()) return;
    const values = { ...page.defaults[kind] };
    const selection = draft?.original;
    if (selection?.kind === "layout") values[kind === "layout" ? "parentid" : "layid"] = selection.id;
    if (kind === "layout") {
        const siblings = page.layouts.filter(node => same(parentId(node), values.parentid));
        values.position = siblings.some(node => node.values.position === "-1") ? "-1"
            : (["0", "1", "4", "2", "3"].find(position => !siblings.some(node => node.values.position === position)) || "0");
    } else {
        if (target !== undefined) values.layid = target;
        else if (selection?.kind === "control") {
            values.layid = controlParents.has(selection.values.ctype) ? selection.id : parentId(selection);
        }
        values.ctrl = suggestedControlName();
        const occupied = new Set(page.controls.filter(node => same(parentId(node), values.layid))
            .map(node => node.values.orderid));
        for (let order = 10; ; order += 10) {
            const candidate = String(order).padStart(3, "0");
            if (!occupied.has(candidate)) { values.orderid = candidate; break; }
        }
    }
    draft = { kind, id: null, values };
    revealTabPath(draft);
    byId("advanced-settings").open = false;
    if (compactScreen.matches) showPane("inspector");
    showInspector();
    form.querySelector(".inspector-body").scrollTop = 0;
    byId(kind === "layout" ? "field-caption" : "field-label").focus();
}

async function request(options) {
    const response = await fetch(endpoint, options);
    const data = response.headers.get("content-type")?.includes("application/json") ? await response.json() : null;
    if (!response.ok || !data) throw Error(data?.message || "请求失败，请重试。");
    return data;
}

async function loadDesign(selectedId, kind) {
    byId("retry-design").hidden = true;
    const data = await request();
    page = {
        ...data,
        layouts: data.layouts.map(node => ({ ...node, kind: "layout" })),
        controls: data.controls.map(node => ({ ...node, kind: "control" }))
    };
    byId("designer-page").textContent = page.title || "未命名页面";
    byId("designer-number").textContent = query.get("number");
    byId("designer-number").hidden = false;
    byId("design-counts").textContent = `${page.layouts.length} 个布局 · ${page.controls.length} 个控件`;
    byId("root-control-tools").hidden = page.layouts.length > 0;
    const selected = allNodes().find(node => node.kind === kind && node.id === selectedId);
    draft = selected ? { ...selected, original: selected, values: { ...selected.values } } : null;
    if (draft) revealTabPath(draft);
    showInspector();
    status.textContent = "拖动配置项可调整归属，保存后生效。";
}

async function refreshDesign() {
    try {
        await loadDesign(query.get("controlId"), "control");
        if (draft && compactScreen.matches) showPane("inspector");
        byId("add-layout").disabled = false;
        byId("add-tab").disabled = false;
        byId("add-control").disabled = false;
    } catch (error) {
        status.textContent = `读取失败。 ${error.message}`;
        byId("retry-design").hidden = false;
    }
}

async function persist(action) {
    if (busy || !draft || (action === "save" && !isDirty())) return;
    busy = true;
    updateEditState();
    if (action === "delete") byId("edit-state").textContent = "正在删除…";
    errorMessage.hidden = true;
    const active = draft;
    const token = form.elements.__RequestVerificationToken.value;
    for (const control of form.querySelectorAll("button, input, select, textarea")) control.disabled = true;
    let committed = false;
    try {
        const result = await request({
            method: "POST",
            headers: { "Content-Type": "application/json", RequestVerificationToken: token },
            body: JSON.stringify({
                action, kind: active.kind, id: active.id, version: active.version, values: active.values,
                initializeRootTabs: initializesRootTabs()
            })
        });
        committed = true;
        draft = null;
        await loadDesign(action === "delete" ? null : result.id, active.kind);
        status.textContent = result.tabConversion === "root-tabs" ? "已创建标签组，原有控件保留在「原页面内容」。"
            : result.tabConversion === "created" ? "已转换为标签组，原有内容已移入首个标签页。"
            : result.tabConversion === "existing" ? "已打开此区域已有的标签组。"
            : { save: "配置已保存。", delete: "配置项已删除。", "default-tab": "已设置默认标签页。" }[action];
    } catch (error) {
        if (committed) {
            showInspector();
            status.textContent = `更改已提交，重新读取失败。 ${error.message}`;
            byId("retry-design").hidden = false;
        } else {
            errorMessage.textContent = error.message;
            errorMessage.hidden = false;
        }
    } finally {
        busy = false;
        for (const control of form.querySelectorAll("button, input, select, textarea")) control.disabled = false;
        updateEditState();
        renderDesign();
    }
}

byId("node-search").addEventListener("input", renderDesign);
byId("node-filter").addEventListener("click", event => {
    const button = event.target.closest("[data-filter]");
    if (!button) return;
    filter = button.dataset.filter;
    for (const item of byId("node-filter").querySelectorAll("button"))
        item.setAttribute("aria-pressed", String(item === button));
    renderDesign();
});
byId("workspace-switch").addEventListener("click", event => {
    const button = event.target.closest("[data-pane]");
    if (button) showPane(button.dataset.pane);
});
byId("retry-design").addEventListener("click", refreshDesign);
byId("add-layout").addEventListener("click", () => newItem("layout"));
byId("add-tab").addEventListener("click", () => newTab());
byId("set-default-tab").addEventListener("click", () => persist("default-tab"));
byId("add-control").addEventListener("click", () => newItem("control"));
byId("add-root-control").addEventListener("click", () => newItem("control", "0"));
byId("cancel-node").addEventListener("click", () => {
    if (!canDiscard()) return;
    draft = null;
    showInspector();
});
form.addEventListener("submit", event => {
    event.preventDefault();
    persist("save");
});
byId("delete-node").addEventListener("click", () => {
    if (!draft?.original) return;
    byId("delete-message").textContent = `将从页面配置中删除「${title(draft.original)}」（${draft.id}）。`;
    deleteDialog.showModal();
});
byId("keep-node").addEventListener("click", () => deleteDialog.close());
byId("confirm-node").addEventListener("click", () => {
    deleteDialog.close();
    persist("delete");
});
window.addEventListener("beforeunload", event => {
    if (isDirty()) {
        event.preventDefault();
        event.returnValue = "";
    }
});

refreshDesign();
