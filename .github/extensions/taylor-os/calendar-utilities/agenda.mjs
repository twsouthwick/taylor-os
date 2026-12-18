import { calendars, readAgenda } from "./calendar.mjs";

/** @typedef {{subject: string, start: string, end: string, allDay: boolean, location: string, calendar: string}} AgendaEvent */
/** @typedef {AgendaEvent & {calendarId?: string}} CachedAgendaEvent */
/** @typedef {{syncedAt: string, from: string, until: string, events: CachedAgendaEvent[], coverage?: {all: boolean, calendarIds: string[]}}} AgendaSnapshot */
/** @typedef {{date: string, nextDate: string, start: string, end: string}} AgendaRange */

/** @type {WeakMap<import("./store.mjs").Store, ReturnType<typeof agenda>>} */
const refreshes = new WeakMap();

/** @param {import("./store.mjs").Store} store @param {ReturnType<typeof import("./accounts.mjs").createCalendarAccounts>} accounts */
export function refreshAgenda(store, accounts) {
    const active = refreshes.get(store);
    if (active) return active;
    const refresh = agenda(store, accounts, true).finally(() => refreshes.delete(store));
    refreshes.set(store, refresh);
    return refresh;
}

/** @param {Date} date */
function localDate(date) {
    const pad = (/** @type {number} */ n) => String(n).padStart(2, "0");
    return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}`;
}

/** @param {Date} now */
function agendaDays(now) {
    const midnight = (/** @type {number} */ offset) => new Date(now.getFullYear(), now.getMonth(), now.getDate() + offset);
    return Array.from({ length: 7 }, (_, offset) => ({
        date: localDate(midnight(offset)), nextDate: localDate(midnight(offset + 1)),
        start: midnight(offset).toISOString(), end: midnight(offset + 1).toISOString(),
    }));
}

/** @param {AgendaEvent} event @param {AgendaRange} range */
function overlaps(event, { date, nextDate, start, end }) {
    if (event.allDay) return event.start < nextDate && event.end > date;
    return event.start < end && (event.end > start || event.start >= start);
}

/**
 * @param {import("./store.mjs").Store} store
 * @param {ReturnType<typeof import("./accounts.mjs").createCalendarAccounts>} accounts
 * @param {boolean} refresh
 * @param {Date} [now]
 */
export async function agenda(store, accounts, refresh, now = new Date()) {
    const days = agendaDays(now);
    const first = days[0];
    const last = days[days.length - 1];
    const from = first.start;
    const until = last.end;
    const range = { ...first, end: until, nextDate: last.nextDate };
    const savedAccounts = store.listConnections();
    const results = await Promise.all(savedAccounts.map(async (account) => {
        let error = "";
        if (refresh) {
            try {
                const calendarIds = await store.loadAgendaSelection(account);
                const request = AbortSignal.timeout(30_000);
                const coverage = { all: calendarIds === null, calendarIds: calendarIds ?? [] };
                /** @type {CachedAgendaEvent[]} */
                let events = [];
                if (calendarIds?.length !== 0) {
                    const session = await accounts.ready(account.id, request);
                    if (session.connectionId !== account.connectionId) throw new Error("The account changed during refresh.");
                    const selected = new Set(calendarIds);
                    const included = (await calendars(session, request)).filter(({ id }) => calendarIds === null || selected.has(id));
                    if (coverage.all) coverage.calendarIds = included.map(({ id }) => id);
                    events = (await readAgenda(session, included, new Date(from), new Date(until), request))
                        .filter((event) => overlaps(event, range));
                }
                request.throwIfAborted();
                await store.saveAgenda(account, now.valueOf(), { coverage, events, from, until, syncedAt: new Date().toISOString() });
            } catch (failure) {
                error = failure instanceof Error ? failure.message : "Calendar refresh failed.";
            }
        }
        const cached = await store.loadAgenda(account);
        // A refresh started before a selection change may still save its snapshot.
        const calendarIds = await store.loadAgendaSelection(account);
        const selected = calendarIds === null ? null : new Set(calendarIds);
        const noCalendarsSelected = selected?.size === 0;
        const covered = new Set(cached?.coverage?.calendarIds);
        const complete = noCalendarsSelected || Boolean(cached && cached.from <= from && cached.until >= until &&
            (calendarIds ? calendarIds.every((id) => covered.has(id)) : cached.coverage?.all ?? true));
        const events = (cached?.events ?? []).filter(({ calendarId }) => !selected || (calendarId !== undefined && selected.has(calendarId)));
        return { account, syncedAt: noCalendarsSelected ? null : cached?.syncedAt ?? null, complete, noCalendarsSelected, error, events };
    }));
    const current = results.filter(({ account }) => accounts.get(account.id)?.connectionId === account.connectionId);
    return {
        timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone,
        accounts: current.map(({ account, syncedAt, complete, noCalendarsSelected, error }) => ({
            account: account.id, label: account.label, syncedAt, error, complete, noCalendarsSelected,
        })),
        days: days.map((day) => ({
            date: day.date,
            events: current.flatMap(({ account, events }) => events
                .filter((event) => overlaps(event, day))
                .map(({ calendarId, ...event }) => ({ ...event, account: account.label })))
                .sort((a, b) => Number(b.allDay) - Number(a.allDay) || a.start.localeCompare(b.start) || a.subject.localeCompare(b.subject)),
        })),
    };
}
