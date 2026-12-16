function element(tag, text, className) {
    const node = document.createElement(tag);
    if (text) node.textContent = text;
    if (className) node.className = className;
    return node;
}

const shortDate = (iso) => new Date(iso).toLocaleDateString(undefined, { month: "short", day: "numeric" });

/** One Needs you row with a Mark handled action. */
export function attentionItem(row, { mailbox, onHandled }) {
    const item = element("li", "", "needs-item");
    const head = element("div", "", "card-head");
    head.append(element("span", row.label, `chip attention ${row.attention.toLowerCase()}`),
        element("span", row.subject, row.unread ? "unread" : ""));
    const meta = [row.sender, mailbox, shortDate(row.receivedAt), row.priority === "High" ? "High priority" : ""].filter(Boolean).join(" · ");
    const handled = element("button", "Mark handled", "link");
    handled.type = "button";
    handled.setAttribute("aria-label", `Mark handled: ${row.subject}`);
    handled.onclick = () => {
        handled.disabled = true;
        void onHandled(row).catch(() => { handled.disabled = false; });
    };
    item.append(head, element("p", row.reason, "preview"), element("p", meta, "muted preview"), handled);
    return item;
}

const JOB_AREAS = {
    calendar: ["agenda-refresh", "calendar-import", "calendar-clear"],
    email: ["email-sync", "email-apply", "inbox-classify"],
};

/** Shows active background jobs inline so people don't need to switch to Jobs. */
export function renderAreaJobs(list, items, area) {
    const kinds = area ? JOB_AREAS[area] : null;
    const active = items.filter((item) => item.kind !== "inbox-email" && !item.completedAt
        && ["queued", "running", "interrupted"].includes(item.status) && (!kinds || kinds.includes(item.kind)));
    list.hidden = !active.length;
    list.replaceChildren(...active.map((item) => {
        const row = element("li");
        const head = element("div", "", "card-head");
        head.append(element("strong", item.title), element("span", item.status, `chip ${item.status}`));
        row.append(head);
        if (item.detail) row.append(element("div", item.detail, "muted"));
        if (item.progress > 0) {
            const bar = element("progress");
            bar.max = 100;
            bar.value = item.progress;
            bar.setAttribute("aria-label", `${item.title} progress`);
            row.append(bar);
        }
        return row;
    }));
}

export function setupToday({ byId, request, visible, openView }) {
    const status = byId("today-status");
    const needs = byId("today-needs");
    const schedule = byId("today-agenda");
    const refresh = byId("today-refresh");
    let loading = false;

    function renderAgenda(result) {
        if (!result.accounts.length) {
            schedule.replaceChildren(element("p", "Connect a Microsoft account in Accounts to see your calendar.", "empty muted"));
            return;
        }
        const timeFormat = new Intl.DateTimeFormat(undefined, { hour: "numeric", minute: "2-digit", timeZone: result.timeZone });
        const today = result.days[0]?.events ?? [];
        const now = Date.now();
        const upcoming = today.filter((event) => event.allDay || Date.parse(event.end) > now);
        const noneSelected = result.accounts.every(({ noCalendarsSelected }) => noCalendarsSelected);
        const complete = result.accounts.every((account) => account.complete && !account.error);
        const synced = result.accounts.map(({ syncedAt }) => syncedAt).filter(Boolean).sort()[0];
        const nodes = [];
        if (!upcoming.length) {
            const empty = noneSelected ? "No calendars selected." : !complete ? "No upcoming events in the saved agenda."
                : today.length ? "Nothing else on your calendar today." : "Nothing on your calendar today.";
            nodes.push(element("p", empty, "empty muted"));
        } else {
            const list = element("ul", "", "row-list");
            for (const event of upcoming) {
                const timed = !event.allDay;
                const when = timed ? `${timeFormat.format(new Date(event.start))} – ${timeFormat.format(new Date(event.end))}` : "All day";
                const current = timed && Date.parse(event.start) <= now;
                const item = element("li");
                item.append(element("strong", event.subject), element("div", [current ? "Now" : when, event.location, event.account].filter(Boolean).join(" · "), "muted"));
                list.append(item);
            }
            nodes.push(list);
        }
        const tomorrow = result.days[1]?.events ?? [];
        if (tomorrow.length) {
            const first = tomorrow.find((event) => !event.allDay) ?? tomorrow[0];
            nodes.push(element("p", `Tomorrow: ${tomorrow.length} event${tomorrow.length === 1 ? "" : "s"}, starting with ${first.subject}${first.allDay ? "" : ` at ${timeFormat.format(new Date(first.start))}`}.`, "muted"));
        }
        const more = element("button", "Open full agenda", "link");
        more.type = "button";
        more.onclick = () => openView("calendar-agenda");
        nodes.push(more);
        if (synced) nodes.push(element("p", `Calendar saved ${new Date(synced).toLocaleString(undefined, { dateStyle: "short", timeStyle: "short" })}.`, "muted"));
        schedule.replaceChildren(...nodes);
    }

    function renderNeeds({ mailboxes }) {
        if (!mailboxes.length) {
            needs.replaceChildren(element("p", "Connect a Microsoft or Google account in Accounts to see mail that needs you.", "empty muted"));
            return;
        }
        const total = mailboxes.reduce((sum, { count }) => sum + count, 0);
        byId("today-needs-title").textContent = total ? `Needs you · ${total.toLocaleString()}` : "Needs you";
        const nodes = [];
        const list = element("ul", "", "row-list");
        for (const box of mailboxes) {
            for (const row of box.items) {
                list.append(attentionItem(row, {
                    mailbox: mailboxes.length > 1 ? box.label : "",
                    onHandled: async () => {
                        await request("email-handled", { alias: box.mailbox, refs: [row.ref] });
                        await load();
                    },
                }));
            }
        }
        if (list.children.length) nodes.push(list);
        else nodes.push(element("p", "Nothing needs you right now.", "empty muted"));
        for (const box of mailboxes) {
            const notes = [];
            if (box.count > box.items.length) notes.push(`${(box.count - box.items.length).toLocaleString()} more in ${box.label}`);
            if (box.error) notes.push(`${box.label}: last sync failed (${box.error})`);
            else if (!box.syncedAt) notes.push(`${box.label} hasn't been synced yet`);
            if (box.pending) notes.push(`${box.pending.toLocaleString()} message${box.pending === 1 ? "" : "s"} in ${box.label} not classified yet`);
            if (!notes.length) continue;
            const line = element("p", `${notes.join(" · ")}. `, "muted");
            if (box.pending && !box.error) {
                const classify = element("button", "Ask Copilot to classify", "link");
                classify.type = "button";
                classify.onclick = () => {
                    classify.disabled = true;
                    void request("email-classify", { alias: box.mailbox })
                        .then(() => { status.textContent = `Classifying ${box.label} in the background. Results appear here as they're saved.`; })
                        .catch((error) => { status.textContent = error.message; classify.disabled = false; });
                };
                line.append(classify);
            }
            nodes.push(line);
        }
        const review = element("button", "Review Inbox cleanup", "link");
        review.type = "button";
        review.onclick = () => openView("email-clean");
        nodes.push(review);
        needs.replaceChildren(...nodes);
    }

    async function load() {
        if (loading || !visible()) return;
        loading = true;
        try {
            const [agendaResult, attention] = await Promise.all([request("agenda"), request("email-attention")]);
            byId("today-title").textContent = `Today · ${new Date().toLocaleDateString(undefined, { weekday: "long", month: "long", day: "numeric" })}`;
            renderNeeds(attention);
            renderAgenda(agendaResult);
        } catch (error) {
            status.textContent = `Couldn't load today: ${error.message}`;
        } finally {
            loading = false;
        }
    }

    refresh.onclick = () => {
        refresh.disabled = true;
        void (async () => {
            try {
                const { mailboxes } = await request("email-mailboxes");
                await Promise.all([request("agenda-refresh", {}), ...mailboxes.map(({ id }) => request("email-sync", { alias: id }))]);
                status.textContent = "Refreshing connected Inboxes and the Outlook agenda. This view updates when it finishes.";
            } catch (error) {
                status.textContent = `Couldn't start the refresh: ${error.message}`;
            } finally {
                refresh.disabled = false;
            }
        })();
    };
    setInterval(() => { if (!document.hidden) void load(); }, 60 * 1000);
    return load;
}
