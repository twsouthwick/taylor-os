import { joinSession } from "@microsoft/copilot-sdk/extension";
import { canvasMailTools, createTaylorOsCanvas } from "./calendar-utilities/canvas.mjs";
import { createMailCommands, mailTools, mailWorkflows } from "./personal-mail/mail-tools.mjs";

/** @type {Awaited<ReturnType<typeof joinSession>> | undefined} */
let session;

function requireSession() {
    if (!session) throw new Error("Taylor OS is not ready yet. Try again in a moment.");
    return session;
}

// Register eagerly so mail workflows are available without opening the canvas first.
session = await joinSession({
    canvases: { definitions: [createTaylorOsCanvas(async (prompt) => {
        await requireSession().send({ prompt });
    })] },
    tools: { definitions: [...canvasMailTools, ...mailTools] },
    interaction: {
        commands: createMailCommands((...args) => requireSession().log(...args)),
    },
    workflows: mailWorkflows,
});
