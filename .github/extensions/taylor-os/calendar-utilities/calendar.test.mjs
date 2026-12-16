import assert from "node:assert/strict";
import { mkdir, mkdtemp, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { DatabaseSync } from "node:sqlite";
import { setTimeout as sleep } from "node:timers/promises";
import test from "node:test";
import { requestAnyAccountDeviceCode } from "../personal-mail/device-auth.mjs";
import { copyEvent, sourceTag } from "./calendar.mjs";
import { agenda } from "./agenda.mjs";
import { createCalendarAccounts } from "./accounts.mjs";
import { createMail } from "./mail.mjs";
import { createHash } from "node:crypto";
import { startServer } from "./server.mjs";
import { configuredStorePath, openStore } from "./store.mjs";
import { createWorkQueue } from "../work-queue.mjs";

/** @param {Parameters<typeof openStore>[0]} [options] */
const testStore = (options) => openStore({
    path: ":memory:",
    ...options,
    protectKey: async (value) => `p:${value}`,
    unprotectKey: async (value) => value.slice(2),
});

const clientId = "12345678-0000-4000-8000-123456789abc";
const newClientId = "87654321-0000-0000-0000-123456789abc";

test("agenda follows Outlook pages, replaces changed events, and keeps the last complete snapshot on failure", async (t) => {
    const store = testStore();
    t.after(() => store.close());
    const accounts = createCalendarAccounts(store);
    const account = { id: "acct", label: "Work", clientId, authority: "https://login.microsoftonline.com/consumers/oauth2/v2.0" };
    await accounts.save(account, { access_token: "access", refresh_token: "refresh" });
    const connection = store.getConnection(account.id);
    assert.ok(connection);
    const now = new Date(2026, 2, 7, 10);
    /** @param {number} date @param {number} hour */
    const time = (date, hour) => ({ dateTime: new Date(2026, 2, date, hour).toISOString().slice(0, -1), timeZone: "UTC" });
    /** @param {string} id @param {string} subject @param {number} date */
    const event = (id, subject, date) => ({ id, subject, start: time(date, 9), end: time(date, 10) });
    const midnight = (/** @type {number} */ date) => ({ dateTime: `2026-03-${String(date).padStart(2, "0")}T00:00:00`, timeZone: "Pacific Standard Time" });
    const allDay = { ...event("holiday", "Holiday", 7), isAllDay: true, originalStartTimeZone: "Pacific Standard Time" };
    let phase = 0;
    let calls = 0;
    t.mock.method(globalThis, "fetch", async (/** @type {URL} */ url, /** @type {RequestInit} */ options) => {
        calls++;
        assert.equal(options.method, undefined);
        if (url.pathname.endsWith("/calendars")) return Response.json({ value: [{ id: "cal", name: "Team" }] });
        if (url.pathname.endsWith("/events/holiday")) return Response.json({ start: midnight(7), end: midnight(9) });
        assert.equal(url.pathname, "/v1.0/me/calendars/cal/calendarView");
        if (url.searchParams.has("page")) {
            if (phase === 2) return new Response(null, { status: 503 });
            return Response.json({ value: [allDay] });
        }
        return Response.json({
            value: phase === 0 ? [event("edited", "Original", 7), event("deleted", "Deleted", 7)]
                : [event("edited", "Moved", 9), { ...event("cancelled", "Cancelled", 7), isCancelled: true }],
            "@odata.nextLink": `${url.origin}${url.pathname}?page=2`,
        });
    });
    const refresh = () => agenda(store, accounts, true, now);
    const cached = () => agenda(store, accounts, false, now);
    assert.equal((await cached()).accounts[0].complete, false);
    assert.equal(calls, 0);
    const first = await refresh();
    assert.equal(first.days.length, 7);
    assert.equal(first.days[0].date, "2026-03-07");
    assert.deepEqual(first.days[0].events.map(({ subject }) => subject), ["Holiday", "Deleted", "Original"]);
    assert.deepEqual(first.days[1].events.map(({ subject }) => subject), ["Holiday"]);

    phase = 1;
    const changed = await refresh();
    assert.deepEqual(changed.days[0].events.map(({ subject }) => subject), ["Holiday"]);
    assert.deepEqual(changed.days[2].events.map(({ subject }) => subject), ["Moved"]);
    assert.deepEqual(await cached(), changed);

    phase = 2;
    const offline = await refresh();
    assert.match(offline.accounts[0].error, /HTTP 503/);
    assert.equal(offline.accounts[0].syncedAt, changed.accounts[0].syncedAt);
    assert.deepEqual(offline.days, changed.days);

    const snapshot = await store.loadAgenda(connection);
    assert.ok(snapshot);
    await accounts.save(account, { access_token: "new", refresh_token: "new-refresh" }, connection.connectionId);
    await store.saveAgenda(connection, Date.now(), snapshot);
    assert.equal(await store.loadAgenda(connection), null);
    assert.equal((await cached()).accounts[0].syncedAt, null);
    phase = 1;
    await refresh();
    accounts.remove(account.id);
    assert.deepEqual((await cached()).accounts, []);
});

test("canvas serves the cached agenda and refreshes only from its own origin", async (t) => {
    const store = testStore();
    const server = await startServer({ store, initialView: "calendar-agenda" });
    t.after(() => { server.close(); store.close(); });
    const get = (/** @type {string} */ path) => fetch(new URL(path, server.url));
    const canvas = await (await get("")).text();
    assert.match(canvas, /aria-controls="dashboard"[^>]*>Jobs<\/button>/);
    assert.match(canvas, /<section id="dashboard"[^>]*>\s*<h1>Jobs<\/h1>/);
    assert.deepEqual(await (await get("view")).json(), { view: "calendar-agenda" });
    assert.equal((await get("agenda-renderer.js")).status, 200);
    const cached = await (await get("agenda")).json();
    assert.deepEqual(cached.accounts, []);
    assert.equal(cached.days.length, 7);
    const url = new URL("agenda-refresh", server.url);
    const post = (/** @type {string} */ origin) => fetch(url, {
        method: "POST", headers: { Origin: origin, "Content-Type": "application/json" }, body: "{}",
    });
    assert.equal((await post("https://example.test")).status, 403);
    assert.deepEqual(await (await post(url.origin)).json(), cached);
});

test("calendar settings persists the per-account selection and filters saved and refreshed events by ID", async (t) => {
    const directory = await mkdtemp(join(tmpdir(), "tayos-calendar-selection-"));
    const path = join(directory, "tayos.db");
    const store = testStore({ path });
    const accounts = createCalendarAccounts(store);
    /** @param {string} id @param {string} [connectionId] */
    const connect = (id, connectionId) => accounts.save(
        { id, label: id, clientId, authority: "https://login.microsoftonline.com/consumers/oauth2/v2.0" },
        { access_token: id, refresh_token: id }, connectionId,
    );
    await connect("home");
    await connect("work");
    const server = await startServer({ store, calendarAccounts: accounts, initialView: "calendar-settings" });
    t.after(async () => { server.close(); store.close(); await rm(directory, { recursive: true, force: true }); });
    const fetchHttp = globalThis.fetch;
    const start = new Date();
    start.setHours(12, 0, 0, 0);
    const end = new Date(start.valueOf() + 30 * 60_000);
    const time = (/** @type {Date} */ date) => ({ dateTime: date.toISOString().slice(0, -1), timeZone: "UTC" });
    /** @type {string[]} */
    const eventReads = [];
    t.mock.method(globalThis, "fetch", (/** @type {URL} */ url, /** @type {RequestInit} */ options) => {
        if (url.hostname !== "graph.microsoft.com") return fetchHttp(url, options);
        assert.equal(options.method, undefined);
        const work = new Headers(options.headers).get("authorization") === "Bearer work";
        const ids = work ? ["team"] : ["primary", "shared"];
        if (url.pathname === "/v1.0/me/calendars") {
            return Response.json({ value: ids.map((id) => ({ id, name: "Calendar", canEdit: id !== "shared" })) });
        }
        const id = url.pathname.split("/").at(-2);
        assert.ok(id && ids.includes(id));
        eventReads.push(id);
        return Response.json({ value: [{ id, subject: id, start: time(start), end: time(end) }] });
    });
    const get = (/** @type {string} */ route) => fetch(new URL(route, server.url)).then((response) => response.json());
    const post = (/** @type {string} */ route, /** @type {object} */ body, origin = new URL(server.url).origin) =>
        fetch(new URL(route, server.url), {
            method: "POST", headers: { Origin: origin, "Content-Type": "application/json" }, body: JSON.stringify(body),
        });
    const refresh = async () => {
        const response = await post("agenda-refresh", {});
        assert.equal(response.status, 200);
        return response.json();
    };
    const choices = () => post("agenda-calendars", { accountId: "home" }).then((response) => response.json());
    /** @param {string[] | null} calendarIds @param {string} [origin] */
    const choose = (calendarIds, origin) =>
        post("agenda-calendar-selection", { accountId: "home", calendarIds }, origin);
    const subjects = (/** @type {Awaited<ReturnType<typeof agenda>>} */ result) =>
        result.days[0].events.map(({ subject }) => subject).sort();

    assert.deepEqual(await get("view"), { view: "calendar-settings" });
    const canvas = await fetch(server.url).then((response) => response.text());
    assert.match(canvas, /aria-controls="calendar-settings"[^>]*>Settings<\/button>/);
    assert.match(canvas, /<section id="calendar-settings"[^>]*>[^]*?<form id="agenda-selection"[^>]*/);
    assert.doesNotMatch(canvas.match(/<section id="agenda"[^>]*>[^]*?<\/section>/)?.[0] ?? "", /id="agenda-selection"/);
    assert.deepEqual(subjects(await refresh()), ["primary", "shared", "team"]);
    assert.deepEqual(await choices(), { calendars: [
        { id: "primary", label: "Calendar", canEdit: true },
        { id: "shared", label: "Calendar", canEdit: false },
    ], calendarIds: null });
    assert.equal((await choose(["shared"], "https://example.test")).status, 403);
    assert.equal((await choose(["team"])).status, 400);
    assert.equal((await choose(["shared"])).status, 200);
    assert.deepEqual(subjects(await get("agenda")), ["shared", "team"]);

    const connection = store.getConnection("home");
    const work = store.getConnection("work");
    assert.ok(connection && work);
    const reopened = testStore({ path });
    try {
        assert.deepEqual(await reopened.loadAgendaSelection(connection), ["shared"]);
        assert.equal(await reopened.loadAgendaSelection(work), null);
    } finally {
        reopened.close();
    }

    eventReads.length = 0;
    assert.deepEqual(subjects(await refresh()), ["shared", "team"]);
    assert.deepEqual(eventReads.sort(), ["shared", "team"]);
    assert.deepEqual((await store.loadAgenda(connection))?.events.map(({ subject }) => subject), ["shared"]);

    assert.equal((await choose([])).status, 200);
    eventReads.length = 0;
    assert.deepEqual(subjects(await refresh()), ["team"]);
    assert.deepEqual(eventReads, ["team"]);
    assert.deepEqual((await store.loadAgenda(connection))?.events, []);
    assert.equal((await choose(null)).status, 200);
    assert.equal((await get("agenda")).accounts.find((/** @type {{account: string}} */ status) => status.account === "home").complete, false);
    assert.deepEqual(subjects(await refresh()), ["primary", "shared", "team"]);

    assert.equal((await choose(["shared"])).status, 200);
    await connect("home", connection.connectionId);
    assert.equal((await choose(["primary"])).status, 400);
    assert.deepEqual((await choices()).calendarIds, ["shared"]);
    accounts.remove("home");
    await connect("home");
    assert.equal((await choices()).calendarIds, null);
});

test("a custom calendar selection hides legacy snapshots without calendar IDs until refreshed", async (t) => {
    const store = testStore();
    t.after(() => store.close());
    const accounts = createCalendarAccounts(store);
    await accounts.save({ id: "acct", label: "Work", clientId, authority: "https://login.microsoftonline.com/consumers/oauth2/v2.0" },
        { access_token: "access", refresh_token: "refresh" });
    const account = store.getConnection("acct");
    assert.ok(account);
    const now = new Date(2026, 2, 7, 10);
    const from = new Date(2026, 2, 7).toISOString();
    const until = new Date(2026, 2, 14).toISOString();
    await store.saveAgenda(account, now.valueOf(), { from, until, syncedAt: now.toISOString(), events: [
        { subject: "Legacy event", calendar: "Calendar", start: "2026-03-07", end: "2026-03-08", allDay: true, location: "" },
    ] });
    const read = () => agenda(store, accounts, false, now);
    assert.equal((await read()).days[0].events[0].subject, "Legacy event");
    await store.saveAgendaSelection(account, ["primary"]);
    const selected = await read();
    assert.equal(selected.accounts[0].complete, false);
    assert.deepEqual(selected.days[0].events, []);
});

const mailboxes = async () => [{ id: "acct", alias: "home" }];
const daysAgo = (/** @type {number} */ days) => new Date(Date.now() - days * 24 * 60 * 60 * 1000).toISOString();
/** @param {string} id @param {string} sender @param {string} subject @param {Record<string, unknown>} [extra] */
const inboxMessage = (id, sender, subject, extra = {}) => ({
    id, subject, from: { emailAddress: { address: sender, name: sender } }, receivedDateTime: daysAgo(30),
    isRead: true, importance: "normal", flag: { flagStatus: "notFlagged" }, bodyPreview: `${subject} preview`, body: { content: `${subject} body` }, ...extra,
});

test("canvas defaults to Today and keeps a queued agenda refresh running after the panel closes", { timeout: 5000 }, async (t) => {
    const store = testStore();
    const accounts = createCalendarAccounts(store);
    await accounts.save({ id: "acct", label: "Work", clientId, authority: "https://login.microsoftonline.com/consumers/oauth2/v2.0" },
        { access_token: "access", refresh_token: "refresh" });
    const { promise: graphResponse, resolve: finishGraph } = Promise.withResolvers();
    const { promise: graphStarted, resolve: startGraph } = Promise.withResolvers();
    const fetchHttp = globalThis.fetch;
    t.mock.method(globalThis, "fetch", (/** @type {URL} */ url, /** @type {RequestInit} */ options) => {
        if (url.hostname !== "graph.microsoft.com") return fetchHttp(url, options);
        startGraph(undefined);
        return graphResponse;
    });
    const workQueue = createWorkQueue();
    const server = await startServer({
        store,
        calendarAccounts: accounts,
        workQueue,
    });
    t.after(() => {
        server.close();
        workQueue.close();
        store.close();
    });

    const view = await fetch(new URL("view", server.url)).then((response) => response.json());
    assert.deepEqual(view, { view: "today" });
    assert.equal((await fetch(new URL("today-renderer.js", server.url))).status, 200);

    let cancelled = false;
    const workItemId = workQueue.start({ title: "Test import", kind: "calendar-import" });
    workQueue.setCancelAction(workItemId, () => { cancelled = true; });
    const items = await fetch(new URL("work-items", server.url)).then((response) => response.json());
    assert.equal(items[0].id, workItemId);

    const url = new URL("work-cancel", server.url);
    const response = await fetch(url, {
        method: "POST",
        headers: { "Content-Type": "application/json", Origin: url.origin },
        body: JSON.stringify({ workItemId }),
    });
    assert.deepEqual(await response.json(), { cancelled: true });
    assert.equal(cancelled, true);

    const refresh = new URL("agenda-refresh", server.url);
    const queued = await fetch(refresh, {
        method: "POST",
        headers: { "Content-Type": "application/json", Origin: refresh.origin },
        body: "{}",
    });
    assert.equal(queued.status, 202);
    const job = await queued.json();
    assert.equal(job.status, "queued");
    await graphStarted;
    assert.ok(workQueue.list().some(({ id, status }) => id === job.workItemId && status === "running"));
    const { promise, resolve } = Promise.withResolvers();
    const unsubscribe = workQueue.subscribe((jobs) => {
        const result = jobs.find((item) => item.id === job.workItemId);
        if (result?.completedAt) resolve(result.status);
    });
    t.after(unsubscribe);
    server.close();
    finishGraph(Response.json({ value: [] }));
    assert.equal(await promise, "completed");
});

/** Graph delta fake: each call returns the next scripted page and records the request. */
function fakeGraph(/** @type {Array<Record<string, unknown>>} */ ...pages) {
    /** @type {Array<{path: string, prefer: string}>} */
    const calls = [];
    return {
        calls,
        /** @param {unknown} _account @param {string} path @param {RequestInit} [options] */
        graph: async (_account, path, options) => {
            calls.push({ path, prefer: new Headers(options?.headers).get("prefer") ?? "" });
            const page = pages.shift();
            if (!page) throw new Error("Unexpected Graph request");
            return page;
        },
    };
}

test("Inbox mirror syncs with delta, applies local rules and protections, and drops mail that leaves the Inbox", async (t) => {
    const store = testStore();
    t.after(() => store.close());
    const { graph, calls } = fakeGraph(
        {
            value: [
                inboxMessage("usps", "auto-reply@usps.com", "USPS® Expected Delivery by Friday"),
                inboxMessage("flagged", "friend@example.test", "Dinner?", { flag: { flagStatus: "flagged" } }),
            ],
            "@odata.nextLink": "https://graph.microsoft.com/v1.0/me/mailFolders/inbox/messages/delta?$skiptoken=next",
        },
        {
            value: [
                inboxMessage("security", "account-security-noreply@accountprotection.microsoft.com", "Microsoft account security info was added", { receivedDateTime: daysAgo(1) }),
                inboxMessage("news", "news@example.test", "Weekly digest 12"),
            ],
            "@odata.deltaLink": "https://graph.microsoft.com/v1.0/me/mailFolders/inbox/messages/delta?$deltatoken=one",
        },
        { value: [{ id: "usps", "@removed": { reason: "deleted" } }], "@odata.deltaLink": "https://graph.microsoft.com/v1.0/me/mailFolders/inbox/messages/delta?$deltatoken=two" },
    );
    const mail = createMail({ store, graph, mailboxes, mapFolders: async () => [] });

    await mail.syncNow("home");
    assert.match(calls[0].path, /^\/me\/mailFolders\/inbox\/messages\/delta\?\$select=.*body/);
    assert.match(calls[0].prefer, /outlook\.body-content-type="text"/);
    assert.equal(calls[1].path, "/me/mailFolders/inbox/messages/delta?$skiptoken=next");
    const stored = await store.listMailMessages("acct");
    assert.equal(stored.find(({ messageId }) => messageId === "news")?.content.body, "Weekly digest 12 body");

    let review = await mail.review("home");
    assert.equal(review.total, 4);
    assert.equal(review.pending, 1);
    assert.deepEqual(review.groups.map(({ action, source, rows }) => [action, source, rows.map(({ subject }) => subject)]),
        [["Delete", "Cleanup rule", ["USPS® Expected Delivery by Friday"]]]);
    assert.deepEqual(review.leftAlone, []);
    assert.deepEqual(review.needsYou.map(({ attention, reason }) => [attention, reason]),
        [["Verify", "Microsoft account security-info change notices, still recent"], ["Flagged", "Flagged in Outlook"]]);
    assert.equal("messageId" in review.groups[0].rows[0], false);

    await mail.syncNow("home");
    assert.equal(calls[2].path, "/me/mailFolders/inbox/messages/delta?$deltatoken=one");
    review = await mail.review("home");
    assert.equal(review.total, 3);
    assert.equal(review.groups.length, 0);
});

test("custom cleanup rules are encrypted, exact-match, mailbox-scoped suggestions and can be removed", async (t) => {
    const store = testStore();
    /** @type {Awaited<ReturnType<typeof startServer>> | undefined} */
    let server;
    t.after(() => { server?.close(); store.close(); });
    const now = new Date("2026-12-16T22:00:00.000Z");
    const old = new Date(now.getTime() - 40 * 24 * 60 * 60 * 1000).toISOString();
    const recent = new Date(now.getTime() - 5 * 24 * 60 * 60 * 1000).toISOString();
    const { graph } = fakeGraph({
        value: [
            inboxMessage("old-match", "alerts@example.test", "Monthly report", { receivedDateTime: old }),
            inboxMessage("recent-match", "alerts@example.test", "Monthly report", { receivedDateTime: recent }),
            inboxMessage("different-subject", "alerts@example.test", "Monthly report 2", { receivedDateTime: old }),
            inboxMessage("different-sender", "other@example.test", "Monthly report", { receivedDateTime: old }),
        ],
        "@odata.deltaLink": "https://graph.microsoft.com/v1.0/me/mailFolders/inbox/messages/delta?$deltatoken=one",
    });
    /** @type {unknown[]} */
    const executed = [];
    const mail = createMail({
        store, graph, mailboxes, now: () => now,
        mapFolders: async () => [{ path: "Archive", id: "archive" }],
        execute: async (_account, steps) => {
            executed.push(...steps);
            return [];
        },
    });
    await mail.syncNow("home");
    const identity = await mail.inboxAnalysisSnapshot("home");
    const loaded = await mail.loadInboxAnalysis("home", identity, ["old-match"]);
    const related = loaded.messages.get("old-match")?.related ?? [];
    assert.ok(related.some(({ messageId }) => messageId === "recent-match"));
    assert.ok(related.find(({ messageId }) => messageId === "recent-match")?.snippet.includes("Monthly report body"));
    const batchRelated = await store.findSimilarMailMessages("acct", [
        { messageId: "old-match", query: "alerts@example.test Monthly report Monthly report body" },
        { messageId: "recent-match", query: "alerts@example.test Monthly report Monthly report body" },
    ]);
    assert.ok(batchRelated.get("old-match")?.some(({ messageId }) => messageId === "recent-match"));
    assert.ok(batchRelated.get("recent-match")?.some(({ messageId }) => messageId === "old-match"));
    const pending = await mail.pending("home", 4);
    assert.ok(pending.messages.some(({ related }) => related.length > 0));
    const added = await mail.addRule("home", {
        sender: "ALERTS@example.test", subject: "Monthly report", action: "Delete", afterDays: 30,
    });
    const rule = added.rule;
    assert.equal(rule.sender, "alerts@example.test");
    assert.equal((await store.listEmailCleanupRules("acct")).length, 1);
    assert.doesNotMatch(store.getSetting("email-cleanup-rules:acct"), /Monthly report|alerts@example\.test/);
    await assert.rejects(mail.addRule("home", {
        sender: "alerts@example.test", subject: " monthly   report ", action: "Delete",
    }), /already exists/);

    const review = await mail.review("home");
    assert.deepEqual(review.groups.flatMap(({ rows }) => rows.map(({ subject }) => subject)), ["Monthly report"]);
    assert.equal(review.groups[0].rows.length, 1);
    assert.equal(review.groups[0].action, "Delete");
    assert.deepEqual(review.leftAlone.map(({ subject, reason }) => [subject, reason]), [
        ["Monthly report", "Your saved Taylor OS rule: keep until 30 day(s) have passed"],
    ]);
    assert.equal(review.pending, 2);
    assert.deepEqual(executed, []);

    const activeServer = await startServer({ store, mail, initialView: "email-clean" });
    server = activeServer;
    /** @param {string} path @param {Record<string, unknown>} body */
    const api = (path, body) => fetch(new URL(path, activeServer.url), {
        method: "POST",
        headers: { Origin: new URL(activeServer.url).origin, "Content-Type": "application/json" },
        body: JSON.stringify(body),
    });
    const listed = await (await api("email-rules", { alias: "home" })).json();
    assert.equal(listed.rules[0].id, rule.id);
    const removed = await (await api("email-rule-remove", { alias: "home", ruleId: rule.id })).json();
    assert.equal(removed.removed, rule.id);
    const afterRemoval = await mail.review("home");
    assert.equal(afterRemoval.groups.length, 0);
    assert.equal(afterRemoval.pending, 4);
    assert.deepEqual(await store.listEmailCleanupRules("acct"), []);

    const messages = await store.listMailMessages("acct");
    const reportRefs = messages.filter(({ messageId }) => ["old-match", "different-sender"].includes(messageId)).map(({ ref }) => ref);
    await mail.suggest("home", reportRefs.map((ref) => ({
        ref, action: "Delete", rationale: "Same topic", group: "Monthly reports",
    })));
    const grouped = await mail.review("home");
    assert.equal(grouped.groups.length, 1);
    assert.equal(grouped.groups[0].group, "Monthly reports");
    assert.equal(grouped.groups[0].rows.length, 2);
    assert.deepEqual(executed, []);
});

test("syncAll waits for every connected mailbox and reports sync state, errors, and pending counts", async (t) => {
    const store = testStore();
    t.after(() => store.close());
    /** @param {{id: string}} account */
    const graph = async (account) => {
        if (account.id === "work") throw new Error("Graph unavailable");
        return {
            value: [inboxMessage("news", "news@example.test", "Weekly digest 3")],
            "@odata.deltaLink": "https://graph.microsoft.com/v1.0/me/mailFolders/inbox/messages/delta?$deltatoken=one",
        };
    };
    const mail = createMail({
        store, graph, mapFolders: async () => [],
        mailboxes: async () => [{ id: "acct", alias: "home", label: "Home" }, { id: "work", alias: "work" }],
    });

    const all = await mail.syncAll();
    assert.deepEqual(all.map(({ mailbox, label, error, pending }) => ({ mailbox, label, error, pending })), [
        { mailbox: "home", label: "Home", error: null, pending: 1 },
        { mailbox: "work", label: "work", error: "Graph unavailable", pending: 0 },
    ]);
    assert.ok(all[0].syncedAt);
    assert.equal(all[1].syncedAt, null);
});

test("applying confirmed changes removes them locally, and repeated skips across reviews teach keep patterns", async (t) => {
    const dir = await mkdtemp(join(tmpdir(), "tayos-mail-"));
    const path = join(dir, "test.db");
    let store = testStore({ path });
    t.after(async () => {
        store.close();
        await rm(dir, { recursive: true, force: true });
    });
    const { graph } = fakeGraph({
        value: [
            inboxMessage("shop1", "shop@example.test", "Delivery 1"),
            inboxMessage("shop2", "shop@example.test", "Delivery 2"),
            inboxMessage("news1", "news@example.test", "Weekly digest 1"),
            inboxMessage("news2", "news@example.test", "Weekly digest 2"),
            inboxMessage("receipt", "store@example.test", "Your receipt"),
        ],
        "@odata.deltaLink": "https://graph.microsoft.com/v1.0/me/mailFolders/inbox/messages/delta?$deltatoken=one",
    });
    /** @type {Array<Array<{ref: string, id: string, action: string, destinationId: string | null}>>} */
    const executed = [];
    /** @param {unknown} _account @param {Array<{ref: string, id: string, action: string, destinationId: string | null}>} steps */
    const execute = async (_account, steps) => {
        executed.push(steps);
        return steps.map(({ ref, id }) => ({ ref, status: id === "receipt" ? "failed" : "success", error: id === "receipt" ? "Access denied" : null, resolvedMessageId: null }));
    };
    const options = { graph, mailboxes, execute, mapFolders: async () => [{ path: "Receipts", id: "folder-receipts" }] };
    let mail = createMail({ store, ...options });
    await mail.syncNow("home");

    const pending = await mail.pending("home", 50);
    assert.equal(pending.remaining, 5);
    assert.deepEqual(pending.folders, ["Receipts"]);
    const ref = (/** @type {string} */ subject) => /** @type {number} */ (pending.messages.find((m) => m.subject === subject)?.ref);
    const saved = await mail.suggest("home", [
        ...["Delivery 1", "Delivery 2", "Weekly digest 1", "Weekly digest 2"].map((subject) => ({ ref: ref(subject), action: "Delete", rationale: "Old" })),
        { ref: ref("Your receipt"), action: "Move", destination: "receipts", rationale: "Receipt" },
        { ref: 9999, action: "Delete", rationale: "Unknown" },
    ]);
    assert.equal(saved.saved, 5);
    assert.equal(saved.rejected.length, 1);

    let review = await mail.review("home");
    const all = review.groups.flatMap(({ rows }) => rows.map((row) => row.ref));
    await assert.rejects(mail.apply("missing"), /expired/);
    let plan = await mail.plan("home", [ref("Weekly digest 1"), ref("Your receipt")], all);
    assert.deepEqual(plan.moves, [{ destination: "Receipts", count: 1 }]);
    assert.equal(plan.deletes, 1);
    const first = await mail.apply(plan.planId);
    assert.deepEqual(executed[0].map(({ id, action, destinationId }) => [id, action, destinationId]).sort(),
        [["news1", "Delete", null], ["receipt", "Move", "folder-receipts"]]);
    assert.deepEqual([first.deleted, first.failed, first.learned], [1, 1, []]);
    await assert.rejects(mail.apply(plan.planId), /expired/);

    const remaining = (await store.listMailMessages("acct")).map(({ messageId }) => messageId).sort();
    assert.deepEqual(remaining, ["news2", "receipt", "shop1", "shop2"]);

    review = await mail.review("home");
    plan = await mail.plan("home", [ref("Weekly digest 2")], review.groups.flatMap(({ rows }) => rows.map((row) => row.ref)));
    const second = await mail.apply(plan.planId);
    assert.deepEqual(second.learned, ["shop@example.test - delivery #"]);

    store.close();
    store = testStore({ path });
    mail = createMail({ store, ...options });
    review = await mail.review("home");
    assert.deepEqual(review.leftAlone.filter(({ reason }) => reason === "Matches a learned keep pattern").map(({ subject }) => subject).sort(), ["Delivery 1", "Delivery 2"]);
    const [preference] = await store.listEmailPreferences("acct");
    assert.equal(preference.batches, 2);
    const { operations } = await mail.activity("home");
    assert.deepEqual(operations.map(({ deleted, failed }) => [deleted, failed]).sort(), [[1, 0], [1, 1]]);
    assert.equal(operations.find(({ failed }) => failed)?.failures[0].error, "Access denied");

    store.forgetEmailPreference("acct", preference.pattern);
    review = await mail.review("home");
    assert.ok(review.groups.some(({ subject }) => subject === "Delivery 1"));

    const { learned } = await mail.keep("home", [ref("Delivery 1")]);
    assert.deepEqual(learned, []);
    review = await mail.review("home");
    assert.ok(review.leftAlone.some(({ subject, kept }) => subject === "Delivery 1" && kept));
    await mail.unkeep("home", [ref("Delivery 1")]);
    assert.ok((await mail.review("home")).groups.some(({ rows }) => rows.some(({ subject }) => subject === "Delivery 1")));
});

test("Needs you surfaces attention mail first, keeps it out of cleanup, and leaves it when marked handled", async (t) => {
    const store = testStore();
    t.after(() => store.close());
    const { graph } = fakeGraph({
        value: [
            inboxMessage("ask", "boss@example.test", "Can you review the plan?", { receivedDateTime: daysAgo(2) }),
            inboxMessage("bill", "billing@example.test", "Invoice due Friday", { receivedDateTime: daysAgo(1) }),
            inboxMessage("news", "news@example.test", "Weekly digest 5"),
            inboxMessage("urgent", "ceo@example.test", "Board deck", { importance: "high" }),
        ],
        "@odata.deltaLink": "https://graph.microsoft.com/v1.0/me/mailFolders/inbox/messages/delta?$deltatoken=one",
    });
    const mail = createMail({ store, graph, mailboxes, mapFolders: async () => [] });
    await mail.syncNow("home");
    const { messages } = await mail.pending("home", 50);
    assert.deepEqual(messages.map(({ subject }) => subject).sort(), ["Can you review the plan?", "Invoice due Friday", "Weekly digest 5"]);
    const ref = (/** @type {string} */ subject) => /** @type {number} */ (messages.find((m) => m.subject === subject)?.ref);
    const saved = await mail.suggest("home", [
        { ref: ref("Can you review the plan?"), action: "Delete", attention: "Reply", rationale: "Asks for a review by Monday" },
        { ref: ref("Invoice due Friday"), action: "Keep", attention: "TakeAction", priority: "High", rationale: "Pay by Friday" },
        { ref: ref("Weekly digest 5"), action: "Delete", rationale: "Newsletter" },
    ]);
    assert.equal(saved.saved, 3);

    let review = await mail.review("home");
    assert.deepEqual(review.needsYou.map(({ subject, label }) => [subject, label]),
        [["Invoice due Friday", "Needs action"], ["Can you review the plan?", "Needs a reply"], ["Board deck", "Important"]]);
    assert.equal(review.needsYouCount, 3);
    assert.deepEqual(review.needsYouByType.map(({ attention, count }) => [attention, count]),
        [["Reply", 1], ["TakeAction", 1], ["Important", 1]]);
    assert.deepEqual(review.groups.flatMap(({ rows }) => rows.map(({ subject }) => subject)), ["Weekly digest 5"]);
    await assert.rejects(mail.plan("home", [ref("Can you review the plan?")], []), /selected messages changed/);

    const { mailboxes: [summary] } = await mail.attention(undefined, 1);
    assert.deepEqual([summary.mailbox, summary.count, summary.items.length, summary.items[0].subject], ["home", 3, 1, "Invoice due Friday"]);

    await mail.handled("home", [ref("Invoice due Friday")]);
    review = await mail.review("home");
    assert.equal(review.needsYouCount, 2);
    assert.ok(review.leftAlone.some(({ subject, handled }) => subject === "Invoice due Friday" && handled));
    await mail.unkeep("home", [ref("Invoice due Friday")]);
    assert.equal((await mail.review("home")).needsYouCount, 3);
});

test("Inbox apply rejects newly kept mail, changed destinations, and expired confirmations before writing", async (t) => {
    const store = testStore();
    t.after(() => store.close());
    const { graph } = fakeGraph({ value: ["kept", "moved", "expired"].map((id) => inboxMessage(id, "shop@example.test", `Review ${id}`)) });
    let time = Date.now();
    const execute = t.mock.fn(async () => []);
    const mail = createMail({
        store, graph, mailboxes, execute, now: () => new Date(time),
        mapFolders: async () => [{ path: "Archive", id: "original" }],
    });
    await mail.syncNow("home");
    const { messages: [kept, moved, expired] } = await mail.pending("home", 50);
    await mail.suggest("home", [
        { ref: kept.ref, action: "Delete", rationale: "Old" },
        { ref: moved.ref, action: "Move", destination: "Archive", rationale: "Archive it" },
        { ref: expired.ref, action: "Delete", rationale: "Old" },
    ]);
    const keepPlan = await mail.plan("home", [kept.ref], []);
    const movePlan = await mail.plan("home", [moved.ref], []);
    const expiringPlan = await mail.plan("home", [expired.ref], []);

    await mail.keep("home", [kept.ref]);
    await assert.rejects(mail.apply(keepPlan.planId), /selected messages changed/);
    await store.saveMailSync("acct", {
        folders: [{ path: "Archive", id: "replacement" }],
        deltaLink: null, syncedAt: new Date(time).toISOString(), error: null,
    });
    await assert.rejects(mail.apply(movePlan.planId), /selected messages changed/);

    time += 15 * 60 * 1000;
    await assert.rejects(mail.apply(expiringPlan.planId), /confirmation expired/);
    assert.equal(execute.mock.callCount(), 0);
    assert.equal((await mail.review("home")).total, 3);
});

test("canceling an Inbox apply aborts its current batch and retains unresolved messages", async (t) => {
    const store = testStore();
    t.after(() => store.close());
    const { graph } = fakeGraph({
        value: [inboxMessage("shop", "shop@example.test", "Delivery update")],
        "@odata.deltaLink": "https://graph.microsoft.com/v1.0/me/mailFolders/inbox/messages/delta?$deltatoken=one",
    });
    const { promise: started, resolve: markStarted } = Promise.withResolvers();
    /** @param {unknown} _account @param {Array<{ref: string}>} steps @param {AbortSignal} signal */
    const execute = async (_account, steps, signal) => {
        markStarted(undefined);
        return new Promise((resolve) => {
            signal.addEventListener("abort", () => resolve(steps.map(({ ref }) => ({
                ref, status: "unresolved", error: "The in-flight batch was stopped.", resolvedMessageId: null,
            }))), { once: true });
        });
    };
    const mail = createMail({
        store,
        graph,
        mailboxes,
        mapFolders: async () => [{ path: "Archive", id: "archive" }],
        execute,
    });
    await mail.syncNow("home");
    const { messages } = await mail.pending("home", 50);
    await mail.suggest("home", [{ ref: messages[0].ref, action: "Move", destination: "Archive", rationale: "Keep it outside Inbox." }]);
    const plan = await mail.plan("home", [messages[0].ref], [messages[0].ref]);

    const applying = mail.apply(plan.planId);
    await started;
    assert.equal(await mail.cancelApply(plan.planId), true);
    const result = await applying;
    assert.equal(result.stopped, true);
    assert.equal(result.failed, 1);
    assert.equal((await store.listMailMessages("acct")).length, 1);
});

test("canceling an Inbox sync aborts the request without recording a sync failure", async (t) => {
    const store = testStore();
    t.after(() => store.close());
    const { promise: started, resolve: markStarted } = Promise.withResolvers();
    /** @param {unknown} _account @param {string} _path @param {RequestInit} [options] */
    const graph = async (_account, _path, options) => new Promise((_resolve, reject) => {
        assert.ok(options?.signal);
        markStarted(undefined);
        options.signal.addEventListener("abort", () => reject(new Error("Sync was aborted.")), { once: true });
    });
    const mail = createMail({ store, graph, mailboxes, mapFolders: async () => [] });

    await mail.sync("home");
    await started;
    assert.equal(await mail.cancelSync("home"), true);
    let review = await mail.review("home");
    for (let attempt = 0; attempt < 20 && review.sync.running; attempt++) {
        await sleep(10);
        review = await mail.review("home");
    }
    assert.equal(review.sync.running, false);
    assert.equal(review.sync.error, null);
});

test("Email discovers the Accounts connections and syncs through their own Graph credentials", async (t) => {
    const fetchLocal = globalThis.fetch;
    const store = testStore();
    const authority = "https://login.microsoftonline.com/consumers/oauth2/v2.0";
    await store.saveAccount({ id: "acct", label: "Home Calendar", clientId, authority, refreshToken: "test-home" });
    await store.saveAccount({ id: "second", label: "Second Calendar", clientId, authority, refreshToken: "test-second" });
    const mail = createMail({ store });
    const app = await startServer({ store, mail });
    t.after(() => { globalThis.fetch = fetchLocal; app.close(); store.close(); });
    let consent = false;
    let signedInId = "second";
    let expectedRefreshToken = "test-home";
    let mailRequests = 0;
    globalThis.fetch = async (input, init) => {
        const url = new URL(String(input));
        if (url.hostname === "127.0.0.1") return fetchLocal(input, init);
        if (url.hostname === "login.microsoftonline.com") {
            const form = new URLSearchParams(String(init?.body));
            if (url.pathname.endsWith("/devicecode")) {
                assert.equal(form.get("scope"), "offline_access User.Read Calendars.ReadWrite Mail.ReadWrite");
                return Response.json({ device_code: "device", user_code: "CODE", verification_uri: "https://microsoft.com/devicelogin", expires_in: 60, interval: 1 });
            }
            if (form.get("grant_type") === "urn:ietf:params:oauth:grant-type:device_code") {
                return Response.json({ access_token: "device-login", refresh_token: "reconnected", expires_in: 3600, scope: "User.Read Calendars.ReadWrite Mail.ReadWrite" });
            }
            assert.equal(form.get("scope"), "offline_access Mail.ReadWrite");
            assert.equal(form.get("refresh_token"), expectedRefreshToken);
            return consent
                ? Response.json({ access_token: "home-mail", refresh_token: "rotated-home", expires_in: 3600, scope: "Mail.ReadWrite" })
                : Response.json({ error: "interaction_required" }, { status: 400 });
        }
        assert.equal(url.origin, "https://graph.microsoft.com");
        if (url.pathname === "/v1.0/me") {
            assert.equal(new Headers(init?.headers).get("Authorization"), "Bearer device-login");
            return Response.json({ id: signedInId, displayName: "Home Calendar" });
        }
        assert.equal(new Headers(init?.headers).get("Authorization"), "Bearer home-mail");
        mailRequests++;
        if (url.pathname === "/v1.0/me/mailFolders") return Response.json({ value: [] });
        assert.equal(url.pathname, "/v1.0/me/mailFolders/inbox/messages/delta");
        return Response.json({ value: [], "@odata.deltaLink": url.href });
    };
    const discover = async () => {
        const response = await fetch(new URL("email-mailboxes", app.url));
        assert.equal(response.status, 200);
        return response.json();
    };

    assert.deepEqual(await discover(), {
        mailboxes: [{ id: "acct", label: "Home Calendar" }, { id: "second", label: "Second Calendar" }],
    });

    await mail.syncNow("acct");
    assert.match((await mail.review("acct")).sync.error ?? "", /Reconnect Home Calendar in Taylor OS > Accounts/);
    assert.equal(mailRequests, 0);

    async function reconnect() {
        const response = await fetch(new URL("connect", app.url), {
            method: "POST",
            headers: { Origin: new URL(app.url).origin, "Content-Type": "application/json" },
            body: JSON.stringify({ accountId: "acct" }),
        });
        assert.equal(response.status, 200);
        for (let attempt = 0; app.status().busy && attempt < 100; attempt++) await sleep(25);
        assert.equal(app.status().busy, false);
        return (await fetch(new URL("state", app.url))).json();
    }

    assert.match((await reconnect()).signInError, /different Microsoft account/);
    assert.equal(await store.loadRefreshToken("acct"), "test-home");
    signedInId = "acct";
    assert.equal((await reconnect()).signInError, "");
    assert.equal(await store.loadRefreshToken("acct"), "reconnected");
    consent = true;
    expectedRefreshToken = "reconnected";
    await mail.syncNow("acct");
    assert.equal((await mail.review("acct")).sync.error, null);
    assert.equal(mailRequests, 2);
    assert.equal(await store.loadRefreshToken("acct"), "rotated-home");
    assert.equal(await store.loadRefreshToken("second"), "test-second");

    store.removeAccount("acct");
    assert.deepEqual(await discover(), {
        mailboxes: [{ id: "second", label: "Second Calendar" }],
    });
    await assert.rejects(mail.syncNow("acct"), /Choose a connected Taylor OS account/);
});

test("removing and reconnecting a Calendar account invalidates other panels' cached credentials and previews", async (t) => {
    const store = testStore();
    const account = { id: "account", label: "Calendar", clientId, authority: "https://login.microsoftonline.com/consumers/oauth2/v2.0" };
    await store.saveAccount({ ...account, refreshToken: "original" });
    const first = await startServer({ store });
    const second = await startServer({ store });
    t.after(() => { first.close(); second.close(); store.close(); });
    const localFetch = globalThis.fetch;
    /** @type {string[]} */
    const graphTokens = [];
    let deletes = 0;
    t.mock.method(globalThis, "fetch", async (/** @type {string | URL} */ input, /** @type {RequestInit} */ init) => {
        const url = new URL(input);
        if (url.hostname === "127.0.0.1") return localFetch(input, init);
        if (url.hostname === "login.microsoftonline.com") {
            return Response.json({ access_token: new URLSearchParams(String(init.body)).get("refresh_token"), expires_in: 3600 });
        }
        assert.equal(url.origin, "https://graph.microsoft.com");
        graphTokens.push(new Headers(init.headers).get("authorization") ?? "");
        if (url.pathname === "/v1.0/me/calendars") return Response.json({ value: [{ id: "calendar", canEdit: true }] });
        if (url.pathname === "/v1.0/me/calendars/calendar/calendarView") return Response.json({ value: [{
            id: "appointment", subject: "Appointment",
            start: { dateTime: "2026-03-10T12:00:00", timeZone: "UTC" },
            end: { dateTime: "2026-03-10T13:00:00", timeZone: "UTC" }, attendees: [],
        }] });
        assert.equal(init.method, "DELETE");
        deletes++;
        return new Response(null, { status: 204 });
    });
    /** @param {string} base @param {string} path @param {object} body */
    const post = (base, path, body) => fetch(new URL(path, base), {
        method: "POST",
        headers: { Origin: new URL(base).origin, "Content-Type": "application/json" },
        body: JSON.stringify(body),
    });
    const selection = { destinationId: account.id, destinationCalendarId: "calendar", from: "2026-03-10", until: "2026-03-11" };
    assert.equal((await post(first.url, "calendars", { accountId: account.id })).status, 200);
    const { id } = await (await post(first.url, "preview-clear", selection)).json();
    assert.ok(id);

    assert.equal((await post(second.url, "remove-account", { accountId: account.id })).status, 200);
    assert.equal(first.status().connectedAccounts, 0);
    assert.equal((await post(first.url, "calendars", { accountId: account.id })).status, 400);
    assert.deepEqual(graphTokens, ["Bearer original", "Bearer original"]);

    await store.saveAccount({ ...account, refreshToken: "replacement" });
    const stale = await post(first.url, "clear", { previewId: id });
    assert.equal(stale.status, 400);
    assert.match((await stale.json()).error, /removed or reconnected/);
    assert.equal(deletes, 0);
    assert.equal((await post(first.url, "calendars", { accountId: account.id })).status, 200);
    const fresh = await (await post(first.url, "preview-clear", selection)).json();
    assert.deepEqual(await (await post(first.url, "clear", { previewId: fresh.id })).json(), { completed: 1 });
    assert.deepEqual(graphTokens.slice(2), ["Bearer replacement", "Bearer replacement", "Bearer replacement"]);
});

test("calendar import and clear preserve ownership, reconcile series, and stop between requests", { timeout: 15000 }, async (t) => {
    const localFetch = globalThis.fetch;
    const store = testStore();
    let app = await startServer({ store });
    t.after(() => { app.close(); store.close(); });
    let signIns = 0;
    let refreshes = 0;
    let nextId = 0;
    const at = (/** @type {string} */ dateTime) => ({ dateTime, timeZone: "UTC" });
    /** @type {Array<Record<string, any>>} */
    let sourceEvents = [
        {
            id: "event1", subject: "Example", isAllDay: true,
            originalStartTimeZone: "Pacific Standard Time",
            start: at("2026-03-08T08:00:00"), end: at("2026-03-09T08:00:00"),
            attendees: [{ emailAddress: { address: "ignored@example.test" } }],
        },
        { id: "event2", subject: "Standup", start: at("2026-03-10T16:00:00"), end: at("2026-03-10T16:30:00") },
        { id: "cancelled", subject: "Gone", isCancelled: true, start: at("2026-03-11T16:00:00"), end: at("2026-03-11T17:00:00") },
        { id: "event3", subject: "Already there", start: at("2026-03-12T16:00:00"), end: at("2026-03-12T17:00:00") },
    ];
    /** @type {Map<string, Record<string, any>>} */
    const destination = new Map([
        ["mine", { id: "mine", subject: "Already there", start: at("2026-03-12T16:00:00.0000000"), end: at("2026-03-12T17:00:00.0000000") }],
        ["meeting", { id: "meeting", subject: "Meeting", start: at("2026-03-13T15:00:00"), end: at("2026-03-13T16:00:00"), attendees: [{}] }],
    ]);
    const writes = { POST: 0, PATCH: 0, DELETE: 0 };
    /** @type {Map<string, Record<string, any>>} */
    const sourceMasters = new Map();
    const preDst = "2026-03-01T17:00:00";
    const postDst = "2026-03-08T16:00:00";
    const cancelledDate = "2026-03-15";
    const cancelledSlot = `${cancelledDate}T16:00:00`;
    const movedSlot = "2026-03-22T16:00:00";
    const slots = [preDst, postDst, cancelledSlot, movedSlot];
    const occurrences = new Map();
    /** @type {{entered: () => void, release: Promise<void>, method?: string} | null} */
    let hold = null;
    let failWrite = false;
    let instanceLookups = 0;
    let omitDirectOriginal = false;
    /** @param {string} id @param {string} slot */
    function instance(id, slot) {
        return {
            id: `${id}-${slot}`, type: "occurrence", seriesMasterId: id, originalStart: `${slot}Z`,
            subject: "Recurring lunch", start: at(slot), end: at(slot.replace(/:00:00$/, ":30:00")), attendees: [],
        };
    }
    /** @param {Record<string, any>} master */
    function metadata(master) {
        return {
            ...master, exceptionOccurrences: master.exceptionOccurrences ?? [],
            cancelledOccurrences: master.cancelledOccurrences ?? [], attendees: master.attendees ?? [],
        };
    }
    /** @param {URLSearchParams} form */
    function tokenResponse(form) {
        if (form.get("grant_type") === "refresh_token") {
            refreshes++;
            const access = String(form.get("refresh_token")).replace(/^refresh-/, "");
            return { access_token: access, refresh_token: `refresh-${access}`, expires_in: 3600 };
        }
        const access = String(form.get("device_code"));
        return { access_token: access, refresh_token: `refresh-${access}`, expires_in: 3600, scope: "User.Read Calendars.ReadWrite Mail.ReadWrite" };
    }
    /**
     * @param {string | URL} input
     * @param {{method?: string, headers: Record<string, string>, body: string | URLSearchParams}} options
     */
    async function mockFetch(input, options) {
        const url = new URL(String(input));
        if (url.hostname === "login.microsoftonline.com") {
            const form = new URLSearchParams(options.body);
            assert.equal(form.get("client_id"), clientId);
            if (url.pathname.endsWith("/devicecode")) assert.equal(form.get("scope"), "offline_access User.Read Calendars.ReadWrite Mail.ReadWrite");
            return Response.json(url.pathname.endsWith("/devicecode")
                ? { device_code: `device-${++signIns}`, user_code: "CODE", verification_uri: "https://microsoft.com/devicelogin", expires_in: 60, interval: 1 }
                : tokenResponse(form));
        }
        assert.equal(url.origin, "https://graph.microsoft.com");
        const auth = options.headers.Authorization;
        if (url.pathname === "/v1.0/me") return Response.json({ id: auth.endsWith("1") ? "source" : "destination" });
        if (url.pathname === "/v1.0/me/calendars") {
            return Response.json({ value: [{ id: auth.endsWith("1") ? "sourceCal" : "destCal", canEdit: auth.endsWith("2") }] });
        }
        if (url.pathname === "/v1.0/me/calendars/sourceCal/calendarView") {
            assert.equal(auth, "Bearer device-1");
            const [first, ...rest] = sourceEvents;
            return Response.json(url.searchParams.has("next")
                ? { value: [first, ...rest] }
                : { value: [first], "@odata.nextLink": `${url.origin}${url.pathname}?next=true` });
        }
        if (url.pathname === "/v1.0/me/calendars/sourceCal/events") {
            return Response.json({ value: [...sourceMasters.values()] });
        }
        if (url.pathname.startsWith("/v1.0/me/calendars/sourceCal/events/")) {
            const id = decodeURIComponent(url.pathname.split("/").at(-1) ?? "");
            const master = sourceMasters.get(id);
            if (master) return Response.json(url.searchParams.has("$expand")
                ? { ...master, exceptionOccurrences: master.exceptionOccurrences?.map(
                    (/** @type {Record<string, any>} */ row) => ({ ...row, originalStart: undefined })) }
                : { start: master.start, end: master.end });
            if (id === `master-${movedSlot}`) {
                assert.match(url.searchParams.get("$select") ?? "", /\boriginalStart\b/);
                assert.match(options.headers.Prefer, /ImmutableId/);
                return Response.json({ ...moved, originalStart: omitDirectOriginal ? null : moved.originalStart });
            }
            assert.match(options.headers.Prefer, /Pacific Standard Time/);
            const day = sourceEvents.find((item) => item.id === "event1")?.start.dateTime.slice(0, 10);
            return Response.json({ start: { dateTime: `${day}T00:00:00`, timeZone: "PST" }, end: { dateTime: "2026-03-09T00:00:00", timeZone: "PST" } });
        }
        assert.equal(auth, "Bearer device-2");
        if (url.pathname === "/v1.0/me/calendars/destCal/calendarView") {
            const from = Date.parse(url.searchParams.get("startDateTime") ?? "");
            const until = Date.parse(url.searchParams.get("endDateTime") ?? "");
            const tags = url.searchParams.get("$expand")?.includes(sourceTag);
            return Response.json({ value: [...destination.values()].flatMap((item) =>
                item.type === "seriesMaster" ? [...occurrences.values()].filter((row) => row.seriesMasterId === item.id) : [item])
                .filter((item) => Date.parse(`${item.start.dateTime}Z`) < until && Date.parse(`${item.end.dateTime}Z`) > from)
                .map(({ singleValueExtendedProperties, ...item }) => tags && singleValueExtendedProperties ? { ...item, singleValueExtendedProperties } : item) });
        }
        if (hold && options.method && options.method !== "GET" && (!hold.method || hold.method === options.method)) {
            const blocked = hold;
            hold = null;
            blocked.entered();
            await blocked.release;
        }
        if (failWrite && options.method && options.method !== "GET") {
            failWrite = false;
            return new Response(null, { status: 503 });
        }
        if (url.pathname === "/v1.0/me/calendars/destCal/events") {
            if (!options.method) return Response.json({ value: [...destination.values()] });
            assert.equal(options.method, "POST");
            const body = JSON.parse(String(options.body));
            assert.equal(body.attendees, undefined);
            const id = `copy${++nextId}`;
            if (body.recurrence) {
                assert.ok(body.transactionId);
                assert.match(options.headers.Prefer, /ImmutableId/);
                destination.set(id, { ...metadata(body), id, type: "seriesMaster" });
                for (const slot of slots) {
                    const row = instance(id, slot);
                    occurrences.set(row.id, row);
                }
            } else {
                destination.set(id, { ...body, id });
            }
            writes.POST++;
            return Response.json({ id }, { status: 201 });
        }
        if (url.pathname.startsWith("/v1.0/me/calendars/destCal/events/")) {
            const master = destination.get(decodeURIComponent(url.pathname.split("/").at(-1) ?? ""));
            assert.ok(master);
            return Response.json(master);
        }
        if (url.pathname.endsWith("/instances")) {
            instanceLookups++;
            const id = decodeURIComponent(url.pathname.split("/").at(-2) ?? "");
            const from = Date.parse(url.searchParams.get("startDateTime") ?? "");
            const until = Date.parse(url.searchParams.get("endDateTime") ?? "");
            return Response.json({ value: [...occurrences.values()].filter((row) =>
                row.seriesMasterId === id && Date.parse(`${row.start.dateTime}Z`) >= from && Date.parse(`${row.start.dateTime}Z`) < until)
                .map((row) => ({
                    ...row, originalStart: undefined,
                    start: options.headers.Prefer.includes("Pacific Standard Time")
                        ? { ...row.start, timeZone: "Pacific Standard Time" } : row.start,
                })) });
        }
        const id = decodeURIComponent(url.pathname.slice("/v1.0/me/events/".length));
        const row = occurrences.get(id);
        if (row) {
            const master = destination.get(row.seriesMasterId);
            assert.ok(master);
            if (!options.method) {
                assert.match(url.searchParams.get("$select") ?? "", /\boriginalStart\b/);
                assert.match(options.headers.Prefer, /ImmutableId/);
                return Response.json(row);
            }
            if (options.method === "DELETE") {
                occurrences.delete(id);
                master.cancelledOccurrences.push(`OID.${master.id}.${row.originalStart.slice(0, 10)}`);
                master.exceptionOccurrences = master.exceptionOccurrences.filter((/** @type {{id: string}} */ item) => item.id !== id);
                writes.DELETE++;
                return new Response(null, { status: 204 });
            }
            assert.equal(options.method, "PATCH");
            const edit = { ...row, ...JSON.parse(String(options.body)), type: "exception" };
            occurrences.set(id, edit);
            master.exceptionOccurrences = [...master.exceptionOccurrences.filter((/** @type {{id: string}} */ item) => item.id !== id), edit];
            writes.PATCH++;
            return Response.json({ id });
        }
        assert.ok(destination.has(id));
        if (!options.method) return Response.json(destination.get(id));
        writes[/** @type {"PATCH" | "DELETE"} */ (options.method)]++;
        if (options.method === "DELETE") {
            destination.delete(id);
            for (const [key, row] of occurrences) if (row.seriesMasterId === id) occurrences.delete(key);
            return new Response(null, { status: 204 });
        }
        assert.equal(options.method, "PATCH");
        destination.set(id, { ...destination.get(id), ...JSON.parse(String(options.body)) });
        return Response.json({ id });
    }
    t.mock.method(globalThis, "fetch", mockFetch);

    /** @param {string} path @param {object} [body] @param {string} [requestOrigin] */
    const local = (path, body, requestOrigin = new URL(app.url).origin) => localFetch(`${app.url}${path}`, body && {
        method: "POST",
        body: JSON.stringify(body),
        headers: { Origin: requestOrigin, "Content-Type": "application/json" },
    });
    /** @param {string} path @param {object} body */
    const call = async (path, body) => (await local(path, body)).json();
    assert.equal((await local("copy", {}, "https://example.test")).status, 403);
    assert.equal((await local("connect", { clientId })).status, 400);
    assert.equal((await local("settings", { clientId }, "https://example.test")).status, 403);
    assert.equal((await local("settings", { clientId: "invalid" })).status, 400);
    assert.equal(store.getSetting("client-id"), null);
    assert.deepEqual(await call("settings", { clientId: ` ${clientId} ` }), { clientId });
    assert.equal(signIns, 0);
    for (const id of ["source", "destination"]) {
        assert.equal((await local("connect", {})).status, 200);
        for (let attempt = 0; app.status().busy && attempt < 100; attempt++) await sleep(25);
        assert.equal((await local("calendars", { accountId: id })).status, 200);
    }

    const selection = {
        sourceId: "source", sourceCalendarId: "sourceCal",
        destinationId: "destination", destinationCalendarId: "destCal",
        from: "2026-03-01", until: "", removeMissing: true,
    };
    assert.equal((await local("preview", { ...selection, destinationId: "source", destinationCalendarId: "sourceCal" })).status, 400);
    assert.equal((await local("preview", { ...selection, from: "2026-02-31" })).status, 400);

    const first = await call("preview", selection);
    assert.deepEqual(first.events.map((/** @type {{action: string}} */ item) => item.action), ["Add", "Add"]);
    assert.equal(first.matched, 1);
    assert.equal(writes.POST, 0);
    assert.equal((await local("copy", { previewId: "wrong" })).status, 400);
    assert.deepEqual(await call("copy", { previewId: first.id }), { added: 2, updated: 0, removed: 0 });
    assert.deepEqual(destination.get("copy1")?.start, at("2026-03-08T00:00:00"));
    assert.equal((await local("copy", { previewId: first.id })).status, 400);

    // A new panel restores saved accounts from the store; the hidden tags alone prevent duplicates.
    assert.deepEqual(await call("settings", { clientId: newClientId }), { clientId: newClientId });
    app.close();
    app = await startServer({ store });
    assert.deepEqual(await (await local("settings")).json(), { clientId: newClientId });
    const restored = await (await local("state")).json();
    assert.deepEqual(restored.accounts.map((/** @type {{id: string}} */ item) => item.id).sort(), ["destination", "source"]);
    for (const id of ["source", "destination"]) assert.equal((await local("calendars", { accountId: id })).status, 200);
    assert.equal(refreshes, 2);
    const again = await call("preview", selection);
    assert.deepEqual(again.events, []);
    assert.equal(again.unchanged, 2);

    sourceEvents = sourceEvents
        .filter((item) => item.id !== "event2")
        .map((item) => item.id === "event1" ? { ...item, subject: "Renamed" } : item);
    const changed = await call("preview", selection);
    assert.deepEqual(changed.events.map((/** @type {{action: string, subject: string}} */ item) => `${item.action} ${item.subject}`),
        ["Update Renamed", "Remove Standup"]);
    assert.equal((await call("preview", { ...selection, removeMissing: false })).events.length, 1);
    const kept = await call("preview", selection);
    assert.deepEqual(await call("copy", { previewId: kept.id }), { added: 0, updated: 1, removed: 1 });
    assert.equal(destination.get("copy1")?.subject, "Renamed");
    assert.ok(destination.has("mine"));
    assert.deepEqual(writes, { POST: 2, PATCH: 1, DELETE: 1 });

    const clear = await call("preview-clear", { destinationId: "destination", destinationCalendarId: "destCal", from: "2026-03-01", until: "" });
    assert.deepEqual(clear.events.map((/** @type {{subject: string}} */ item) => item.subject).sort(), ["Already there", "Renamed"]);
    assert.equal(clear.meetings, 1);
    assert.equal((await local("copy", { previewId: clear.id })).status, 400);
    assert.deepEqual(await call("clear", { previewId: clear.id }), { completed: 2 });
    assert.deepEqual([...destination.keys()], ["meeting"]);

    const zone = "Pacific Standard Time";
    const recurrence = {
        pattern: { type: "weekly", interval: 1, daysOfWeek: ["sunday"], firstDayOfWeek: "sunday" },
        range: { type: "noEnd", startDate: "2026-03-01", recurrenceTimeZone: zone },
    };
    const moved = {
        ...instance("master", movedSlot), type: "exception", subject: "Moved lunch",
        start: at("2026-03-23T18:00:00"), end: at("2026-03-23T18:30:00"),
    };
    sourceMasters.set("master", {
        id: "master", type: "seriesMaster", subject: "Recurring lunch", originalStartTimeZone: zone, recurrence,
        start: { dateTime: "2026-03-01T09:00:00", timeZone: zone },
        end: { dateTime: "2026-03-01T09:30:00", timeZone: zone },
        exceptionOccurrences: [moved], cancelledOccurrences: [`OID.master.${cancelledDate}`],
    });
    const selectedOccurrence = instance("master", postDst);
    const recurringSelection = { ...selection, from: "2026-03-07", until: "2026-03-10", removeMissing: false };
    sourceEvents = [selectedOccurrence];
    const sourceKey = createHash("sha256").update(JSON.stringify(["source", "sourceCal"])).digest("base64url").slice(0, 32);
    const oldCopy = copyEvent(selectedOccurrence, sourceKey);
    destination.set("legacy", { ...oldCopy.body, id: "legacy", attendees: [] });
    destination.set("unowned", { ...selectedOccurrence, id: "unowned", type: "singleInstance", seriesMasterId: undefined });
    omitDirectOriginal = true;
    const unidentified = await local("preview", recurringSelection);
    assert.equal(unidentified.status, 400);
    assert.match((await unidentified.json()).error, /did not identify the original start/);
    assert.equal(destination.has("legacy"), true);
    omitDirectOriginal = false;
    const series = await call("preview", recurringSelection);
    assert.equal(series.error, undefined);
    assert.deepEqual(series.events.map((/** @type {{action: string}} */ row) => row.action.split(" (")[0]), [
        "Add series", "Edit occurrence", "Cancel occurrence", "Replace earlier standalone copy",
    ]);
    assert.match(series.events[1].action, /2026-03-22 16:00 UTC/);
    assert.deepEqual(series.events[0].recurrence, recurrence);
    assert.equal(series.overlaps, 1);

    const entered = Promise.withResolvers();
    const release = Promise.withResolvers();
    hold = { entered: () => entered.resolve(undefined), release: release.promise };
    const apply = call("copy", { previewId: series.id });
    await entered.promise;
    try {
        assert.deepEqual(await call("calendar-write-progress", { previewId: series.id }), { completed: 0 });
        assert.deepEqual(await call("calendar-write-progress", { previewId: "stale" }), { completed: null });
        assert.equal((await local("calendar-write-progress", { previewId: series.id }, "https://example.test")).status, 403);
        assert.equal((await local("stop-calendar-write", { previewId: series.id }, "https://example.test")).status, 403);
        assert.deepEqual(await call("stop-calendar-write", { previewId: "stale" }), { stopping: false });
        assert.deepEqual(await call("stop-calendar-write", { previewId: series.id }), { stopping: true });
        assert.equal((await local("preview", recurringSelection)).status, 409);
    } finally {
        release.resolve(undefined);
    }
    assert.deepEqual(await apply, {
        added: 1, updated: 0, removed: 0, editedOccurrences: 0, cancelledOccurrences: 0, stopped: true, incompleteSeries: true,
    });
    assert.deepEqual(await call("calendar-write-progress", { previewId: series.id }), { completed: null });
    assert.ok(destination.has("legacy"));
    const native = [...destination.values()].find((item) => item.type === "seriesMaster");
    assert.ok(native);
    assert.deepEqual(native.start, { dateTime: "2026-03-01T09:00:00", timeZone: zone });
    assert.deepEqual(native.recurrence, recurrence);
    assert.equal(native.exceptionOccurrences.length, 0);
    assert.equal(native.cancelledOccurrences.length, 0);
    assert.equal(instanceLookups, 0);
    const resume = await call("preview", recurringSelection);
    assert.equal(resume.events.length, 3);
    const cancellationEntered = Promise.withResolvers();
    const cancellationRelease = Promise.withResolvers();
    hold = { method: "DELETE", entered: () => cancellationEntered.resolve(undefined), release: cancellationRelease.promise };
    const resuming = call("copy", { previewId: resume.id });
    await Promise.race([cancellationEntered.promise, resuming.then((result) => assert.fail(JSON.stringify(result)))]);
    try {
        assert.deepEqual(await call("calendar-write-progress", { previewId: resume.id }), { completed: 1 });
    } finally {
        cancellationRelease.resolve(undefined);
    }
    assert.deepEqual(await resuming, {
        added: 0, updated: 0, removed: 1, editedOccurrences: 1, cancelledOccurrences: 1,
    });
    assert.equal(native.exceptionOccurrences[0].id, `${native.id}-${movedSlot}`);
    assert.deepEqual(native.exceptionOccurrences[0].start, moved.start);
    assert.deepEqual(native.cancelledOccurrences, [`OID.${native.id}.${cancelledDate}`]);
    assert.ok(destination.has("unowned"));
    assert.ok(!destination.has("legacy"));
    const settled = await call("preview", recurringSelection);
    assert.deepEqual(settled.events, []);
    assert.equal(settled.unchanged, 1);

    const sourceMaster = sourceMasters.get("master");
    assert.ok(sourceMaster);
    sourceMaster.exceptionOccurrences = [{ ...moved, subject: "Edited again" }];
    const revised = await call("preview", recurringSelection);
    assert.equal(revised.events.length, 1);
    assert.match(revised.events[0].action, /^Edit occurrence/);
    assert.deepEqual(await call("copy", { previewId: revised.id }), {
        added: 0, updated: 0, removed: 0, editedOccurrences: 1, cancelledOccurrences: 0,
    });
    assert.equal(native.exceptionOccurrences[0].subject, "Edited again");
    assert.equal(instanceLookups, 2);

    sourceMaster.exceptionOccurrences = [];
    sourceMaster.cancelledOccurrences = [];
    sourceMaster.subject = "New recurring lunch";
    const restore = await call("preview", recurringSelection);
    assert.deepEqual(restore.events.map((/** @type {{action: string}} */ row) => row.action), ["Add series", "Remove earlier series"]);
    assert.deepEqual(await call("copy", { previewId: restore.id }), {
        added: 1, updated: 0, removed: 1, editedOccurrences: 0, cancelledOccurrences: 0,
    });
    assert.equal(destination.has(native.id), false);
    const replacement = [...destination.values()].find((item) => item.type === "seriesMaster");
    assert.ok(replacement);
    assert.equal(occurrences.get(`${replacement.id}-${cancelledSlot}`)?.type, "occurrence");
    assert.equal(occurrences.get(`${replacement.id}-${movedSlot}`)?.type, "occurrence");

    sourceMaster.subject = "Renamed series";
    const rename = await call("preview", recurringSelection);
    assert.deepEqual(rename.events.map((/** @type {{action: string}} */ row) => row.action), ["Update series"]);
    assert.deepEqual(await call("copy", { previewId: rename.id }), {
        added: 0, updated: 1, removed: 0, editedOccurrences: 0, cancelledOccurrences: 0,
    });
    assert.equal(destination.get(replacement.id)?.subject, "Renamed series");
    assert.deepEqual((await call("preview", recurringSelection)).events, []);

    delete sourceMaster.cancelledOccurrences;
    const missingMetadata = await local("preview", recurringSelection);
    assert.equal(missingMetadata.status, 400);
    assert.match((await missingMetadata.json()).error, /exception and cancellation data/);
    sourceMaster.cancelledOccurrences = [];

    sourceEvents = [instance("other", postDst)];
    assert.equal((await local("preview", recurringSelection)).status, 400);
    sourceEvents = [{ ...selectedOccurrence, subject: "Outside repeat", seriesMasterId: undefined, type: "singleInstance" }];
    const retained = await call("preview", { ...recurringSelection, removeMissing: true });
    assert.deepEqual(retained.events.map((/** @type {{action: string}} */ row) => row.action), ["Add"]);
    sourceMasters.clear();
    const deleted = await call("preview", { ...recurringSelection, removeMissing: true });
    assert.equal(deleted.events[1].action, "Remove");
    assert.deepEqual(deleted.events[1].recurrence, recurrence);

    const clearRange = { destinationId: "destination", destinationCalendarId: "destCal", from: "2026-03-07", until: "2026-03-10" };
    const stopClear = await call("preview-clear", clearRange);
    assert.equal(stopClear.events.length, 2);
    const clearEntered = Promise.withResolvers();
    const clearRelease = Promise.withResolvers();
    hold = { entered: () => clearEntered.resolve(undefined), release: clearRelease.promise };
    const clearing = call("clear", { previewId: stopClear.id });
    await clearEntered.promise;
    try {
        assert.deepEqual(await call("stop-calendar-write", { previewId: stopClear.id }), { stopping: true });
    } finally {
        clearRelease.resolve(undefined);
    }
    assert.deepEqual(await clearing, { completed: 1, stopped: true });
    const remaining = await call("preview-clear", clearRange);
    assert.equal(remaining.events.length, 1);
    failWrite = true;
    const failed = await local("clear", { previewId: remaining.id });
    assert.equal(failed.status, 502);
    assert.match((await failed.json()).error, /confirmed 0 of 1 deletions/);
    assert.deepEqual(await call("calendar-write-progress", { previewId: remaining.id }), { completed: null });
    const last = await call("preview-clear", clearRange);
    const lastEntered = Promise.withResolvers();
    const lastRelease = Promise.withResolvers();
    hold = { entered: () => lastEntered.resolve(undefined), release: lastRelease.promise };
    const finishing = call("clear", { previewId: last.id });
    await lastEntered.promise;
    try {
        assert.deepEqual(await call("stop-calendar-write", { previewId: stopClear.id }), { stopping: false });
        assert.deepEqual(await call("stop-calendar-write", { previewId: last.id }), { stopping: true });
    } finally {
        lastRelease.resolve(undefined);
    }
    assert.deepEqual(await finishing, { completed: 1 });

    assert.equal((await local("remove-account", { accountId: "source" })).status, 200);
    assert.deepEqual(store.listAccounts().map((item) => item.id), ["destination"]);
    assert.equal((await local("calendars", { accountId: "source" })).status, 400);
});

test("store encrypts refresh tokens", async () => {
    const store = testStore();
    const authority = "https://login.microsoftonline.com/consumers/oauth2/v2.0";
    await store.saveAccount({ id: "a", label: "A", clientId: "c", authority, refreshToken: "secret-token" });
    assert.equal(await store.loadRefreshToken("a"), "secret-token");
    assert.deepEqual(store.listAccounts(), [{ id: "a", label: "A", clientId: "c", authority }]);
    assert.equal(await store.loadRefreshToken("missing"), null);
    store.removeAccount("a");
    assert.deepEqual(store.listAccounts(), []);
    store.close();
});

test("tayos.db migrates saved accounts, credentials, and settings only once", async () => {
    const dir = await mkdtemp(join(tmpdir(), "tayos-store-"));
    const legacyPath = join(dir, "calendar-utilities", "utilities.db");
    const path = join(dir, "tayos.db");
    const legacy = testStore({ path: legacyPath });
    const account = { id: "a", label: "A", clientId: newClientId, authority: "https://login.microsoftonline.com/consumers/oauth2/v2.0" };
    const retiredClientId = "00000000-0000-0000-0000-000000000000";
    const customAccount = { ...account, id: "custom", label: "Custom calendar", clientId: retiredClientId };
    try {
        legacy.setSetting("client-id", retiredClientId);
        await legacy.saveAccount({ ...account, refreshToken: "legacy-token" });
        await legacy.saveAccount({ ...customAccount, refreshToken: "custom-token" });
        for (const id of ["source", "destination"]) {
            await legacy.saveAccount({ ...account, id, label: `Microsoft account (${id})`, clientId: retiredClientId, refreshToken: "test-token" });
        }

        const migrated = testStore({ path, legacyPath });
        try {
            assert.equal(migrated.getSetting("client-id"), null);
            assert.deepEqual(migrated.listAccounts(), [account, customAccount]);
            assert.equal(await migrated.loadRefreshToken(account.id), "legacy-token");
            migrated.setSetting("client-id", newClientId);
            migrated.removeAccount(account.id);
        } finally {
            migrated.close();
        }

        const reopened = testStore({ path, legacyPath });
        try {
            assert.equal(reopened.getSetting("client-id"), newClientId);
            assert.deepEqual(reopened.listAccounts(), [customAccount]);
            assert.equal(legacy.getSetting("client-id"), retiredClientId);
            assert.deepEqual(legacy.listAccounts().map(({ id }) => id).sort(), ["a", "custom", "destination", "source"]);
        } finally {
            reopened.close();
        }
    } finally {
        legacy.close();
        await rm(dir, { recursive: true, force: true });
    }
});

for (const hasAgenda of [false, true]) {
    test(`tayos.db upgrades version 6 ${hasAgenda ? "with" : "without"} the agenda cache`, async (t) => {
        const dir = await mkdtemp(join(tmpdir(), "tayos-agenda-migration-"));
        t.after(() => rm(dir, { recursive: true, force: true }));
        const path = join(dir, "tayos.db");
        const account = { id: "a", label: "A", clientId: newClientId, authority: "https://login.microsoftonline.com/consumers/oauth2/v2.0" };
        const inbox = { deltaLink: "saved-delta-link", folders: [], syncedAt: null, error: null };
        const snapshot = { events: [], from: "2026-12-16", until: "2026-12-23", syncedAt: "2026-12-16T12:00:00Z" };
        const original = testStore({ path });
        try {
            await original.saveAccount({ ...account, refreshToken: "original-token" });
            await original.saveMailSync(account.id, inbox);
            await original.saveAgenda(original.listConnections()[0], 1, snapshot);
        } finally {
            original.close();
        }

        const db = new DatabaseSync(path);
        try {
            if (!hasAgenda) db.exec("DROP TRIGGER clear_agenda_on_reconnect; DROP TABLE calendar_agenda;");
            db.exec("PRAGMA user_version = 6");
        } finally {
            db.close();
        }

        const upgraded = testStore({ path });
        try {
            const [connection] = upgraded.listConnections();
            assert.equal(await upgraded.loadRefreshToken(account.id), "original-token");
            assert.deepEqual(await upgraded.getMailSync(account.id), inbox);
            assert.deepEqual(await upgraded.loadAgenda(connection), hasAgenda ? snapshot : null);
            await upgraded.saveAgenda(connection, 2, snapshot);
            assert.deepEqual(await upgraded.loadAgenda(connection), snapshot);
            await upgraded.saveAccount({ ...account, refreshToken: "new-token" });
            assert.equal(await upgraded.loadAgenda(upgraded.listConnections()[0]), null);
        } finally {
            upgraded.close();
        }
    });
}

test("linked worktrees share data unless marked for schema testing", async (t) => {
    const dir = await mkdtemp(join(tmpdir(), "tayos-worktrees-"));
    const environment = {
        LOCALAPPDATA: process.env.LOCALAPPDATA,
        GRAPH_CLIENT_ID: process.env.GRAPH_CLIENT_ID,
        TAYOS_DB_PATH: process.env.TAYOS_DB_PATH,
        TAYOS_SEED_ACCOUNTS: process.env.TAYOS_SEED_ACCOUNTS,
    };
    /** @type {ReturnType<typeof openStore>[]} */
    const stores = [];
    t.after(async () => {
        for (const store of stores) store.close();
        for (const [name, value] of Object.entries(environment)) {
            if (value === undefined) delete process.env[name];
            else process.env[name] = value;
        }
        await rm(dir, { recursive: true, force: true });
    });
    process.env.LOCALAPPDATA = dir;
    delete process.env.GRAPH_CLIENT_ID;
    delete process.env.TAYOS_DB_PATH;
    delete process.env.TAYOS_SEED_ACCOUNTS;
    const regular = join(dir, "repo");
    for (const name of ["first", "second"]) {
        const admin = join(regular, ".git", "worktrees", name);
        const worktree = join(dir, name);
        await mkdir(admin, { recursive: true });
        await mkdir(worktree);
        await writeFile(join(worktree, ".git"), `gitdir: ${join("..", "repo", ".git", "worktrees", name)}\n`);
        await writeFile(join(admin, "commondir"), "../..\n");
    }
    /** @param {string} checkoutPath */
    function openCheckout(checkoutPath) {
        const store = testStore({ path: undefined, checkoutPath });
        stores.push(store);
        return store;
    }
    const firstCheckout = join(dir, "first");
    const secondCheckout = join(dir, "second");
    const shared = openCheckout(regular);
    const account = { id: "shared", label: "Shared", clientId: newClientId, authority: "authority" };
    shared.setSetting("client-id", newClientId);
    await shared.saveAccount({ ...account, refreshToken: "test-token" });
    const sharedPath = join(dir, "TaylorOS", "tayos.db");
    const normalWorktree = openCheckout(firstCheckout);
    assert.equal(configuredStorePath(firstCheckout), sharedPath);
    assert.deepEqual(normalWorktree.listAccounts(), [account]);
    normalWorktree.setSetting("shared-from-worktree", "yes");
    assert.equal(openCheckout(secondCheckout).getSetting("shared-from-worktree"), "yes");

    await writeFile(join(firstCheckout, ".tayos-test-db"), "");
    await writeFile(join(secondCheckout, ".tayos-test-db"), "");
    process.env.TAYOS_DB_PATH = sharedPath;
    process.env.TAYOS_SEED_ACCOUNTS = "1";
    const newer = new DatabaseSync(sharedPath);
    try {
        newer.exec("PRAGMA user_version = 99");
    } finally {
        newer.close();
    }

    const first = openCheckout(firstCheckout);
    assert.notEqual(configuredStorePath(firstCheckout), sharedPath);
    assert.equal(await first.getOrSeedClientId(async () => null), null);
    assert.deepEqual(first.listAccounts(), []);
    assert.equal(first.getSetting("encryption-key"), null);
    assert.equal(first.getSetting("shared-from-worktree"), null);
    first.setSetting("local-only", "first");
    const reopened = openCheckout(firstCheckout);
    assert.equal(reopened.getSetting("local-only"), "first");
    assert.equal(shared.getSetting("local-only"), null);

    const second = openCheckout(secondCheckout);
    assert.equal(second.getSetting("local-only"), null);
    await rm(join(firstCheckout, ".tayos-test-db"));
    assert.throws(() => openCheckout(firstCheckout), /created by a newer version/);
});

test("custom development databases reuse the client ID and copy encrypted accounts only when enabled", async () => {
    const dir = await mkdtemp(join(tmpdir(), "tayos-dev-"));
    const seedPath = join(dir, "shared.db");
    const idOnlyPath = join(dir, "id-only.db");
    const withAccountsPath = join(dir, "with-accounts.db");
    const account = { id: "dev-account", label: "Development", clientId: newClientId, authority: "https://login.microsoftonline.com/consumers/oauth2/v2.0" };
    const environment = {
        GRAPH_CLIENT_ID: process.env.GRAPH_CLIENT_ID,
        TAYOS_DB_PATH: process.env.TAYOS_DB_PATH,
        TAYOS_SEED_ACCOUNTS: process.env.TAYOS_SEED_ACCOUNTS,
    };
    delete process.env.GRAPH_CLIENT_ID;
    try {
        const shared = testStore({ path: seedPath });
        try {
            shared.setSetting("client-id", clientId);
            shared.setSetting("unrelated", "not copied");
            await shared.saveAccount({ ...account, refreshToken: "test-token" });
        } finally {
            shared.close();
        }
        const newer = new DatabaseSync(seedPath);
        try {
            newer.exec("PRAGMA user_version = 99");
        } finally {
            newer.close();
        }
        const unexpectedFallback = async () => { throw new Error("The saved ID should be available."); };
        process.env.TAYOS_DB_PATH = idOnlyPath;
        delete process.env.TAYOS_SEED_ACCOUNTS;
        const idOnly = testStore({ path: undefined, seedPath });
        try {
            const app = await startServer({ store: idOnly });
            try {
                const response = await fetch(`${app.url}settings`);
                assert.equal(response.status, 200);
                assert.deepEqual(await response.json(), { clientId });
            } finally {
                app.close();
            }
            assert.equal(idOnly.getSetting("client-id"), clientId);
            assert.deepEqual(idOnly.listAccounts(), []);
            assert.equal(idOnly.getSetting("encryption-key"), null);
        } finally {
            idOnly.close();
        }
        process.env.TAYOS_DB_PATH = withAccountsPath;
        process.env.TAYOS_SEED_ACCOUNTS = "1";
        const withAccounts = testStore({ path: undefined, seedPath });
        try {
            process.env.GRAPH_CLIENT_ID = newClientId;
            assert.equal(await withAccounts.getOrSeedClientId(unexpectedFallback), newClientId);
            assert.deepEqual(withAccounts.listAccounts(), [account]);
            assert.equal(await withAccounts.loadRefreshToken(account.id), "test-token");
            assert.equal(withAccounts.getSetting("unrelated"), null);
            withAccounts.setSetting("client-id", clientId);
            withAccounts.removeAccount(account.id);
        } finally {
            withAccounts.close();
        }
        const reopened = testStore({ path: undefined, seedPath });
        try {
            assert.equal(await reopened.getOrSeedClientId(unexpectedFallback), clientId);
            assert.deepEqual(reopened.listAccounts(), []);
        } finally {
            reopened.close();
        }
        const sharedCheck = new DatabaseSync(seedPath, { readOnly: true });
        try {
            assert.equal(sharedCheck.prepare("PRAGMA user_version").get()?.user_version, 99);
            assert.equal(sharedCheck.prepare("SELECT count(*) AS count FROM accounts").get()?.count, 1);
        } finally {
            sharedCheck.close();
        }
    } finally {
        for (const [name, value] of Object.entries(environment)) {
            if (value === undefined) delete process.env[name];
            else process.env[name] = value;
        }
        await rm(dir, { recursive: true, force: true });
    }
});

test("the job queue uses the same schema-test database as the calendar store", async (t) => {
    const dir = await mkdtemp(join(tmpdir(), "tayos-worktree-"));
    const environment = { LOCALAPPDATA: process.env.LOCALAPPDATA, TAYOS_DB_PATH: process.env.TAYOS_DB_PATH };
    process.env.LOCALAPPDATA = dir;
    delete process.env.TAYOS_DB_PATH;
    const checkout = join(dir, "repo");
    await mkdir(checkout, { recursive: true });
    await writeFile(join(checkout, ".tayos-test-db"), "");
    const store = openStore({ checkoutPath: checkout, protectKey: async (value) => `p:${value}`, unprotectKey: async (value) => value.slice(2) });
    const queue = createWorkQueue({ path: configuredStorePath(checkout) });
    t.after(() => {
        queue.close();
        store.close();
        for (const [name, value] of Object.entries(environment)) {
            if (value === undefined) delete process.env[name];
            else process.env[name] = value;
        }
        return rm(dir, { recursive: true, force: true });
    });
    store.setSetting("queue-shared", "yes");
    const id = queue.start({ title: "Test", kind: "test" });
    const queueDb = new DatabaseSync(configuredStorePath(checkout));
    try {
        assert.ok(queueDb.prepare("SELECT id FROM work_jobs WHERE id = ?").get(id));
        assert.equal(queueDb.prepare("SELECT value FROM settings WHERE key = 'queue-shared'").get()?.value, "yes");
    } finally {
        queueDb.close();
    }
});

test("device sign-in retries on /consumers for personal-account-only apps", async (t) => {
    const original = globalThis.fetch;
    t.after(() => { globalThis.fetch = original; });
    /** @type {string[]} */
    const urls = [];
    globalThis.fetch = /** @type {typeof fetch} */ (async (url) => {
        urls.push(String(url));
        if (String(url).includes("/common/")) {
            return Response.json({ error: "invalid_request", error_description: "AADSTS9002346: Please use the /consumers endpoint." }, { status: 400 });
        }
        return Response.json({ device_code: "d", user_code: "U", verification_uri: "https://www.microsoft.com/link", expires_in: 900 });
    });
    const { authority, grant } = await requestAnyAccountDeviceCode("client", ["User.Read"]);
    assert.equal(authority, "https://login.microsoftonline.com/consumers/oauth2/v2.0");
    assert.equal(grant.user_code, "U");
    assert.deepEqual(urls.map((url) => new URL(url).pathname.split("/")[1]), ["common", "consumers"]);
});
