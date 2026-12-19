import { createServer } from "node:http";
import { createCanvas, joinSession } from "@microsoft/copilot-sdk/extension";
import manifest from "./extension.json" with { type: "json" };
import {
    buildKanban, buildSnapshot, fetchGitHub, ledgerPath, readLedger, resolveRepository, setOrchestrator, upsertWorkstream, addEvent, updateLedgerFile,
} from "./board.mjs";
import { PAGE } from "./page.mjs";

/** @typedef {ReturnType<typeof buildSnapshot>} Snapshot */
/** @typedef {import("./board.mjs").Repository} Repository */
/** @typedef {import("./board.mjs").Ledger} Ledger */

const GITHUB_TTL_MS = 30_000;
const POLL_MS = 60_000;

/** @type {Awaited<ReturnType<typeof joinSession>> | undefined} */
let session;
/** @type {Promise<Repository> | undefined} */
let repoPromise;
/** @type {{ at: number, data?: import("./board.mjs").GitHubState, error?: string } | undefined} */
let githubCache;
/** @type {Promise<void> | undefined} */
let githubInFlight;
/** @type {Map<string, { server: import("node:http").Server, url: string, clients: Set<import("node:http").ServerResponse>, timer: NodeJS.Timeout }>} */
const servers = new Map();

function cwd() {
    return session?.workspacePath && !/session-state/.test(session.workspacePath) ? session.workspacePath : process.cwd();
}

function repository() {
    repoPromise ??= resolveRepository(cwd()).catch((error) => {
        repoPromise = undefined;
        throw error;
    });
    return repoPromise;
}

/** @param {(ledger: Ledger) => unknown} mutate */
async function updateLedger(mutate) {
    const result = await updateLedgerFile(ledgerPath(await repository()), mutate);
    void broadcast();
    return result;
}

/** @param {boolean} force */
async function loadGitHub(force) {
    if (!force && githubCache && Date.now() - githubCache.at < GITHUB_TTL_MS) return;
    githubInFlight ??= (async () => {
        try {
            const repo = await repository();
            const tracked = readLedger(ledgerPath(repo)).workstreams.flatMap((item) => item.issues ?? []);
            githubCache = { at: Date.now(), data: await fetchGitHub(repo, { cwd: cwd(), tracked }) };
        } catch (error) {
            githubCache = { at: Date.now(), data: githubCache?.data, error: error instanceof Error ? error.message : String(error) };
        } finally {
            githubInFlight = undefined;
        }
    })();
    await githubInFlight;
}

/** @param {boolean} [force] @returns {Promise<Snapshot>} */
async function snapshot(force = false) {
    const repo = await repository();
    await loadGitHub(force);
    return buildSnapshot(repo, readLedger(ledgerPath(repo)), githubCache?.data, githubCache?.error);
}

/** @param {boolean} [force] */
async function canvasSnapshot(force = false) {
    const state = await snapshot(force);
    const { workstreams, completed, issuesInFlight, backlog, ...details } = state;
    return { ...details, columns: buildKanban(state) };
}

async function broadcast() {
    if (![...servers.values()].some((entry) => entry.clients.size)) return;
    const data = `event: state\ndata: ${JSON.stringify(await canvasSnapshot())}\n\n`;
    for (const entry of servers.values()) for (const client of entry.clients) client.write(data);
}

/** @param {import("node:http").ServerResponse} res @param {number} status @param {unknown} body */
function sendJson(res, status, body) {
    res.writeHead(status, { "Content-Type": "application/json; charset=utf-8", "Cache-Control": "no-store" });
    res.end(JSON.stringify(body));
}

async function startServer() {
    /** @type {Set<import("node:http").ServerResponse>} */
    const clients = new Set();
    const server = createServer((req, res) => {
        const path = new URL(req.url ?? "/", "http://127.0.0.1").pathname;
        if (path === "/events") {
            res.writeHead(200, { "Content-Type": "text/event-stream", "Cache-Control": "no-store", Connection: "keep-alive" });
            res.write(": connected\n\n");
            clients.add(res);
            req.on("close", () => clients.delete(res));
            return;
        }
        if (path === "/api/state" || (path === "/api/refresh" && req.method === "POST")) {
            canvasSnapshot(path === "/api/refresh").then((body) => {
                sendJson(res, 200, body);
                if (path === "/api/refresh") void broadcast();
            }, (error) => sendJson(res, 500, { error: error instanceof Error ? error.message : String(error) }));
            return;
        }
        if (path === "/") {
            res.writeHead(200, { "Content-Type": "text/html; charset=utf-8", "Cache-Control": "no-store" });
            res.end(PAGE);
            return;
        }
        res.writeHead(404).end();
    });
    await new Promise((resolve) => server.listen(0, "127.0.0.1", () => resolve(undefined)));
    const address = server.address();
    const port = typeof address === "object" && address ? address.port : 0;
    const timer = setInterval(() => void loadGitHub(true).then(broadcast).catch(() => {}), POLL_MS);
    timer.unref();
    return { server, url: `http://127.0.0.1:${port}/`, clients, timer };
}

const [declaration] = manifest.canvases;
/** @type {Record<string, (ctx: any) => Promise<unknown>>} */
const actionHandlers = {
    refresh: async () => {
        const result = await snapshot(true);
        void broadcast();
        return result;
    },
};

const canvas = createCanvas({
    ...declaration,
    actions: declaration.actions.map((action) => ({ ...action, handler: actionHandlers[action.name] })),
    open: async (ctx) => {
        let entry = servers.get(ctx.instanceId);
        if (!entry) {
            entry = await startServer();
            servers.set(ctx.instanceId, entry);
        }
        const repo = await repository().catch(() => undefined);
        return { title: repo ? `Delivery · ${repo.owner}/${repo.name}` : "Delivery board", url: entry.url };
    },
    onClose: async (ctx) => {
        const entry = servers.get(ctx.instanceId);
        if (!entry) return;
        servers.delete(ctx.instanceId);
        clearInterval(entry.timer);
        for (const client of entry.clients) client.end();
        await new Promise((resolve) => entry.server.close(() => resolve(undefined)));
    },
});

/** @type {Record<string, (args: any, invocation: import("@microsoft/copilot-sdk").ToolInvocation) => Promise<unknown>>} */
const toolHandlers = {
    delivery_board_status: async () => snapshot(true),
    delivery_board_orchestrator: async ({ action, sessionId, name, force }, invocation) => {
        const target = sessionId || invocation.sessionId;
        const orchestrator = await updateLedger((ledger) => setOrchestrator(ledger, { action, sessionId: target, name, force }));
        return action === "claim"
            ? { orchestrator, message: `${name ?? target} is the main orchestrator. Route ready issues here for delivery, not issue design.` }
            : { orchestrator: null, message: "The orchestrator role is free; claim it when there's a ready issue to deliver." };
    },
    delivery_board_record: async ({ note, ...update }) => {
        const workstream = await updateLedger((ledger) => {
            if (update.title === undefined && Object.keys(update).length === 1 && note) {
                addEvent(ledger, note, update.id);
                return ledger.workstreams.find((item) => item.id === update.id);
            }
            return upsertWorkstream(ledger, update, note);
        });
        return { workstream };
    },
};

session = await joinSession({
    canvases: { definitions: [canvas] },
    tools: {
        definitions: manifest.tools.map((tool) => ({ ...tool, handler: toolHandlers[tool.name] })),
    },
});
