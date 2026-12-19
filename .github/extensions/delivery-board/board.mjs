import { execFile } from "node:child_process";
import { closeSync, mkdirSync, openSync, readFileSync, renameSync, statSync, unlinkSync, writeFileSync } from "node:fs";
import { homedir } from "node:os";
import { dirname, join } from "node:path";

const COPILOT_REVIEWER = /copilot/i;
const MAX_EVENTS = 200;
const SESSION_ID = /^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$/;
export const STATUSES = /** @type {const} */ (["queued", "active", "waiting", "blocked", "done"]);

/**
 * @typedef {typeof STATUSES[number]} WorkstreamStatus
 * @typedef {{ id: string, title: string, status: WorkstreamStatus, sessionId?: string, sessionName?: string, next?: string, prs?: number[], issues?: number[], updatedAt: string }} Workstream
 * @typedef {{ at: string, workstream?: string, note: string }} LedgerEvent
 * @typedef {{ sessionId: string, name?: string, claimedAt: string }} Orchestrator
 * @typedef {{ orchestrator?: Orchestrator, workstreams: Workstream[], events: LedgerEvent[] }} Ledger
 * @typedef {{ owner: string, name: string }} Repository
 * @typedef {{ number: number, title: string, url: string, branch: string, head: string, draft: boolean, author: string, updatedAt: string, mergeState: string, checks: "green" | "failing" | "pending", failingChecks: string[], copilotReviews: number, unresolvedThreads: number }} PullRequestFacts
 * @typedef {PullRequestFacts & { next: string, stage: number, closes: number[] }} PullRequestGate
 * @typedef {{ number: number, title: string, url: string, updatedAt: string, labels: string[], state?: "OPEN" | "CLOSED" }} Issue
 * @typedef {{ number: number, title: string, url: string, mergedAt: string, commit: string }} MergedPullRequest
 * @typedef {{ pullRequests: PullRequestGate[], merged: MergedPullRequest[], issues: Issue[], openIssueCount?: number, trackedIssues?: Issue[] }} GitHubState
 * @typedef {{ id: string, title?: string, status?: WorkstreamStatus, sessionId?: string, sessionName?: string, next?: string, prs?: number[], issues?: number[] }} WorkstreamUpdate
 */

/** @param {string | undefined} sessionId */
export function sessionUrl(sessionId) {
    return sessionId && SESSION_ID.test(sessionId) ? `ghapp://sessions/${sessionId}` : undefined;
}

/** @param {string | undefined} remote @returns {Repository | undefined} */
export function parseRepository(remote) {
    const match = /github\.com[:/]([^/\s]+)\/([^/\s]+?)(?:\.git)?\/?$/i.exec(remote?.trim() ?? "");
    return match ? { owner: match[1], name: match[2] } : undefined;
}

/** @param {Repository} repo @param {string} [home] */
export function ledgerPath(repo, home = process.env.COPILOT_HOME || join(homedir(), ".copilot")) {
    return join(home, "extensions", "delivery-board", "artifacts", `${repo.owner}__${repo.name}`, "ledger.json");
}

/** @param {string} path @returns {Ledger} */
export function readLedger(path) {
    let text;
    try {
        text = readFileSync(path, "utf8");
    } catch {
        return { workstreams: [], events: [] };
    }
    const data = JSON.parse(text);
    return {
        orchestrator: data.orchestrator?.sessionId ? data.orchestrator : undefined,
        workstreams: Array.isArray(data.workstreams) ? data.workstreams : [],
        events: Array.isArray(data.events) ? data.events : [],
    };
}

/** @param {string} path @param {Ledger} ledger */
export function writeLedger(path, ledger) {
    mkdirSync(dirname(path), { recursive: true });
    const temp = `${path}.${process.pid}.tmp`;
    writeFileSync(temp, `${JSON.stringify(ledger, null, 2)}\n`, "utf8");
    renameSync(temp, path);
}

/**
 * Runs fn while holding a cross-process lock file next to path, so concurrent sessions can't lose each other's updates.
 * A lock older than staleMs is treated as abandoned by a crashed process.
 * @template T
 * @param {string} path @param {() => T | Promise<T>} fn
 * @param {{ timeoutMs?: number, staleMs?: number }} [options]
 * @returns {Promise<T>}
 */
export async function withFileLock(path, fn, { timeoutMs = 10_000, staleMs = 30_000 } = {}) {
    const lock = `${path}.lock`;
    mkdirSync(dirname(path), { recursive: true });
    const deadline = Date.now() + timeoutMs;
    let fd;
    while (fd === undefined) {
        try {
            fd = openSync(lock, "wx");
        } catch (error) {
            if (/** @type {NodeJS.ErrnoException} */ (error).code !== "EEXIST") throw error;
            try {
                if (Date.now() - statSync(lock).mtimeMs > staleMs) unlinkSync(lock);
            } catch {
                // The holder released it between our checks; retry.
            }
            if (Date.now() > deadline) throw new Error(`Timed out waiting for the ledger lock at ${lock}.`);
            await new Promise((resolve) => setTimeout(resolve, 25));
        }
    }
    try {
        writeFileSync(fd, String(process.pid));
        return await fn();
    } finally {
        closeSync(fd);
        try { unlinkSync(lock); } catch { /* already removed */ }
    }
}

/**
 * Reads, mutates and writes the ledger under the cross-process lock.
 * @template T
 * @param {string} path @param {(ledger: Ledger) => T} mutate
 */
export function updateLedgerFile(path, mutate) {
    return withFileLock(path, () => {
        const ledger = readLedger(path);
        const result = mutate(ledger);
        writeLedger(path, ledger);
        return result;
    });
}

/**
 * Upserts a workstream. Fields left undefined keep their saved values.
 * @param {Ledger} ledger @param {WorkstreamUpdate} update @param {string} [note] @param {Date} [now]
 */
export function upsertWorkstream(ledger, update, note, now = new Date()) {
    const at = now.toISOString();
    const existing = ledger.workstreams.find((item) => item.id === update.id);
    if (!existing && !update.title) throw new Error(`Workstream "${update.id}" doesn't exist yet; include a title to create it.`);
    if (!existing && !update.issues?.length) {
        throw new Error(`Workstream "${update.id}" needs a tracking issue that's ready to build. Do any issue design in a separate session, then pass its number in issues.`);
    }
    if (update.sessionId !== undefined && update.sessionId !== "" && !SESSION_ID.test(update.sessionId)) {
        throw new Error(`"${update.sessionId}" isn't a valid session ID.`);
    }
    /** @type {Workstream} */
    const merged = { ...(existing ?? { id: update.id, title: update.id, status: "queued" }), updatedAt: at };
    for (const key of /** @type {const} */ (["title", "status", "sessionId", "sessionName", "next", "prs", "issues"])) {
        if (update[key] !== undefined) /** @type {any} */ (merged)[key] = update[key];
    }
    ledger.workstreams = existing
        ? ledger.workstreams.map((item) => item.id === update.id ? merged : item)
        : [...ledger.workstreams, merged];
    if (note) addEvent(ledger, note, update.id, now);
    return merged;
}

/** @param {Ledger} ledger @param {string} note @param {string} [workstream] @param {Date} [now] */
export function addEvent(ledger, note, workstream, now = new Date()) {
    ledger.events = [...ledger.events, { at: now.toISOString(), workstream, note }].slice(-MAX_EVENTS);
}

/**
 * Claims or releases the repository's main orchestrator role.
 * A different session can take over only with force, after confirming the current one is archived.
 * @param {Ledger} ledger
 * @param {{ action: "claim" | "release", sessionId: string, name?: string, force?: boolean }} request
 * @param {Date} [now]
 */
export function setOrchestrator(ledger, { action, sessionId, name, force = false }, now = new Date()) {
    const current = ledger.orchestrator;
    const other = current && current.sessionId !== sessionId;
    if (other && !force) {
        throw new Error(action === "release"
            ? `Session ${current.sessionId} is the orchestrator; only it can release the role unless force is set.`
            : `Session ${current.sessionId}${current.name ? ` (${current.name})` : ""} is already the orchestrator. Route ready tracking issues to it, or set force after confirming it is archived.`);
    }
    if (action === "release") {
        ledger.orchestrator = undefined;
        addEvent(ledger, `Orchestrator ${current?.name ?? sessionId} released the role.`, undefined, now);
        return undefined;
    }
    ledger.orchestrator = {
        sessionId,
        name: name ?? (other ? undefined : current?.name),
        claimedAt: current && !other ? current.claimedAt : now.toISOString(),
    };
    if (!current || other) {
        addEvent(ledger, other
            ? `${name ?? sessionId} took over orchestration from ${current.name ?? current.sessionId}.`
            : `${name ?? sessionId} became the orchestrator.`, undefined, now);
    }
    return ledger.orchestrator;
}

/** @param {any} rollup */
function checkState(rollup) {
    const contexts = rollup?.contexts?.nodes ?? [];
    const failing = contexts
        .filter((/** @type {any} */ item) => ["FAILURE", "ERROR", "TIMED_OUT", "CANCELLED", "ACTION_REQUIRED", "STARTUP_FAILURE"].includes(item?.conclusion ?? item?.state))
        .map((/** @type {any} */ item) => String(item.name ?? item.context));
    const state = rollup?.state;
    /** @type {"green" | "failing" | "pending"} */
    const checks = failing.length || state === "FAILURE" || state === "ERROR" ? "failing" : state === "SUCCESS" || !rollup ? "green" : "pending";
    return { checks, failing };
}

/**
 * The delivery pipeline stage (0 Open, 1 Reviewed, 2 Fixed, 3 Green, 4 Ready) and the next step.
 * @param {PullRequestFacts} pr
 */
export function assessPullRequest(pr) {
    const reviewed = pr.copilotReviews > 0;
    const fixed = reviewed && pr.unresolvedThreads === 0;
    const green = fixed && pr.checks === "green";
    const mergeable = !pr.draft && ["CLEAN", "HAS_HOOKS", "UNSTABLE"].includes(pr.mergeState);
    const stage = green && mergeable ? 4 : green ? 3 : fixed ? 2 : reviewed ? 1 : 0;
    let next;
    if (pr.checks === "failing") next = `Fix failing checks${pr.failingChecks.length ? `: ${pr.failingChecks.join(", ")}` : ""}`;
    else if (pr.mergeState === "DIRTY") next = "Resolve merge conflicts with main";
    else if (pr.draft) next = "Draft";
    else if (!reviewed) next = "Waiting for the Copilot review";
    else if (pr.unresolvedThreads > 0) next = `Fix and resolve ${pr.unresolvedThreads} review thread${pr.unresolvedThreads === 1 ? "" : "s"}`;
    else if (pr.mergeState === "BEHIND") next = "Merge main into the branch";
    else if (pr.checks === "pending") next = "Waiting for checks";
    else if (mergeable) next = "Ready to squash-merge";
    else next = `Waiting for GitHub (${pr.mergeState.toLowerCase() || "unknown"})`;
    return { stage, next };
}

/** @param {any} node @returns {PullRequestGate} */
export function toGate(node) {
    const { checks, failing } = checkState(node.commits?.nodes?.[0]?.commit?.statusCheckRollup);
    /** @type {PullRequestFacts} */
    const facts = {
        number: node.number,
        title: node.title,
        url: node.url,
        branch: node.headRefName,
        head: node.headRefOid,
        draft: Boolean(node.isDraft),
        author: node.author?.login ?? "",
        updatedAt: node.updatedAt,
        mergeState: node.mergeStateStatus ?? "UNKNOWN",
        checks,
        failingChecks: failing,
        copilotReviews: (node.reviews?.nodes ?? []).filter((/** @type {any} */ review) => COPILOT_REVIEWER.test(review?.author?.login ?? "")).length,
        unresolvedThreads: (node.reviewThreads?.nodes ?? []).filter((/** @type {any} */ thread) => !thread.isResolved).length,
    };
    return { ...facts, ...assessPullRequest(facts), closes: (node.closingIssuesReferences?.nodes ?? []).map((/** @type {any} */ issue) => Number(issue.number)) };
}

/** @param {PullRequestGate} pr */
function hasBrokenGate(pr) {
    return pr.checks === "failing" || pr.mergeState === "DIRTY";
}

export const BOARD_QUERY = `query($owner: String!, $name: String!) {
  repository(owner: $owner, name: $name) {
    open: pullRequests(states: OPEN, first: 50, orderBy: {field: UPDATED_AT, direction: DESC}) {
      nodes {
        number title url headRefName headRefOid isDraft mergeStateStatus updatedAt
        author { login }
        closingIssuesReferences(first: 10) { nodes { number } }
        reviews(first: 30) { nodes { author { login } } }
        reviewThreads(first: 100) { nodes { isResolved } }
        commits(last: 1) { nodes { commit { statusCheckRollup { state contexts(first: 50) {
          nodes { ... on CheckRun { name conclusion } ... on StatusContext { context state } }
        } } } } }
      }
    }
    merged: pullRequests(states: MERGED, first: 15, orderBy: {field: UPDATED_AT, direction: DESC}) {
      nodes { number title url mergedAt mergeCommit { oid } }
    }
    issues(states: OPEN, first: 100, orderBy: {field: UPDATED_AT, direction: DESC}) {
      totalCount
      nodes { number title url updatedAt labels(first: 10) { nodes { name } } }
    }
  }
}`;

/**
 * @param {string} file @param {string[]} args @param {{ cwd?: string, timeoutMs?: number }} [options]
 * @returns {Promise<string>}
 */
export function run(file, args, { cwd, timeoutMs = 60_000 } = {}) {
    return new Promise((resolve, reject) => {
        execFile(file, args, { cwd, timeout: timeoutMs, maxBuffer: 16 * 1024 * 1024, windowsHide: true }, (error, stdout, stderr) => {
            if (error) reject(new Error(`${file} ${args[0]} failed: ${(stderr || error.message).trim()}`));
            else resolve(stdout);
        });
    });
}

/** @param {string} cwd @param {typeof run} [exec] */
export async function resolveRepository(cwd, exec = run) {
    const repo = parseRepository(await exec("git", ["remote", "get-url", "origin"], { cwd }).catch(() => ""));
    if (!repo) throw new Error(`Couldn't find a GitHub origin remote in ${cwd}.`);
    return repo;
}

/** @param {any} issue @returns {Issue} */
function toIssue(issue) {
    return {
        number: Number(issue.number), title: String(issue.title), url: String(issue.url), updatedAt: String(issue.updatedAt),
        labels: (issue.labels?.nodes ?? []).map((/** @type {any} */ label) => String(label.name)),
        ...(issue.state ? { state: issue.state === "OPEN" ? "OPEN" : "CLOSED" } : {}),
    };
}

/** @param {number[]} numbers */
export function trackedIssuesQuery(numbers) {
    const fields = (/** @type {number} */ n) => `i${n}: issue(number: ${n}) { number title url state updatedAt labels(first: 10) { nodes { name } } }`;
    return `query($owner: String!, $name: String!) { repository(owner: $owner, name: $name) { ${numbers.map(fields).join(" ")} } }`;
}

/**
 * The open-issue page is capped, so tracked issues outside it are looked up by number; absence from the page never implies closure.
 * @param {Repository} repo @param {{ cwd?: string, exec?: typeof run, gh?: string, tracked?: number[] }} [options] @returns {Promise<GitHubState>}
 */
export async function fetchGitHub(repo, { cwd, exec = run, gh = process.env.DELIVERY_BOARD_GH || "gh", tracked = [] } = {}) {
    /** @param {string} query */
    const graphql = async (query) => {
        const output = await exec(gh, ["api", "graphql", "-f", `query=${query}`, "-F", `owner=${repo.owner}`, "-F", `name=${repo.name}`], { cwd });
        const data = JSON.parse(output).data?.repository;
        if (!data) throw new Error(`GitHub returned no data for ${repo.owner}/${repo.name}.`);
        return data;
    };
    const data = await graphql(BOARD_QUERY);
    const issues = (data.issues?.nodes ?? []).map(toIssue);
    const missing = [...new Set(tracked)].filter((n) => Number.isInteger(n) && n > 0 && !issues.some((/** @type {Issue} */ issue) => issue.number === n));
    /** @type {Issue[]} */
    const trackedIssues = [];
    for (let i = 0; i < missing.length; i += 50) {
        const page = await graphql(trackedIssuesQuery(missing.slice(i, i + 50)));
        for (const node of Object.values(page)) if (node) trackedIssues.push(toIssue(node));
    }
    return {
        pullRequests: /** @type {PullRequestGate[]} */ ((data.open?.nodes ?? []).map(toGate)),
        merged: (data.merged?.nodes ?? []).filter((/** @type {any} */ pr) => pr.mergedAt).map((/** @type {any} */ pr) => ({
            number: Number(pr.number), title: String(pr.title), url: String(pr.url), mergedAt: String(pr.mergedAt), commit: String(pr.mergeCommit?.oid ?? "").slice(0, 7),
        })),
        issues,
        openIssueCount: typeof data.issues?.totalCount === "number" ? data.issues.totalCount : issues.length,
        trackedIssues,
    };
}

/**
 * Builds the read model shared by the canvas and the status tool.
 * @param {Repository} repo @param {Ledger} ledger
 * @param {GitHubState | undefined} github @param {string} [githubError] @param {Date} [now]
 */
export function buildSnapshot(repo, ledger, github, githubError, now = new Date()) {
    const pullRequests = github?.pullRequests ?? [];
    const merged = github?.merged ?? [];
    const lookedUp = github?.trackedIssues ?? [];
    const issues = [...(github?.issues ?? []), ...lookedUp.filter((issue) => issue.state === "OPEN")];
    const base = `https://github.com/${repo.owner}/${repo.name}`;
    /** @type {Map<number, Workstream>} */
    const prOwner = new Map();
    /** @type {Map<number, Workstream>} */
    const issueOwner = new Map();
    for (const item of ledger.workstreams) {
        for (const number of item.prs ?? []) prOwner.set(number, item);
        for (const number of item.issues ?? []) if (item.status !== "done" || !issueOwner.has(number)) issueOwner.set(number, item);
    }
    const openPrs = pullRequests.map((pr) => {
        const owner = prOwner.get(pr.number) ?? pr.closes.map((issue) => issueOwner.get(issue)).find(Boolean);
        return { ...pr, workstream: owner?.id, sessionUrl: sessionUrl(owner?.sessionId) };
    });
    const workstreams = ledger.workstreams.map((item) => ({
        ...item,
        sessionUrl: sessionUrl(item.sessionId),
        trackingIssues: (item.issues ?? []).map((number) => {
            const open = issues.find((issue) => issue.number === number);
            const found = open ?? lookedUp.find((issue) => issue.number === number);
            return { number, title: found?.title ?? "", url: found?.url ?? `${base}/issues/${number}`, state: open ? "open" : found?.state === "CLOSED" ? "closed" : "unknown" };
        }),
        pullRequests: [...new Set([
            ...(item.prs ?? []),
            ...pullRequests.filter((pr) => pr.closes.some((number) => item.issues?.includes(number))).map((pr) => pr.number),
        ])].map((number) => {
            const open = pullRequests.find((pr) => pr.number === number);
            if (open) return { number, title: open.title, url: open.url, state: "open", stage: open.stage, next: open.next };
            const done = merged.find((pr) => pr.number === number);
            return done
                ? { number, title: done.title, url: done.url, state: "merged", stage: 5, next: `Merged ${done.commit}` }
                : { number, title: "", url: `${base}/pull/${number}`, state: "unknown", stage: 0, next: "" };
        }),
    }));
    const active = workstreams.filter((item) => item.status !== "done");
    const trackedIssues = issues.map((issue) => {
        const owner = issueOwner.get(issue.number);
        const prs = openPrs.filter((pr) => pr.closes.includes(issue.number) || (owner?.prs ?? []).includes(pr.number));
        return {
            ...issue,
            workstream: owner && owner.status !== "done" ? { id: owner.id, title: owner.title, status: owner.status, next: owner.next, sessionUrl: sessionUrl(owner.sessionId), sessionName: owner.sessionName } : null,
            pullRequests: prs.map((pr) => ({ number: pr.number, url: pr.url, stage: pr.stage, next: pr.next })),
        };
    });
    const inFlight = trackedIssues.filter((issue) => issue.workstream || issue.pullRequests.length);
    const untracked = (/** @type {typeof openPrs[number]} */ pr) => !pr.workstream && !pr.closes.length && !pr.draft;
    const attention = [
        ...openPrs.filter(hasBrokenGate).map((pr) => ({
            kind: "pr", title: `#${pr.number} ${pr.title}`, url: pr.url, reason: untracked(pr) ? `${pr.next} · no tracking issue` : pr.next, sessionUrl: pr.sessionUrl,
        })),
        ...active.filter((item) => item.status === "blocked").map((item) => ({
            kind: "workstream", title: item.title, url: item.trackingIssues[0]?.url, reason: item.next ?? "Blocked", sessionUrl: item.sessionUrl,
        })),
        ...active.filter((item) => !item.trackingIssues.length).map((item) => ({
            kind: "untracked", title: item.title, url: undefined, reason: "No tracking issue; find or create one and record it", sessionUrl: item.sessionUrl,
        })),
        ...openPrs.filter((pr) => untracked(pr) && !hasBrokenGate(pr)).map((pr) => ({
            kind: "unowned", title: `#${pr.number} ${pr.title}`, url: pr.url, reason: `No tracking issue or workstream (${pr.author})`, sessionUrl: undefined,
        })),
    ];
    return {
        repository: `${repo.owner}/${repo.name}`,
        refreshedAt: now.toISOString(),
        orchestrator: ledger.orchestrator ? { ...ledger.orchestrator, sessionUrl: sessionUrl(ledger.orchestrator.sessionId) } : null,
        counts: {
            active: active.filter((item) => item.status === "active").length,
            waiting: active.filter((item) => item.status === "waiting" || item.status === "queued").length,
            blocked: active.filter((item) => item.status === "blocked").length,
            openPullRequests: pullRequests.length,
            readyToMerge: pullRequests.filter((pr) => pr.stage === 4).length,
            issuesInFlight: inFlight.length,
            openIssues: Math.max(github?.openIssueCount ?? 0, (github?.issues ?? []).length),
        },
        issuesTruncated: (github?.openIssueCount ?? 0) > (github?.issues ?? []).length,
        attention,
        workstreams: active,
        completed: workstreams.filter((item) => item.status === "done").slice(-20).reverse(),
        pullRequests: openPrs,
        merged,
        issuesInFlight: inFlight,
        backlog: trackedIssues.filter((issue) => !inFlight.includes(issue)),
        events: ledger.events.slice(-40).reverse(),
        githubError: githubError ?? null,
    };
}

/**
 * @typedef {ReturnType<typeof buildSnapshot>} Snapshot
 * @typedef {{ kind: "workstream", item: Snapshot["workstreams"][number] } | { kind: "issue", item: Snapshot["backlog"][number] }} KanbanCard
 */

/** @param {Snapshot} snapshot */
export function buildKanban(snapshot) {
    /** @type {Record<"backlog" | "ready" | "inProgress" | "inReview" | "readyToMerge" | "blocked" | "done", KanbanCard[]>} */
    const columns = { backlog: [], ready: [], inProgress: [], inReview: [], readyToMerge: [], blocked: [], done: [] };
    const openPrs = new Map(snapshot.pullRequests.map((pr) => [pr.number, pr]));

    /** @param {{ number: number }[]} links @param {WorkstreamStatus} [status] */
    function stage(links, status) {
        if (status === "blocked" || status === "waiting") return "blocked";
        const prs = links.map((link) => openPrs.get(link.number)).filter((pr) => pr !== undefined);
        if (prs.some(hasBrokenGate)) return "blocked";
        if (!prs.length) return status === "queued" ? "ready" : "inProgress";
        if (prs.some((pr) => pr.draft)) return "inProgress";
        return prs.every((pr) => pr.stage === 4) ? "readyToMerge" : "inReview";
    }

    for (const item of snapshot.backlog) columns.backlog.push({ kind: "issue", item });
    for (const item of snapshot.issuesInFlight) {
        if (!item.workstream) columns[stage(item.pullRequests)].push({ kind: "issue", item });
    }
    for (const item of snapshot.workstreams) columns[stage(item.pullRequests, item.status)].push({ kind: "workstream", item });
    for (const item of snapshot.completed) columns.done.push({ kind: "workstream", item });
    return columns;
}