import { attentionItem } from "./today-renderer.js";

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
    const status = byId("email-status");
    const ruleForm = byId("email-rule-form");
    const ruleAction = byId("email-rule-action");
    const ruleAgeLabel = byId("email-rule-age-label");
    const ruleDestinationLabel = byId("email-rule-destination-label");
    const ruleDestination = byId("email-rule-destination");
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
        byId("email-classify").disabled = busy || !review?.pending;
        mailbox.disabled = busy || mailbox.options.length <= 1;
        for (const control of ruleForm.elements) control.disabled = busy || !alias();
    }

    function selectionChanged() {
        hideConfirm();
        updateActions();
    }

    function renderSync() {
        const { sync, total } = review;
        syncStatus.className = sync.error && !sync.running ? "error" : "muted";
        syncStatus.textContent = sync.running ? `Syncing Inbox… ${plural(sync.progress?.received ?? 0, "message")} received so far.`
            : sync.error ? `Last sync failed: ${sync.error}`
                : sync.syncedAt ? `${plural(total, "message")} in Inbox · synced ${since(sync.syncedAt)}`
                    : "Not synced yet.";
    }

    function renderGroup(group) {
        const container = element("div", "", "group");
        const head = element("label", "", "group-head");
        const all = element("input");
        all.type = "checkbox";
        const badge = element("span", group.action === "Move" ? `Move → ${group.destination}` : "Delete", `badge ${group.action.toLowerCase()}`);
        const title = group.group ? `Topic · ${group.group}` : `${group.sender} — ${group.subject}`;
        head.append(all, badge, element("strong", group.rows.length.toLocaleString()), element("span", title),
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
            label.append(box, element("span", row.subject, row.unread ? "unread" : ""), element("span", `${row.sender} · ${date(row.receivedAt)}`, "muted"));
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

    const NEXT_STEP = {
        Reply: (n) => `Reply to ${plural(n, "message")}`,
        TakeAction: (n) => `Take action on ${plural(n, "message")} (tasks, deadlines, payments, forms)`,
        Verify: (n) => `Verify ${plural(n, "security or account notice")}`,
        Flagged: (n) => `Follow up on ${plural(n, "flagged message")}`,
        Important: (n) => `Check ${plural(n, "important message")}`,
        Read: (n) => `Read ${plural(n, "message")} when you have time`,
    };
    const openNeedTypes = new Set();

    function markHandled(rows) {
        return run(async () => {
            await request("email-handled", { alias: alias(), refs: rows.map(({ ref }) => ref) });
            status.textContent = rows.length === 1
                ? `Marked “${rows[0].subject}” handled. Undo it under Left alone.`
                : `Marked ${plural(rows.length, "message")} handled. Undo them under Left alone.`;
            await loadReview();
        });
    }

    function renderNeedsType({ attention, label, count }) {
        const rows = review.needsYou.filter((row) => row.attention === attention);
        const section = element("details", "", "needs-type");
        section.id = `email-needs-${attention.toLowerCase()}`;
        section.open = openNeedTypes.has(attention) || (review.needsYouByType.length === 1);
        section.ontoggle = () => (section.open ? openNeedTypes.add(attention) : openNeedTypes.delete(attention));
        const summary = element("summary");
        summary.append(element("span", label, `badge attention ${attention.toLowerCase()}`), ` ${count.toLocaleString()}`);
        if (rows.length > 1) {
            const all = element("button", `Mark ${rows.length.toLocaleString()} handled`);
            all.type = "button";
            all.setAttribute("aria-label", `Mark all ${label} messages handled`);
            all.onclick = (event) => {
                event.preventDefault();
                void markHandled(rows);
            };
            summary.append(all);
        }
        const list = element("ul", "", "messages needs");
        list.append(...rows.map((row) => attentionItem(row, { mailbox: "", onHandled: () => markHandled([row]) })));
        section.append(summary, list);
        return section;
    }

    function actionButton(text, onClick, label) {
        const button = element("button", text);
        button.type = "button";
        if (label) button.setAttribute("aria-label", label);
        button.onclick = onClick;
        return button;
    }

    function selectGroups(groups) {
        for (const group of groups) for (const { ref } of group.rows) selected.add(ref);
        hideConfirm();
        render();
        byId("email-actions").scrollIntoView({ block: "nearest" });
    }

    function renderSummary() {
        const steps = [];
        const step = (text, detail, ...buttons) => {
            const item = element("li");
            item.append(element("span", text));
            if (detail) item.append(element("span", detail, "muted"));
            item.append(...buttons);
            steps.push(item);
        };
        for (const type of review.needsYouByType ?? []) {
            step(NEXT_STEP[type.attention]?.(type.count) ?? `${type.label}: ${plural(type.count, "message")}`, "",
                actionButton("Show", () => {
                    openNeedTypes.add(type.attention);
                    const section = byId(`email-needs-${type.attention.toLowerCase()}`);
                    section.open = true;
                    section.scrollIntoView({ block: "start" });
                }, `Show ${type.label} messages`));
        }
        const deletes = review.groups.filter(({ action }) => action === "Delete");
        if (deletes.length) {
            const count = deletes.reduce((sum, { rows }) => sum + rows.length, 0);
            step(`Delete ${plural(count, "message")}`, `${plural(deletes.length, "group")}, e.g. ${deletes.slice(0, 3).map(groupName).join("; ")}`,
                actionButton("Select", () => selectGroups(deletes), "Select all suggested deletions"));
        }
        const moves = new Map();
        for (const group of review.groups.filter(({ action }) => action === "Move")) {
            moves.set(group.destination, [...(moves.get(group.destination) ?? []), group]);
        }
        for (const [destination, groups] of moves) {
            const count = groups.reduce((sum, { rows }) => sum + rows.length, 0);
            step(`Move ${plural(count, "message")} to ${destination}`, `${plural(groups.length, "group")}, e.g. ${groups.slice(0, 3).map(groupName).join("; ")}`,
                actionButton("Select", () => selectGroups(groups), `Select all suggested moves to ${destination}`));
        }
        if (review.groups.length > 1 && (deletes.length || moves.size)) {
            step("Review every suggested change at once", "",
                actionButton("Select all & review", () => {
                    selectGroups(review.groups);
                    planButton.click();
                }));
        }
        if (review.pending) {
            step(`Classify and group ${plural(review.pending, "unsorted message")} with Copilot`,
                "Suggests replies, actions, deletions, and moves; nothing changes until you apply it.",
                actionButton("Classify", () => byId("email-classify").click()));
        }
        if (!steps.length && review.sync.syncedAt && review.total) step("You're all caught up — nothing needs you or cleanup right now.", "");
        byId("email-summary").hidden = !steps.length;
        byId("email-summary-list").replaceChildren(...steps);
    }

    const groupName = (group) => group.group || `${group.sender} — ${group.subject}`;

    function render() {
        renderSync();
        options(ruleDestination, review.folders.map((path) => ({ id: path, label: path })), "Choose folder");
        const refs = new Set(groupRefs());
        for (const ref of selected) if (!refs.has(ref)) selected.delete(ref);
        const suggested = refs.size;
        const synced = review.sync.syncedAt;
        byId("email-overview").textContent = !synced ? (review.sync.running ? "Your Inbox is being copied to Taylor OS. Suggestions appear as soon as it finishes." : "")
            : !review.total ? "Your Inbox is empty."
                : suggested ? `${plural(suggested, "suggested change")} in ${plural(review.groups.length, "group")}. Nothing changes until you confirm.`
                    : "Nothing to clean up right now.";
        byId("email-pending").hidden = !review.pending;
        byId("email-pending-text").textContent = `${plural(review.pending, "message")} ${review.pending === 1 ? "hasn't" : "haven't"} been classified yet. `;

        byId("email-groups").replaceChildren(...review.groups.map(renderGroup));

        const needs = byId("email-needs");
        needs.hidden = !review.needsYouCount;
        byId("email-needs-title").textContent = `Needs you · ${review.needsYouCount.toLocaleString()}`;
        const needsList = byId("email-needs-list");
        needsList.replaceChildren(...(review.needsYouByType ?? []).map(renderNeedsType));
        if (review.needsYouCount > review.needsYou.length) {
            needsList.append(element("p", `Showing the first ${review.needsYou.length.toLocaleString()} of ${plural(review.needsYouCount, "message")}.`, "muted"));
        }
        renderSummary();

        const leftAlone = byId("email-left-alone");
        leftAlone.hidden = !review.leftAloneCount;
        byId("email-left-alone-title").textContent = `Left alone · ${review.leftAloneCount.toLocaleString()}`;
        byId("email-left-alone-list").replaceChildren(...review.leftAlone.map((row) => {
            const item = element("li");
            item.append(element("span", row.subject, row.unread ? "unread" : ""), element("span", ` — ${row.reason} · ${row.sender} · ${date(row.receivedAt)}`, "muted"));
            if (row.kept || row.handled) {
                const undo = element("button", row.handled ? "Undo handled" : "Undo keep");
                undo.type = "button";
                undo.setAttribute("aria-label", `${row.handled ? "Undo handled" : "Undo keep"} for ${row.subject}`);
                undo.onclick = () => void run(async () => {
                    await request("email-unkeep", { alias: alias(), refs: [row.ref] });
                    status.textContent = row.handled ? "Moved back into Needs you or suggestions." : "Moved back into suggestions.";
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
            if (polled !== mailbox.value) return;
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

    async function loadRules() {
        const list = byId("email-rule-list");
        const feedback = byId("email-rule-status");
        if (!alias()) {
            list.replaceChildren();
            feedback.textContent = "Choose a mailbox.";
            return;
        }
        const { rules } = await request("email-rules", { alias: alias() });
        list.replaceChildren(...rules.map((rule) => {
            const item = element("li");
            const wait = rule.action === "Keep" ? "always" : rule.afterDays ? `after ${rule.afterDays} day(s)` : "immediately";
            const detail = rule.action === "Move" ? `Move to ${rule.destination}` : rule.action;
            const summary = element("span", `${rule.sender} — ${rule.subject}: ${detail} ${wait}`);
            const remove = element("button", "Remove");
            remove.type = "button";
            remove.setAttribute("aria-label", `Remove rule for ${rule.sender}: ${rule.subject}`);
            remove.onclick = () => void run(async () => {
                await request("email-rule-remove", { alias: alias(), ruleId: rule.id });
                await loadRules();
                feedback.textContent = "Rule removed. Existing suggestions were restored where possible.";
                await loadReview();
            }, feedback);
            item.append(summary, remove);
            return item;
        }));
        if (!rules.length) list.replaceChildren(element("li", "No custom rules yet.", "muted"));
        feedback.textContent = "";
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
        if (!mailbox.value) {
            syncStatus.textContent = "";
            byId("email-groups").replaceChildren();
            byId("email-actions").hidden = true;
            byId("email-left-alone").hidden = true;
            byId("email-needs").hidden = true;
            byId("email-summary").hidden = true;
            byId("email-pending").hidden = true;
            byId("email-overview").textContent = "";
            byId("email-rule-list").replaceChildren();
            byId("email-rule-status").textContent = "";
        } else {
            await loadReview();
            await loadRules();
        }
        if (tabs.activity.tab.getAttribute("aria-selected") === "true") await loadActivity();
        if (tabs.learned.tab.getAttribute("aria-selected") === "true") await loadPreferences();
    }

    mailbox.onchange = () => void run(chooseMailbox);
    ruleAction.onchange = () => {
        const keep = ruleAction.value === "Keep";
        ruleAgeLabel.hidden = keep;
        ruleDestinationLabel.hidden = ruleAction.value !== "Move";
    };
    ruleForm.onsubmit = (event) => {
        event.preventDefault();
        void run(async () => {
            const input = {
                alias: alias(),
                sender: byId("email-rule-sender").value,
                subject: byId("email-rule-subject").value,
                action: ruleAction.value,
                afterDays: ruleAction.value === "Keep" ? 0 : Number(byId("email-rule-age").value),
                destination: ruleDestination.value,
            };
            const { rule } = await request("email-rule-add", input);
            ruleForm.reset();
            ruleAction.onchange();
            await loadRules();
            byId("email-rule-status").textContent = "Rule saved. Matching Inbox messages are now suggestions for review.";
            await loadReview();
            byId("email-rule-sender").focus();
            return rule;
        }, byId("email-rule-status"));
    };
    syncButton.onclick = () => void run(async () => {
        await request("email-sync", { alias: mailbox.value });
        status.textContent = "Inbox sync started. Progress shows above.";
        pollUntil = Date.now() + 15 * 60 * 1000;
        schedulePoll();
    });
    byId("email-classify").onclick = () => void run(async () => {
        await request("email-classify", { alias: alias() });
        pollUntil = Date.now() + 15 * 60 * 1000;
        status.textContent = "Classifying and grouping with related messages from this Inbox. Suggestions appear here as they're saved; nothing changes in Outlook until you apply a review.";
        schedulePoll();
    });

    keepButton.onclick = () => void run(async () => {
        const refs = [...selected];
        const { learned } = await request("email-keep", { alias: alias(), refs });
        selected.clear();
        status.textContent = `Kept ${plural(refs.length, "message")} in your Inbox and out of suggestions.`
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
        await request("email-apply", { planId });
        selected.clear();
        status.textContent = "Applying confirmed changes. Progress shows above.";
        pollUntil = Date.now() + 15 * 60 * 1000;
        schedulePoll();
    });

    async function loadMailboxes() {
        const previous = mailbox.value;
        const { mailboxes } = await request("email-mailboxes");
        status.textContent = "";
        byId("email-setup").hidden = mailboxes.length > 0;
        options(mailbox, mailboxes, mailboxes.length ? "Choose mailbox" : "No Microsoft accounts connected");
        const saved = previous || localStorage.getItem("taylor-os-mailbox");
        mailbox.value = mailboxes.some(({ id }) => id === saved) ? saved : mailboxes.length === 1 ? mailboxes[0].id : "";
        options(ruleDestination, review?.folders.map((path) => ({ id: path, label: path })) ?? [], "Choose folder");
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
