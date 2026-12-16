import assert from "node:assert/strict";
import test from "node:test";
import { createWorkQueue } from "./work-queue.mjs";
import { mirrorWorkflowLog } from "./workflow-log.mjs";

/** @param {number} seq */
const record = (seq) => ({ seq, attempt: 1, phaseId: null, recordedAt: seq, kind: "log", text: `line ${seq}` });

/** @param {number[]} seqs @param {{hasMoreOlder?: boolean, hasMoreNewer?: boolean}} [more] */
function page(seqs, { hasMoreOlder = false, hasMoreNewer = false } = {}) {
    return {
        records: seqs.map(record),
        oldestSeq: seqs.length ? seqs[0] : null,
        newestSeq: seqs.length ? seqs[seqs.length - 1] : null,
        hasMoreOlder, hasMoreNewer, revision: 1,
    };
}

test("a workflow's progress is cached in the shared job log and its resumability recorded", async (t) => {
    const queue = createWorkQueue();
    t.after(() => queue.close());
    const id = queue.start({ title: "Classify", kind: "inbox-classify" });
    /** @type {unknown[]} */
    const requests = [];
    const pages = [
        page([3, 4], { hasMoreOlder: true }),
        page([1, 2]),
        page([5, 6], { hasMoreNewer: true }),
        page([7]),
    ];
    const workflow = {
        getRunProgress: async (/** @type {string} */ runId, /** @type {object} */ options) => {
            requests.push({ runId, ...options });
            return /** @type {any} */ (pages.shift() ?? page([]));
        },
        getRunDetail: async () => /** @type {any} */ ({ canResume: true }),
    };

    const mirror = mirrorWorkflowLog({ workflow, workQueue: queue, runId: "run-1", workItemId: id, intervalMs: 60_000 });
    await new Promise((resolve) => setImmediate(resolve));
    assert.deepEqual(queue.logs(id).map(({ seq }) => seq), [1, 2, 3, 4, 5, 6, 7]);
    await mirror.finish();
    queue.update(id, { status: "completed" });
    assert.equal(queue.compactLog(id), true);

    assert.deepEqual(requests.slice(0, 4), [
        { runId: "run-1", limit: 500 },
        { runId: "run-1", beforeSeq: 3, limit: 500 },
        { runId: "run-1", afterSeq: 4, limit: 500 },
        { runId: "run-1", afterSeq: 6, limit: 500 },
    ]);
    const [job] = queue.list();
    assert.equal(job.resumable, true);
    assert.equal(job.logCount, 0);
    assert.equal(job.logSummary?.lineCount, 7);
});

test("log copy failures are reported once and do not fail the job", async (t) => {
    const queue = createWorkQueue();
    t.after(() => queue.close());
    const id = queue.start({ title: "Classify", kind: "inbox-classify" });
    /** @type {unknown[]} */
    const errors = [];
    const workflow = {
        getRunProgress: async () => { throw new Error("not found"); },
        getRunDetail: async () => { throw new Error("not found"); },
    };

    const mirror = mirrorWorkflowLog({
        workflow, workQueue: queue, runId: "run-1", workItemId: id, intervalMs: 60_000,
        onError: (error) => errors.push(error),
    });
    await mirror.finish();

    assert.equal(errors.length, 2);
    assert.equal(queue.list()[0].status, "running");
    assert.equal(queue.list()[0].resumable, null);
});
