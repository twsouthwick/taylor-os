import { readAgenda } from "./calendar.mjs";

/** @typedef {{subject: string, start: string, end: string, allDay: boolean, location: string, calendar: string}} AgendaEvent */
/** @typedef {{syncedAt: string, from: string, until: string, events: AgendaEvent[]}} AgendaSnapshot */
/** @typedef {{date: string, nextDate: string, start: string, end: string}} AgendaRange */

/** @type {WeakMap<import("./store.mjs").Store, ReturnType<typeof agenda>>} */
const refreshes = new WeakMap();

/** @param {import("./store.mjs").Store} store @param {ReturnType<import("./accounts.mjs").createCalendarAccounts>} accounts */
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
 * @param {ReturnType<import("./accounts.mjs").createCalendarAccounts>} accounts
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
                const request = AbortSignal.timeout(30_000);
                const session = await accounts.ready(account.id, request);
                if (session.connectionId !== account.connectionId) throw new Error("The account changed during refresh.");
                const events = (await readAgenda(session, new Date(from), new Date(until), request))
                    .filter((event) => overlaps(event, range));
                request.throwIfAborted();
                await store.saveAgenda(account, now.valueOf(), { events, from, until, syncedAt: new Date().toISOString() });
            } catch (failure) {
                error = failure instanceof Error ? failure.message : "Calendar refresh failed.";
            }
        }
        const cached = await store.loadAgenda(account);
        return { account, cached, error };
    }));
    const current = results.filter(({ account }) => accounts.get(account.id)?.connectionId === account.connectionId);
    return {
        timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone,
        accounts: current.map(({ account, cached, error }) => ({
            account: account.id, label: account.label, syncedAt: cached?.syncedAt ?? null, error,
            complete: Boolean(cached && cached.from <= from && cached.until >= until),
        })),
        days: days.map((day) => ({
            date: day.date,
            events: current.flatMap(({ account, cached }) => (cached?.events ?? [])
                .filter((event) => overlaps(event, day))
                .map((event) => ({ ...event, account: account.label })))
                .sort((a, b) => Number(b.allDay) - Number(a.allDay) || a.start.localeCompare(b.start) || a.subject.localeCompare(b.subject)),
        })),
    };
}
