import assert from "node:assert/strict";
import { register } from "node:module";
import test from "node:test";

const mockSdk = `data:text/javascript,${encodeURIComponent(`
    export class CanvasError extends Error {}
    export function createCanvas(definition) { return definition; }
    export function defineWorkflow(definition) { return definition; }
    export async function joinSession(options) {
        const key = Symbol.for("taylor-os.test.registrations");
        const registrations = Reflect.get(globalThis, key) ?? [];
        registrations.push(options);
        Reflect.set(globalThis, key, registrations);
        return { log: async (message) => Reflect.set(globalThis, Symbol.for("taylor-os.test.log"), message) };
    }
`)}`;
const loader = `
    export async function resolve(specifier, context, nextResolve) {
        if (specifier === "@microsoft/copilot-sdk/extension") {
            return { url: ${JSON.stringify(mockSdk)}, shortCircuit: true };
        }
        return nextResolve(specifier, context);
    }
`;
register(`data:text/javascript,${encodeURIComponent(loader)}`, import.meta.url);
await import("./extension.mjs");

/**
 * @typedef {{
 *   meta: {name: string},
 *   run: (context: {args: object, phase?: (name: string) => void, agent?: (prompt: string, options: {label: string}) => Promise<unknown>}) => Promise<{
 *     mailbox: {provider: string, alias: string},
 *     summary: {reviewCount: number},
 *     items: unknown[]
 *   }>
 * }} TestWorkflow
 * @typedef {{
 *   canvases: {definitions: Array<{id: string, actions: Array<{name: string}>}>},
 *   workflows: TestWorkflow[],
 *   factories?: unknown,
 *   tools: {definitions: Array<{name: string, handler: (args: {alias: string}) => Promise<string>}>},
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
    assert.deepEqual(
        registration.workflows.map((workflow) => workflow.meta.name),
        ["email-daily-triage", "email-review-batch", "email-execute-batch"],
    );
    assert.equal(registration.factories, undefined);
    const toolNames = new Set(registration.tools.definitions.map(({ name }) => name));
    assert.equal(toolNames.size, registration.tools.definitions.length);
    for (const name of ["mailbox_select", "taylor_os_mail_pending", "taylor_os_mail_suggest"]) {
        assert.ok(toolNames.has(name));
    }
    for (const name of ["mailbox_add", "mailbox_configure", "mailbox_remove"]) {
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
        agent: async (prompt, options) => options.label === "daily-triage:workiq"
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
