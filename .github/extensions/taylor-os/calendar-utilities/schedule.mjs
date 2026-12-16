// Read-only scheduling helpers over the cached agenda. Timed events use ISO instants; all-day events use
// YYYY-MM-DD dates and never block free time because Outlook availability isn't cached.

/** @typedef {{subject: string, start: string, end: string, allDay: boolean, account?: string}} ScheduleEvent */

const MINUTE = 60_000;

/** Unique timed events, dropping copies of the same event seen on several days. @param {ScheduleEvent[]} events */
function timed(events) {
    const seen = new Set();
    return events.filter((event) => {
        const key = JSON.stringify([event.subject, event.start, event.end, event.account ?? ""]);
        if (event.allDay || seen.has(key)) return false;
        seen.add(key);
        return true;
    }).sort((a, b) => a.start.localeCompare(b.start));
}

/**
 * Overlapping timed events. Identical subject and times are treated as copies of one event, not a conflict.
 * @param {ScheduleEvent[]} events
 */
export function findConflicts(events) {
    const list = timed(events);
    const conflicts = [];
    for (let i = 0; i < list.length; i++) {
        for (let j = i + 1; j < list.length && list[j].start < list[i].end; j++) {
            const [a, b] = [list[i], list[j]];
            if (a.subject === b.subject && a.start === b.start && a.end === b.end) continue;
            conflicts.push({ first: a, second: b });
        }
    }
    return conflicts;
}

/** @param {string} value */
function clock(value) {
    const match = /^([01]\d|2[0-3]):([0-5]\d)$/.exec(value);
    if (!match) throw new Error("Use 24-hour HH:MM times, for example 09:00.");
    return Number(match[1]) * 60 + Number(match[2]);
}

/**
 * Free slots within working hours in the local time zone.
 * @param {ScheduleEvent[]} events
 * @param {{from: Date, until: Date, durationMinutes: number, workdayStart?: string, workdayEnd?: string, includeWeekends?: boolean, limit?: number}} options
 */
export function findFreeTime(events, { from, until, durationMinutes, workdayStart = "09:00", workdayEnd = "17:00", includeWeekends = false, limit = 20 }) {
    const [open, close] = [clock(workdayStart), clock(workdayEnd)];
    if (close <= open) throw new Error("The workday must end after it starts.");
    const busy = timed(events).map(({ start, end }) => [Date.parse(start), Date.parse(end)]);
    const slots = [];
    for (const day = new Date(from.getFullYear(), from.getMonth(), from.getDate()); day < until && slots.length < limit; day.setDate(day.getDate() + 1)) {
        if (!includeWeekends && (day.getDay() === 0 || day.getDay() === 6)) continue;
        const dayStart = new Date(day.getFullYear(), day.getMonth(), day.getDate(), 0, open).valueOf();
        const dayEnd = Math.min(new Date(day.getFullYear(), day.getMonth(), day.getDate(), 0, close).valueOf(), until.valueOf());
        let cursor = Math.max(dayStart, from.valueOf());
        const blocks = busy.filter(([start, end]) => start < dayEnd && end > cursor);
        for (const [start, end] of [...blocks, [dayEnd, dayEnd]]) {
            if (start - cursor >= durationMinutes * MINUTE && slots.length < limit) {
                slots.push({ start: new Date(cursor).toISOString(), end: new Date(start).toISOString(), minutes: Math.round((start - cursor) / MINUTE) });
            }
            cursor = Math.max(cursor, end);
        }
    }
    return slots;
}
