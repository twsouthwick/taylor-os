function element(tag, text, className) {
    const node = document.createElement(tag);
    if (text) node.textContent = text;
    if (className) node.className = className;
    return node;
}

const date = (iso) => new Date(iso).toLocaleDateString(undefined, { month: "short", day: "numeric", year: new Date(iso).getFullYear() === new Date().getFullYear() ? undefined : "numeric" });
const plural = (count, word) => `${count.toLocaleString()} ${word}${count === 1 ? "" : "s"}`;

function since(iso) {
    const minutes = Math.round((Date.now() - Date.parse(iso)) / 60000);
    if (minutes < 1) return "just now";
    if (minutes < 60) return `${minutes} min ago`;
    const hours = Math.round(minutes / 60);
    return hours < 24 ? `${hours} hr ago` : date(iso);
}

export function setupEmail({ byId, request, options, tabList }) {
    const mailbox = byId("email-mailbox");
    const syncButton = byId("email-sync");
    const syncStatus = byId("email-sync-status");
    const scope = byId("email-folder-scope");
    const folderOptions = byId("email-folder-options");
    const saveFolders = byId("email-save-folders");
    const status = byId("email-status");
    const keepButton = byId("email-keep");
    const planButton = byId("email-plan");
    const confirm = byId("email-confirm");
    const selected = new Set();
    const openGroups = new Set();
    let review = null;
    let plan = null;
    let busy = false;
    let pollUntil = 0;
    let pollTimer = null;
    let renderedScope = "";

    const tabs = {
        clean: { tab: byId("email-tab-clean"), panel: byId("email-clean") },
        activity: { tab: byId("email-tab-activity"), panel: byId("email-activity") },
        learned: { tab: byId("email-tab-learned"), panel: byId("email-learned") },
    };
    const selectTab = tabList(Object.values(tabs), (entry) => {
        if (entry === tabs.activity) void run(loadActivity);
        if (entry === tabs.learned) void run(loadPreferences, byId("email-preference-status"));
    });

    const alias = () => mailbox.value;
    const groupRefs = () => (review?.groups ?? []).flatMap(({ rows }) => rows.map(({ ref }) => ref));
    const selectedFolders = () => [...folderOptions.querySelectorAll("input:checked")].map(({ value }) => value);

    async function run(action, feedback = status) {
        if (busy) return;
        busy = true;
        updateActions();
        try {
            await action();
        } catch (error) {
            feedback.textContent = error.message;
        } finally {
            busy = false;
            updateActions();
        }
    }

    function hideConfirm() {
        plan = null;
        confirm.hidden = true;
    }

    function updateActions() {
        const counts = { Move: 0, Delete: 0 };
        for (const group of review?.groups ?? []) counts[group.action] += group.rows.filter(({ ref }) => selected.has(ref)).length;
        const total = counts.Move + counts.Delete;
        byId("email-selection").textContent = total
            ? `Selected ${total.toLocaleString()}: ${counts.Move.toLocaleString()} to move, ${counts.Delete.toLocaleString()} to delete`
            : "Select groups or messages to clean up.";
        const blocked = busy || !total;
        keepButton.disabled = blocked;
        planButton.disabled = blocked;
        byId("email-apply").disabled = busy || !plan;
        syncButton.disabled = busy || !mailbox.value || Boolean(review?.sync.running);
        folderOptions.disabled = busy;
        const savedIds = new Set(review?.scope.folderIds ?? []);
        const draftIds = selectedFolders();
        saveFolders.disabled = busy || !review || (draftIds.length === savedIds.size && draftIds.every((id) => savedIds.has(id)));
        byId("email-classify").disabled = busy || !review?.pending;
        mailbox.disabled = busy || mailbox.options.length <= 1;
    }

    function selectionChanged() {
        hideConfirm();
        updateActions();
    }

    function renderSync() {
        const { sync, total } = review;
        syncStatus.className = sync.error && !sync.running ? "error" : "muted";
        syncStatus.textContent = sync.running ? `Syncing included folders… ${plural(sync.progress?.received ?? 0, "message")} received so far.`
            : sync.error ? `Last sync failed: ${sync.error}`
                : !review.scope.folderIds.length ? "No folders included."
                : sync.syncedAt ? `${plural(total, "message")} in included folders · synced ${since(sync.syncedAt)}`
                    : "Not synced yet.";
    }

    function renderScope() {
        const signature = JSON.stringify(review.scope);
        scope.hidden = false;
        if (signature === renderedScope) return;
        renderedScope = signature;
        folderOptions.replaceChildren(...review.scope.options.map(({ id, path }) => {
            const label = element("label");
            const box = element("input");
            box.type = "checkbox";
            box.value = id;
            box.checked = review.scope.folderIds.includes(id);
            const text = element("span");
            text.append(box, document.createTextNode(` ${path}`));
            label.append(text);
            return label;
        }));
    }

    function renderGroup(group) {
        const container = element("div", "", "group");
        const head = element("label", "", "group-head");
        const all = element("input");
        all.type = "checkbox";
        const badge = element("span", group.action === "Move" ? `Move → ${group.destination}` : "Delete", `badge ${group.action.toLowerCase()}`);
        head.append(all, badge, element("strong", group.rows.length.toLocaleString()), element("span", `${group.sender} — ${group.subject}`),
            element("span", group.source, "muted"));
        container.append(head);
        if (group.rationale) {
            const why = element("p", group.rationale, "muted");
            why.style.margin = "0 0 0 1.6rem";
            container.append(why);
        }

        const details = element("details");
        details.open = openGroups.has(group.key);
        details.ontoggle = () => (details.open ? openGroups.add(group.key) : openGroups.delete(group.key));
        details.append(element("summary", group.rows.length === 1 ? "Show message" : `Show ${group.rows.length} messages`));
        const list = element("ul", "", "messages");
        const boxes = [];
        const sync = () => {
            const checked = boxes.filter((box) => box.checked).length;
            all.checked = checked === boxes.length;
            all.indeterminate = checked > 0 && checked < boxes.length;
        };
        for (const row of group.rows) {
            const item = element("li");
            const label = element("label");
            const box = element("input");
            box.type = "checkbox";
            box.checked = selected.has(row.ref);
            box.onchange = () => {
                box.checked ? selected.add(row.ref) : selected.delete(row.ref);
                sync();
                selectionChanged();
            };
            boxes.push(box);
            label.append(box, element("span", row.subject, row.unread ? "unread" : ""), element("span", `${row.sender} · ${row.folder} · ${date(row.receivedAt)}`, "muted"));
            item.append(label);
            if (row.preview) item.append(element("p", row.preview, "muted preview"));
            list.append(item);
        }
        all.onchange = () => {
            group.rows.forEach((row, i) => {
                boxes[i].checked = all.checked;
                all.checked ? selected.add(row.ref) : selected.delete(row.ref);
            });
            sync();
            selectionChanged();
        };
        sync();
        details.append(list);
        container.append(details);
        return container;
    }

    function render() {
        renderSync();
        renderScope();
        const refs = new Set(groupRefs());
        for (const ref of selected) if (!refs.has(ref)) selected.delete(ref);
        const suggested = refs.size;
        const synced = review.sync.syncedAt;
        byId("email-overview").textContent = !review.scope.folderIds.length ? ""
            : !synced ? (review.sync.running ? "The included folders are being copied to Taylor OS. Suggestions appear as soon as it finishes." : "")
            : !review.total ? "The included folders are empty."
                : suggested ? `${plural(suggested, "suggested change")} in ${plural(review.groups.length, "group")}. Nothing changes until you confirm.`
                    : "Nothing to clean up right now.";
        byId("email-pending").hidden = !review.pending;
        byId("email-pending-text").textContent = `${plural(review.pending, "message")} ${review.pending === 1 ? "hasn't" : "haven't"} been classified yet. `;

        byId("email-groups").replaceChildren(...review.groups.map(renderGroup));

        const leftAlone = byId("email-left-alone");
        leftAlone.hidden = !review.leftAloneCount;
        byId("email-left-alone-title").textContent = `Left alone · ${review.leftAloneCount.toLocaleString()}`;
        byId("email-left-alone-list").replaceChildren(...review.leftAlone.map((row) => {
            const item = element("li");
            item.append(element("span", row.subject, row.unread ? "unread" : ""), element("span", ` — ${row.reason} · ${row.sender} · ${row.folder} · ${date(row.receivedAt)}`, "muted"));
            if (row.kept) {
                const undo = element("button", "Undo keep");
                undo.type = "button";
                undo.setAttribute("aria-label", `Undo keep for ${row.subject}`);
                undo.onclick = () => void run(async () => {
                    await request("email-unkeep", { alias: alias(), refs: [row.ref] });
                    status.textContent = "Moved back into suggestions.";
                    await loadReview();
                });
                item.append(" ", undo);
            }
            return item;
        }));
        if (review.leftAloneCount > review.leftAlone.length) {
            byId("email-left-alone-list").append(element("li", `…and ${plural(review.leftAloneCount - review.leftAlone.length, "more message")}.`, "muted"));
        }
        byId("email-actions").hidden = !review.groups.length;
        updateActions();
    }

    function schedulePoll() {
        clearTimeout(pollTimer);
        const active = review && (review.sync.running || Date.now() < pollUntil);
        if (active) pollTimer = setTimeout(() => void poll(), review.sync.running ? 2000 : 5000);
    }

    async function poll() {
        if (busy || !mailbox.value) return schedulePoll();
        try {
            const polled = mailbox.value;
            const next = await request("email-review", { alias: polled });
            if (polled !== mailbox.value || busy) return schedulePoll();
            const changed = JSON.stringify(next) !== JSON.stringify(review);
            review = next;
            if (!review.pending) pollUntil = 0;
            // Don't redraw the list under an open confirmation; the plan was built from what's on screen.
            if (confirm.hidden && changed) render();
            else renderSync();
        } catch (error) {
            syncStatus.textContent = error.message;
        }
        schedulePoll();
    }

    async function loadReview() {
        review = await request("email-review", { alias: mailbox.value });
        render();
        schedulePoll();
    }

    async function loadActivity() {
        const list = byId("email-activity-list");
        if (!alias()) {
            list.replaceChildren(element("li", "Choose a mailbox.", "muted"));
            return;
        }
        const { operations } = await request("email-activity", { alias: alias() });
        list.replaceChildren(...operations.map((op) => {
            const item = element("li");
            const parts = [];
            if (op.moved) parts.push(`moved ${plural(op.moved, "message")}`);
            if (op.deleted) parts.push(`deleted ${plural(op.deleted, "message")}`);
            if (op.failed) parts.push(`${op.failed.toLocaleString()} failed`);
            const when = new Date(op.createdAt).toLocaleString(undefined, { dateStyle: "medium", timeStyle: "short" });
            item.append(element("strong", when), element("span", ` — ${parts.join(", ") || "no changes"}`));
            if (op.learned?.length) item.append(element("div", `Learned to keep: ${op.learned.join("; ")}`, "muted"));
            if (op.failures?.length) {
                const failures = element("ul");
                for (const { subject, error } of op.failures) failures.append(element("li", `${subject}: ${error}`, "error"));
                item.append(failures);
            }
            return item;
        }));
        if (!operations.length) list.replaceChildren(element("li", "No changes applied yet.", "muted"));
    }

    async function loadPreferences() {
        const list = byId("email-preference-list");
        const feedback = byId("email-preference-status");
        if (!alias()) {
            list.replaceChildren();
            feedback.textContent = "Choose a mailbox.";
            return;
        }
        const { preferences } = await request("email-preferences", { alias: alias() });
        showPreferences(preferences);
    }

    function showPreferences(preferences) {
        const feedback = byId("email-preference-status");
        byId("email-preference-list").replaceChildren(...preferences.map(({ pattern, label, batches }) => {
            const item = element("li");
            const text = element("span", label);
            const state = element("span", batches >= 2 ? " Leaves similar mail alone" : " Still learning (skipped in 1 review)", "muted");
            const forget = element("button", "Forget");
            forget.type = "button";
            forget.setAttribute("aria-label", `Forget ${label}`);
            forget.onclick = () => void run(async () => {
                const result = await request("email-forget", { alias: alias(), pattern });
                showPreferences(result.preferences);
                feedback.textContent = "Preference forgotten. Matching mail can be suggested again.";
                await loadReview();
            }, feedback);
            const wrap = element("span");
            wrap.append(text, state);
            item.append(wrap, forget);
            return item;
        }));
        feedback.textContent = preferences.length ? "" : "Nothing learned yet.";
    }

    async function chooseMailbox() {
        localStorage.setItem("taylor-os-mailbox", mailbox.value);
        clearTimeout(pollTimer);
        pollUntil = 0;
        selected.clear();
        openGroups.clear();
        hideConfirm();
        status.textContent = "";
        review = null;
        scope.hidden = true;
        scope.open = false;
        renderedScope = "";
        if (!mailbox.value) {
            syncStatus.textContent = "";
            byId("email-groups").replaceChildren();
            byId("email-actions").hidden = true;
            byId("email-left-alone").hidden = true;
            byId("email-pending").hidden = true;
            byId("email-overview").textContent = "";
        } else {
            await loadReview();
            if (!review.sync.syncedAt && !review.sync.running && !review.sync.error) {
                await request("email-sync", { alias: mailbox.value });
                await loadReview();
            }
        }
        if (tabs.activity.tab.getAttribute("aria-selected") === "true") await loadActivity();
        if (tabs.learned.tab.getAttribute("aria-selected") === "true") await loadPreferences();
    }

    mailbox.onchange = () => void run(chooseMailbox);
    syncButton.onclick = () => void run(async () => {
        await request("email-sync", { alias: mailbox.value });
        await loadReview();
    });
    folderOptions.onchange = updateActions;
    saveFolders.onclick = () => void run(async () => {
        await request("email-scope", { alias: alias(), folderIds: selectedFolders() });
        hideConfirm();
        selected.clear();
        status.textContent = "Included folders saved.";
        await loadReview();
    });
    byId("email-classify").onclick = () => void run(async () => {
        const { workItemId } = await request("email-classify", { alias: alias() });
        pollUntil = Date.now() + 15 * 60 * 1000;
        status.textContent = `Started background mail classification${workItemId ? ` (${workItemId})` : ""}. The foreground chat is available; suggestions appear here as they're saved. Nothing changes in your mailbox.`;
        schedulePoll();
    });

    keepButton.onclick = () => void run(async () => {
        const refs = [...selected];
        const { learned } = await request("email-keep", { alias: alias(), refs });
        selected.clear();
        status.textContent = `Kept ${plural(refs.length, "message")} in place and out of suggestions.`
            + (learned.length ? ` Learned to leave alone: ${learned.join("; ")}.` : "");
        await loadReview();
    });

    planButton.onclick = () => void run(async () => {
        plan = await request("email-plan", { alias: alias(), refs: [...selected], reviewed: groupRefs() });
        const items = plan.moves.map(({ destination, count }) => element("li", `Move ${plural(count, "message")} to ${destination}`));
        if (plan.deletes) items.push(element("li", `Delete ${plural(plan.deletes, "message")}`));
        byId("email-confirm-list").replaceChildren(...items);
        byId("email-apply").textContent = `Apply ${plural(plan.total, "change")}`;
        confirm.hidden = false;
        byId("email-confirm-title").focus();
    });
    byId("email-cancel").onclick = () => {
        hideConfirm();
        updateActions();
        planButton.focus();
    };
    byId("email-apply").onclick = () => void run(async () => {
        const planId = plan?.planId;
        hideConfirm();
        status.textContent = "Applying changes…";
        const result = await request("email-apply", { planId });
        selected.clear();
        const done = [result.moved && `moved ${plural(result.moved, "message")}`, result.deleted && `deleted ${plural(result.deleted, "message")}`].filter(Boolean);
        status.textContent = (done.length ? `Done: ${done.join(" and ")}.` : "No changes were made.")
            + (result.failed ? ` ${plural(result.failed, "change")} failed; see Activity.` : "")
            + (result.learned.length ? ` Learned to leave alone: ${result.learned.join("; ")}.` : "");
        await loadReview();
        if (tabs.activity.tab.getAttribute("aria-selected") === "true") await loadActivity();
    });

    async function loadMailboxes() {
        const previous = mailbox.value;
        const { mailboxes } = await request("email-mailboxes");
        status.textContent = "";
        byId("email-setup").hidden = mailboxes.length > 0;
        options(mailbox, mailboxes, mailboxes.length ? "Choose mailbox" : "No Microsoft accounts connected");
        const saved = previous || localStorage.getItem("taylor-os-mailbox");
        mailbox.value = mailboxes.some(({ id }) => id === saved) ? saved : mailboxes.length === 1 ? mailboxes[0].id : "";
        if (previous !== mailbox.value || (mailbox.value && (!review || review.sync.error))) {
            await chooseMailbox();
        }
    }

    return async (view) => {
        if (view) {
            const tab = tabs[view];
            if (tab) selectTab(tab);
        }
        await run(loadMailboxes);
    };
}
