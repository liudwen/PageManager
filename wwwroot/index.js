"use strict";

const byId = id => document.getElementById(id);
const manager = byId("manager");
const systems = byId("system");
const systemDropdown = byId("system-dropdown");
const systemOptions = byId("system-options");
const search = byId("search");
const list = byId("page-list");
const listStatus = byId("list-status");
const retry = byId("retry");
const newPage = byId("new-page");
const preview = byId("preview-frame");
const openPage = byId("open-page");
const editPage = byId("edit-page");
const openStructure = byId("open-structure");
const openResources = byId("open-resources");
const openPageQuery = byId("open-page-query");
const dialog = byId("create-dialog");
const form = byId("create-form");
const save = byId("save-page");
const cancel = byId("cancel-create");
let pages = [];
let pageRequest;
let selectedNumber;
let noticeTimer;
let availableSystems = [];
let visibleSystems = [];
let selectedSystem = null;
let activeSystemIndex = -1;
const pageNumberOrder = new Intl.Collator("zh-CN", { numeric: true });

async function requestJson(url, options) {
    const response = await fetch(url, { headers: { Accept: "application/json" }, ...options });
    const result = response.headers.get("content-type")?.includes("application/json")
        ? await response.json() : null;
    if (!response.ok || result === null) {
        const fallback = response.status === 400 ? "请求无效，请刷新页面后重试。" : "请求失败，请重试。";
        throw new Error(result?.message || fallback);
    }
    return result;
}

function endpoint(path, parameters) {
    const url = new URL(path, location.href);
    url.search = new URLSearchParams(parameters);
    return url;
}

function selectPage(page) {
    selectedNumber = page?.number;
    byId("selection").hidden = !page;
    byId("preview-empty").hidden = Boolean(page);
    openPage.hidden = !page;
    editPage.hidden = !page;
    openStructure.hidden = !page;
    openResources.hidden = !page;
    openPageQuery.hidden = !page;
    preview.hidden = !page;
    if (!page) {
        preview.removeAttribute("src");
        openPage.removeAttribute("href");
        openStructure.removeAttribute("href");
        openResources.removeAttribute("href");
        openPageQuery.removeAttribute("href");
        return;
    }
    byId("selected-title").textContent = page.title || "未命名页面";
    byId("selected-number").textContent = page.number;
    preview.title = `预览 ${page.title || page.number}`;
    const url = endpoint(manager.dataset.preview, { systemId: selectedSystem.id, number: page.number });
    preview.src = url;
    openPage.href = url;
    openStructure.href = endpoint(manager.dataset.structure, { systemId: selectedSystem.id, number: page.number });
    openResources.href = endpoint(manager.dataset.resources, { systemId: selectedSystem.id, number: page.number });
    openPageQuery.href = endpoint(manager.dataset.pageQuery, { systemId: selectedSystem.id, number: page.number });
}

function renderPages() {
    const keyword = search.value.trim().toLowerCase();
    const matches = pages.filter(page => page.number.toLowerCase().includes(keyword)
        || page.title.toLowerCase().includes(keyword));
    const items = document.createDocumentFragment();
    for (const page of matches) {
        const item = document.createElement("li");
        const button = document.createElement("button");
        const title = document.createElement("strong");
        const number = document.createElement("code");
        button.type = "button";
        button.setAttribute("aria-current", String(page.number === selectedNumber));
        title.textContent = page.title || "未命名页面";
        number.textContent = page.number;
        button.append(title, number);
        button.addEventListener("click", () => {
            list.querySelector('[aria-current="true"]')?.setAttribute("aria-current", "false");
            button.setAttribute("aria-current", "true");
            selectPage(page);
        });
        item.append(button);
        items.append(item);
    }
    list.replaceChildren(items);
    byId("page-count").textContent = `${matches.length} 个`;
    listStatus.textContent = matches.length ? "" : (keyword ? "没有匹配的页面。" : "该系统暂无页面。");
}

async function loadPages(selectedPage, keyword = "", initialNumber = "") {
    pageRequest?.abort();
    const controller = new AbortController();
    pageRequest = controller;
    pages = [];
    search.value = keyword;
    search.disabled = true;
    newPage.disabled = !selectedSystem;
    selectPage(selectedPage);
    list.replaceChildren();
    byId("page-count").textContent = "";
    retry.hidden = true;
    listStatus.textContent = selectedSystem ? "正在加载页面…" : "请先选择系统。";
    if (!selectedSystem) return;
    try {
        const result = await requestJson(endpoint(manager.dataset.pages, { systemId: selectedSystem.id }),
            { signal: controller.signal });
        if (controller.signal.aborted) return;
        pages = result.sort((left, right) => pageNumberOrder.compare(left.number, right.number));
        if (initialNumber) selectPage(pages.find(page => page.number === initialNumber));
        search.disabled = false;
        renderPages();
        if (selectedPage) list.querySelector('[aria-current="true"]')?.scrollIntoView({ block: "nearest" });
    } catch (error) {
        if (controller.signal.aborted) return;
        listStatus.textContent = `页面列表加载失败。 ${error.message}`;
        retry.hidden = false;
    }
}

function showNotice(message) {
    const notice = byId("notice");
    clearTimeout(noticeTimer);
    notice.hidden = false;
    notice.textContent = message;
    noticeTimer = setTimeout(() => { notice.hidden = true; }, 5000);
}

async function loadSystems() {
    systems.disabled = true;
    retry.hidden = true;
    listStatus.textContent = "正在加载系统…";
    try {
        availableSystems = await requestJson(manager.dataset.systems);
        systems.disabled = availableSystems.length === 0;
        systems.placeholder = availableSystems.length ? "输入系统名称或编号" : "暂无系统";
        listStatus.textContent = availableSystems.length ? "请先选择系统。" : "暂无可管理的系统。";
        const initial = new URLSearchParams(location.search);
        const savedSystem = availableSystems.find(system => String(system.id) === initial.get("systemId"));
        if (savedSystem) {
            selectedSystem = savedSystem;
            systems.value = systemLabel(savedSystem);
            await loadPages(undefined, "", initial.get("number") || "");
        }
    } catch (error) {
        systems.placeholder = "系统加载失败";
        listStatus.textContent = `系统列表加载失败。 ${error.message}`;
        retry.hidden = false;
    }
}

function systemLabel(system) {
    return system ? `${system.title}（${system.id}）` : "";
}

function setActiveSystem(index) {
    systemOptions.children[activeSystemIndex]?.classList.remove("active");
    activeSystemIndex = index;
    const option = systemOptions.children[index];
    if (!option) {
        systems.removeAttribute("aria-activedescendant");
        return;
    }
    option.classList.add("active");
    systems.setAttribute("aria-activedescendant", option.id);
    option.scrollIntoView({ block: "nearest" });
}

function showSystemDropdown(query = "") {
    const keywords = query.normalize("NFKC").trim().toLowerCase().split(/\s+/).filter(Boolean);
    visibleSystems = availableSystems.filter(system => {
        const label = systemLabel(system).normalize("NFKC").toLowerCase();
        return keywords.every(keyword => {
            let position = 0;
            for (const character of keyword) {
                position = label.indexOf(character, position) + 1;
                if (!position) return false;
            }
            return true;
        });
    });
    systemOptions.replaceChildren(...visibleSystems.map((system, index) => {
        const option = document.createElement("div");
        option.id = `system-option-${index}`;
        option.className = "system-option";
        option.setAttribute("role", "option");
        option.setAttribute("aria-selected", String(system.id === selectedSystem?.id));
        option.dataset.index = index;
        option.textContent = systemLabel(system);
        return option;
    }));
    byId("system-empty").hidden = visibleSystems.length > 0;
    systemDropdown.hidden = false;
    systems.setAttribute("aria-expanded", "true");
    setActiveSystem(-1);
}

function closeSystemDropdown() {
    systemDropdown.hidden = true;
    systems.setAttribute("aria-expanded", "false");
    setActiveSystem(-1);
    systems.value = systemLabel(selectedSystem);
}

function chooseSystem(index) {
    const choice = visibleSystems[index];
    if (!choice) return;
    const changed = choice.id !== selectedSystem?.id;
    selectedSystem = choice;
    closeSystemDropdown();
    if (changed) loadPages();
}

systems.addEventListener("focus", () => {
    systems.select();
    showSystemDropdown();
});
systems.addEventListener("click", () => {
    if (systemDropdown.hidden) {
        systems.select();
        showSystemDropdown();
    }
});
systems.addEventListener("blur", closeSystemDropdown);
systems.addEventListener("input", event => {
    if (!event.isComposing) showSystemDropdown(systems.value);
});
systems.addEventListener("compositionend", () => showSystemDropdown(systems.value));
systems.addEventListener("keydown", event => {
    if (event.isComposing) return;
    if (event.key === "ArrowDown" || event.key === "ArrowUp") {
        event.preventDefault();
        if (systemDropdown.hidden) showSystemDropdown();
        if (!visibleSystems.length) return;
        const direction = event.key === "ArrowDown" ? 1 : -1;
        const next = activeSystemIndex < 0 && direction < 0 ? visibleSystems.length - 1
            : Math.max(0, Math.min(activeSystemIndex + direction, visibleSystems.length - 1));
        setActiveSystem(next);
    } else if (event.key === "Enter" && !systemDropdown.hidden) {
        event.preventDefault();
        chooseSystem(activeSystemIndex >= 0 ? activeSystemIndex : 0);
    } else if (event.key === "Escape" && !systemDropdown.hidden) {
        event.preventDefault();
        closeSystemDropdown();
    }
});
systemOptions.addEventListener("mousedown", event => event.preventDefault());
systemOptions.addEventListener("click", event => {
    const option = event.target.closest("[data-index]");
    if (option) chooseSystem(Number(option.dataset.index));
});
search.addEventListener("input", renderPages);
retry.addEventListener("click", () => systems.disabled ? loadSystems() : loadPages());
newPage.addEventListener("click", () => {
    form.reset();
    form.elements.systemId.value = selectedSystem.id;
    byId("dialog-system").textContent = systemLabel(selectedSystem);
    byId("create-error").hidden = true;
    byId("notice").hidden = true;
    dialog.showModal();
});
cancel.addEventListener("click", () => dialog.close());
dialog.addEventListener("cancel", event => {
    if (save.disabled) event.preventDefault();
});
form.addEventListener("submit", async event => {
    event.preventDefault();
    if (save.disabled) return;
    const errorMessage = byId("create-error");
    errorMessage.hidden = true;
    save.disabled = true;
    cancel.disabled = true;
    save.textContent = "正在创建…";
    try {
        const page = await requestJson(form.action, { method: "POST", body: new FormData(form) });
        dialog.close();
        showNotice(`已创建 ${page.title}（${page.number}）。`);
        await loadPages(page);
    } catch (error) {
        errorMessage.textContent = error.message;
        errorMessage.hidden = false;
    } finally {
        save.disabled = false;
        cancel.disabled = false;
        save.textContent = "创建页面";
    }
});

const editDialog = byId("edit-dialog");
const editForm = byId("edit-form");
const editFields = byId("edit-fields");
const editLoading = byId("edit-loading");
const editError = byId("edit-error");
const saveEdit = byId("save-edit");
const cancelEdit = byId("cancel-edit");
const editInputs = [...editFields.querySelectorAll("[name]")];
let editRequest;
let editingPage;

editPage.addEventListener("click", async () => {
    const identity = { systemId: selectedSystem.id, number: selectedNumber };
    const controller = new AbortController();
    editRequest?.abort();
    editRequest = controller;
    editingPage = null;
    editFields.hidden = true;
    editError.hidden = true;
    editLoading.hidden = false;
    saveEdit.disabled = true;
    byId("edit-page-info").textContent = `${systemLabel(selectedSystem)} / ${identity.number}`;
    editDialog.showModal();

    try {
        const settings = await requestJson(endpoint(editForm.dataset.read, identity), { signal: controller.signal });
        if (controller.signal.aborted || !editDialog.open) return;
        for (const input of editInputs) {
            const value = String(settings[input.name]);
            if (input.matches("select")) {
                input.querySelector("[data-current-value]")?.remove();
                if (![...input.options].some(option => option.value === value)) {
                    const option = new Option(`当前值（${value}）`, value);
                    option.dataset.currentValue = "";
                    input.add(option);
                }
            }
            input.value = value;
        }
        editingPage = { identity, version: settings.version };
        editFields.hidden = false;
        saveEdit.disabled = false;
        byId("edit-title").focus();
    } catch (error) {
        if (controller.signal.aborted) return;
        editError.textContent = `页面配置加载失败。 ${error.message}`;
        editError.hidden = false;
    } finally {
        if (editRequest === controller) editLoading.hidden = true;
    }
});

cancelEdit.addEventListener("click", () => editDialog.close());
editDialog.addEventListener("close", () => {
    if (!editDialog.open) editRequest?.abort();
});
editDialog.addEventListener("cancel", event => {
    if (cancelEdit.disabled) event.preventDefault();
});
editForm.addEventListener("submit", async event => {
    event.preventDefault();
    if (!editingPage || saveEdit.disabled) return;
    editError.hidden = true;
    saveEdit.disabled = true;
    cancelEdit.disabled = true;
    saveEdit.textContent = "正在保存…";
    const { identity, version } = editingPage;
    const settings = Object.fromEntries(editInputs.map(input =>
        [input.name, input.hasAttribute("data-numeric") ? Number(input.value) : input.value]));

    try {
        const page = await requestJson(endpoint(editForm.action, identity), {
            method: "POST",
            headers: {
                Accept: "application/json",
                "Content-Type": "application/json",
                RequestVerificationToken: editForm.elements.__RequestVerificationToken.value
            },
            body: JSON.stringify({ ...settings, version })
        });
        editDialog.close();
        showNotice(`已保存 ${page.title}（${page.number}）。`);
        await loadPages(page, search.value);
    } catch (error) {
        editError.textContent = error.message;
        editError.hidden = false;
    } finally {
        saveEdit.disabled = false;
        cancelEdit.disabled = false;
        saveEdit.textContent = "保存更改";
    }
});

loadSystems();
