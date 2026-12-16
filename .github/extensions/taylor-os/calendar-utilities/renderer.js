import { setupEmail } from "./email-renderer.js";
import { setupAgenda } from "./agenda-renderer.js";

const byId = (id) => document.getElementById(id);
const clientId = byId("client-id");
const clientSettings = byId("client-settings");
const editClientId = byId("edit-client-id");
const cancelClientId = byId("cancel-client-id");
const connect = byId("connect");
const cancel = byId("cancel");
const stopWrite = byId("stop-write");
const progress = byId("calendar-progress");
const progressBar = byId("calendar-progress-bar");
const progressLabel = byId("calendar-progress-label");
/** @type {{id: string, stopping: boolean} | null} */
let activeWrite = null;
const status = byId("status");
const review = byId("review");
const workItemsList = byId("work-items");
const workQueueStatus = byId("work-queue-status");
const confirm = byId("confirm");
const importer = {
    tab: byId("tab-import"), panel: byId("import"), fields: byId("import-fields"),
    source: byId("source"), sourceCalendar: byId("source-calendar"),
    destination: byId("destination"), destinationCalendar: byId("destination-calendar"),
    from: byId("import-from"), until: byId("import-until"), removeMissing: byId("remove-missing"), preview: byId("preview-import"),
};
const clearer = {
    tab: byId("tab-clear"), panel: byId("clear"), fields: byId("clear-fields"),
    account: byId("clear-account"), calendar: byId("clear-calendar"),
    from: byId("clear-from"), until: byId("clear-until"), preview: byId("preview-clear"),
};
const utilities = [importer, clearer];
const agenda = { tab: byId("tab-agenda"), panel: byId("agenda") };
let connected = [];
/** @type {{id: string, kind: "copy" | "clear", total: number} | null} */
let pending = null;
let locked = false;
let signingIn = false;
let savedClientId = null;
let editingClientId = false;

const today = new Date().toISOString().slice(0, 10);
importer.from.value = clearer.from.value = today;

async function request(path, body) {
    const response = await fetch(path, body === undefined ? undefined : {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(body),
    });
    const result = await response.json();
    if (!response.ok) throw new Error(result.error || `Request failed (HTTP ${response.status}).`);
    return result;
}

function options(select, choices, placeholder) {
    select.replaceChildren(new Option(placeholder, ""), ...choices.map(({ id, label }) => new Option(label, id)));
}

function showAccounts(accounts) {
    connected = accounts;
    byId("accounts").textContent = accounts.length ? "" : "No accounts connected yet.";
    byId("no-accounts").hidden = accounts.length > 0;
    byId("account-list").replaceChildren(...accounts.map(({ id, label, error }) => {
        const item = document.createElement("li");
        const text = document.createElement("span");
        text.textContent = label;
        if (error) {
            const note = document.createElement("span");
            note.className = "error";
            note.textContent = ` - ${error}`;
            text.append(note);
        }
        const remove = document.createElement("button");
        remove.type = "button";
        remove.textContent = "Remove";
        remove.setAttribute("aria-label", `Remove ${label}`);
        remove.onclick = () => {
            invalidateReview();
            void run(async () => {
                await request("remove-account", { accountId: id });
                await pollSignIn(false);
                status.textContent = `Removed ${label}.`;
            });
        };
        const reconnect = document.createElement("button");
        reconnect.type = "button";
        reconnect.textContent = "Reconnect";
        reconnect.setAttribute("aria-label", `Reconnect ${label}`);
        reconnect.onclick = () => connectAccount(id);
        const actions = document.createElement("span");
        actions.className = "toolbar";
        actions.append(reconnect, remove);
        item.append(text, actions);
        return item;
    }));
    for (const select of [importer.source, importer.destination, clearer.account]) options(select, accounts, "Choose account");
    for (const select of [importer.sourceCalendar, importer.destinationCalendar, clearer.calendar]) options(select, [], "Choose calendar");
}

function refreshControls() {
    const idle = !locked && !signingIn;
    connect.hidden = !savedClientId;
    connect.disabled = !idle || editingClientId;
    editClientId.hidden = !savedClientId;
    editClientId.disabled = !idle || editingClientId;
    editClientId.setAttribute("aria-expanded", String(editingClientId));
    clientSettings.hidden = !editingClientId;
    cancelClientId.hidden = !savedClientId;
    for (const control of clientSettings.elements) control.disabled = !idle;
    cancel.hidden = !signingIn;
    stopWrite.hidden = !activeWrite;
    stopWrite.disabled = activeWrite?.stopping !== false;
    for (const utility of utilities) utility.fields.disabled = !idle || connected.length === 0;
    for (const button of byId("account-list").querySelectorAll("button")) button.disabled = !idle;
    importer.preview.disabled = !(importer.sourceCalendar.value && importer.destinationCalendar.value && importer.from.value);
    clearer.preview.disabled = !(clearer.calendar.value && clearer.from.value);
    confirm.disabled = locked || !pending;
}

function invalidateReview() {
    pending = null;
    review.hidden = true;
    status.textContent = "";
    refreshControls();
}

async function run(action, queryLabel) {
    locked = true;
    refreshControls();
    try {
        if (queryLabel) {
            progressBar.removeAttribute("value");
            progressLabel.textContent = queryLabel;
            progress.hidden = false;
        }
        await action();
    } catch (error) {
        status.textContent = error.message;
    } finally {
        if (queryLabel) progress.hidden = true;
        locked = false;
        refreshControls();
    }
}

/** Wires a WAI-ARIA tab list; each entry needs `tab` and `panel` elements. */
function tabList(entries, onSelect) {
    const select = (selected) => {
        if (locked) return;
        for (const entry of entries) {
            const active = entry === selected;
            entry.tab.setAttribute("aria-selected", String(active));
            entry.tab.tabIndex = active ? 0 : -1;
            entry.panel.hidden = !active;
        }
        onSelect?.(selected);
    };
    for (const entry of entries) {
        entry.tab.onclick = () => select(entry);
        entry.tab.onkeydown = (event) => {
            if (event.key !== "ArrowRight" && event.key !== "ArrowLeft") return;
            const next = entries[(entries.indexOf(entry) + (event.key === "ArrowRight" ? 1 : entries.length - 1)) % entries.length];
            select(next);
            next.tab.focus();
        };
    }
    return select;
}
const areas = {
    calendar: { tab: byId("area-calendar"), panel: byId("calendar") },
    email: { tab: byId("area-email"), panel: byId("email") },
    accounts: { tab: byId("area-accounts"), panel: byId("accounts-area") },
    dashboard: { tab: byId("area-dashboard"), panel: byId("dashboard") },
};
const refreshEmail = setupEmail({ byId, request, options, tabList });
const refreshAgenda = setupAgenda({ byId, request, visible: () => !areas.calendar.panel.hidden && !agenda.panel.hidden });
const selectArea = tabList([areas.calendar, areas.email, areas.accounts, areas.dashboard], (area) => {
    invalidateReview();
    if (area === areas.email) void refreshEmail();
    if (area === areas.calendar && !agenda.panel.hidden) void refreshAgenda();
});
const selectUtility = tabList([agenda, ...utilities], (utility) => {
    invalidateReview();
    if (utility === agenda) void refreshAgenda();
});
const selectEmailView = (view) => refreshEmail(view);

function selectView(view) {
    if (view === "dashboard") {
        selectArea(areas.dashboard);
    } else if (view === "accounts") {
        selectArea(areas.accounts);
    } else if (view === "calendar-agenda" || view === "calendar-import" || view === "calendar-clear") {
        selectArea(areas.calendar);
        selectUtility(view === "calendar-agenda" ? agenda : view === "calendar-import" ? importer : clearer);
    } else if (view === "email-clean" || view === "email-activity" || view === "email-learned") {
        selectArea(areas.email);
        void selectEmailView(view.slice("email-".length));
    }
}

function renderWorkItems(items) {
    workQueueStatus.textContent = items.length ? `${items.filter(({ status }) => status === "running" || status === "queued").length} active operation(s).` : "No active or recent operations.";
    workItemsList.replaceChildren(...items.map((item) => {
        const row = document.createElement("li");
        row.className = "work-item";
        const heading = document.createElement("h2");
        heading.textContent = `${item.title} — ${item.status}`;
        const detail = document.createElement("p");
        detail.textContent = item.detail;
        const timestamp = document.createElement("p");
        timestamp.className = "muted";
        timestamp.textContent = `Updated ${new Date(item.updatedAt).toLocaleTimeString()}`;
        row.append(heading, detail);
        if (item.status === "running" || item.status === "queued") {
            if (item.progress > 0) {
                const progress = document.createElement("progress");
                progress.max = 100;
                progress.value = item.progress;
                row.append(progress);
            }
            if (item.canCancel) {
                const cancel = document.createElement("button");
                cancel.type = "button";
                cancel.textContent = item.cancelRequested ? "Stopping…" : "Cancel";
                cancel.disabled = item.cancelRequested;
                cancel.onclick = () => {
                    cancel.disabled = true;
                    void request("work-cancel", { workItemId: item.id }).then(({ cancelled }) => {
                        if (!cancelled) workQueueStatus.textContent = "That operation is already finished or cannot be cancelled.";
                    }).catch((error) => {
                        cancel.disabled = false;
                        workQueueStatus.textContent = `Couldn't cancel operation: ${error.message}`;
                    });
                };
                row.append(cancel);
            }
        }
        row.append(timestamp);
        return row;
    }));
}

const initialView = new URLSearchParams(location.search).get("view");
if (initialView) selectView(initialView);
const canvasEvents = new EventSource("events");
canvasEvents.addEventListener("view", (event) => {
    const { view } = JSON.parse(event.data);
    selectView(view);
});
canvasEvents.addEventListener("work-items", (event) => {
    renderWorkItems(JSON.parse(event.data));
});
async function pollSignIn(reset) {
    const state = await request("state");
    signingIn = state.signIn;
    byId("device").hidden = !state.device;
    if (state.device) {
        byId("verification").href = state.device.verificationUri;
        byId("user-code").textContent = state.device.userCode;
    } else {
        byId("verification").removeAttribute("href");
        byId("user-code").textContent = "";
    }
    if (state.signIn) {
        status.textContent = "Waiting for Microsoft sign-in.";
        setTimeout(() => { void run(() => pollSignIn(true)); }, 1000);
    } else {
        showAccounts(state.accounts);
        if (reset) status.textContent = state.signInError || "Microsoft account connected.";
    }
}

editClientId.onclick = () => {
    clientId.value = savedClientId;
    editingClientId = true;
    refreshControls();
    clientId.focus();
};

cancelClientId.onclick = () => {
    editingClientId = false;
    status.textContent = "";
    refreshControls();
    editClientId.focus();
};

clientSettings.onsubmit = (event) => {
    event.preventDefault();
    void run(async () => {
        const settings = await request("settings", { clientId: clientId.value.trim() });
        savedClientId = settings.clientId;
        editingClientId = false;
        status.textContent = "Client ID saved.";
    }).then(() => {
        if (!editingClientId) connect.focus();
    });
};

function connectAccount(accountId) {
    invalidateReview();
    void run(async () => {
        await request("connect", { accountId });
        await pollSignIn(true);
    });
}
connect.onclick = () => connectAccount();
cancel.onclick = () => { void run(() => request("cancel", {})); };

function loadCalendars(account, select, writable) {
    invalidateReview();
    options(select, [], "Choose calendar");
    if (!account.value) return;
    void run(async () => {
        const { calendars } = await request("calendars", { accountId: account.value });
        const choices = calendars.filter((entry) => !writable || entry.canEdit);
        options(select, choices, "Choose calendar");
        if (!choices.length) status.textContent = writable ? "No writable calendars found." : "No calendars found.";
    }, "Loading calendars...");
}
importer.source.onchange = () => loadCalendars(importer.source, importer.sourceCalendar, false);
importer.destination.onchange = () => loadCalendars(importer.destination, importer.destinationCalendar, true);
clearer.account.onchange = () => loadCalendars(clearer.account, clearer.calendar, true);
for (const input of [importer.sourceCalendar, importer.destinationCalendar, importer.from, importer.until, importer.removeMissing,
    clearer.calendar, clearer.from, clearer.until]) input.onchange = invalidateReview;

function showReview(kind, result, note) {
    const copying = kind === "copy";
    byId("review-title").textContent = copying ? "Review import" : "Review clear";
    if (copying) {
        byId("summary").textContent = `${result.events.length} planned change(s) in ${result.destination}.`;
    } else {
        byId("summary").textContent = `${result.events.length} event(s) to delete from ${result.destination}.`;
    }
    byId("note").textContent = note;
    byId("events").replaceChildren(...result.events.map(({ action, subject, start, isAllDay, recurrence, zone, dateOnly }) => {
        const item = document.createElement("li");
        const when = dateOnly ? start : isAllDay ? `${start.slice(0, 10)} (all day)` : `${start.slice(0, 16).replace("T", " ")} ${zone || "UTC"}`;
        const range = recurrence?.range;
        const series = range ? `; repeating series from ${range.startDate}, ${range.type === "endDate" ? `through ${range.endDate}` :
            range.type === "numbered" ? `${range.numberOfOccurrences} occurrences` : "no end date"}` : "";
        item.textContent = `${action ? `${action}: ` : ""}${subject} - ${when}${series}`;
        return item;
    }));
    pending = { id: result.id, kind, total: result.events.length };
    confirm.textContent = copying ? `Apply ${result.events.length} change(s)` : `Delete ${result.events.length} event(s)`;
    review.hidden = false;
}

importer.preview.onclick = () => {
    invalidateReview();
    void run(async () => {
        const result = await request("preview", {
            sourceId: importer.source.value, sourceCalendarId: importer.sourceCalendar.value,
            destinationId: importer.destination.value, destinationCalendarId: importer.destinationCalendar.value,
            from: importer.from.value, until: importer.until.value, removeMissing: importer.removeMissing.checked,
        });
        const skipped = [];
        if (result.unchanged) skipped.push(`${result.unchanged} already copied and unchanged`);
        if (result.matched) skipped.push(`${result.matched} already in the destination with the same title and times`);
        const skippedText = skipped.length ? ` Skipping ${skipped.join("; ")}.` : "";
        const overlap = result.overlaps ? ` ${result.overlaps} series may overlap untagged destination events; those events will not be changed.` : "";
        if (!result.events.length) {
            status.textContent = `The destination is up to date for this date range.${skippedText}`;
            return;
        }
        showReview("copy", result, `The dates select whole recurring series. A series can add or remove occurrences outside these dates. Only earlier standalone copies verified in this range are replaced; other copies may remain. Descriptions, attendees, attachments, and reminders are not copied. Updates overwrite changes made to imported copies.${overlap}${skippedText}`);
    }, "Checking the source and destination calendars...");
};

clearer.preview.onclick = () => {
    invalidateReview();
    void run(async () => {
        const result = await request("preview-clear", {
            destinationId: clearer.account.value, destinationCalendarId: clearer.calendar.value,
            from: clearer.from.value, until: clearer.until.value,
        });
        const kept = result.meetings ? ` ${result.meetings} meeting(s) with attendees will be kept, because deleting them can send cancellations.` : "";
        if (!result.events.length) {
            status.textContent = `No events to delete in this date range.${kept}`;
            return;
        }
        showReview("clear", result, `Deletes events that start in this range, including single occurrences of recurring series. Deleted events go to Deleted Items.${kept}`);
    }, "Checking the destination calendar...");
};

confirm.onclick = () => {
    if (!pending || locked) return;
    const { id, kind, total } = pending;
    invalidateReview();
    void run(async () => {
        const operation = { id, stopping: false };
        activeWrite = operation;
        refreshControls();
        const showCompleted = (completed) => {
            progressBar.value = completed;
            progressLabel.textContent = `${completed} of ${total} changes confirmed`;
        };
        progressBar.max = total;
        showCompleted(0);
        progress.hidden = false;
        const pollProgress = async () => {
            try {
                const { completed } = await request("calendar-write-progress", { previewId: id });
                if (activeWrite === operation && completed !== null) showCompleted(completed);
            } catch (error) {
                if (activeWrite === operation) progressLabel.textContent = `Couldn't refresh progress: ${error.message}`;
            } finally {
                if (activeWrite === operation) timer = setTimeout(pollProgress, 400);
            }
        };
        let timer = setTimeout(pollProgress, 400);
        try {
            status.textContent = kind === "copy" ? "Applying changes..." : "Deleting events...";
            const result = await request(kind, { previewId: id });
            let counts = kind === "copy"
                ? `Added ${result.added}, updated ${result.updated}, removed ${result.removed} event(s).`
                : `Deleted ${result.completed} event(s).`;
            if (result.editedOccurrences || result.cancelledOccurrences) {
                counts += ` Edited ${result.editedOccurrences} and cancelled ${result.cancelledOccurrences} recurring occurrence(s).`;
            }
            if (result.incompleteSeries) counts += " A recurring series was only partly updated.";
            status.textContent = result.stopped ? `Stopped. ${counts} Preview again to see what remains.` : counts;
        } finally {
            activeWrite = null;
            clearTimeout(timer);
            progress.hidden = true;
        }
    });
};

stopWrite.onclick = async () => {
    const operation = activeWrite;
    if (!operation || operation.stopping) return;
    operation.stopping = true;
    refreshControls();
    try {
        const result = await request("stop-calendar-write", { previewId: operation.id });
        if (activeWrite === operation && result.stopping) status.textContent = "Stopping after the current Microsoft Graph request...";
    } catch (error) {
        if (activeWrite === operation) {
            status.textContent = `Couldn't request cancellation: ${error.message}`;
            operation.stopping = false;
        }
    } finally {
        refreshControls();
    }
};

void run(async () => {
    await pollSignIn(false);
    const settings = await request("settings");
    savedClientId = settings.clientId;
    editingClientId = !savedClientId;
}).then(() => {
    if (!connected.length && !initialView) selectArea(areas.accounts);
});