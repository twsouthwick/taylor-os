import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { setTimeout as sleep } from "node:timers/promises";
import test from "node:test";
import { createCalendarAccounts, createMailboxAccounts } from "./accounts.mjs";
import { createGmail } from "./gmail.mjs";
import { googleAuthority } from "./google-auth.mjs";
import { createMail } from "./mail.mjs";
import { startServer } from "./server.mjs";
import { openStore } from "./store.mjs";

const client = { clientId: "test-desktop.apps.googleusercontent.com", clientSecret: "test-desktop-secret" };
const scope = "https://www.googleapis.com/auth/gmail.modify";
const google = { id: "google:subject", label: "mail@example.test", authority: googleAuthority, ...client, refreshToken: "test-refresh" };
const testStore = () => openStore({ path: ":memory:", protectKey: async (value) => value, unprotectKey: async (value) => value });

test("canvas connects Gmail through Google PKCE without exposing credentials or enabling it for Calendar or direct tools", { timeout: 5000 }, async (t) => {
    const store = testStore();
    const app = await startServer({ store, initialView: "accounts" });
    t.after(() => { app.close(); store.close(); });
    const nativeFetch = globalThis.fetch;
    const origin = new URL(app.url).origin;
    /** @param {string} path @param {object} [body] @param {string} [requestOrigin] */
    const local = (path, body, requestOrigin = origin) => nativeFetch(new URL(path, app.url), body === undefined ? undefined : {
        method: "POST", headers: { Origin: requestOrigin, "Content-Type": "application/json" }, body: JSON.stringify(body),
    });
    /** @param {(state: any) => boolean} ready */
    async function waitForState(ready) {
        for (let attempt = 0; attempt < 100; attempt++) {
            const state = await (await local("state")).json();
            if (ready(state)) return state;
            await sleep(20);
        }
        assert.fail("Google sign-in did not reach the expected canvas state");
    }

    await store.saveAccount({ id: "outlook", label: "Work Outlook", clientId: "ms", authority: "https://login.microsoftonline.com/common/oauth2/v2.0", refreshToken: "test-ms" });
    assert.equal((await local("google-settings", client, "https://other.example.test")).status, 403);
    assert.equal((await local("connect-google", {})).status, 400);
    assert.deepEqual(await (await local("google-settings", client)).json(), { configured: true });
    assert.notEqual(store.getSetting("google-client"), JSON.stringify(client));

    /** @type {URL | undefined} */
    let authorization;
    let subject = "subject";
    let tokenCalls = 0;
    t.mock.method(globalThis, "fetch", async (/** @type {string} */ input, /** @type {RequestInit} */ options) => {
        if (input === `${googleAuthority}/token`) {
            tokenCalls++;
            assert.ok(authorization && options.body instanceof URLSearchParams);
            assert.equal(options.body.get("grant_type"), "authorization_code");
            assert.equal(options.body.get("code"), "google-code");
            assert.equal(options.body.get("client_secret"), client.clientSecret);
            assert.equal(options.body.get("redirect_uri"), authorization.searchParams.get("redirect_uri"));
            const verifier = options.body.get("code_verifier");
            assert.ok(verifier);
            assert.equal(createHash("sha256").update(verifier).digest("base64url"), authorization.searchParams.get("code_challenge"));
            return Response.json({ access_token: "test-access", refresh_token: google.refreshToken, expires_in: 3600, scope });
        }
        assert.equal(input, "https://openidconnect.googleapis.com/v1/userinfo");
        assert.equal(new Headers(options.headers).get("authorization"), "Bearer test-access");
        return Response.json({ sub: subject, email: google.label, email_verified: true });
    });

    /** @param {object} body */
    async function startSignIn(body) {
        assert.equal((await local("connect-google", body)).status, 200);
        const state = await waitForState(({ googleSignInUrl }) => Boolean(googleSignInUrl));
        authorization = new URL(state.googleSignInUrl);
        assert.equal(authorization.origin, "https://accounts.google.com");
        assert.equal(authorization.searchParams.get("code_challenge_method"), "S256");
        assert.ok(authorization.searchParams.get("scope")?.includes(scope));
        assert.ok(!JSON.stringify(state).includes(client.clientSecret));
        const redirect = authorization.searchParams.get("redirect_uri");
        assert.ok(redirect);
        const callback = new URL(redirect);
        assert.equal(callback.hostname, "127.0.0.1");
        assert.notEqual(callback.origin, origin);
        callback.searchParams.set("code", "google-code");
        callback.searchParams.set("state", "wrong");
        const before = tokenCalls;
        assert.equal((await nativeFetch(callback)).status, 400);
        assert.equal(tokenCalls, before);
        callback.searchParams.set("state", authorization.searchParams.get("state") ?? "");
        assert.equal((await nativeFetch(callback)).status, 200);
        return waitForState(({ signIn }) => !signIn);
    }

    const connected = await startSignIn({});
    assert.equal(connected.signInError, "");
    assert.ok(connected.accounts.some((/** @type {{id: string, provider?: string}} */ account) => account.id === google.id && account.provider === "google"));
    assert.equal((await store.loadAccountCredential(google.id))?.refreshToken, google.refreshToken);
    assert.deepEqual(createCalendarAccounts(store).list().map(({ id }) => id), ["outlook"]);
    assert.deepEqual((await createMailboxAccounts(store).list()).map(({ id }) => id), ["outlook"]);
    const inboxes = await (await local("email-mailboxes")).json();
    assert.deepEqual(inboxes.mailboxes.map((/** @type {{id: string}} */ account) => account.id), ["outlook", google.id]);

    subject = "different-subject";
    const original = store.getConnection(google.id);
    assert.match((await startSignIn({ accountId: google.id })).signInError, /different Google account/);
    assert.deepEqual(store.getConnection(google.id), original);
    assert.equal(store.getConnection("google:different-subject"), undefined);

    assert.equal((await local("connect-google", {})).status, 200);
    await waitForState(({ googleSignInUrl }) => Boolean(googleSignInUrl));
    assert.equal((await local("cancel", {})).status, 200);
    assert.equal((await waitForState(({ signIn }) => !signIn)).signInError, "Sign-in cancelled.");
    assert.equal(tokenCalls, 2);

    await store.saveMailSync(google.id, { deltaLink: "30", folders: [], syncedAt: null, error: null });
    assert.equal((await local("remove-account", { accountId: google.id })).status, 200);
    assert.equal(await store.loadAccountCredential(google.id), null);
    assert.equal(await store.getMailSync(google.id), null);
    assert.ok(store.getConnection("outlook"));
});

test("Gmail mirrors Inbox history and only moves to labels or Trash after confirmation", async (t) => {
    const store = testStore();
    t.after(() => store.close());
    const publicClient = { ...google, clientSecret: undefined };
    await store.saveAccount(publicClient);
    const mail = createMail({ store });
    let phase = 0;
    let refreshes = 0;
    /** @type {string[]} */
    const mutations = [];
    t.mock.method(globalThis, "fetch", async (/** @type {string} */ input, /** @type {RequestInit} */ options) => {
        const url = new URL(input);
        if (url.origin === googleAuthority) {
            refreshes++;
            assert.ok(options.body instanceof URLSearchParams);
            assert.equal(options.body.get("refresh_token"), google.refreshToken);
            assert.equal(options.body.has("client_secret"), false, "Desktop app clients refresh without a client secret");
            return Response.json({ access_token: "test-gmail", expires_in: 3600 });
        }
        assert.equal(url.origin, "https://gmail.googleapis.com");
        assert.equal(new Headers(options.headers).get("authorization"), "Bearer test-gmail");
        const path = url.pathname.replace("/gmail/v1/users/me", "");
        if (path === "/labels") return Response.json({
            labels: [{ id: "Label_1", name: "Receipts", type: "user" }, { id: "INBOX", name: "Inbox", type: "system" }],
        });
        if (path === "/profile") return Response.json({ historyId: phase === 0 ? "101" : "300" });
        if (path === "/messages") {
            assert.equal(url.searchParams.get("labelIds"), "INBOX");
            if (phase === 2 || url.searchParams.has("pageToken")) return Response.json({ messages: [{ id: "starred" }] });
            return Response.json({ messages: [{ id: "move" }, { id: "trash" }], nextPageToken: "next" });
        }
        if (path === "/history") {
            assert.equal(url.searchParams.get("startHistoryId"), phase === 1 ? "101" : "201");
            if (phase === 2) return Response.json({ error: { message: "History expired." } }, { status: 404 });
            if (url.searchParams.has("pageToken")) return Response.json({ historyId: "201", history: [{ messagesAdded: [{ message: { id: "new" } }] }] });
            return Response.json({ historyId: "201", nextPageToken: "next", history: [{ labelsRemoved: [{ message: { id: "move" } }, { message: { id: "trash" } }] }] });
        }
        if (options.method === "POST") {
            mutations.push(path);
            if (path === "/messages/move/modify") {
                assert.equal(options.body, JSON.stringify({ addLabelIds: ["Label_1"], removeLabelIds: ["INBOX"] }));
            } else {
                assert.equal(path, "/messages/trash/trash");
            }
            return Response.json({ id: path.split("/")[2] });
        }
        const id = path.split("/").at(-1);
        if (phase === 1 && (id === "trash" || id === "move")) {
            assert.equal(url.searchParams.get("format"), "minimal", "Do not download content for messages outside the Inbox");
            if (id === "trash") return new Response(null, { status: 404 });
        }
        return Response.json({
            id, internalDate: "1700000000000", snippet: "preview",
            labelIds: id === "starred" ? ["INBOX", "STARRED", "UNREAD"] : phase === 1 && id === "move" ? ["Label_1"] : ["INBOX"],
            payload: { headers: [{ name: "From", value: "Sample <sender@example.test>" }, { name: "Subject", value: id }],
                mimeType: "multipart/alternative", parts: [{ mimeType: "text/plain", body: { data: Buffer.from("Plain text").toString("base64url") } }] },
        });
    });
    await mail.syncNow(google.id);
    assert.equal(refreshes, 1);
    assert.equal((await store.getMailSync(google.id))?.deltaLink, "101");
    const review = await mail.review(google.id);
    assert.equal(review.total, 3);
    assert.deepEqual(review.folders, ["Receipts"]);
    assert.equal(review.needsYou[0].reason, "Starred in Gmail");
    const { messages } = await mail.pending(google.id, 10);
    const move = messages.find(({ subject }) => subject === "move");
    const trash = messages.find(({ subject }) => subject === "trash");
    assert.ok(move && trash);
    assert.equal(move.text, "Plain text");
    await mail.suggest(google.id, [
        { ref: move.ref, action: "Move", destination: "Receipts" }, { ref: trash.ref, action: "Delete" },
    ]);
    const obsolete = await mail.plan(google.id, [move.ref], []);
    await store.saveAccount(publicClient);
    await assert.rejects(mail.apply(obsolete.planId), /mailbox changed/i);
    const plan = await mail.plan(google.id, [move.ref, trash.ref], []);
    assert.deepEqual(mutations, []);
    const applied = await mail.apply(plan.planId);
    assert.deepEqual([applied.moved, applied.deleted, applied.failed], [1, 1, 0]);
    assert.deepEqual(mutations, ["/messages/move/modify", "/messages/trash/trash"]);

    phase = 1;
    await mail.syncNow(google.id);
    assert.equal((await store.getMailSync(google.id))?.deltaLink, "201");
    assert.deepEqual(store.listMailMessageIds(google.id).sort(), ["new", "starred"]);

    phase = 2;
    await mail.syncNow(google.id);
    assert.equal((await store.getMailSync(google.id))?.deltaLink, "300");
    assert.deepEqual(store.listMailMessageIds(google.id), ["starred"]);
    assert.equal(refreshes, 2);
});

test("Gmail refuses confirmed moves to renamed labels and protects newly starred messages", async (t) => {
    const store = testStore();
    t.after(() => store.close());
    await store.saveAccount(google);
    const gmail = createGmail(store);
    t.mock.method(globalThis, "fetch", async (/** @type {string} */ input, /** @type {RequestInit} */ options) => {
        if (input === `${googleAuthority}/token`) return Response.json({ access_token: "test-gmail", expires_in: 3600 });
        assert.equal(options.method, undefined, "A changed label or starred message must not trigger a write");
        const path = new URL(input).pathname;
        if (path.endsWith("/labels")) return Response.json({ labels: [{ id: "Label_1", name: "Renamed", type: "user" }] });
        assert.ok(path.endsWith("/messages/starred"));
        return Response.json({ labelIds: ["INBOX", "STARRED"] });
    });
    const results = await gmail.forAccount(gmail.mailboxes()[0]).apply([
        { ref: 1, subject: "Receipt", action: "Move", messageId: "move", destination: "Receipts", destinationId: "Label_1" },
        { ref: 2, subject: "Starred", action: "Delete", messageId: "starred", destination: null, destinationId: null },
    ], new AbortController().signal);
    assert.deepEqual(results.map(({ status }) => status), ["failed", "failed"]);
    assert.match(results[0].error ?? "", /Gmail label changed/);
    assert.match(results[1].error ?? "", /now needs attention/);
});
