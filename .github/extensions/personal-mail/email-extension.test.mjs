import assert from "node:assert/strict";
import { register } from "node:module";
import test from "node:test";

const mockSdk = `data:text/javascript,${encodeURIComponent(`
    export function defineWorkflow(definition) { return definition; }
    export async function joinSession(options) {
        Reflect.set(globalThis, Symbol.for("personal-mail.test.registration"), options);
        return { log: async () => {} };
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
 *   workflows: TestWorkflow[],
 *   factories?: unknown,
 *   tools: {definitions: Array<{name: string, handler: (args: {alias: string}) => Promise<string>}>},
 *   interaction: {commands: Array<{name: string}>}
 * }} TestRegistration
 */
const registration = /** @type {TestRegistration} */ (
    Reflect.get(globalThis, Symbol.for("personal-mail.test.registration"))
);
Reflect.deleteProperty(globalThis, Symbol.for("personal-mail.test.registration"));

test("registers mailbox tools and workflows without weakening approval", async () => {
    assert.deepEqual(
        registration.workflows.map((workflow) => workflow.meta.name),
        ["email-daily-triage", "email-review-batch", "email-execute-batch"],
    );
    assert.equal(registration.factories, undefined);
    assert.ok(registration.tools.definitions.some((tool) => tool.name === "mailbox_select"));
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
