import assert from "node:assert/strict";
import test from "node:test";
import { findConflicts, findFreeTime } from "./schedule.mjs";

const at = (/** @type {number} */ day, /** @type {number} */ hour, minute = 0) => new Date(2026, 2, day, hour, minute).toISOString();
const meeting = (/** @type {string} */ subject, /** @type {number} */ day, /** @type {number} */ start, /** @type {number} */ end, account = "Work") =>
    ({ subject, start: at(day, start), end: at(day, end), allDay: false, account });

test("conflicts list overlapping events but not copies of the same event", () => {
    const events = [
        meeting("Standup", 9, 9, 10),
        meeting("Standup", 9, 9, 10, "Home"),
        meeting("Dentist", 9, 9, 11, "Home"),
        meeting("Lunch", 9, 12, 13),
        { subject: "Holiday", start: "2026-03-09", end: "2026-03-10", allDay: true },
    ];
    assert.deepEqual(findConflicts(events).map(({ first, second }) => [first.subject, second.subject]),
        [["Standup", "Dentist"], ["Standup", "Dentist"]]);
});

test("free time fills working-hour gaps, skips weekends, and starts from now", () => {
    // 2026-03-06 is a Friday; 7-8 are the weekend.
    const events = [
        meeting("Planning", 6, 9, 10),
        meeting("Overlap", 6, 9, 11),
        meeting("Review", 6, 13, 16, "Home"),
        meeting("Monday sync", 9, 9, 17),
        { subject: "Holiday", start: "2026-03-06", end: "2026-03-07", allDay: true },
    ];
    const slots = findFreeTime(events, {
        from: new Date(2026, 2, 6, 8, 30), until: new Date(2026, 2, 10), durationMinutes: 60,
    });
    assert.deepEqual(slots.map(({ start, end }) => [start, end]), [[at(6, 11), at(6, 13)], [at(6, 16), at(6, 17)]]);
    assert.deepEqual(findFreeTime(events, { from: new Date(2026, 2, 6, 16, 30), until: new Date(2026, 2, 7), durationMinutes: 30 })
        .map(({ start, minutes }) => [start, minutes]), [[at(6, 16, 30), 30]]);
    assert.equal(findFreeTime([], { from: new Date(2026, 2, 7), until: new Date(2026, 2, 9), durationMinutes: 30, includeWeekends: true }).length, 2);
    assert.throws(() => findFreeTime([], { from: new Date(), until: new Date(), durationMinutes: 30, workdayStart: "9am" }), /HH:MM/);
});
