import { setupEmail } from "./email-renderer.js";
import { setupAgenda, setupCalendarSettings } from "./agenda-renderer.js";
import { renderAreaJobs, setupToday } from "./today-renderer.js";

const byId = (id) => document.getElementById(id);
const clientId = byId("client-id");
const clientSettings = byId("client-settings");
const editClientId = byId("edit-client-id");
const cancelClientId = byId("cancel-client-id");
const connect = byId("connect");
const connectGoogle = byId("connect-google");
const editGoogleClient = byId("edit-google-client");
const cancelGoogleClient = byId("cancel-google-client");
const googleClientForm = byId("google-client-form");
const accountStatus = byId("accounts-status");
const cancel = byId("cancel");
const progress = byId("calendar-progress");
const progressBar = byId("calendar-progress-bar");
const progressLabel = byId("calendar-progress-label");
/** @type {{id: string, stopping: boolean} | null} */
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
const calendarSettings = { tab: byId("tab-calendar-settings"), panel: byId("calendar-settings") };
const calendarViews = new Map([
    ["calendar-agenda", agenda], ["calendar-import", importer], ["calendar-clear", clearer], ["calendar-settings", calendarSettings],
]);
let connected = [];
/** @type {{id: string, kind: "copy" | "clear"} | null} */
let pending = null;
let locked = false;
let signingIn = false;
let savedClientId = null;
let editingClientId = false;
let googleConfigured = false;
let editingGoogleClient = false;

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

function element(tag, text, className) {
    const node = document.createElement(tag);
    if (text) node.textContent = text;
    if (className) node.className = className;
    return node;
}

function button(text, label, onclick, className) {
    const node = element("button", text, className);
    node.type = "button";
    node.setAttribute("aria-label", label);
    node.onclick = onclick;
    return node;
}

/** Microsoft labels are "Name (address)"; Google labels are the address. */
function accountName(label) {
    const match = /^(.*) \(([^()]+)\)$/.exec(label);
    return match ? { name: match[1], address: match[2] } : { name: label, address: "" };
}

function showAccounts(accounts) {
    connected = accounts.filter(({ provider }) => provider !== "google");
    byId("accounts").textContent = accounts.length ? "" : "No accounts connected yet. Add one below.";
    byId("no-accounts").hidden = connected.length > 0;
    byId("account-list").replaceChildren(...accounts.map(({ id, label, error, provider }) => {
        const google = provider === "google";
        const { name, address } = accountName(label);
        const who = element("div", "", "account-who");
        who.append(element("strong", name));
        const details = [address, google ? "Email" : "Calendar and Email"].filter(Boolean).join(" · ");
        who.append(element("span", details, "muted"));
        if (error) who.append(element("span", error, "error"));
        const actions = element("div", "", "account-actions");
        actions.append(
            button("Reconnect", `Reconnect ${label}`, () => connectAccount(id, provider)),
            button("Remove", `Remove ${label}`, () => {
                invalidateReview();
                void run(async () => {
                    await request("remove-account", { accountId: id });
                    await pollSignIn(false);
                    accountStatus.textContent = `Removed ${label}.`;
                });
            }, "danger"),
        );
        const item = element("li");
        item.append(element("span", google ? "Gmail" : "Outlook", `chip ${google ? "google" : "microsoft"}`), who, actions);
        return item;
    }));
    for (const select of [importer.source, importer.destination, clearer.account]) options(select, connected, "Choose account");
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
    connectGoogle.hidden = !googleConfigured;
    connectGoogle.disabled = !idle || editingGoogleClient;
    editGoogleClient.hidden = !googleConfigured;
    editGoogleClient.disabled = !idle || editingGoogleClient;
    editGoogleClient.setAttribute("aria-expanded", String(editingGoogleClient));
    googleClientForm.hidden = !editingGoogleClient && googleConfigured;
    cancelGoogleClient.hidden = !googleConfigured;
    for (const control of googleClientForm.elements) control.disabled = !idle;
    cancel.hidden = !signingIn;
    byId("sign-in").hidden = !signingIn;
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
        (areas.accounts.panel.hidden ? status : accountStatus).textContent = error.message;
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
    today: { tab: byId("area-today"), panel: byId("today") },
    calendar: { tab: byId("area-calendar"), panel: byId("calendar") },
    email: { tab: byId("area-email"), panel: byId("email") },
    accounts: { tab: byId("area-accounts"), panel: byId("accounts-area") },
    dashboard: { tab: byId("area-dashboard"), panel: byId("dashboard") },
};
const refreshEmail = setupEmail({ byId, request, options, tabList });
const refreshAgenda = setupAgenda({ byId, request, visible: () => !areas.calendar.panel.hidden && !agenda.panel.hidden });
const refreshCalendarSettings = setupCalendarSettings({ byId, request, visible: () => !areas.calendar.panel.hidden && !calendarSettings.panel.hidden });
const refreshToday = setupToday({ byId, request, visible: () => !areas.today.panel.hidden, openView: (view) => selectView(view) });
function refreshCalendarView() {
    void refreshAgenda();
    void refreshCalendarSettings();
}
const selectArea = tabList([areas.today, areas.dashboard, areas.calendar, areas.email, areas.accounts], (area) => {
    invalidateReview();
    if (area === areas.today) void refreshToday();
    if (area === areas.email) void refreshEmail();
    if (area === areas.calendar) refreshCalendarView();
});
const selectUtility = tabList([...calendarViews.values()], () => {
    invalidateReview();
    refreshCalendarView();
});
const selectEmailView = (view) => refreshEmail(view);

function selectView(view) {
    const calendarView = calendarViews.get(view);
    if (view === "today") {
        selectArea(areas.today);
    } else if (view === "dashboard") {
        selectArea(areas.dashboard);
    } else if (view === "accounts") {
        selectArea(areas.accounts);
    } else if (calendarView) {
        selectUtility(calendarView);
        selectArea(areas.calendar);
    } else if (view === "email-clean" || view === "email-activity" || view === "email-learned") {
        selectArea(areas.email);
        void selectEmailView(view.slice("email-".length));
    }
}

const workLogs = new Map();

function renderLogSummary({ lineCount, firstAt, lastAt, phases, notes }) {
    const details = document.createElement("details");
    const summary = document.createElement("summary");
    summary.textContent = "Log summary";
    const span = document.createElement("p");
    span.className = "muted";
    span.textContent = `${lineCount} progress line${lineCount === 1 ? "" : "s"} from ${new Date(firstAt).toLocaleTimeString()} to ${new Date(lastAt).toLocaleTimeString()}.`;
    details.append(summary, span);
    if (phases.length) {
        const phaseList = document.createElement("p");
        phaseList.textContent = `Phases: ${phases.join(" → ")}`;
        details.append(phaseList);
    }
    if (notes.length) {
        const noteList = document.createElement("ul");
        noteList.append(...notes.map((note) => {
            const entry = document.createElement("li");
            entry.textContent = note;
            return entry;
        }));
        details.append(noteList);
    }
    return details;
}

function renderWorkLog(item) {
    let log = workLogs.get(item.id);
    if (!log) {
        log = { open: false, lines: [], loading: null };
        workLogs.set(item.id, log);
    }
    const details = document.createElement("details");
    details.open = log.open;
    const summary = document.createElement("summary");
    summary.textContent = `Log (${item.logCount} line${item.logCount === 1 ? "" : "s"})`;
    const output = document.createElement("pre");
    output.className = "work-log";
    const show = () => {
        output.textContent = log.lines.map(({ recordedAt, text }) => `${new Date(recordedAt).toLocaleTimeString()}  ${text}`).join("\n");
    };
    const load = () => {
        if (log.loading) return log.loading;
        const afterSeq = log.lines.at(-1)?.seq;
        log.loading = request("work-log", afterSeq === undefined ? { workItemId: item.id } : { workItemId: item.id, afterSeq })
            .then(({ lines }) => {
                log.lines.push(...lines);
                show();
            })
            .catch((error) => { output.textContent = `Couldn't load the log: ${error.message}`; })
            .finally(() => { log.loading = null; });
        return log.loading;
    };
    details.ontoggle = () => {
        log.open = details.open;
        if (details.open) void load();
    };
    show();
    if (log.open && log.lines.length < item.logCount) void load();
    details.append(summary, output);
    return details;
}

function renderWorkItems(items) {
    const ids = new Set(items.map(({ id }) => id));
    for (const id of workLogs.keys()) if (!ids.has(id)) workLogs.delete(id);
    const active = items.filter(({ status }) => status === "running" || status === "queued").length;
    const interrupted = items.filter(({ status }) => status === "interrupted").length;
    workQueueStatus.textContent = items.length
        ? `${active} active operation(s).${interrupted ? ` ${interrupted} waiting to resume.` : ""}`
        : "No active or recent operations.";
    workItemsList.replaceChildren(...items.map((item) => {
        const row = element("li", "", "card");
        const head = element("div", "", "card-head");
        head.append(element("h2", item.title), element("span", item.status, `chip ${item.status}`));
        const detail = document.createElement("p");
        detail.textContent = item.detail;
        const timestamp = document.createElement("p");
        timestamp.className = "muted";
        timestamp.textContent = `Updated ${new Date(item.updatedAt).toLocaleTimeString()}`;
        row.append(head);
        if (item.detail) row.append(detail);
        const technical = [];
        if (item.sessionId) technical.push(`Copilot session: ${item.sessionId}${item.isCurrentSession ? " (this session)" : ""}`);
        if (item.runId) technical.push(`Agent workflow run: ${item.runId}`);
        if (item.completedAt && item.runId && item.resumable !== null) {
            technical.push(item.resumable
                ? `This run can only be resumed from Copilot session ${item.sessionId ?? "that started it"}.`
                : "This run can't be resumed.");
        }
        if (technical.length) {
            const details = document.createElement("details");
            const summary = document.createElement("summary");
            summary.textContent = "Technical details";
            details.append(summary, ...technical.map((text) => {
                const line = document.createElement("p");
                line.className = "muted";
                line.textContent = text;
                return line;
            }));
            row.append(details);
        }
        if (item.logSummary) row.append(renderLogSummary(item.logSummary));
        else if (item.logCount > 0) row.append(renderWorkLog(item));
        if (item.status === "running" || item.status === "queued" || item.status === "interrupted") {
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
                const actions = element("div", "", "card-actions");
                actions.append(cancel);
                row.append(actions);
            }
        }
        row.append(timestamp);
        return row;
    }));
}

const initialView = new URLSearchParams(location.search).get("view");
if (initialView) selectView(initialView);
let activeAgendaJobs = new Set();
let activeJobs = new Set();
const canvasEvents = new EventSource("events");
canvasEvents.addEventListener("view", (event) => {
    const { view } = JSON.parse(event.data);
    selectView(view);
});
canvasEvents.addEventListener("work-items", (event) => {
    const items = JSON.parse(event.data);
    renderWorkItems(items);
    renderAreaJobs(byId("today-jobs"), items);
    renderAreaJobs(byId("calendar-jobs"), items, "calendar");
    renderAreaJobs(byId("email-jobs"), items, "email");
    if (items.some((item) => item.completedAt && activeAgendaJobs.has(item.id))) void refreshAgenda();
    if (items.some((item) => item.completedAt && activeJobs.has(item.id))) void refreshToday();
    activeAgendaJobs = new Set(items.filter((item) => item.kind === "agenda-refresh" && !item.completedAt).map((item) => item.id));
    activeJobs = new Set(items.filter((item) => item.kind !== "inbox-email" && !item.completedAt).map((item) => item.id));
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
    byId("google-sign-in").hidden = !state.googleSignInUrl;
    if (state.googleSignInUrl) byId("google-authorization").href = state.googleSignInUrl;
    else byId("google-authorization").removeAttribute("href");
    const provider = state.signInProvider === "google" ? "Google" : "Microsoft";
    if (state.signIn) {
        accountStatus.textContent = `Waiting for ${provider} sign-in…`;
        setTimeout(() => { void run(() => pollSignIn(true)); }, 1000);
    } else {
        showAccounts(state.accounts);
        if (reset) accountStatus.textContent = state.signInError || `${provider} account connected.`;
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
    accountStatus.textContent = "";
    refreshControls();
    editClientId.focus();
};

clientSettings.onsubmit = (event) => {
    event.preventDefault();
    void run(async () => {
        const settings = await request("settings", { clientId: clientId.value.trim() });
        savedClientId = settings.clientId;
        editingClientId = false;
        accountStatus.textContent = "Microsoft client ID saved.";
    }).then(() => {
        if (!editingClientId) connect.focus();
    });
};

editGoogleClient.onclick = () => {
    editingGoogleClient = true;
    refreshControls();
    byId("google-client-id").focus();
};

cancelGoogleClient.onclick = () => {
    editingGoogleClient = false;
    googleClientForm.reset();
    accountStatus.textContent = "";
    refreshControls();
    editGoogleClient.focus();
};

googleClientForm.onsubmit = (event) => {
    event.preventDefault();
    void run(async () => {
        await request("google-settings", {
            clientId: byId("google-client-id").value, clientSecret: byId("google-client-secret").value,
        });
        googleClientForm.reset();
        googleConfigured = true;
        editingGoogleClient = false;
        accountStatus.textContent = "Google OAuth client saved.";
    }).then(() => {
        if (!editingGoogleClient) connectGoogle.focus();
    });
};

function connectAccount(accountId, provider) {
    invalidateReview();
    void run(async () => {
        await request(provider === "google" ? "connect-google" : "connect", { accountId });
        await pollSignIn(true);
    });
}
connect.onclick = () => connectAccount();
connectGoogle.onclick = () => connectAccount(undefined, "google");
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
    pending = { id: result.id, kind };
    confirm.textContent = copying ? `Apply ${result.events.length} change(s)` : `Delete ${result.events.length} event(s)`;
    confirm.classList.toggle("primary", copying);
    confirm.classList.toggle("danger", !copying);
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
    const { id, kind } = pending;
    invalidateReview();
    void run(async () => {
        await request(kind, { previewId: id });
        status.textContent = "Job started. Progress shows at the top of Calendar.";
    });
};

void run(async () => {
    await pollSignIn(false);
    const [settings, google] = await Promise.all([request("settings"), request("google-settings")]);
    savedClientId = settings.clientId;
    editingClientId = !savedClientId;
    googleConfigured = google.configured;
}).then(() => {
    if (!areas.today.panel.hidden) void refreshToday();
});