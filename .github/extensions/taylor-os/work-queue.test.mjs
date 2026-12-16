import assert from "node:assert/strict";
import test from "node:test";
import { createWorkQueue } from "./work-queue.mjs";

test("work queue streams progress, snapshots state, and exposes cancellation", async () => {
    const queue = createWorkQueue();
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

test("queue keeps only the configured number of terminal items", () => {
    const queue = createWorkQueue({ historyLimit: 1 });
    const first = queue.start({ title: "First", kind: "test" });
    const second = queue.start({ title: "Second", kind: "test" });
    queue.update(first, { status: "completed" });
    queue.update(second, { status: "failed" });

    assert.deepEqual(queue.list().map(({ title }) => title), ["Second"]);
});

test("queue does not dispatch duplicate cancellation requests", async () => {
    const queue = createWorkQueue();
    const id = queue.start({ title: "Sync Inbox", kind: "email-sync" });
    let finishCancellation;
    let calls = 0;
    queue.setCancelAction(id, () => {
        calls++;
        return new Promise((resolve) => { finishCancellation = resolve; });
    });

    const first = queue.cancel(id);
    assert.equal(await queue.cancel(id), false);
    assert.equal(calls, 1);
    finishCancellation(true);
    assert.equal(await first, true);
});
