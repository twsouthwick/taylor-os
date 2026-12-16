import assert from "node:assert/strict";
import { mkdtemp, rm } from "node:fs/promises";
import { register } from "node:module";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { createCalendarAccounts } from "./calendar-utilities/accounts.mjs";
import { createMail } from "./calendar-utilities/mail.mjs";
import { openStore } from "./calendar-utilities/store.mjs";
import { MANIFEST_VERSION, buildManifestRows, buildReviewSet } from "./personal-mail/email-factory-core.mjs";
import { createManifestStore } from "./personal-mail/manifest-store.mjs";
import { createWorkQueue } from "./work-queue.mjs";

const mockSdk = `data:text/javascript,${encodeURIComponent(`
    export class CanvasError extends Error {}
    export function createCanvas(definition) { return definition; }
    export function defineWorkflow(definition) { return definition; }
    export async function joinSession(options) {
        const key = Symbol.for("taylor-os.test.registrations");
        const registrations = Reflect.get(globalThis, key) ?? [];
        registrations.push(options);
        Reflect.set(globalThis, key, registrations);
        const calls = Reflect.get(globalThis, Symbol.for("taylor-os.test.canvas-calls")) ?? [];
        Reflect.set(globalThis, Symbol.for("taylor-os.test.canvas-calls"), calls);
        return {
            sessionId: "test-session-id",
            log: async (message) => Reflect.set(globalThis, Symbol.for("taylor-os.test.log"), message),
            workflow: {
                start: async (workflow, options) => ({
                    runId: "test-run",
                    status: "running",
                    workflow,
                    options,
                }),
                cancel: async () => ({ status: "cancelled" }),
                waitForRun: () => new Promise(() => {}),
                getRunProgress: async () => ({ records: [], oldestSeq: null, newestSeq: null, hasMoreOlder: false, hasMoreNewer: false, revision: 0 }),
                getRunDetail: async () => ({ canResume: false }),
            },
            rpc: { canvas: {
                open: async (args) => {
                    calls.push({ method: "open", args });
                    return { instanceId: args.instanceId };
                },
                action: { invoke: async (args) => {
                    calls.push({ method: "invoke", args });
                    return { result: args.actionName === "cancel_work" ? { cancelled: true } : [] };
                } },
            } },
        };
    }
`)}`;
const loader = `
    export async function resolve(specifier, context, nextResolve) {
        if (specifier === "@microsoft/copilot-sdk/extension") {
            return { url: ${JSON.stringify(mockSdk)}, shortCircuit: true };
        }
        if (specifier === "./calendar-utilities/store.mjs" && context.parentURL?.endsWith("/extension.mjs")) {
            return { url: "data:text/javascript,export const configuredStorePath = () => ':memory:';", shortCircuit: true };
        }
        return nextResolve(specifier, context);
    }
`;
register(`data:text/javascript,${encodeURIComponent(loader)}`, import.meta.url);
await import("./extension.mjs");
const { createTaylorOsCanvas, createUpdateTool } = await import("./calendar-utilities/canvas.mjs");
const { createEmailWorkflows } = await import("./personal-mail/email-workflows.mjs");

/**
 * @typedef {{
 *   meta: {name: string},
 *   run: (...args: any[]) => Promise<any>
 * }} TestWorkflow
 * @typedef {{
 *   canvases: {definitions: Array<{id: string, actions: Array<{name: string}>}>},
 *   workflows: TestWorkflow[],
 *   factories?: unknown,
 *   tools: {definitions: Array<{name: string, handler: (args: Record<string, any>) => Promise<string>}>},
 *   interaction: {commands: import("@microsoft/copilot-sdk").CommandDefinition[]}
 * }} TestRegistration
 */
const registrations = /** @type {TestRegistration[]} */ (
    Reflect.get(globalThis, Symbol.for("taylor-os.test.registrations"))
);
Reflect.deleteProperty(globalThis, Symbol.for("taylor-os.test.registrations"));
const [registration] = registrations;

test("one Taylor OS registration exposes the canvas, Inbox tools, and approval-bound mail workflows", async () => {
    assert.equal(registrations.length, 1);
    assert.deepEqual(registration.canvases.definitions.map(({ id }) => id), ["taylor-os"]);
    assert.ok(registration.canvases.definitions[0].actions.some(({ name }) => name === "status"));
    assert.ok(registration.canvases.definitions[0].actions.some(({ name }) => name === "show_view"));
    assert.deepEqual(
        registration.workflows.map((workflow) => workflow.meta.name),
        ["email-daily-triage", "email-review-batch", "email-execute-batch", "taylor-os-inbox-classify"],
    );
    assert.equal(registration.factories, undefined);
    const toolNames = new Set(registration.tools.definitions.map(({ name }) => name));
    assert.equal(toolNames.size, registration.tools.definitions.length);
    for (const name of ["taylor_os_open_canvas", "taylor_os_work_queue", "taylor_os_cancel_work", "taylor_os_start_inbox_classification", "mailbox_select", "taylor_os_update", "taylor_os_mail_pending", "taylor_os_mail_suggest"]) {
        assert.ok(toolNames.has(name));
    }
    for (const name of ["mailbox_add", "mailbox_configure", "mailbox_remove", "taylor_os_mail_sync"]) {
        assert.ok(!toolNames.has(name));
    }
    assert.deepEqual(
        registration.interaction.commands.map((command) => command.name),
        ["mailbox", "mail"],
    );

    const execute = registration.workflows.find((workflow) => workflow.meta.name === "email-execute-batch");
    if (!execute) {
        throw new Error("The execute workflow was not registered.");
    }
    const args = { batchId: "batch-test", expectedRevision: 0 };
    await assert.rejects(execute.run({ args }), /exactly one of approval or attentionApproval/);
    await assert.rejects(
        execute.run({ args: { ...args, approval: { approveAll: true }, attentionApproval: { approveDrafts: true } } }),
        /exactly one of approval or attentionApproval/,
    );
    await assert.rejects(
        execute.run({ args: { ...args, approval: { approveAll: true } } }),
        /Select a mailbox/,
    );
});

test("the chat canvas tool opens the requested view and navigates the existing instance", async () => {
    const tool = registration.tools.definitions.find(({ name }) => name === "taylor_os_open_canvas");
    assert.ok(tool);
    assert.equal(await tool.handler({ view: "email-clean" }), "Opened Taylor OS at email-clean (instance taylor-os-chat). No changes were applied.");
    assert.deepEqual(Reflect.get(globalThis, Symbol.for("taylor-os.test.canvas-calls")), [
        { method: "open", args: { canvasId: "taylor-os", instanceId: "taylor-os-chat", input: { view: "email-clean" } } },
        { method: "invoke", args: { instanceId: "taylor-os-chat", actionName: "show_view", input: { view: "email-clean" } } },
    ]);
});

test("scheduled update refreshes the agenda even when Inbox sync fails, without returning event content", async (t) => {
    const store = openStore({
        path: ":memory:", protectKey: async (key) => key, unprotectKey: async (key) => key,
    });
    t.after(() => store.close());
    const calendarAccounts = createCalendarAccounts(store);
    await calendarAccounts.save({ id: "work", label: "Work", clientId: "client", authority: "https://login.microsoftonline.com/consumers/oauth2/v2.0" },
        { access_token: "access", refresh_token: "refresh" });
    let mailFinished = false;
    let failMail = true;
    const mail = {
        async syncAll() {
            mailFinished = true;
            if (failMail) throw new Error("Inbox unavailable");
            return [{ mailbox: "work", label: "Work", syncedAt: null, error: null, pending: 2 }];
        },
    };
    t.mock.method(globalThis, "fetch", (/** @type {URL} */ url) => {
        assert.equal(mailFinished, true);
        if (url.pathname.endsWith("/calendars")) return Response.json({ value: [{ id: "cal" }] });
        const dateTime = new Date().toISOString().slice(0, -1);
        const time = { dateTime, timeZone: "UTC" };
        return Response.json({ value: [{ id: "evt", subject: "private event", start: time, end: time }] });
    });
    const tool = createUpdateTool(() => ({ store, mail, calendarAccounts }));
    const handler = tool.handler;
    assert.ok(handler);
    const invoke = () => handler({}, { sessionId: "test", toolCallId: "update", toolName: tool.name, arguments: {} });
    const partial = await invoke();
    assert.ok(typeof partial === "string");
    assert.equal(JSON.parse(partial).errors.inbox, "Inbox unavailable");
    assert.ok(JSON.parse(partial).calendars[0].syncedAt);
    assert.doesNotMatch(partial, /private event/);
    const account = store.getConnection("work");
    assert.ok(account);
    assert.equal((await store.loadAgenda(account))?.events[0].subject, "private event");

    failMail = false;
    mailFinished = false;
    const complete = await invoke();
    assert.ok(typeof complete === "string");
    assert.equal(JSON.parse(complete).mailboxes[0].pending, 2);
    assert.deepEqual(JSON.parse(complete).errors, { inbox: null, calendar: null });
});

test("the canvas provider reuses an open instance and releases its loopback server on close", async (t) => {
    const store = openStore({ path: ":memory:" });
    const mail = createMail({ store });
    const calendarAccounts = createCalendarAccounts(store);
    const workQueue = createWorkQueue();
    const canvas = createTaylorOsCanvas({
        workQueue,
        startInboxClassification: async () => { throw new Error("Unexpected classifier launch"); },
        getServices: () => ({ store, mail, calendarAccounts }),
    });
    const context = {
        sessionId: "test-session", extensionId: "project:taylor-os", canvasId: "taylor-os",
        instanceId: "lifecycle", input: { view: "dashboard" },
    };
    t.after(async () => { await canvas.onClose?.(context); store.close(); });
    const [opened, reopened] = await Promise.all([canvas.open(context), canvas.open(context)]);
    assert.ok(opened.url);
    assert.equal(opened.url, reopened.url);
    const viewUrl = new URL("view", opened.url);
    assert.deepEqual(await (await fetch(viewUrl)).json(), { view: "dashboard" });

    await canvas.onClose?.(context);
    await assert.rejects(fetch(viewUrl));
    const fresh = await canvas.open({ ...context, input: { view: "accounts" } });
    assert.ok(fresh.url);
    assert.deepEqual(await (await fetch(new URL("view", fresh.url))).json(), { view: "accounts" });
});

test("the chat cancellation tool opens the dashboard and invokes the canvas cancellation action", async () => {
    const tool = registration.tools.definitions.find(({ name }) => name === "taylor_os_cancel_work");
    assert.ok(tool);
    const calls = Reflect.get(globalThis, Symbol.for("taylor-os.test.canvas-calls"));
    calls.length = 0;
    assert.equal(await tool.handler({ workItemId: "work-123" }), JSON.stringify({ result: { cancelled: true } }));
    assert.deepEqual(calls, [
        { method: "open", args: { canvasId: "taylor-os", instanceId: "taylor-os-chat", input: { view: "dashboard" } } },
        { method: "invoke", args: { instanceId: "taylor-os-chat", actionName: "cancel_work", input: { workItemId: "work-123" } } },
    ]);
});

test("chat starts Inbox classification as a background workflow and opens its dashboard", async () => {
    const tool = registration.tools.definitions.find(({ name }) => name === "taylor_os_start_inbox_classification");
    assert.ok(tool);
    const calls = Reflect.get(globalThis, Symbol.for("taylor-os.test.canvas-calls"));
    calls.length = 0;
    const result = JSON.parse(await tool.handler({ alias: "home" }));
    assert.equal(result.runId, "test-run");
    assert.equal(result.status, "started");
    assert.ok(result.workItemId);
    assert.deepEqual(calls, [
        { method: "open", args: { canvasId: "taylor-os", instanceId: "taylor-os-chat", input: { view: "dashboard" } } },
        { method: "invoke", args: { instanceId: "taylor-os-chat", actionName: "show_view", input: { view: "dashboard" } } },
    ]);
});

test("the mailbox command can select WorkIQ through the unified registration", async () => {
    const command = registration.interaction.commands.find(({ name }) => name === "mailbox");
    assert.ok(command);
    await command.handler({ commandName: "mailbox", command: "/mailbox use workiq", args: "use workiq", sessionId: "test-session" });
    const logKey = Symbol.for("taylor-os.test.log");
    assert.match(Reflect.get(globalThis, logKey), /Selected mailbox "workiq"/);
    Reflect.deleteProperty(globalThis, logKey);
});

test("daily triage reports an agent failure rather than an empty success", async () => {
    const selectMailbox = registration.tools.definitions.find((tool) => tool.name === "mailbox_select");
    if (!selectMailbox) {
        throw new Error("The mailbox selection tool was not registered.");
    }
    const selection = JSON.parse(await selectMailbox.handler({ alias: "workiq" }));
    assert.equal(selection.selected, true);

    const daily = registration.workflows.find((workflow) => workflow.meta.name === "email-daily-triage");
    if (!daily) {
        throw new Error("The daily triage workflow was not registered.");
    }
    /** @param {string} _prompt @param {{label: string}} options */
    const agent = async (_prompt, { label }) => {
        if (label === "workiq-map-folders") {
            return { folders: [{ path: "Inbox", id: "inbox" }] };
        }
        if (label === "workiq-fetch-messages") {
            return { messages: [{ id: "message", receivedDateTime: new Date().toISOString() }] };
        }
        if (label === "daily-triage:workiq") {
            return null;
        }
        throw new Error(`Unexpected agent call: ${label}`);
    };
    await assert.rejects(
        daily.run({ args: {}, phase: () => {}, agent }),
        /Daily triage failed.*no valid classification/,
    );

    const result = await daily.run({
        args: {},
        phase: () => {},
        agent: async (/** @type {string} */ prompt, /** @type {{label: string}} */ options) => options.label === "daily-triage:workiq"
            ? {
                items: [{ ref: "message", category: "Review", priority: "Normal", summary: "Review", reason: "Relevant" }],
                summary: { criticalCount: 0, reviewCount: 1, junkCount: 0, focus: "One message" },
            }
            : agent(prompt, options),
    });
    assert.deepEqual(result.mailbox, { provider: "workiq", alias: "workiq" });
    assert.equal(result.summary.reviewCount, 1);
    assert.equal(result.items.length, 1);
});

test("approved cleanup checkpoints and verifies WorkIQ writes without repeating them on resume", async (t) => {
    const directory = await mkdtemp(join(tmpdir(), "tayos-workflow-"));
    t.after(() => rm(directory, { recursive: true, force: true }));
    const manifestStore = createManifestStore({ directory, keyProvider: async () => Buffer.alloc(32, 1) });
    /** @type {import("./personal-mail/email-factory-core.mjs").MailboxIdentity} */
    const mailbox = { provider: "workiq", alias: "workiq" };
    const workflow = createEmailWorkflows({
        manifestStore,
        resolveActiveMailbox: async () => ({ provider: "workiq", identity: mailbox }),
    }).find(({ meta }) => meta.name === "email-execute-batch");
    assert.ok(workflow && "run" in workflow && typeof workflow.run === "function");
    const folderMap = [{ path: "Inbox", id: "inbox" }];
    const { rows } = buildReviewSet([
        { id: "to-delete", subject: "Old reminder", receivedDateTime: "2026-03-01T10:00:00Z", from: "news@example.test" },
        { id: "to-keep", subject: "Keep me", receivedDateTime: "2026-03-01T11:00:00Z", from: "news@example.test" },
    ], 2);
    const batchId = "batch-workiq";
    await manifestStore.create({
        batchId, version: MANIFEST_VERSION, revision: 0, mailbox, folderMap,
        source: { folderId: "inbox", folderDisplay: "Inbox" },
        rows: buildManifestRows(rows, [
            { ref: "m1", action: "Delete", confidence: "High", attention: "None", priority: "Normal", protection: "None" },
            { ref: "m2", action: "Keep", confidence: "High", attention: "None", priority: "Normal", protection: "None" },
        ], folderMap),
    });

    let writes = 0;
    const context = {
        args: { batchId, expectedRevision: 0, approval: { approveAll: true } },
        phase: () => {}, log: () => {},
        step: async (/** @type {string} */ _id, /** @type {() => Promise<unknown>} */ run) => run(),
        agent: async (/** @type {string} */ prompt, /** @type {{label: string}} */ { label }) => {
            if (label === "workiq-message-locations") return { locations: [{ key: "m1", status: "found", parentFolderId: "inbox" }] };
            if (label === "workiq-execute-steps") {
                assert.equal((await manifestStore.load(batchId)).approval.baseRevision, 0);
                assert.match(prompt, /to-delete/);
                assert.doesNotMatch(prompt, /to-keep/);
                writes++;
                return { outcomes: [{ ref: "m1", status: "success" }] };
            }
            if (label === "workiq-verify:0") {
                const checkpoint = await manifestStore.load(batchId);
                assert.equal(checkpoint.rows[0].status, "success");
                return { results: [{ ref: "m1", verified: true }, { ref: "m2", verified: true }] };
            }
            throw new Error(`Unexpected agent call: ${label}`);
        },
    };
    assert.equal((await workflow.run(context)).complete, true);
    assert.equal((await manifestStore.load(batchId)).rows[0].verificationStatus, "verified");
    assert.equal((await workflow.run(context)).complete, true);
    assert.equal(writes, 1);
});
