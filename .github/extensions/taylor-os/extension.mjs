import { joinSession } from "@microsoft/copilot-sdk/extension";
import { canvasTools, canvasViews, createInboxClassificationWorkflow, createTaylorOsCanvas } from "./calendar-utilities/canvas.mjs";
import { createMailCommands, mailTools, mailWorkflows } from "./personal-mail/mail-tools.mjs";
import { createWorkQueue } from "./work-queue.mjs";
import { mirrorWorkflowLog } from "./workflow-log.mjs";
import { configuredStorePath } from "./calendar-utilities/store.mjs";

/** @type {Awaited<ReturnType<typeof joinSession>> | undefined} */
let session;
const workQueue = createWorkQueue({ path: configuredStorePath() });
const inboxClassificationWorkflow = createInboxClassificationWorkflow(workQueue);

function requireSession() {
    if (!session) throw new Error("Taylor OS is not ready yet. Try again in a moment.");
    return session;
}

/** @param {string} alias @param {{waitForAdmission?: boolean, resumeId?: string}} [options] */
async function startInboxClassification(alias, { waitForAdmission = true, resumeId } = {}) {
    workQueue.list();
    const { workItemId, claimed, runId } = workQueue.inbox.acquire(alias, resumeId);
    if (!claimed) return { workItemId, runId: runId ?? undefined, status: "existing" };
    const launch = launchInboxClassification(alias, workItemId);
    if (waitForAdmission) return launch;
    void launch.catch((error) => requireSession().log(
        `Could not launch the Inbox classification job: ${error instanceof Error ? error.message : String(error)}`,
        { level: "error" },
    ));
    return { workItemId, status: "started" };
}

/** @param {string} alias @param {string} workItemId */
async function launchInboxClassification(alias, workItemId) {
    try {
        await new Promise((resolve) => setImmediate(resolve));
        if (!workQueue.update(workItemId, { status: "running" })) return { workItemId, status: "stopped" };
        const { workflow } = requireSession();
        let runId = "";
        const stop = () => workQueue.update(workItemId, { status: "stopped", detail: "Stopped at your request." });
        workQueue.setCancelAction(workItemId, async () => {
            if (!runId) return true;
            const result = await workflow.cancel(runId);
            if (["cancelled", "completed", "error", "halted", "paused"].includes(result.status)) {
                stop();
                return true;
            }
            return false;
        });
        const startChunk = () => workflow.start(inboxClassificationWorkflow, {
            args: { alias, workItemId },
            notifyOnComplete: false,
        });
        const first = await startChunk();
        const drain = async () => {
            let current = first;
            for (;;) {
                runId = current.runId;
                if (!workQueue.inbox.active(workItemId)) {
                    await workflow.cancel(runId);
                    if (workQueue.cancellationRequested(workItemId)) stop();
                    return;
                }
                workQueue.update(workItemId, { runId });
                const log = mirrorWorkflowLog({
                    workflow, workQueue, runId, workItemId,
                    onError: (error) => requireSession().log(
                        `Could not copy the Inbox classification log: ${error instanceof Error ? error.message : String(error)}`,
                        { level: "warning" },
                    ),
                });
                let status;
                try {
                    ({ status } = await workflow.waitForRun(runId));
                } finally {
                    await log.finish();
                }
                runId = "";
                if (workQueue.cancellationRequested(workItemId)) {
                    stop();
                    return;
                }
                if (status !== "completed") {
                    if (status === "cancelled") stop();
                    else workQueue.update(workItemId, { status: "failed", detail: `Inbox classification workflow ${status}.` });
                    return;
                }
                if (!workQueue.inbox.active(workItemId)) return;
                const { queued, running, completed, skipped, failed } = workQueue.inbox.counts(workItemId);
                if (running) throw new Error("Inbox analysis ended without checkpointing its active email jobs.");
                if (!queued) {
                    workQueue.update(workItemId, {
                        status: failed ? "failed" : "completed", progress: 100,
                        detail: `${completed} suggestions saved, ${skipped} skipped, ${failed} failed.`,
                    });
                    return;
                }
                current = await startChunk();
            }
        };
        void drain().catch((error) => {
            if (workQueue.cancellationRequested(workItemId)) stop();
            else workQueue.update(workItemId, {
                status: "failed",
                detail: `Inbox analysis could not continue: ${error instanceof Error ? error.message : String(error)}`,
            });
        }).finally(() => workQueue.compactLog(workItemId));
        return { workItemId, runId: first.runId, status: "started" };
    } catch (error) {
        if (workQueue.cancellationRequested(workItemId)) {
            workQueue.update(workItemId, { status: "stopped", detail: "Stopped at your request." });
            return { workItemId, status: "stopped" };
        }
        workQueue.update(workItemId, {
            status: "failed",
            detail: error instanceof Error ? error.message : String(error),
        });
        throw error;
    }
}
const openCanvasTool = {
    name: "taylor_os_open_canvas",
    description:
        "Open or focus Taylor OS at Dashboard, Accounts, a calendar view, or an Inbox review. The dashboard shows shared jobs and supports canceling eligible operations. " +
        "Opening or switching views never applies or approves changes.",
    parameters: {
        type: "object",
        properties: { view: { type: "string", enum: canvasViews } },
        required: ["view"],
        additionalProperties: false,
    },
    handler: async (/** @type {{view: string}} */ { view }) => {
        const activeSession = requireSession();
        const opened = await activeSession.rpc.canvas.open({
            canvasId: "taylor-os",
            instanceId: "taylor-os-chat",
            input: { view },
        });
        await activeSession.rpc.canvas.action.invoke({
            instanceId: opened.instanceId,
            actionName: "show_view",
            input: { view },
        });
        return `Opened Taylor OS at ${view} (instance ${opened.instanceId}). No changes were applied.`;
    },
};

const workQueueTool = {
    name: "taylor_os_work_queue",
    description: "Open the Taylor OS Dashboard and read active and recent jobs across local sessions. Read-only.",
    parameters: { type: "object", properties: {}, additionalProperties: false },
    handler: async () => {
        const activeSession = requireSession();
        const opened = await activeSession.rpc.canvas.open({
            canvasId: "taylor-os",
            instanceId: "taylor-os-chat",
            input: { view: "dashboard" },
        });
        await activeSession.rpc.canvas.action.invoke({
            instanceId: opened.instanceId,
            actionName: "show_view",
            input: { view: "dashboard" },
        });
        const result = await activeSession.rpc.canvas.action.invoke({
            instanceId: opened.instanceId,
            actionName: "work_queue",
            input: {},
        });
        return JSON.stringify(result);
    },
};

const cancelWorkTool = {
    name: "taylor_os_cancel_work",
    description: "Open the Taylor OS Dashboard and request cancellation of the specified active operation after its current request. Use only when the user explicitly asks to cancel it.",
    parameters: {
        type: "object",
        properties: { workItemId: { type: "string" } },
        required: ["workItemId"],
        additionalProperties: false,
    },
    handler: async (/** @type {{workItemId: string}} */ { workItemId }) => {
        const activeSession = requireSession();
        const opened = await activeSession.rpc.canvas.open({
            canvasId: "taylor-os",
            instanceId: "taylor-os-chat",
            input: { view: "dashboard" },
        });
        const result = await activeSession.rpc.canvas.action.invoke({
            instanceId: opened.instanceId,
            actionName: "cancel_work",
            input: { workItemId },
        });
        return JSON.stringify(result);
    },
};

const startInboxClassificationTool = {
    name: "taylor_os_start_inbox_classification",
    description:
        "Start Inbox classification for a connected Taylor OS mailbox using a background agent, leaving the foreground chat available. " +
        "Opens the Dashboard to show progress. This saves suggestions only; it does not change mail.",
    parameters: {
        type: "object",
        properties: { alias: { type: "string", description: "Connected Taylor OS mailbox alias." } },
        required: ["alias"],
        additionalProperties: false,
    },
    handler: async (/** @type {{alias: string}} */ { alias }) => {
        const activeSession = requireSession();
        const opened = await activeSession.rpc.canvas.open({
            canvasId: "taylor-os",
            instanceId: "taylor-os-chat",
            input: { view: "dashboard" },
        });
        await activeSession.rpc.canvas.action.invoke({
            instanceId: opened.instanceId,
            actionName: "show_view",
            input: { view: "dashboard" },
        });
        const run = await startInboxClassification(alias);
        return JSON.stringify({ ...run, instanceId: opened.instanceId });
    },
};

// Register eagerly so mail workflows are available without opening the canvas first.
session = await joinSession({
    canvases: { definitions: [createTaylorOsCanvas({
        workQueue,
        startInboxClassification: (alias) => startInboxClassification(alias, { waitForAdmission: false }),
        resumeInboxClassification: (alias, resumeId) => startInboxClassification(alias, { waitForAdmission: false, resumeId }),
        reportRecoveryError: (error) => void requireSession().log(
            `Could not resume Inbox analysis: ${error instanceof Error ? error.message : String(error)}`, { level: "error" },
        ),
    })] },
    tools: { definitions: [openCanvasTool, workQueueTool, cancelWorkTool, startInboxClassificationTool, ...canvasTools, ...mailTools] },
    interaction: {
        commands: createMailCommands((...args) => requireSession().log(...args)),
    },
    workflows: [...mailWorkflows, inboxClassificationWorkflow],
});
if (session.sessionId) workQueue.setSessionId(session.sessionId);
