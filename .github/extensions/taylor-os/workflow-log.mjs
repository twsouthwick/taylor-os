/**
 * @typedef {Pick<import("@microsoft/copilot-sdk/extension").SessionWorkflowApi, "getRunProgress" | "getRunDetail">} WorkflowLogSource
 * @typedef {Pick<ReturnType<import("./work-queue.mjs").createWorkQueue>, "appendLogs" | "recordOutcome" | "compactLog">} WorkflowLogSink
 */

/**
 * Copies a workflow run's durable progress into the shared work queue so any session's Dashboard can show it.
 * Runs are scoped to the session that started them, so only the owning session can read them from the SDK.
 * @param {{workflow: WorkflowLogSource, workQueue: WorkflowLogSink, runId: string, workItemId: string,
 *   intervalMs?: number, onError?: (error: unknown) => void}} options
 */
export function mirrorWorkflowLog({ workflow, workQueue, runId, workItemId, intervalMs = 1000, onError = () => {} }) {
    /** @type {number | undefined} */
    let afterSeq;
    let reported = false;
    /** @type {Promise<void>} */
    let pending = Promise.resolve();

    /** @param {import("@microsoft/copilot-sdk/extension").WorkflowProgressPage} page */
    function store(page) {
        workQueue.appendLogs(workItemId, page.records.map(({ seq, recordedAt, kind, text }) => ({ seq, recordedAt, kind, text })));
        if (page.newestSeq !== null && (afterSeq === undefined || page.newestSeq > afterSeq)) afterSeq = page.newestSeq;
    }

    async function drain() {
        if (afterSeq === undefined) {
            let page = await workflow.getRunProgress(runId, { limit: 500 });
            store(page);
            while (page.hasMoreOlder && page.oldestSeq !== null) {
                page = await workflow.getRunProgress(runId, { beforeSeq: page.oldestSeq, limit: 500 });
                store(page);
            }
            if (afterSeq === undefined) return;
        }
        for (;;) {
            const page = await workflow.getRunProgress(runId, { afterSeq, limit: 500 });
            store(page);
            if (!page.hasMoreNewer || !page.records.length) return;
        }
    }

    function poll() {
        pending = pending.then(drain).catch((error) => {
            if (reported) return;
            reported = true;
            onError(error);
        });
        return pending;
    }

    const timer = setInterval(poll, intervalMs);
    timer.unref?.();
    void poll();

    return {
        /** Stops polling, copies the final progress, records whether the run can be resumed, then summarizes the log. */
        async finish() {
            clearInterval(timer);
            await poll();
            try {
                const detail = await workflow.getRunDetail(runId);
                workQueue.recordOutcome(workItemId, { resumable: Boolean(detail.canResume) });
            } catch (error) {
                onError(error);
            }
            workQueue.compactLog(workItemId);
        },
    };
}
