import { joinSession } from "@microsoft/copilot-sdk/extension";
import { canvasMailTools, canvasViews, createInboxClassificationWorkflow, createTaylorOsCanvas } from "./calendar-utilities/canvas.mjs";
import { createMailCommands, mailTools, mailWorkflows } from "./personal-mail/mail-tools.mjs";
import { createWorkQueue } from "./work-queue.mjs";

/** @type {Awaited<ReturnType<typeof joinSession>> | undefined} */
let session;
const workQueue = createWorkQueue();
const inboxClassificationWorkflow = createInboxClassificationWorkflow(workQueue);

function requireSession() {
    if (!session) throw new Error("Taylor OS is not ready yet. Try again in a moment.");
    return session;
}

/** @param {string} alias */
async function startInboxClassification(alias) {
    const active = workQueue.list().find((item) =>
        item.kind === "inbox-classify" &&
        item.title === `Classify mail for ${alias}` &&
        (item.status === "queued" || item.status === "running"));
    if (active) throw new Error(`Mail classification is already running for ${alias}.`);
    const workItemId = workQueue.start({
        title: `Classify mail for ${alias}`,
        kind: "inbox-classify",
        status: "queued",
        detail: "Waiting for a background agent",
    });
    try {
        const run = await requireSession().workflow.start(inboxClassificationWorkflow, {
            args: { alias, workItemId },
            notifyOnComplete: false,
        });
        workQueue.setCancelAction(workItemId, async () => {
            const result = await requireSession().workflow.cancel(run.runId);
            if (result.status === "cancelled") {
                workQueue.update(workItemId, { status: "stopped", detail: "Stopped at your request." });
            }
            return result.status === "cancelled";
        });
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
        "Open or focus Taylor OS at Dashboard, Accounts, a calendar view, or a mail review. The dashboard shows session activity and supports canceling eligible operations. " +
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
    description: "Open the Taylor OS Dashboard and read active and recent session operations. Read-only.",
    parameters: { type: "object", properties: {}, additionalProperties: false },
    handler: async () => {
        const activeSession = requireSession();
        const opened = await activeSession.rpc.canvas.open({
            canvasId: "taylor-os",
            instanceId: "taylor-os-chat",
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
        "Start classification for included folders in a connected Taylor OS mailbox using a background agent, leaving the foreground chat available. " +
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
    canvases: { definitions: [createTaylorOsCanvas({ workQueue, startInboxClassification })] },
    tools: { definitions: [openCanvasTool, workQueueTool, cancelWorkTool, startInboxClassificationTool, ...canvasMailTools, ...mailTools] },
    interaction: {
        commands: createMailCommands((...args) => requireSession().log(...args)),
    },
    workflows: [...mailWorkflows, inboxClassificationWorkflow],
});
