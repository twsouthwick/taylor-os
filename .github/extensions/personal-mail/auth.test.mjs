import assert from "node:assert/strict";
import { register } from "node:module";
import test from "node:test";

const storage = `data:text/javascript,${encodeURIComponent(`
    export const loadConfig = async () => ({ clientId: "test-client" });
    export const normalizeAlias = alias => alias;
    export const loadToken = () => {};
    export const removeLegacyToken = () => {};
    export const removeToken = () => {};
    export const saveConfig = () => {};
    export const saveToken = () => {};
    export const withConfigLock = () => {};
`)}`;
const loader = `
    export async function resolve(specifier, context, nextResolve) {
        if (specifier === "./storage.mjs" && context.parentURL?.endsWith("auth.mjs")) {
            return { url: ${JSON.stringify(storage)}, shortCircuit: true };
        }
        return nextResolve(specifier, context);
    }
`;
register(`data:text/javascript,${encodeURIComponent(loader)}`, import.meta.url);
const { authenticateMailbox } = await import("./auth.mjs");

test("Microsoft sign-in surfaces the underlying connection failure", async () => {
    const originalFetch = globalThis.fetch;
    globalThis.fetch = async () => {
        throw new Error("fetch failed", { cause: new Error("connection refused") });
    };
    try {
        await assert.rejects(
            authenticateMailbox("personal", async () => {}),
            /Microsoft sign-in request failed: connection refused/,
        );
    } finally {
        globalThis.fetch = originalFetch;
    }
});
