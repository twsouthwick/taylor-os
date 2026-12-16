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

/** @param {string} alias @param {{waitForAdmission?: boolean}} [options] */
async function startInboxClassification(alias, { waitForAdmission = true } = {}) {
    const workItemId = workQueue.start({
        title: `Classify Inbox for ${alias}`,
        kind: "inbox-classify",
        status: "queued",
        detail: "Waiting for a background agent",
        unique: true,
    });
    const launch = launchInboxClassification(alias, workItemId);
    if (waitForAdmission) return launch;
    void launch.catch((error) => requireSession().log(
        `Could not launch the Inbox classification job: ${error instanceof Error ? error.message : String(error)}`,
        { level: "error" },
    ));
    return { workItemId };
}

/** @param {string} alias @param {string} workItemId */
async function launchInboxClassification(alias, workItemId) {
    try {
        await new Promise((resolve) => setImmediate(resolve));
        if (!workQueue.update(workItemId, { status: "running" })) return { workItemId };
        const { workflow } = requireSession();
        const run = await workflow.start(inboxClassificationWorkflow, {
            args: { alias, workItemId },
            notifyOnComplete: false,
        });
        workQueue.update(workItemId, { runId: run.runId });
        const log = mirrorWorkflowLog({
            workflow, workQueue, runId: run.runId, workItemId,
            onError: (error) => requireSession().log(
                `Could not copy the Inbox classification log: ${error instanceof Error ? error.message : String(error)}`,
                { level: "warning" },
            ),
        });
        workQueue.setCancelAction(workItemId, async () => {
            const result = await workflow.cancel(run.runId);
            if (result.status === "cancelled") {
                workQueue.update(workItemId, { status: "stopped", detail: "Stopped at your request." });
            }
            return result.status === "cancelled";
        });
        void workflow.waitForRun(run.runId).then(({ status }) => {
            if (status === "completed") return;
            workQueue.update(workItemId, {
                status: status === "cancelled" ? "stopped" : "failed",
                detail: `Inbox classification workflow ${status}.`,
            });
        }, (error) => {
            workQueue.update(workItemId, {
                status: "failed",
                detail: `Lost track of the classification workflow: ${error instanceof Error ? error.message : String(error)}`,
            });
        }).finally(() => log.finish());
        return { workItemId, runId: run.runId };
    } catch (error) {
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
        return JSON.stringify({ ...run, instanceId: opened.instanceId, status: "started" });
    },
};

// Register eagerly so mail workflows are available without opening the canvas first.
session = await joinSession({
    canvases: { definitions: [createTaylorOsCanvas({
        workQueue,
        startInboxClassification: (alias) => startInboxClassification(alias, { waitForAdmission: false }),
    })] },
    tools: { definitions: [openCanvasTool, workQueueTool, cancelWorkTool, startInboxClassificationTool, ...canvasTools, ...mailTools] },
    interaction: {
        commands: createMailCommands((...args) => requireSession().log(...args)),
    },
    workflows: [...mailWorkflows, inboxClassificationWorkflow],
});
if (session.sessionId) workQueue.setSessionId(session.sessionId);
