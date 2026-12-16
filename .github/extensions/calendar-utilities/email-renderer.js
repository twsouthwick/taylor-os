const day = 24 * 60 * 60 * 1000;
const ago = (days) => new Date(Date.now() - days * day).toISOString();
const sample = {
    sample: true,
    mailbox: "Sample mailbox",
    sync: { running: false, progress: null, syncedAt: ago(0), error: null },
    total: 9,
    pending: 2,
    groups: [
        {
            key: 1, action: "Delete", destination: null, source: "Cleanup rule", sender: "USPS",
            subject: "USPS® Expected Delivery by Friday", rationale: "Expired USPS expected-delivery notifications, older than 14 days",
            rows: [
                { ref: 1, subject: "USPS® Expected Delivery by Friday", sender: "USPS", receivedAt: ago(30), preview: "Your package is scheduled for delivery…", unread: false },
                { ref: 2, subject: "USPS® Expected Delivery on Monday", sender: "USPS", receivedAt: ago(21), preview: "Your package is scheduled for delivery…", unread: false },
            ],
        },
        {
            key: 3, action: "Move", destination: "Receipts", source: "Copilot", sender: "Contoso Store",
            subject: "Your order 4182 receipt", rationale: "Receipt worth keeping outside the Inbox",
            rows: [
                { ref: 3, subject: "Your order 4182 receipt", sender: "Contoso Store", receivedAt: ago(12), preview: "Thanks for your order. Total: $42.10", unread: false },
                { ref: 4, subject: "Your order 5371 receipt", sender: "Contoso Store", receivedAt: ago(4), preview: "Thanks for your order. Total: $18.99", unread: true },
            ],
        },
        {
            key: 5, action: "Delete", destination: null, source: "Copilot", sender: "Fabrikam Deals",
            subject: "Weekend sale ends tonight", rationale: "Promotion that has ended",
            rows: [{ ref: 5, subject: "Weekend sale ends tonight", sender: "Fabrikam Deals", receivedAt: ago(9), preview: "Last chance for 30% off…", unread: true }],
        },
    ],
    leftAloneCount: 2,
    leftAlone: [
        { ref: 6, subject: "Microsoft account security info was added", sender: "Microsoft account team", receivedAt: ago(2), reason: "Microsoft account security-info change notices, still recent", kept: false },
        { ref: 7, subject: "Dinner Saturday?", sender: "Alex", receivedAt: ago(1), reason: "Flagged in Outlook", kept: false },
    ],
    folders: ["Receipts"],
};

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
    tabList(Object.values(tabs), (entry) => {
        if (entry === tabs.activity) void run(loadActivity);
        if (entry === tabs.learned) void run(loadPreferences, byId("email-preference-status"));
    });

    const alias = () => (review?.sample ? "" : mailbox.value);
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
        const blocked = busy || !total || Boolean(review?.sample);
        keepButton.disabled = blocked;
        planButton.disabled = blocked;
        byId("email-apply").disabled = busy || !plan;
        syncButton.disabled = busy || !mailbox.value || Boolean(review?.sync.running);
        byId("email-classify").disabled = busy || Boolean(review?.sample);
    }

    function selectionChanged() {
        hideConfirm();
        updateActions();
    }

    function renderSync() {
        const { sync, total } = review;
        syncStatus.className = sync.error && !sync.running ? "error" : "muted";
        syncStatus.textContent = review.sample ? "Sample data only. Nothing here reads or changes a mailbox."
            : sync.running ? `Syncing Inbox… ${plural(sync.progress?.received ?? 0, "message")} received so far.`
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

    function render() {
        renderSync();
        const refs = new Set(groupRefs());
        for (const ref of selected) if (!refs.has(ref)) selected.delete(ref);
        const suggested = refs.size;
        const synced = review.sample || review.sync.syncedAt;
        byId("email-overview").textContent = !synced ? (review.sync.running ? "Your Inbox is being copied to Taylor OS. Suggestions appear as soon as it finishes." : "")
            : !review.total ? "Your Inbox is empty."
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
            item.append(element("span", row.subject, row.unread ? "unread" : ""), element("span", ` — ${row.reason} · ${row.sender} · ${date(row.receivedAt)}`, "muted"));
            if (row.kept && !review.sample) {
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
        const active = review && !review.sample && (review.sync.running || Date.now() < pollUntil);
        if (active) pollTimer = setTimeout(() => void poll(), review.sync.running ? 2000 : 5000);
    }

    async function poll() {
        if (busy || !mailbox.value) return schedulePoll();
        try {
            const polled = mailbox.value;
            const next = await request("email-review", { alias: polled });
            if (polled !== mailbox.value || review?.sample) return;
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
            list.replaceChildren(element("li", review?.sample ? "Activity appears here after you apply changes to a real mailbox." : "Choose a mailbox.", "muted"));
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
            feedback.textContent = review?.sample ? "Learned preferences are saved per real mailbox." : "Choose a mailbox.";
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
            byId("email-pending").hidden = true;
            byId("email-overview").textContent = "";
            return;
        }
        await loadReview();
        if (!review.sync.syncedAt && !review.sync.running && !review.sync.error) {
            await request("email-sync", { alias: mailbox.value });
            await loadReview();
        }
        if (tabs.activity.tab.getAttribute("aria-selected") === "true") await loadActivity();
        if (tabs.learned.tab.getAttribute("aria-selected") === "true") await loadPreferences();
    }

    mailbox.onchange = () => void run(chooseMailbox);
    syncButton.onclick = () => void run(async () => {
        await request("email-sync", { alias: mailbox.value });
        await loadReview();
    });
    byId("email-sample").onclick = () => {
        clearTimeout(pollTimer);
        selected.clear();
        openGroups.clear();
        hideConfirm();
        status.textContent = "";
        review = structuredClone(sample);
        render();
        void run(loadActivity);
        void run(loadPreferences, byId("email-preference-status"));
    };
    byId("email-classify").onclick = () => void run(async () => {
        await request("email-classify", { alias: alias() });
        pollUntil = Date.now() + 15 * 60 * 1000;
        status.textContent = "Asked Copilot to classify in chat. Suggestions appear here as they're saved; nothing changes in your mailbox.";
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

    void run(async () => {
        const { mailboxes } = await request("email-mailboxes");
        options(mailbox, mailboxes, mailboxes.length ? "Choose mailbox" : "No mailboxes registered");
        if (!mailboxes.length) {
            syncStatus.className = "muted";
            syncStatus.textContent = "Register a personal mailbox in Copilot chat with /mailbox add <alias>, then reopen this tab. Or try the sample.";
            return;
        }
        const saved = localStorage.getItem("taylor-os-mailbox");
        mailbox.value = mailboxes.some(({ id }) => id === saved) ? saved : mailboxes.length === 1 ? mailboxes[0].id : "";
        if (mailbox.value) await chooseMailbox();
    });
}
