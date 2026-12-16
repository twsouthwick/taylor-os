export function setupCalendarSettings({ byId, request, visible }) {
    const form = byId("agenda-selection");
    const pickerAccount = byId("agenda-picker-account");
    const pickerFields = byId("agenda-picker-fields");
    const pickerCalendars = byId("agenda-picker-calendars");
    const pickerStatus = byId("agenda-picker-status");
    const includeAll = byId("agenda-include-all");
    let busy = false;

    async function run(action, failure) {
        if (busy) return;
        busy = pickerAccount.disabled = pickerFields.disabled = true;
        try {
            await action();
        } catch (error) {
            pickerStatus.textContent = `Couldn't ${failure}: ${error.message}`;
        } finally {
            busy = pickerAccount.disabled = pickerFields.disabled = false;
        }
    }

    async function loadCalendars() {
        pickerFields.hidden = true;
        pickerStatus.textContent = "Loading calendars...";
        const { calendars, calendarIds } = await request("agenda-calendars", { accountId: pickerAccount.value });
        includeAll.checked = calendarIds === null;
        const selected = new Set(calendarIds);
        pickerCalendars.replaceChildren(...calendars.map(({ id, label }) => {
            const input = document.createElement("input");
            input.type = "checkbox";
            input.value = id;
            input.checked = includeAll.checked || selected.has(id);
            const row = document.createElement("label");
            row.append(input, label);
            return row;
        }));
        pickerCalendars.hidden = includeAll.checked;
        pickerFields.hidden = false;
        pickerStatus.textContent = calendars.length ? "" : "No Outlook calendars were found for this account.";
    }

    pickerAccount.onchange = () => void run(loadCalendars, "load calendars");
    includeAll.onchange = () => { pickerCalendars.hidden = includeAll.checked; };
    form.onsubmit = (event) => {
        event.preventDefault();
        if (pickerFields.hidden) return;
        void run(async () => {
            const calendarIds = includeAll.checked ? null : [...pickerCalendars.querySelectorAll("input:checked")].map(({ value }) => value);
            await request("agenda-calendar-selection", { accountId: pickerAccount.value, calendarIds });
            pickerStatus.textContent = "Selection saved. Use Refresh in Agenda to load calendars that aren't cached yet.";
        }, "save calendars");
    };

    return () => {
        if (!visible()) return;
        return run(async () => {
            form.hidden = true;
            pickerStatus.textContent = "Loading accounts...";
            const { accounts } = await request("state");
            if (!visible()) return;
            if (!accounts.length) {
                pickerStatus.textContent = "Connect a Microsoft account in Accounts to choose calendars.";
                return;
            }
            const previous = pickerAccount.value;
            pickerAccount.replaceChildren(...accounts.map(({ id, label }) => new Option(label, id)));
            if (accounts.some(({ id }) => id === previous)) pickerAccount.value = previous;
            form.hidden = false;
            await loadCalendars();
        }, "load calendar settings");
    };
}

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
        accounts.replaceChildren(...result.accounts.map(({ label, syncedAt, error, complete, noCalendarsSelected }) => {
            if (noCalendarsSelected) return text("li", `${label}: No calendars selected`);
            const sync = syncedAt ? `Last synced ${dateTimeFormat.format(new Date(syncedAt))}` : "Not synced yet";
            return text("li", `${label}: ${sync}${syncedAt && !complete ? " (some calendars or dates aren't cached yet)" : ""}${error ? `. Refresh failed: ${error}` : ""}`);
        }));
        accounts.hidden = !result.accounts.length;
        const complete = result.accounts.every((account) => account.complete && !account.error);
        if (result.accounts.length && result.accounts.every(({ noCalendarsSelected }) => noCalendarsSelected)) {
            days.replaceChildren(text("p", "No calendars selected.", "empty muted"));
            return;
        }
        days.replaceChildren(...(result.accounts.length ? result.days.map(({ date, events }, index) => {
            const section = document.createElement("section");
            section.className = "card";
            const heading = dayFormat.format(new Date(`${date}T00:00:00Z`));
            section.append(text("h3", index === 0 ? `Today · ${heading}` : heading));
            if (!events.length) {
                section.append(text("p", complete ? "No events." : "No saved events.", "muted"));
                return section;
            }
            const list = text("ul", "", "row-list");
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
            status.textContent = "";
        } catch (error) {
            status.textContent = `Couldn't load the agenda: ${error.message}`;
        } finally {
            refresh.disabled = false;
            loading = false;
        }
    }

    refresh.onclick = async () => {
        refresh.disabled = true;
        try {
            await request("agenda-refresh", {});
            status.textContent = "Refreshing from Outlook. The agenda updates when it finishes.";
        } catch (error) {
            status.textContent = `Couldn't queue the refresh: ${error.message}`;
        } finally {
            refresh.disabled = false;
        }
    };
    setInterval(() => { if (!document.hidden) void load(); }, 5 * 60 * 1000);
    return load;
}
