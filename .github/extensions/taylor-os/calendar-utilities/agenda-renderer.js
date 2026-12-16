export function setupAgenda({ byId, request, visible }) {
    const refresh = byId("agenda-refresh");
    const status = byId("agenda-status");
    const accounts = byId("agenda-accounts");
    const days = byId("agenda-days");
    let loading = false;

    function text(tag, value, className = "") {
        const element = document.createElement(tag);
        element.textContent = value;
        element.className = className;
        return element;
    }

    function render(result) {
        const dayFormat = new Intl.DateTimeFormat(undefined, { weekday: "long", month: "short", day: "numeric", timeZone: "UTC" });
        const timeFormat = new Intl.DateTimeFormat(undefined, { hour: "numeric", minute: "2-digit", timeZone: result.timeZone });
        const dateTimeFormat = new Intl.DateTimeFormat(undefined, { dateStyle: "short", timeStyle: "short", timeZone: result.timeZone });
        const localDateFormat = new Intl.DateTimeFormat("en-CA", {
            year: "numeric", month: "2-digit", day: "2-digit", timeZone: result.timeZone,
        });
        accounts.replaceChildren(...result.accounts.map(({ label, syncedAt, error, complete }) => {
            const sync = syncedAt ? `Last synced ${dateTimeFormat.format(new Date(syncedAt))}` : "Not synced yet";
            return text("li", `${label}: ${sync}${syncedAt && !complete ? " (partial date range)" : ""}${error ? `. Refresh failed: ${error}` : ""}`);
        }));
        accounts.hidden = !result.accounts.length;
        const complete = result.accounts.every((account) => account.complete && !account.error);
        days.replaceChildren(...(result.accounts.length ? result.days.map(({ date, events }, index) => {
            const section = document.createElement("section");
            const heading = dayFormat.format(new Date(`${date}T00:00:00Z`));
            section.append(text("h3", index === 0 ? `Today · ${heading}` : heading));
            if (!events.length) {
                section.append(text("p", complete ? "No events." : "No saved events.", "muted"));
                return section;
            }
            const list = document.createElement("ul");
            for (const event of events) {
                const item = document.createElement("li");
                const time = (value) => {
                    const instant = new Date(value);
                    return (localDateFormat.format(instant) === date ? timeFormat : dateTimeFormat).format(instant);
                };
                const when = event.allDay ? "All day" : `${time(event.start)} – ${time(event.end)}`;
                item.append(text("strong", event.subject), text("div", [when, event.location, event.calendar, event.account].filter(Boolean).join(" · "), "muted"));
                list.append(item);
            }
            section.append(list);
            return section;
        }) : []));
    }

    async function load() {
        if (loading || !visible()) return;
        loading = true;
        refresh.disabled = true;
        status.textContent = "Loading saved agenda…";
        try {
            const cached = await request("agenda");
            render(cached);
            if (!cached.accounts.length) {
                status.textContent = "Connect a Microsoft account in Accounts to see your agenda.";
                return;
            }
            status.textContent = "Refreshing from Outlook…";
            const updated = await request("agenda-refresh", {});
            render(updated);
            status.textContent = updated.accounts.some((account) => account.error)
                ? "Some calendars could not refresh. Showing saved events where available."
                : updated.accounts.length ? "" : "Connect a Microsoft account in Accounts to see your agenda.";
        } catch (error) {
            status.textContent = `Couldn't load the agenda: ${error.message}`;
        } finally {
            refresh.disabled = false;
            loading = false;
        }
    }

    refresh.onclick = load;
    setInterval(() => { if (!document.hidden) void load(); }, 5 * 60 * 1000);
    return load;
}
