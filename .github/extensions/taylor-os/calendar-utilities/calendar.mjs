import { createHash } from "node:crypto";

const graphRoot = "https://graph.microsoft.com";
const utc = 'outlook.timezone="UTC"';
const immutable = 'IdType="ImmutableId"';
const maxEvents = 500;
const maxDays = 366;
const day = 86400000;

/** @typedef {{id: string, label: string}} Choice */
/** @typedef {Choice & {accessToken: string}} Account */
/** @typedef {{dateTime: string, timeZone: string}} GraphTime */
/** @typedef {{type: string, interval: number, month?: number, dayOfMonth?: number, daysOfWeek?: string[], firstDayOfWeek?: string, index?: string}} Pattern */
/** @typedef {{type: string, startDate: string, endDate?: string, numberOfOccurrences?: number, recurrenceTimeZone?: string}} RecurrenceRange */
/** @typedef {{pattern: Pattern, range: RecurrenceRange}} Recurrence */
/** @typedef {{id: string, subject?: string, start: GraphTime, end: GraphTime, isAllDay?: boolean, isCancelled?: boolean, originalStartTimeZone?: string, location?: {displayName?: string}, showAs?: string, sensitivity?: string, type?: string, seriesMasterId?: string, originalStart?: string, occurrenceId?: string, recurrence?: Recurrence, attendees?: unknown[], singleValueExtendedProperties?: Array<{id?: string, value?: string}>}} GraphEvent */

/**
 * @param {string} token
 * @param {string} path
 * @param {RequestInit} options
 * @param {WriteRequest["beforeRequest"]} [beforeRequest]
 */
export async function graph(token, path, options = {}, beforeRequest) {
    beforeRequest?.();
    options.signal?.throwIfAborted();
    const url = new URL(path, graphRoot);
    if (url.origin !== graphRoot || (url.pathname !== "/v1.0/me" && !url.pathname.startsWith("/v1.0/me/"))) {
        throw new Error("Microsoft Graph returned an unexpected paging URL.");
    }
    const response = await fetch(url, {
        ...options,
        redirect: "error",
        headers: {
            Authorization: `Bearer ${token}`,
            Accept: "application/json",
            ...(options.body ? { "Content-Type": "application/json" } : {}),
            ...options.headers,
        },
    });
    if (response.status === 204) return null;
    if (response.status === 401) throw new Error("The Microsoft session expired. Connect the account again.");
    if (response.status === 403) throw new Error("Microsoft denied calendar access. Check consent and calendar permissions.");
    if (response.status === 429) throw new Error("Microsoft is throttling calendar requests. Try again later.");
    if (!response.ok) throw new Error(`Microsoft Graph request failed (HTTP ${response.status}).`);
    return response.json();
}

/**
 * @template T
 * @param {Account} account
 * @param {string} path
 * @param {RequestInit} options
 * @param {WriteRequest["beforeRequest"]} [beforeRequest]
 * @returns {AsyncGenerator<T>}
 */
async function* pages(account, path, options, beforeRequest) {
    const visited = new Set();
    while (path) {
        if (visited.has(path)) throw new Error("Microsoft Graph repeated a calendar page.");
        visited.add(path);
        const page = await graph(account.accessToken, path, options, beforeRequest);
        if (!Array.isArray(page.value)) throw new Error("Microsoft Graph returned an invalid calendar page.");
        yield* page.value;
        path = page["@odata.nextLink"];
    }
}

/**
 * @param {Account} account
 * @param {AbortSignal} signal
 * @returns {Promise<Array<Choice & {canEdit: boolean}>>}
 */
export async function calendars(account, signal) {
    const result = [];
    for await (const item of pages(account, "/v1.0/me/calendars?$select=id,name,canEdit", { signal })) {
        if (typeof item?.id !== "string" || !item.id) throw new Error("A calendar returned by Microsoft has no ID.");
        result.push({ id: item.id, label: item.name || "Unnamed calendar", canEdit: item.canEdit === true });
    }
    return result;
}

/** @param {unknown} value */
function dateBound(value) {
    if (typeof value !== "string" || !/^\d{4}-\d{2}-\d{2}$/.test(value)) {
        throw new Error("Enter valid calendar dates.");
    }
    const date = new Date(`${value}T00:00:00Z`);
    if (!Number.isFinite(date.valueOf()) || date.toISOString().slice(0, 10) !== value) {
        throw new Error("Enter valid calendar dates.");
    }
    return date;
}

/**
 * A blank Until means the maximum range after From.
 * @param {{from?: unknown, until?: unknown}} range
 */
export function dateRange(range) {
    if (typeof range.from !== "string" || !range.from) throw new Error("Enter a From date.");
    const start = dateBound(range.from);
    const end = range.until === undefined || range.until === null || range.until === ""
        ? new Date(start.valueOf() + maxDays * day)
        : dateBound(range.until);
    if (end <= start || end.valueOf() - start.valueOf() > maxDays * day) {
        throw new Error(`Choose a date range of 1 to ${maxDays} days.`);
    }
    return { start, end };
}

/** @param {string} id */
function calendarPath(id) {
    return `/v1.0/me/calendars/${encodeURIComponent(id)}`;
}

/** @param {GraphTime | undefined} value @param {boolean} allDay @param {string} [zone] */
function copyTime(value, allDay, zone) {
    const dateTime = value?.dateTime;
    if (typeof dateTime !== "string" || !/^\d{4}-\d{2}-\d{2}T(?:[01]\d|2[0-3]):[0-5]\d:[0-5]\d(?:\.\d{1,7})?$/.test(dateTime)) {
        throw new Error("Microsoft returned an event without a valid date or time.");
    }
    dateBound(dateTime.slice(0, 10));
    if (allDay && !/T00:00:00(?:\.0+)?$/.test(dateTime)) {
        throw new Error("Microsoft did not return this all-day event's local dates.");
    }
    if ((!allDay || zone) && value?.timeZone !== (zone ?? "UTC")) {
        throw new Error(`Microsoft did not return event times in ${zone ?? "UTC"}.`);
    }
    return { dateTime, timeZone: zone ?? "UTC" };
}

/** Hidden extended property that links a copied event to its source event. */
export const sourceTag = "String {6d3f2a8e-5b7c-4e19-9a42-1c8b7e0f3d55} Name CalendarUtilitiesSource";
const destinationScanLimit = 5000;

/** @param {unknown[]} parts */
function digest(...parts) {
    return createHash("sha256").update(JSON.stringify(parts)).digest("base64url").slice(0, 32);
}

/**
 * @param {GraphEvent} item
 * @param {string} [zone]
 */
function eventFields(item, zone) {
    const allDay = item.isAllDay === true;
    const start = copyTime(item.start, allDay, zone);
    const end = copyTime(item.end, allDay, zone);
    if (Date.parse(`${end.dateTime}Z`) < Date.parse(`${start.dateTime}Z`) ||
        (allDay && end.dateTime.slice(0, 10) === start.dateTime.slice(0, 10))) {
        throw new Error("Microsoft returned an invalid event range.");
    }
    return {
        subject: item.subject || "(No title)",
        start,
        end,
        isAllDay: allDay,
        location: { displayName: item.location?.displayName || "" },
        showAs: item.showAs,
        sensitivity: item.sensitivity,
    };
}

/** @param {GraphEvent} item @param {string} calendarKey */
export function copyEvent(item, calendarKey) {
    const fields = eventFields(item);
    const eventKey = digest(calendarKey, item.id);
    const tag = `v1:${calendarKey}:${eventKey}:${digest(fields)}`;
    return {
        eventKey,
        body: { ...fields, isReminderOn: false, singleValueExtendedProperties: [{ id: sourceTag, value: tag }] },
    };
}

/** @param {string | undefined} value */
function parseTag(value) {
    const match = /^(v[12]):([\w-]+):([\w-]+):([\w-]+)$/.exec(value ?? "");
    return match ? { version: match[1], calendarKey: match[2], eventKey: match[3], tag: match[0] } : null;
}

/** @param {GraphEvent} item */
function eventTag(item) {
    return parseTag(item.singleValueExtendedProperties?.find((entry) => entry.id?.toLowerCase() === sourceTag.toLowerCase())?.value);
}

/** @param {string | undefined} zone */
function preferLocal(zone) {
    if (!zone || zone === "tzone://Microsoft/Custom" || /[\u0000-\u001f"\\]/.test(zone)) {
        throw new Error("An event has an unsupported time zone.");
    }
    return { Prefer: `outlook.timezone="${zone}", ${immutable}` };
}

/** @param {Account} account @param {string} path @param {GraphEvent} item @param {AbortSignal} signal */
async function localAllDay(account, path, item, signal) {
    if (!item.isAllDay || item.originalStartTimeZone === "UTC") return item;
    const local = await graph(account.accessToken, `${path}/events/${encodeURIComponent(item.id)}?$select=start,end`, {
        headers: preferLocal(item.originalStartTimeZone), signal,
    });
    return { ...item, start: local.start, end: local.end };
}

/**
 * @param {Account} account @param {Choice[]} included @param {Date} start @param {Date} end @param {AbortSignal} signal
 * @returns {Promise<import("./agenda.mjs").CachedAgendaEvent[]>}
 */
export async function readAgenda(account, included, start, end, signal) {
    const events = [];
    // All-day events are displayed on their original dates, even across the date line.
    const query = new URLSearchParams({
        startDateTime: new Date(start.valueOf() - 2 * day).toISOString(),
        endDateTime: new Date(end.valueOf() + 2 * day).toISOString(),
        $select: "id,subject,start,end,isAllDay,isCancelled,originalStartTimeZone,location",
    });
    for (const calendar of included) {
        const path = calendarPath(calendar.id);
        const seen = new Set();
        for await (const item of /** @type {AsyncIterable<GraphEvent>} */ (
            pages(account, `${path}/calendarView?${query}`, { headers: { Prefer: `${utc}, ${immutable}` }, signal })
        )) {
            if (item.isCancelled || seen.has(item.id)) continue;
            if (typeof item.id !== "string" || !item.id) throw new Error("Microsoft returned a calendar event without an ID.");
            seen.add(item.id);
            const fields = eventFields(await localAllDay(account, path, item, signal), item.isAllDay ? item.originalStartTimeZone : undefined);
            const normalize = (/** @type {GraphTime} */ time) => fields.isAllDay
                ? time.dateTime.slice(0, 10) : new Date(`${time.dateTime}Z`).toISOString();
            events.push({
                subject: fields.subject, start: normalize(fields.start), end: normalize(fields.end),
                allDay: fields.isAllDay, location: fields.location.displayName, calendar: calendar.label, calendarId: calendar.id,
            });
        }
    }
    return events;
}

/** @param {GraphTime | undefined} time */
function instant(time) {
    return typeof time?.dateTime === "string" ? time.dateTime.slice(0, 19) : "";
}

/** @typedef {ReturnType<typeof copyEvent>} Copy */
/** @typedef {{signal: AbortSignal, beforeRequest: () => void}} WriteRequest */
/** @typedef {{subject: string, start: string, isAllDay: boolean, recurrence?: Recurrence, zone?: string}} Summary */
/** @typedef {Summary & {id: string, expectedTag?: string}} Removal */
/** @typedef {{original: number, fields: ReturnType<typeof eventFields>, destinationId?: string}} Exception */
/** @typedef {{body: Copy["body"] & {recurrence: Recurrence}, exceptions: Map<number, Exception>, cancelled: Set<string>, tag: string, revision: string}} Series */
/** @typedef {{desired: Series, existingId?: string, overwrite?: boolean, restartFrom?: string, retire: Removal[], legacy: Removal[], edits: Exception[], cancellations: string[]}} SeriesPlan */
/** @typedef {{create: Copy[], update: Array<Copy & {id: string}>, remove: Removal[], series: SeriesPlan[], unchanged: number, matched: number, overlaps: number}} CopyPlan */

/** @param {Pick<Copy, "body">} copy @returns {Summary} */
export function summary({ body }) {
    return { subject: body.subject, start: body.start.dateTime, isAllDay: body.isAllDay };
}

/** @param {Series} series @returns {Summary} */
export function seriesSummary(series) {
    return { ...summary(series), recurrence: series.body.recurrence, zone: series.body.start.timeZone };
}

/** @param {GraphEvent} item */
function eventSignature(item) {
    return JSON.stringify([item.subject || "(No title)", instant(item.start), instant(item.end), item.isAllDay === true]);
}

/** @param {ReturnType<typeof eventFields>} fields */
function comparableFields(fields) {
    const time = (/** @type {GraphTime} */ value) => [
        value.dateTime.replace(/(\.\d*?)0+$/, "$1").replace(/\.$/, ""), value.timeZone,
    ];
    return { ...fields, start: time(fields.start), end: time(fields.end) };
}

/** @param {string | undefined} value */
function cancellationDate(value) {
    const match = /^OID\.[^.]+\.(\d{4}-\d{2}-\d{2})$/.exec(value ?? "");
    if (!match) throw new Error("Microsoft returned an unrecognized cancellation slot for a recurring series.");
    dateBound(match[1]);
    return match[1];
}

/** @param {GraphEvent} event */
function originalTime(event) {
    return typeof event.originalStart === "string" && /Z$|[+-]\d{2}:\d{2}$/.test(event.originalStart)
        ? Date.parse(event.originalStart) : NaN;
}

/**
 * @param {Account} account @param {string} path @param {GraphEvent} event
 * @param {AbortSignal} signal @param {WriteRequest["beforeRequest"]} [beforeRequest]
 */
async function resolveOriginalTime(account, path, event, signal, beforeRequest) {
    const projected = originalTime(event);
    if (Number.isFinite(projected)) return projected;
    if (!event.id || (event.type !== "occurrence" && event.type !== "exception")) {
        throw new Error("Microsoft returned an invalid recurring occurrence.");
    }
    // Graph collections and expanded relationships can omit originalStart.
    const current = await graph(account.accessToken, `${path}/events/${encodeURIComponent(event.id)}?$select=id,type,originalStart`, {
        headers: { Prefer: `${utc}, ${immutable}` }, signal,
    }, beforeRequest);
    if (current?.id !== event.id || current.type !== event.type) {
        throw new Error("Microsoft returned a different event while looking up a recurring occurrence.");
    }
    const time = originalTime(current);
    if (!Number.isFinite(time)) throw new Error("Microsoft did not identify the original start of a recurring occurrence.");
    return time;
}

/** @param {Recurrence | undefined} value @param {string} zone @returns {Recurrence} */
function recurrenceFields(value, zone) {
    const pattern = value?.pattern;
    const range = value?.range;
    if (!pattern || !range || !Number.isInteger(pattern.interval) || pattern.interval < 1) {
        throw new Error("Microsoft did not return a valid recurrence pattern.");
    }
    const { type, interval, month, dayOfMonth, daysOfWeek, firstDayOfWeek, index } = pattern;
    /** @type {Pattern} */
    const rule = { type, interval };
    switch (type) {
        case "relativeYearly":
        case "absoluteYearly":
            if (!Number.isInteger(month) || !month || month < 1 || month > 12) throw new Error("Invalid recurrence month.");
            rule.month = month;
            break;
        case "daily": case "weekly": case "relativeMonthly": case "absoluteMonthly":
            break;
        default:
            throw new Error("Microsoft returned an unsupported recurrence pattern.");
    }
    if (type === "absoluteMonthly" || type === "absoluteYearly") {
        if (!Number.isInteger(dayOfMonth) || !dayOfMonth || dayOfMonth < 1 || dayOfMonth > 31) throw new Error("Invalid recurrence day.");
        rule.dayOfMonth = dayOfMonth;
    }
    if (type === "weekly" || type.startsWith("relative")) {
        if (!Array.isArray(daysOfWeek) || !daysOfWeek.length) throw new Error("No weekdays were returned for a recurring series.");
        rule.daysOfWeek = [...daysOfWeek].sort();
        if (type === "weekly") rule.firstDayOfWeek = firstDayOfWeek || "sunday";
        else rule.index = index || "first";
    }
    const recurrenceTimeZone = range.recurrenceTimeZone || zone;
    preferLocal(recurrenceTimeZone);
    dateBound(range.startDate);
    const bounds = { type: range.type, startDate: range.startDate, recurrenceTimeZone };
    if (range.type === "endDate") {
        if (dateBound(range.endDate) < dateBound(range.startDate)) throw new Error("Invalid recurring series end date.");
        return { pattern: rule, range: { ...bounds, endDate: range.endDate } };
    }
    if (range.type === "numbered" && Number.isInteger(range.numberOfOccurrences) && (range.numberOfOccurrences ?? 0) > 0) {
        return { pattern: rule, range: { ...bounds, numberOfOccurrences: range.numberOfOccurrences } };
    }
    if (range.type === "noEnd") return { pattern: rule, range: bounds };
    throw new Error("Microsoft returned an invalid recurring series range.");
}

const masterFields = "id,type,subject,start,end,isAllDay,isCancelled,originalStartTimeZone,recurrence,location,showAs,sensitivity,attendees";
const exceptionFields = "id,type,isCancelled,originalStart,originalStartTimeZone,subject,start,end,isAllDay,location,showAs,sensitivity,attendees";
const tagExpand = `singleValueExtendedProperties($filter=id eq '${sourceTag}')`;

/**
 * @param {Account} account @param {string} path @param {string} id @param {AbortSignal} signal
 * @param {WriteRequest["beforeRequest"]} [beforeRequest]
 */
async function masterMetadata(account, path, id, signal, beforeRequest) {
    const query = new URLSearchParams({
        $select: `${masterFields},exceptionOccurrences,cancelledOccurrences`,
        $expand: `exceptionOccurrences($select=${exceptionFields}),${tagExpand}`,
    });
    const eventPath = `${path}/events/${encodeURIComponent(id)}`;
    const master = await graph(account.accessToken, `${eventPath}?${query}`, {
        headers: { Prefer: `${utc}, ${immutable}` }, signal,
    }, beforeRequest);
    if (master?.type !== "seriesMaster" ||
        !(master.exceptionOccurrences === null || Array.isArray(master.exceptionOccurrences)) ||
        !(master.cancelledOccurrences === null || Array.isArray(master.cancelledOccurrences))) {
        throw new Error("Microsoft did not return recurrence exception and cancellation data. This series cannot be copied safely.");
    }
    const cancelled = new Set(/** @type {string[]} */ (master.cancelledOccurrences ?? []).map(cancellationDate));
    /** @type {GraphEvent[]} */
    const exceptions = [...(master.exceptionOccurrences ?? [])];
    const next = master["exceptionOccurrences@odata.nextLink"];
    if (next) {
        for await (const row of /** @type {AsyncGenerator<GraphEvent>} */ (pages(account, next, { headers: { Prefer: `${utc}, ${immutable}` }, signal }, beforeRequest))) {
            if (exceptions.length + cancelled.size >= maxEvents) throw new Error("This series has too many modified occurrences to copy safely.");
            exceptions.push(row);
        }
    }
    if (exceptions.length + cancelled.size > maxEvents) throw new Error("This series has too many modified occurrences to copy safely.");
    return { master: /** @type {GraphEvent} */ (master), eventPath, exceptions, cancelled };
}

/** @param {Account} account @param {string} path @param {string} id @param {AbortSignal} signal */
async function readSeries(account, path, id, signal) {
    const metadata = await masterMetadata(account, path, id, signal);
    /** @type {Map<number, Exception>} */
    const edits = new Map();
    for (const event of metadata.exceptions) {
        if (!event.id || event.type !== "exception" || event.isCancelled) throw new Error("Microsoft returned an invalid modified occurrence.");
        const original = await resolveOriginalTime(account, path, event, signal);
        if (edits.has(original)) throw new Error("Microsoft returned duplicate modified occurrences for the same slot.");
        const local = await localAllDay(account, path, event, signal);
        edits.set(original, { original, fields: eventFields(local, event.isAllDay ? event.originalStartTimeZone : undefined) });
    }
    return { ...metadata, edits };
}

/** @param {Account} account @param {string} path @param {string} id @param {string} key @param {AbortSignal} signal */
async function sourceSeries(account, path, id, key, signal) {
    const { master, eventPath, exceptions, edits, cancelled } = await readSeries(account, path, id, signal);
    const zone = master.originalStartTimeZone;
    if (!zone) throw new Error("Microsoft did not return the recurring series time zone.");
    const local = zone === "UTC" ? master : await graph(account.accessToken, `${eventPath}?$select=start,end`, {
        headers: preferLocal(zone), signal,
    });
    const fields = eventFields({ ...master, start: local.start, end: local.end }, zone);
    const recurrence = recurrenceFields(master.recurrence, zone);
    if (fields.start.dateTime.slice(0, 10) !== recurrence.range.startDate) {
        throw new Error("Microsoft returned inconsistent start dates for a recurring series.");
    }
    const eventKey = digest(key, id);
    const tag = `v2:${key}:${eventKey}:${digest(comparableFields(fields), recurrence)}`;
    const revision = digest(tag, [...edits].sort(([a], [b]) => a - b)
        .map(([slot, edit]) => [slot, comparableFields(edit.fields)]), [...cancelled].sort());
    const series = {
        body: { ...fields, recurrence, isReminderOn: false, singleValueExtendedProperties: [{ id: sourceTag, value: tag }] },
        exceptions: edits, cancelled, tag, revision,
    };
    return { series, eventKey, exceptionIds: new Set(exceptions.map((event) => event.id)), isCancelled: master.isCancelled };
}

/** @param {GraphEvent} item @returns {Removal} */
function removal(item) {
    return { id: item.id, subject: item.subject || "(No title)", start: instant(item.start), isAllDay: item.isAllDay === true };
}

/** @param {GraphEvent} item */
function requireAppointment(item) {
    if (!Array.isArray(item.attendees) || item.attendees.length) {
        throw new Error("A recurring copy may have attendees. Remove its attendees in Outlook before updating or removing it here.");
    }
}

/**
 * @param {Account} account @param {string} path @param {Series} desired @param {GraphEvent[]} candidates
 * @param {Removal[]} legacy @param {AbortSignal} signal @returns {Promise<SeriesPlan>}
 */
async function reconcileSeries(account, path, desired, candidates, legacy, signal) {
    const matching = candidates.filter((item) => eventTag(item)?.tag === desired.tag);
    /** @type {SeriesPlan} */
    const plan = {
        desired, legacy, retire: [], edits: [...desired.exceptions.values()], cancellations: [...desired.cancelled],
    };
    const metadata = new Map();
    for (const existing of matching) {
        const current = await readSeries(account, path, existing.id, signal);
        metadata.set(existing.id, current);
        if (![...current.cancelled].some((date) => !desired.cancelled.has(date)) &&
            ![...current.edits.keys()].some((slot) => !desired.exceptions.has(slot))) {
            plan.existingId = existing.id;
            plan.cancellations = plan.cancellations.filter((date) => !current.cancelled.has(date));
            plan.edits = plan.edits.filter((edit) => {
                const present = current.edits.get(edit.original);
                return !present || digest(comparableFields(present.fields)) !== digest(comparableFields(edit.fields));
            }).map((edit) => {
                const present = current.exceptions.find((item) => originalTime(item) === edit.original);
                if (!present) return edit;
                requireAppointment(present);
                return { ...edit, destinationId: present.id };
            });
            if (plan.edits.length || plan.cancellations.length) requireAppointment(current.master);
            break;
        }
    }
    if (!matching.length && candidates.length === 1 && !plan.edits.length && !plan.cancellations.length) {
        const current = await masterMetadata(account, path, candidates[0].id, signal);
        metadata.set(candidates[0].id, current);
        if (!current.exceptions.length && !current.cancelled.size) {
            requireAppointment(current.master);
            plan.existingId = current.master.id;
            plan.overwrite = true;
        }
    }
    const obsolete = candidates.filter((item) => item.id !== plan.existingId);
    if (!plan.existingId && obsolete.length) {
        plan.restartFrom = (matching.length ? matching : obsolete).map((item) => item.id).sort()[0];
    }
    for (const item of obsolete) {
        const current = metadata.get(item.id) ?? await masterMetadata(account, path, item.id, signal);
        requireAppointment(current.master);
        current.exceptions.forEach(requireAppointment);
        plan.retire.push({ ...removal(item), recurrence: item.recurrence, zone: "UTC", expectedTag: eventTag(item)?.tag });
    }
    return plan;
}

/**
 * Compares the source range with the destination so the import can be repeated safely.
 * Copies are matched by their hidden source tag. Untagged destination events with the same
 * title and times count as already present and are left alone.
 * @param {Account} source
 * @param {Choice} sourceCalendar
 * @param {Account} destination
 * @param {Choice} destinationCalendar
 * @param {{from?: unknown, until?: unknown, removeMissing?: unknown}} range
 * @param {AbortSignal} signal
 * @returns {Promise<CopyPlan>}
 */
export async function previewCopy(source, sourceCalendar, destination, destinationCalendar, range, signal) {
    const { start, end } = dateRange(range);
    if (source.id === destination.id && sourceCalendar.id === destinationCalendar.id) {
        throw new Error("Choose a different destination calendar.");
    }
    const calendarKey = digest(source.id, sourceCalendar.id);
    const path = calendarPath(sourceCalendar.id);
    const query = new URLSearchParams({ startDateTime: start.toISOString(), endDateTime: end.toISOString(), $top: "100" });
    /** @type {Copy[]} */
    const copies = [];
    const seen = new Set();
    /** @type {Map<string, GraphEvent[]>} */
    const groups = new Map();
    for await (const item of /** @type {AsyncGenerator<GraphEvent>} */ (pages(
        source, `${path}/calendarView?${query}`, { headers: { Prefer: `${utc}, ${immutable}` }, signal },
    ))) {
        if (!item.id) throw new Error("Microsoft returned an event without an ID.");
        if (seen.has(item.id)) continue;
        if (seen.size === maxEvents) throw new Error(`More than ${maxEvents} events matched. Choose a smaller date range.`);
        seen.add(item.id);
        if (item.seriesMasterId || item.type === "occurrence" || item.type === "exception" || item.type === "seriesMaster") {
            const id = item.type === "seriesMaster" ? item.id : item.seriesMasterId;
            if (!id) throw new Error("Microsoft did not identify the master of a recurring occurrence.");
            const group = groups.get(id);
            if (group) group.push(item);
            else groups.set(id, [item]);
        } else if (!item.isCancelled) {
            // All-day dates come from the local event, not its UTC projection.
            copies.push(copyEvent(await localAllDay(source, path, item, signal), calendarKey));
        }
    }

    // All-day copies use UTC midnight, so look a day beyond each edge to find them.
    const scan = new URLSearchParams({
        startDateTime: new Date(start.valueOf() - day).toISOString(),
        endDateTime: new Date(end.valueOf() + day).toISOString(),
        $top: "100",
        $select: "id,subject,start,end,isAllDay,type,seriesMasterId,attendees",
        $expand: tagExpand,
    });
    /** @type {Map<string, {id: string, tag: string}>} */
    const tagged = new Map();
    /** @type {Array<Removal & {eventKey: string, event: GraphEvent}>} */
    const ownedInRange = [];
    const untagged = new Set();
    const destinationSeriesInRange = new Set();
    const destinationPath = calendarPath(destinationCalendar.id);
    let scanned = 0;
    for await (const item of /** @type {AsyncGenerator<GraphEvent>} */ (pages(
        destination, `${destinationPath}/calendarView?${scan}`, { headers: { Prefer: `${utc}, ${immutable}` }, signal },
    ))) {
        if (++scanned > destinationScanLimit) throw new Error("The destination has too many events in this range. Choose a smaller date range.");
        if (!item.id) throw new Error("Microsoft returned an event without an ID.");
        const startsAt = Date.parse(`${instant(item.start)}Z`);
        const endsAt = Date.parse(`${instant(item.end)}Z`);
        const inRange = startsAt < end.valueOf() && (endsAt > start.valueOf() || startsAt >= start.valueOf());
        if (inRange && item.seriesMasterId) destinationSeriesInRange.add(item.seriesMasterId);
        const parsed = eventTag(item);
        if (!parsed) {
            untagged.add(eventSignature(item));
            continue;
        }
        if (parsed.version !== "v1" || parsed.calendarKey !== calendarKey || item.seriesMasterId || (item.type && item.type !== "singleInstance")) continue;
        tagged.set(parsed.eventKey, { id: item.id, tag: parsed.tag });
        if (inRange) {
            ownedInRange.push({ ...removal(item), eventKey: parsed.eventKey, event: item });
        }
    }

    /** @type {CopyPlan} */
    const plan = { create: [], update: [], remove: [], series: [], unchanged: 0, matched: 0, overlaps: 0 };
    const sourceKeys = new Set();
    for (const copy of copies) {
        sourceKeys.add(copy.eventKey);
        const existing = tagged.get(copy.eventKey);
        const { body } = copy;
        if (existing) {
            if (existing.tag === body.singleValueExtendedProperties[0].value) plan.unchanged++;
            else plan.update.push({ ...copy, id: existing.id });
        } else if (untagged.has(eventSignature({ id: "", ...body }))) {
            plan.matched++;
        } else {
            plan.create.push(copy);
        }
    }
    /** @type {Map<string, GraphEvent[]>} */
    const masters = new Map();
    if (groups.size || (range.removeMissing === true && destinationSeriesInRange.size)) {
        const ownedQuery = new URLSearchParams({ $top: "100", $select: masterFields, $expand: tagExpand });
        let count = 0;
        for await (const item of /** @type {AsyncGenerator<GraphEvent>} */ (pages(
            destination, `${destinationPath}/events?${ownedQuery}`, { headers: { Prefer: `${utc}, ${immutable}` }, signal },
        ))) {
            if (++count > destinationScanLimit) throw new Error("There are too many destination events to identify imported series safely.");
            const tag = eventTag(item);
            if (item.type !== "seriesMaster" || tag?.version !== "v2" || tag.calendarKey !== calendarKey) continue;
            if (!item.id) throw new Error("Microsoft returned a recurring copy without an ID.");
            const group = masters.get(tag.eventKey);
            if (group) group.push(item);
            else masters.set(tag.eventKey, [item]);
        }
    }
    const activeMasterKeys = new Set();
    for (const [id, occurrences] of groups) {
        const eventKey = digest(calendarKey, id);
        for (const item of occurrences) sourceKeys.add(digest(calendarKey, item.id));
        if (occurrences.every((item) => item.isCancelled)) continue;
        const { series, exceptionIds, isCancelled } = await sourceSeries(source, path, id, calendarKey, signal);
        if (isCancelled) continue;
        activeMasterKeys.add(eventKey);
        if (occurrences.some((item) => item.type === "exception" && !item.isCancelled && !exceptionIds.has(item.id))) {
            throw new Error("Microsoft did not return all modified occurrences for a recurring series. No changes were made.");
        }
        if (occurrences.some((item) => item.isCancelled && item.occurrenceId &&
            !series.cancelled.has(cancellationDate(item.occurrenceId)))) {
            throw new Error("Microsoft did not return all cancelled occurrences for a recurring series. No changes were made.");
        }
        const occurrenceKeys = new Set([...occurrences.filter((item) => item.id !== id).map((item) => item.id), ...exceptionIds]
            .map((occurrenceId) => digest(calendarKey, occurrenceId)));
        occurrenceKeys.forEach((key) => sourceKeys.add(key));
        const candidates = masters.get(eventKey) ?? [];
        // A series' generated rows are not guaranteed to carry the master's extended property.
        if (!candidates.length && occurrences.some((item) => !item.isCancelled && untagged.has(eventSignature(item)))) plan.overlaps++;
        const legacy = ownedInRange.filter((item) => occurrenceKeys.has(item.eventKey) && item.event.attendees?.length === 0)
            .map(({ event }) => ({ ...removal(event), expectedTag: eventTag(event)?.tag }));
        const change = await reconcileSeries(destination, destinationPath, series, candidates, legacy, signal);
        if (change.existingId && !change.overwrite && !change.edits.length && !change.cancellations.length && !change.retire.length && !legacy.length) {
            plan.unchanged++;
        } else {
            plan.series.push(change);
        }
    }
    if (range.removeMissing === true) {
        for (const { eventKey, event } of ownedInRange) {
            if (!sourceKeys.has(eventKey) && !event.attendees?.length) plan.remove.push(removal(event));
        }
        const possible = [...masters].filter(([key, items]) => !activeMasterKeys.has(key) &&
            items.some((item) => destinationSeriesInRange.has(item.id)));
        if (possible.length) {
            const live = new Set();
            let count = 0;
            for await (const item of /** @type {AsyncGenerator<GraphEvent>} */ (pages(
                source, `${path}/events?$select=id,type,isCancelled&$top=100`, { headers: { Prefer: immutable }, signal },
            ))) {
                if (++count > destinationScanLimit) throw new Error("There are too many source events to verify deleted series safely.");
                if (!item.id) throw new Error("Microsoft returned an event without an ID.");
                if (item.type === "seriesMaster" && !item.isCancelled) live.add(digest(calendarKey, item.id));
            }
            for (const [key, items] of possible) {
                if (live.has(key)) continue;
                for (const item of items) {
                    const current = await masterMetadata(destination, destinationPath, item.id, signal);
                    requireAppointment(current.master);
                    current.exceptions.forEach(requireAppointment);
                    plan.remove.push({ ...removal(item), recurrence: item.recurrence, zone: "UTC", expectedTag: eventTag(item)?.tag });
                }
            }
        }
    }
    return plan;
}

/**
 * @param {Account} destination
 * @param {Choice} calendar
 * @param {Copy} copy
 * @param {WriteRequest} request
 */
export async function createEvent(destination, calendar, { body }, request) {
    const created = await graph(destination.accessToken, `${calendarPath(calendar.id)}/events`, {
        method: "POST",
        body: JSON.stringify(body),
        signal: request.signal,
    }, request.beforeRequest);
    if (!created?.id) throw new Error("Microsoft did not confirm the event was created.");
}

/**
 * @param {Account} account @param {string} masterId @param {number | string} slot @param {string} zone
 * @param {WriteRequest} request
 */
async function occurrence(account, masterId, slot, zone, request) {
    const center = typeof slot === "string" ? dateBound(slot).valueOf() : slot;
    const params = new URLSearchParams({
        startDateTime: new Date(center - 2 * day).toISOString(),
        endDateTime: new Date(center + 2 * day).toISOString(),
        $select: exceptionFields,
        $top: "100",
    });
    /** @type {GraphEvent | undefined} */
    let match;
    for await (const item of /** @type {AsyncGenerator<GraphEvent>} */ (pages(
        account, `/v1.0/me/events/${encodeURIComponent(masterId)}/instances?${params}`,
        { headers: typeof slot === "string" ? preferLocal(zone) : { Prefer: `${utc}, ${immutable}` }, signal: request.signal },
        request.beforeRequest,
    ))) {
        if (item.isCancelled) continue;
        const sameSlot = typeof slot === "number"
            ? (await resolveOriginalTime(account, "/v1.0/me", item, request.signal, request.beforeRequest)) === slot
            : item.occurrenceId ? cancellationDate(item.occurrenceId) === slot
            : item.type === "occurrence" && item.start?.timeZone === zone && item.start.dateTime.slice(0, 10) === slot;
        if (!sameSlot) continue;
        if (!item.id || (match && match.id !== item.id)) throw new Error("Microsoft returned ambiguous instances for an original recurrence slot.");
        match = item;
    }
    if (!match) throw new Error("Microsoft did not find the destination instance for a recurring change. Preview the import again.");
    requireAppointment(match);
    return match;
}

/** @param {Account} account @param {string} id @param {object} fields @param {WriteRequest} request */
async function patchEvent(account, id, fields, request) {
    const updated = await graph(account.accessToken, `/v1.0/me/events/${encodeURIComponent(id)}`, {
        method: "PATCH",
        headers: { Prefer: immutable },
        body: JSON.stringify(fields),
        signal: request.signal,
    }, request.beforeRequest);
    if (!updated?.id) throw new Error("Microsoft did not confirm the event was updated.");
}

/**
 * @param {Account} account @param {Choice} calendar @param {SeriesPlan} change @param {WriteRequest} request
 * @param {(kind: "added" | "updated" | "removed" | "editedOccurrences" | "cancelledOccurrences") => void} confirmed
 */
export async function applySeries(account, calendar, change, request, confirmed) {
    const { desired, edits, cancellations, retire, legacy, overwrite, restartFrom } = change;
    let id = change.existingId;
    if (!id) {
        const created = await graph(account.accessToken, `${calendarPath(calendar.id)}/events`, {
            method: "POST",
            headers: { Prefer: immutable },
            body: JSON.stringify({ ...desired.body, transactionId: digest(calendar.id, desired.revision, restartFrom) }),
            signal: request.signal,
        }, request.beforeRequest);
        if (typeof created?.id !== "string" || !created.id) throw new Error("Microsoft did not confirm the recurring series was created.");
        id = created.id;
        confirmed("added");
    } else if (overwrite) {
        const { isReminderOn, ...fields } = desired.body;
        await patchEvent(account, id, fields, request);
        confirmed("updated");
    }
    if (!id) throw new Error("Microsoft did not return a recurring series ID.");
    const zone = desired.body.recurrence.range.recurrenceTimeZone ?? desired.body.start.timeZone;
    for (const edit of edits) {
        const occurrenceId = edit.destinationId ?? (await occurrence(account, id, edit.original, zone, request)).id;
        await patchEvent(account, occurrenceId, edit.fields, request);
        confirmed("editedOccurrences");
    }
    for (const date of cancellations) {
        const item = await occurrence(account, id, date, zone, request);
        await deleteEvent(account, item.id, request);
        confirmed("cancelledOccurrences");
    }
    // The new master and its exceptions must be complete before earlier copies are retired.
    for (const item of [...retire, ...legacy]) {
        await removeCopy(account, item, request);
        confirmed("removed");
    }
}

/** @param {Account} account @param {Removal} item @param {WriteRequest} request */
export async function removeCopy(account, item, request) {
    if (item.expectedTag) {
        if (item.expectedTag.startsWith("v2:")) {
            const { master, exceptions } = await masterMetadata(account, "/v1.0/me", item.id, request.signal, request.beforeRequest);
            requireAppointment(master);
            exceptions.forEach(requireAppointment);
            if (eventTag(master)?.tag !== item.expectedTag) throw new Error("A recurring copy changed after preview. Preview again before removing it.");
        } else {
            const query = new URLSearchParams({ $select: "id,type,attendees", $expand: tagExpand });
            const current = await graph(account.accessToken, `/v1.0/me/events/${encodeURIComponent(item.id)}?${query}`, {
                headers: { Prefer: immutable }, signal: request.signal,
            }, request.beforeRequest);
            requireAppointment(current);
            if ((current.type && current.type !== "singleInstance") || eventTag(current)?.tag !== item.expectedTag) {
                throw new Error("An earlier standalone copy changed after preview. Preview again before removing it.");
            }
        }
    }
    await deleteEvent(account, item.id, request);
}

/**
 * @param {Account} destination
 * @param {Copy & {id: string}} copy
 * @param {WriteRequest} request
 */
export async function updateEvent(destination, { id, body }, request) {
    const { isReminderOn, ...fields } = body;
    await patchEvent(destination, id, fields, request);
}
/** @typedef {{id: string, subject: string, start: string, isAllDay: boolean}} ClearItem */

/**
 * Lists events that start inside the range. Meetings with attendees are skipped because
 * deleting a meeting you organize sends cancellations.
 * @param {Account} account
 * @param {Choice} calendar
 * @param {{from?: unknown, until?: unknown}} range
 * @param {AbortSignal} signal
 */
export async function previewClear(account, calendar, range, signal) {
    const { start, end } = dateRange(range);
    const query = new URLSearchParams({
        startDateTime: start.toISOString(), endDateTime: end.toISOString(), $top: "100",
        $select: "id,subject,start,isAllDay,attendees",
    });
    /** @type {ClearItem[]} */
    const events = [];
    const seen = new Set();
    let meetings = 0;
    for await (const item of /** @type {AsyncGenerator<GraphEvent & {attendees?: unknown[]}>} */ (pages(
        account, `${calendarPath(calendar.id)}/calendarView?${query}`, { headers: { Prefer: `${utc}, ${immutable}` }, signal },
    ))) {
        if (!item.id) throw new Error("Microsoft returned an event without an ID.");
        if (seen.has(item.id)) continue;
        seen.add(item.id);
        const startsAt = Date.parse(`${item.start?.dateTime}Z`);
        if (!Number.isFinite(startsAt)) throw new Error("Microsoft returned an event without a valid start.");
        if (startsAt < start.valueOf() || startsAt >= end.valueOf()) continue;
        if (Array.isArray(item.attendees) && item.attendees.length > 0) {
            meetings++;
            continue;
        }
        if (events.length === maxEvents) throw new Error(`More than ${maxEvents} events matched. Choose a smaller date range.`);
        events.push({ id: item.id, subject: item.subject || "(No title)", start: item.start.dateTime, isAllDay: item.isAllDay === true });
    }
    return { events, meetings };
}

/**
 * @param {Account} account
 * @param {string} id
 * @param {WriteRequest} request
 */
export async function deleteEvent(account, id, request) {
    await graph(account.accessToken, `/v1.0/me/events/${encodeURIComponent(id)}`, {
        method: "DELETE",
        headers: { Prefer: immutable },
        signal: request.signal,
    }, request.beforeRequest);
}
