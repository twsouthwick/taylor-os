import assert from "node:assert/strict";
import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { DatabaseSync } from "node:sqlite";
import test from "node:test";
import { createWorkQueue } from "./work-queue.mjs";

test("work queue streams progress, snapshots state, and exposes cancellation", async (t) => {
    const queue = createWorkQueue();
    t.after(() => queue.close());
    const updates = [];
    const unsubscribe = queue.subscribe((items) => updates.push(items));
    const id = queue.start({ title: "Import events", kind: "calendar-import", status: "queued" });
    let cancelled = false;
    queue.setCancelAction(id, () => { cancelled = true; });
    queue.update(id, { status: "running", progress: 35, detail: "Applying changes" });

    const current = queue.list()[0];
    assert.equal(current.status, "running");
    assert.equal(current.progress, 35);
    assert.equal(current.canCancel, true);
    assert.equal(await queue.cancel(id), true);
    assert.equal(cancelled, true);
    assert.equal(queue.list()[0].cancelRequested, true);

    queue.update(id, { status: "stopped", detail: "Stopped at your request." });
    assert.equal(queue.list()[0].canCancel, false);
    assert.equal(queue.list()[0].cancelRequested, false);
    assert.ok(updates.length >= 5);
    current.detail = "mutated";
    assert.equal(queue.list()[0].detail, "Stopped at your request.");
    unsubscribe();
});

test("queue keeps only the configured number of terminal items", (t) => {
    const queue = createWorkQueue({ historyLimit: 1 });
    t.after(() => queue.close());
    const first = queue.start({ title: "First", kind: "test" });
    const second = queue.start({ title: "Second", kind: "test" });
    queue.update(first, { status: "completed" });
    queue.update(second, { status: "failed" });

    assert.deepEqual(queue.list().map(({ title }) => title), ["Second"]);
});

test("queue does not dispatch duplicate cancellation requests", async (t) => {
    const queue = createWorkQueue();
    t.after(() => queue.close());
    const id = queue.start({ title: "Sync Inbox", kind: "email-sync" });
    const { promise, resolve } = Promise.withResolvers();
    let calls = 0;
    queue.setCancelAction(id, () => {
        calls++;
        return promise;
    });

    const first = queue.cancel(id);
    assert.equal(await queue.cancel(id), false);
    assert.equal(calls, 1);
    resolve(true);
    assert.equal(await first, true);
});

test("another session sees, subscribes to, and cancels work in the same database", { timeout: 5000 }, async (t) => {
    const directory = mkdtempSync(join(tmpdir(), "tayos-jobs-"));
    const path = join(directory, "tayos.db");
    const worker = createWorkQueue({ path, pollMs: 10 });
    const viewer = createWorkQueue({ path, pollMs: 10 });
    const keepAlive = setInterval(() => {}, 1000);
    t.after(() => {
        clearInterval(keepAlive);
        viewer.close();
        worker.close();
        rmSync(directory, { recursive: true });
    });
    const { promise: seen, resolve: see } = Promise.withResolvers();
    const { promise: stopped, resolve: stop } = Promise.withResolvers();
    viewer.subscribe((items) => {
        if (items.some((item) => item.runId === "run-1")) see(undefined);
        if (items.some((item) => item.status === "stopped")) stop(undefined);
    });
    const job = { title: "Classify Inbox for home", kind: "inbox-classify", status: "queued", unique: true };
    const id = worker.start(job);
    assert.throws(() => viewer.start(job), /already queued or running/);
    worker.update(id, { status: "running", progress: 10, runId: "run-1" });
    worker.setCancelAction(id, () => worker.update(id, { status: "stopped" }));
    await seen;
    assert.equal(viewer.list()[0].progress, 10);
    assert.equal(await viewer.cancel(id), true);
    await stopped;
    assert.equal(viewer.list()[0].cancelRequested, false);

    const queued = worker.start(job);
    assert.equal(await viewer.cancel(queued), true);
    assert.equal(worker.update(queued, { status: "running" }), false);
});

test("an interrupted worker leaves a durable failed job, not a replay", (t) => {
    const directory = mkdtempSync(join(tmpdir(), "tayos-jobs-"));
    const path = join(directory, "tayos.db");
    const worker = createWorkQueue({ path, leaseMs: 60_000 });
    const id = worker.start({ title: "Clear calendar", kind: "calendar-clear" });
    worker.update(id, { progress: 25 });
    worker.close();

    const viewer = createWorkQueue({ path });
    t.after(() => {
        viewer.close();
        rmSync(directory, { recursive: true });
    });
    assert.equal(viewer.list()[0].status, "running");
    const expires = Date.now() + 60_001;
    t.mock.method(Date, "now", () => expires);
    const [job] = viewer.list();
    assert.equal(job.id, id);
    assert.equal(job.status, "failed");
    assert.equal(job.progress, 25);
    assert.match(job.detail, /partial changes/);
});

test("jobs record their owning session and share a capped log cache across sessions", (t) => {
    const directory = mkdtempSync(join(tmpdir(), "tayos-jobs-"));
    const path = join(directory, "tayos.db");
    const worker = createWorkQueue({ path, logLimit: 3 });
    const viewer = createWorkQueue({ path });
    t.after(() => {
        viewer.close();
        worker.close();
        rmSync(directory, { recursive: true });
    });
    const early = worker.start({ title: "Classify", kind: "inbox-classify" });
    worker.setSessionId("session-a");
    viewer.setSessionId("session-b");
    worker.start({ title: "Sync", kind: "email-sync" });
    assert.deepEqual(worker.list().map(({ sessionId, isCurrentSession }) => [sessionId, isCurrentSession]), [["session-a", true], ["session-a", true]]);
    assert.equal(viewer.list()[0].isCurrentSession, false);

    const line = (/** @type {number} */ seq) => ({ seq, recordedAt: seq, kind: "log", text: `line ${seq}` });
    assert.equal(viewer.appendLogs(early, "run-1", [line(1)]), 0);
    assert.equal(worker.appendLogs(early, "run-1", [1, 2, 3, 4].map(line)), 4);
    assert.equal(worker.appendLogs(early, "run-1", [line(4)]), 0);
    assert.equal(worker.appendLogs(early, "run-2", [line(1)]), 1);
    const cached = viewer.logs(early);
    assert.deepEqual(cached.map(({ text }) => text), ["line 3", "line 4", "line 1"]);
    assert.deepEqual(viewer.logs(early, { afterSeq: cached[1].seq }).map(({ text }) => text), ["line 1"]);
    assert.equal(viewer.list().find(({ id }) => id === early)?.logCount, 3);

    worker.update(early, { status: "completed" });
    assert.equal(worker.recordOutcome(early, { resumable: true }), true);
    assert.equal(viewer.list().find(({ id }) => id === early)?.resumable, true);
});

test("a finished job's log cache is replaced by a summary", (t) => {
    const queue = createWorkQueue({ logGraceMs: 60_000 });
    t.after(() => queue.close());
    const id = queue.start({ title: "Classify", kind: "inbox-classify" });
    queue.appendLogs(id, "run-1", [
        { seq: 1, recordedAt: 10, kind: "phase", text: "Load Inbox" },
        { seq: 2, recordedAt: 20, kind: "log", text: "Found 3 pending message(s)" },
        { seq: 3, recordedAt: 30, kind: "phase", text: "Classify messages" },
        { seq: 4, recordedAt: 40, kind: "log", text: "Saved 3 suggestion(s)" },
    ]);
    assert.equal(queue.compactLog(id), false);

    queue.update(id, { status: "completed" });
    assert.equal(queue.list()[0].logSummary, null);
    assert.equal(queue.compactLog(id), true);
    const [job] = queue.list();
    assert.deepEqual(job.logSummary, {
        lineCount: 4, firstAt: 10, lastAt: 40,
        phases: ["Load Inbox", "Classify messages"],
        notes: ["Found 3 pending message(s)", "Saved 3 suggestion(s)"],
    });
    assert.equal(job.logCount, 0);
    assert.equal(queue.appendLogs(id, "run-1", [{ seq: 5, recordedAt: 50, kind: "log", text: "late" }]), 0);
});

test("finished logs left behind by a stopped session are summarized after a grace period", (t) => {
    const queue = createWorkQueue({ logGraceMs: 1_000 });
    t.after(() => queue.close());
    const id = queue.start({ title: "Classify", kind: "inbox-classify" });
    queue.appendLogs(id, "run-1", [{ seq: 1, recordedAt: 10, kind: "log", text: "started" }]);
    queue.update(id, { status: "failed" });
    assert.equal(queue.list()[0].logCount, 1);

    const later = Date.now() + 1_001;
    t.mock.method(Date, "now", () => later);
    const [job] = queue.list();
    assert.equal(job.logCount, 0);
    assert.deepEqual(job.logSummary?.notes, ["started"]);
});

test("a database from before session logs gains the new columns", (t) => {
    const directory = mkdtempSync(join(tmpdir(), "tayos-jobs-"));
    const path = join(directory, "tayos.db");
    const legacy = new DatabaseSync(path);
    legacy.exec(`CREATE TABLE work_jobs (
        id TEXT PRIMARY KEY, owner TEXT NOT NULL, lease INTEGER NOT NULL,
        title TEXT NOT NULL, kind TEXT NOT NULL, status TEXT NOT NULL, detail TEXT NOT NULL,
        progress INTEGER NOT NULL DEFAULT 0, canCancel INTEGER NOT NULL DEFAULT 0,
        cancelRequested INTEGER NOT NULL DEFAULT 0, startedAt TEXT NOT NULL, updatedAt TEXT NOT NULL,
        completedAt TEXT, runId TEXT
    )`);
    legacy.close();
    const queue = createWorkQueue({ path });
    t.after(() => {
        queue.close();
        rmSync(directory, { recursive: true });
    });
    queue.setSessionId("session-a");
    queue.start({ title: "Import", kind: "calendar-import" });
    const [job] = queue.list();
    assert.equal(job.sessionId, "session-a");
    assert.equal(job.resumable, null);
    assert.equal(job.logSummary, null);
    assert.equal(job.logCount, 0);
});

test("a resumed Inbox job moves to the session that claimed it", (t) => {
    const directory = mkdtempSync(join(tmpdir(), "tayos-jobs-"));
    const path = join(directory, "tayos.db");
    const first = createWorkQueue({ path, leaseMs: 1_000 });
    first.setSessionId("session-a");
    const { workItemId } = first.inbox.acquire("home");
    first.close();
    const second = createWorkQueue({ path, leaseMs: 1_000 });
    t.after(() => {
        second.close();
        rmSync(directory, { recursive: true });
    });
    second.setSessionId("session-b");
    assert.equal(second.list()[0].sessionId, "session-a");

    const later = Date.now() + 1_001;
    t.mock.method(Date, "now", () => later);
    second.list();
    assert.equal(second.inbox.acquire("home", workItemId).claimed, true);
    const [job] = second.list();
    assert.equal(job.sessionId, "session-b");
    assert.equal(job.isCurrentSession, true);
});
