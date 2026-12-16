import { CanvasError, createCanvas, joinSession } from "@microsoft/copilot-sdk/extension";
import manifest from "./extension.json" with { type: "json" };
import { startServer } from "./server.mjs";
import { openStore } from "./store.mjs";

const [declaration] = manifest.canvases;
/** @type {Map<string, ReturnType<typeof startServer>>} */
const servers = new Map();
/** @type {import("./store.mjs").Store | undefined} */
let store;

await joinSession({
    canvases: { definitions: [createCanvas({
        ...declaration,
        actions: [{
            ...declaration.actions[0],
            handler: async ({ instanceId }) => {
                const entry = await servers.get(instanceId);
                if (!entry) throw new CanvasError("calendar_unavailable", "The calendar canvas is closed.");
                return entry.status();
            },
        }],
        open: async ({ instanceId }) => {
            let entry = servers.get(instanceId);
            if (!entry) {
                entry = startServer({ store: store ??= openStore() });
                servers.set(instanceId, entry);
            }
            try {
                return { title: declaration.displayName, url: (await entry).url };
            } catch (error) {
                if (servers.get(instanceId) === entry) servers.delete(instanceId);
                throw error;
            }
        },
        onClose: async ({ instanceId }) => {
            const entry = servers.get(instanceId);
            servers.delete(instanceId);
            if (entry) (await entry).close();
        },
    })] },
});
