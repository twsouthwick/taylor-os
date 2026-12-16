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
/** @typedef {{id: string, subject?: string, start: GraphTime, end: GraphTime, isAllDay?: boolean, isCancelled?: boolean, originalStartTimeZone?: string, location?: {displayName?: string}, showAs?: string, sensitivity?: string}} GraphEvent */

/**
 * @param {string} token
 * @param {string} path
 * @param {RequestInit} options
 */
export async function graph(token, path, options = {}) {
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
 * @returns {AsyncGenerator<T>}
 */
async function* pages(account, path, options) {
    const visited = new Set();
    while (path) {
        if (visited.has(path)) throw new Error("Microsoft Graph repeated a calendar page.");
        visited.add(path);
        const page = await graph(account.accessToken, path, options);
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

/** @param {GraphTime | undefined} value @param {boolean} allDay */
function copyTime(value, allDay) {
    const dateTime = value?.dateTime;
    if (typeof dateTime !== "string" || !/^\d{4}-\d{2}-\d{2}T(?:[01]\d|2[0-3]):[0-5]\d:[0-5]\d(?:\.\d{1,7})?$/.test(dateTime)) {
        throw new Error("Microsoft returned an event without a valid date or time.");
    }
    dateBound(dateTime.slice(0, 10));
    if (allDay && !/T00:00:00(?:\.0+)?$/.test(dateTime)) {
        throw new Error("Microsoft did not return this all-day event's local dates.");
    }
    if (!allDay && value?.timeZone !== "UTC") throw new Error("Microsoft did not return event times in UTC.");
    return { dateTime, timeZone: "UTC" };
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
 * @param {string} calendarKey
 */
export function copyEvent(item, calendarKey) {
    const allDay = item.isAllDay === true;
    const start = copyTime(item.start, allDay);
    const end = copyTime(item.end, allDay);
    if (Date.parse(`${end.dateTime}Z`) < Date.parse(`${start.dateTime}Z`) ||
        (allDay && end.dateTime.slice(0, 10) === start.dateTime.slice(0, 10))) {
        throw new Error("Microsoft returned an invalid event range.");
    }
    const fields = {
        subject: item.subject || "(No title)",
        start,
        end,
        isAllDay: allDay,
        location: { displayName: item.location?.displayName || "" },
        showAs: item.showAs,
        sensitivity: item.sensitivity,
    };
    const eventKey = digest(calendarKey, item.id);
    const tag = `v1:${calendarKey}:${eventKey}:${digest(fields)}`;
    return {
        eventKey,
        body: { ...fields, isReminderOn: false, singleValueExtendedProperties: [{ id: sourceTag, value: tag }] },
    };
}

/** @param {string | undefined} value */
function parseTag(value) {
    const match = /^v1:([\w-]+):([\w-]+):([\w-]+)$/.exec(value ?? "");
    return match ? { calendarKey: match[1], eventKey: match[2], tag: match[0] } : null;
}

/** @param {GraphTime | undefined} time */
function instant(time) {
    return typeof time?.dateTime === "string" ? time.dateTime.slice(0, 19) : "";
}

/** @typedef {ReturnType<typeof copyEvent>} Copy */
/** @typedef {{subject: string, start: string, isAllDay: boolean}} Summary */
/** @typedef {{create: Copy[], update: Array<Copy & {id: string}>, remove: Array<Summary & {id: string}>, unchanged: number, matched: number}} CopyPlan */

/** @param {Copy} copy @returns {Summary} */
export function summary({ body }) {
    return { subject: body.subject, start: body.start.dateTime, isAllDay: body.isAllDay };
}

/**
 * Compares the source range with the destination so the import can be repeated safely.
 * Copies are matched by their hidden source tag. Untagged destination events with the same
 * title and times count as already present and are left alone.
 * @param {Account} source
 * @param {Choice} sourceCalendar
 * @param {Account} destination
 * @param {Choice} destinationCalendar
 * @param {{from?: unknown, until?: unknown}} range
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
    for await (const item of /** @type {AsyncGenerator<GraphEvent>} */ (pages(
        source, `${path}/calendarView?${query}`, { headers: { Prefer: `${utc}, ${immutable}` }, signal },
    ))) {
        if (item.isCancelled) continue;
        if (!item.id) throw new Error("Microsoft returned an event without an ID.");
        if (seen.has(item.id)) continue;
        if (copies.length === maxEvents) throw new Error(`More than ${maxEvents} events matched. Choose a smaller date range.`);
        seen.add(item.id);

        let event = item;
        if (item.isAllDay && item.originalStartTimeZone !== "UTC") {
            const zone = item.originalStartTimeZone;
            if (!zone || /[\u0000-\u001f"\\]/.test(zone)) throw new Error("An all-day event has an unsupported time zone.");
            // Read all-day dates in the event's original zone, not its UTC projection.
            const local = await graph(source.accessToken,
                `${path}/events/${encodeURIComponent(item.id)}?$select=start,end`,
                { headers: { Prefer: `outlook.timezone="${zone}", ${immutable}` }, signal },
            );
            event = { ...item, start: local.start, end: local.end };
        }
        copies.push(copyEvent(event, calendarKey));
    }

    // All-day copies use UTC midnight, so look a day beyond each edge to find them.
    const scan = new URLSearchParams({
        startDateTime: new Date(start.valueOf() - day).toISOString(),
        endDateTime: new Date(end.valueOf() + day).toISOString(),
        $top: "100",
        $select: "id,subject,start,end,isAllDay",
        $expand: `singleValueExtendedProperties($filter=id eq '${sourceTag}')`,
    });
    /** @type {Map<string, {id: string, tag: string}>} */
    const tagged = new Map();
    /** @type {Array<Summary & {id: string, eventKey: string}>} */
    const ownedInRange = [];
    const untagged = new Set();
    let scanned = 0;
    for await (const item of /** @type {AsyncGenerator<GraphEvent & {singleValueExtendedProperties?: Array<{id?: string, value?: string}>}>} */ (pages(
        destination, `${calendarPath(destinationCalendar.id)}/calendarView?${scan}`, { headers: { Prefer: `${utc}, ${immutable}` }, signal },
    ))) {
        if (++scanned > destinationScanLimit) throw new Error("The destination has too many events in this range. Choose a smaller date range.");
        if (!item.id) throw new Error("Microsoft returned an event without an ID.");
        const parsed = parseTag(item.singleValueExtendedProperties?.find((entry) => entry.id?.toLowerCase() === sourceTag.toLowerCase())?.value);
        if (!parsed) {
            untagged.add(JSON.stringify([item.subject || "(No title)", instant(item.start), instant(item.end), item.isAllDay === true]));
            continue;
        }
        if (parsed.calendarKey !== calendarKey) continue;
        tagged.set(parsed.eventKey, { id: item.id, tag: parsed.tag });
        const startsAt = Date.parse(`${instant(item.start)}Z`);
        const endsAt = Date.parse(`${instant(item.end)}Z`);
        if (startsAt < end.valueOf() && (endsAt > start.valueOf() || startsAt >= start.valueOf())) {
            ownedInRange.push({ id: item.id, eventKey: parsed.eventKey, subject: item.subject || "(No title)", start: instant(item.start), isAllDay: item.isAllDay === true });
        }
    }

    /** @type {CopyPlan} */
    const plan = { create: [], update: [], remove: [], unchanged: 0, matched: 0 };
    const sourceKeys = new Set();
    for (const copy of copies) {
        sourceKeys.add(copy.eventKey);
        const existing = tagged.get(copy.eventKey);
        const { body } = copy;
        if (existing) {
            if (existing.tag === body.singleValueExtendedProperties[0].value) plan.unchanged++;
            else plan.update.push({ ...copy, id: existing.id });
        } else if (untagged.has(JSON.stringify([body.subject, instant(body.start), instant(body.end), body.isAllDay]))) {
            plan.matched++;
        } else {
            plan.create.push(copy);
        }
    }
    for (const { eventKey, ...item } of ownedInRange) {
        if (!sourceKeys.has(eventKey)) plan.remove.push(item);
    }
    return plan;
}

/**
 * @param {Account} destination
 * @param {Choice} calendar
 * @param {Copy} copy
 * @param {AbortSignal} signal
 */
export async function createEvent(destination, calendar, { body }, signal) {
    const created = await graph(destination.accessToken, `${calendarPath(calendar.id)}/events`, {
        method: "POST",
        body: JSON.stringify(body),
        signal,
    });
    if (!created?.id) throw new Error("Microsoft did not confirm the event was created.");
}

/**
 * @param {Account} destination
 * @param {Copy & {id: string}} copy
 * @param {AbortSignal} signal
 */
export async function updateEvent(destination, { id, body }, signal) {
    const { isReminderOn, ...fields } = body;
    const updated = await graph(destination.accessToken, `/v1.0/me/events/${encodeURIComponent(id)}`, {
        method: "PATCH",
        headers: { Prefer: immutable },
        body: JSON.stringify(fields),
        signal,
    });
    if (!updated?.id) throw new Error("Microsoft did not confirm the event was updated.");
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
 * @param {AbortSignal} signal
 */
export async function deleteEvent(account, id, signal) {
    await graph(account.accessToken, `/v1.0/me/events/${encodeURIComponent(id)}`, {
        method: "DELETE",
        headers: { Prefer: immutable },
        signal,
    });
}
