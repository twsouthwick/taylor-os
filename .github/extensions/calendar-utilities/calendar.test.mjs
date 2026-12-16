import assert from "node:assert/strict";
import { mkdtemp, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { setTimeout as sleep } from "node:timers/promises";
import test from "node:test";
import { requestAnyAccountDeviceCode } from "../personal-mail/device-auth.mjs";
import { sourceTag } from "./calendar.mjs";
import { createMail } from "./mail.mjs";
import { startServer } from "./server.mjs";
import { openStore } from "./store.mjs";

/** @param {Parameters<typeof openStore>[0]} [options] */
const testStore = (options) => openStore({
    path: ":memory:",
    ...options,
    protectKey: async (value) => `p:${value}`,
    unprotectKey: async (value) => value.slice(2),
});

const clientId = "12345678-0000-0000-0000-123456789abc";
const newClientId = "87654321-0000-0000-0000-123456789abc";

const mailboxes = async () => [{ id: "acct", alias: "home" }];
const daysAgo = (/** @type {number} */ days) => new Date(Date.now() - days * 24 * 60 * 60 * 1000).toISOString();
/** @param {string} id @param {string} sender @param {string} subject @param {Record<string, unknown>} [extra] */
const inboxMessage = (id, sender, subject, extra = {}) => ({
    id, subject, from: { emailAddress: { address: sender, name: sender } }, receivedDateTime: daysAgo(30),
    isRead: true, importance: "normal", flag: { flagStatus: "notFlagged" }, bodyPreview: `${subject} preview`, body: { content: `${subject} body` }, ...extra,
});

/** Graph delta fake: each call returns the next scripted page and records the request. */
function fakeGraph(/** @type {Array<Record<string, unknown>>} */ ...pages) {
    /** @type {Array<{path: string, prefer: string}>} */
    const calls = [];
    return {
        calls,
        /** @param {unknown} _account @param {string} path @param {{headers?: Record<string, string>}} [options] */
        graph: async (_account, path, options) => {
            calls.push({ path, prefer: options?.headers?.Prefer ?? "" });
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
    const mail = createMail({ store, graph: /** @type {any} */ (graph), mailboxes, mapFolders: async () => [] });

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
    assert.deepEqual(review.leftAlone.map(({ reason }) => reason).sort(),
        ["Flagged in Outlook", "Microsoft account security-info change notices, still recent"]);
    assert.equal("messageId" in review.groups[0].rows[0], false);

    await mail.syncNow("home");
    assert.equal(calls[2].path, "/me/mailFolders/inbox/messages/delta?$deltatoken=one");
    review = await mail.review("home");
    assert.equal(review.total, 3);
    assert.equal(review.groups.length, 0);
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
    const options = { graph: /** @type {any} */ (graph), mailboxes, execute: /** @type {any} */ (execute), mapFolders: async () => [{ path: "Receipts", id: "folder-receipts", displayName: "Receipts" }] };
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

test("repeated imports add, update, and remove only tagged copies; clear is a separate preview", async (t) => {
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
    /** @param {URLSearchParams} form */
    function tokenResponse(form) {
        if (form.get("grant_type") === "refresh_token") {
            refreshes++;
            const access = String(form.get("refresh_token")).replace(/^refresh-/, "");
            return { access_token: access, refresh_token: `refresh-${access}`, expires_in: 3600 };
        }
        const access = String(form.get("device_code"));
        return { access_token: access, refresh_token: `refresh-${access}`, expires_in: 3600 };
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
            if (url.pathname.endsWith("/devicecode")) assert.match(String(form.get("scope")), /offline_access/);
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
        if (url.pathname.startsWith("/v1.0/me/calendars/sourceCal/events/")) {
            assert.match(options.headers.Prefer, /Pacific Standard Time/);
            const day = sourceEvents.find((item) => item.id === "event1")?.start.dateTime.slice(0, 10);
            return Response.json({ start: { dateTime: `${day}T00:00:00`, timeZone: "PST" }, end: { dateTime: "2026-03-09T00:00:00", timeZone: "PST" } });
        }
        assert.equal(auth, "Bearer device-2");
        if (url.pathname === "/v1.0/me/calendars/destCal/calendarView") {
            const from = Date.parse(url.searchParams.get("startDateTime") ?? "");
            const until = Date.parse(url.searchParams.get("endDateTime") ?? "");
            const tags = url.searchParams.get("$expand")?.includes(sourceTag);
            return Response.json({ value: [...destination.values()]
                .filter((item) => Date.parse(`${item.start.dateTime}Z`) < until && Date.parse(`${item.end.dateTime}Z`) > from)
                .map(({ singleValueExtendedProperties, ...item }) => tags && singleValueExtendedProperties ? { ...item, singleValueExtendedProperties } : item) });
        }
        if (url.pathname === "/v1.0/me/calendars/destCal/events") {
            assert.equal(options.method, "POST");
            const body = JSON.parse(String(options.body));
            assert.equal(body.attendees, undefined);
            const id = `copy${++nextId}`;
            destination.set(id, { ...body, id });
            writes.POST++;
            return Response.json({ id }, { status: 201 });
        }
        const id = decodeURIComponent(url.pathname.slice("/v1.0/me/events/".length));
        assert.ok(destination.has(id));
        writes[/** @type {"PATCH" | "DELETE"} */ (options.method)]++;
        if (options.method === "DELETE") {
            destination.delete(id);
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
    try {
        legacy.setSetting("client-id", clientId);
        await legacy.saveAccount({ ...account, refreshToken: "legacy-token" });
        for (const id of ["source", "destination"]) {
            await legacy.saveAccount({ ...account, id, label: `Microsoft account (${id})`, clientId, refreshToken: "test-token" });
        }

        const migrated = testStore({ path, legacyPath });
        try {
            assert.equal(migrated.getSetting("client-id"), null);
            assert.deepEqual(migrated.listAccounts(), [account]);
            assert.equal(await migrated.loadRefreshToken(account.id), "legacy-token");
            migrated.setSetting("client-id", newClientId);
            migrated.removeAccount(account.id);
        } finally {
            migrated.close();
        }

        const reopened = testStore({ path, legacyPath });
        try {
            assert.equal(reopened.getSetting("client-id"), newClientId);
            assert.deepEqual(reopened.listAccounts(), []);
            assert.equal(legacy.getSetting("client-id"), clientId);
            assert.deepEqual(legacy.listAccounts().map(({ id }) => id).sort(), ["a", "destination", "source"]);
        } finally {
            reopened.close();
        }
    } finally {
        legacy.close();
        await rm(dir, { recursive: true, force: true });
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
