import assert from "node:assert/strict";
import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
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
