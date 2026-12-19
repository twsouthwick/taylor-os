import assert from "node:assert/strict";
import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import {
    assessPullRequest, buildKanban, buildSnapshot, fetchGitHub, parseRepository, readLedger, sessionUrl, setOrchestrator, toGate, updateLedgerFile, upsertWorkstream, withFileLock, writeLedger,
} from "./board.mjs";

const repo = { owner: "octo", name: "app" };
const now = new Date("2026-01-02T03:04:05Z");
/** @returns {import("./board.mjs").Ledger} */
const empty = () => ({ workstreams: [], events: [] });

/** @param {Partial<import("./board.mjs").PullRequestFacts>} overrides */
function facts(overrides = {}) {
    return {
        number: 1, title: "t", url: "u", branch: "b", head: "h", draft: false, author: "a", updatedAt: "",
        mergeState: "CLEAN", checks: /** @type {const} */ ("green"), failingChecks: [], copilotReviews: 1, unresolvedThreads: 0, ...overrides,
    };
}

/** @param {Partial<import("./board.mjs").PullRequestFacts>} overrides @param {number[]} [closes] */
function gate(overrides, closes = []) {
    const pr = facts(overrides);
    return { ...pr, ...assessPullRequest(pr), closes };
}

/** @param {number} number */
const issue = (number) => ({ number, title: `I${number}`, url: `u${number}`, updatedAt: "", labels: [] });

test("parseRepository handles HTTPS and SSH remotes", () => {
    assert.deepEqual(parseRepository("https://github.com/octo/app.git\n"), repo);
    assert.deepEqual(parseRepository("git@github.com:octo/app.git"), repo);
    assert.equal(parseRepository("https://example.com/octo/app"), undefined);
});

test("sessionUrl links valid session IDs only", () => {
    assert.equal(sessionUrl("8aaa46e7-4584"), "ghapp://sessions/8aaa46e7-4584");
    assert.equal(sessionUrl("../evil"), undefined);
    assert.equal(sessionUrl(undefined), undefined);
});

test("orchestrator claim is exclusive until released or forced", () => {
    const ledger = empty();
    setOrchestrator(ledger, { action: "claim", sessionId: "s1", name: "First" }, now);
    assert.throws(() => setOrchestrator(ledger, { action: "claim", sessionId: "s2" }), /s1 \(First\) is already the orchestrator/);
    assert.throws(() => setOrchestrator(ledger, { action: "release", sessionId: "s2" }), /only it can release/);

    setOrchestrator(ledger, { action: "claim", sessionId: "s1" }, new Date("2026-02-01Z"));
    assert.deepEqual(ledger.orchestrator, { sessionId: "s1", name: "First", claimedAt: now.toISOString() });

    setOrchestrator(ledger, { action: "claim", sessionId: "s2", name: "Second", force: true }, now);
    assert.equal(ledger.orchestrator?.sessionId, "s2");
    assert.match(ledger.events.at(-1)?.note ?? "", /Second took over orchestration from First/);

    setOrchestrator(ledger, { action: "release", sessionId: "s2" }, now);
    assert.equal(ledger.orchestrator, undefined);
});

test("upsertWorkstream creates, merges partial updates and validates", () => {
    const ledger = empty();
    assert.throws(() => upsertWorkstream(ledger, { id: "x" }), /include a title/);
    assert.throws(() => upsertWorkstream(ledger, { id: "x", title: "X" }), /needs a tracking issue/);
    assert.throws(() => upsertWorkstream(ledger, { id: "x", title: "X", issues: [1], sessionId: "bad id" }), /valid session ID/);

    upsertWorkstream(ledger, { id: "x", title: "X", issues: [1], sessionId: "s1", prs: [5] }, "Started", now);
    const updated = upsertWorkstream(ledger, { id: "x", status: "blocked", next: "Needs a decision" }, undefined, now);
    assert.deepEqual(updated, { id: "x", title: "X", status: "blocked", issues: [1], sessionId: "s1", prs: [5], next: "Needs a decision", updatedAt: now.toISOString() });
    assert.equal(ledger.workstreams.length, 1);
    assert.deepEqual(ledger.events, [{ at: now.toISOString(), workstream: "x", note: "Started" }]);
});

test("ledger round-trips through disk and tolerates a missing file", () => {
    const dir = mkdtempSync(join(tmpdir(), "delivery-board-"));
    try {
        const path = join(dir, "nested", "ledger.json");
        assert.deepEqual(readLedger(path), empty());
        const ledger = empty();
        upsertWorkstream(ledger, { id: "x", title: "X", issues: [1] }, undefined, now);
        writeLedger(path, ledger);
        assert.deepEqual(readLedger(path).workstreams, ledger.workstreams);
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
});

test("assessPullRequest orders the delivery gates", () => {
    assert.deepEqual(assessPullRequest(facts({ copilotReviews: 0, checks: "pending" })), { stage: 0, next: "Waiting for the Copilot review" });
    assert.deepEqual(assessPullRequest(facts({ unresolvedThreads: 2 })), { stage: 1, next: "Fix and resolve 2 review threads" });
    assert.deepEqual(assessPullRequest(facts({ checks: "failing", failingChecks: ["build"] })), { stage: 2, next: "Fix failing checks: build" });
    assert.equal(assessPullRequest(facts({ mergeState: "DIRTY", copilotReviews: 0 })).next, "Resolve merge conflicts with main");
    assert.deepEqual(assessPullRequest(facts({ mergeState: "BEHIND" })), { stage: 3, next: "Merge main into the branch" });
    assert.deepEqual(assessPullRequest(facts()), { stage: 4, next: "Ready to squash-merge" });
});

test("toGate counts Copilot reviews, open threads and failing checks", () => {
    const gate = toGate({
        number: 7, title: "T", url: "u", headRefName: "b", headRefOid: "abc", isDraft: false, mergeStateStatus: "BLOCKED", updatedAt: "",
        author: { login: "me" },
        closingIssuesReferences: { nodes: [{ number: 4 }] },
        reviews: { nodes: [{ author: { login: "copilot-pull-request-reviewer" } }, { author: { login: "human" } }] },
        reviewThreads: { nodes: [{ isResolved: true }, { isResolved: false }] },
        commits: { nodes: [{ commit: { statusCheckRollup: { state: "FAILURE", contexts: { nodes: [{ name: "build", conclusion: "FAILURE" }, { name: "lint", conclusion: "SUCCESS" }] } } } }] },
    });
    assert.equal(gate.copilotReviews, 1);
    assert.equal(gate.unresolvedThreads, 1);
    assert.equal(gate.checks, "failing");
    assert.deepEqual(gate.failingChecks, ["build"]);
    assert.equal(gate.next, "Fix failing checks: build");
    assert.deepEqual(gate.closes, [4]);
});

test("fetchGitHub shapes the result and looks up tracked issues outside the open-issue page", async () => {
    /** @type {string[][]} */
    const calls = [];
    const data = await fetchGitHub(repo, {
        gh: "gh",
        tracked: [9, 500, 501],
        exec: async (_file, args) => {
            calls.push(args);
            if (calls.length === 2) {
                return JSON.stringify({ data: { repository: {
                    i500: { number: 500, title: "Old", url: "u500", state: "OPEN", updatedAt: "x", labels: { nodes: [] } },
                    i501: { number: 501, title: "Gone", url: "u501", state: "CLOSED", updatedAt: "x", labels: { nodes: [] } },
                } } });
            }
            return JSON.stringify({ data: { repository: {
                open: { nodes: [] },
                merged: { nodes: [{ number: 3, title: "M", url: "u3", mergedAt: "2026-01-01T00:00:00Z", mergeCommit: { oid: "abcdef1234" } }] },
                issues: { totalCount: 150, nodes: [{ number: 9, title: "I", url: "u9", updatedAt: "x", labels: { nodes: [{ name: "epic" }] } }] },
            } } });
        },
    });
    assert.ok(calls[0].includes("owner=octo") && calls[0].includes("name=app"));
    assert.match(calls[1].join(" "), /i500: issue\(number: 500\).*i501: issue\(number: 501\)/);
    assert.ok(!calls[1].join(" ").includes("number: 9)"));
    assert.deepEqual(data.merged[0], { number: 3, title: "M", url: "u3", mergedAt: "2026-01-01T00:00:00Z", commit: "abcdef1" });
    assert.deepEqual(data.issues[0].labels, ["epic"]);
    assert.equal(data.openIssueCount, 150);
    assert.deepEqual(data.trackedIssues?.map((i) => [i.number, i.state]), [[500, "OPEN"], [501, "CLOSED"]]);
});

test("updateLedgerFile serializes concurrent writers through the lock", async () => {
    const dir = mkdtempSync(join(tmpdir(), "delivery-board-"));
    try {
        const path = join(dir, "ledger.json");
        const slowWriter = (/** @type {number} */ n) => withFileLock(path, async () => {
            const ledger = readLedger(path);
            await new Promise((resolve) => setTimeout(resolve, 5));
            upsertWorkstream(ledger, { id: `w${n}`, title: `W${n}`, issues: [n] }, undefined, now);
            writeLedger(path, ledger);
        });
        await Promise.all([1, 2, 3, 4, 5].map(slowWriter));
        await updateLedgerFile(path, (ledger) => setOrchestrator(ledger, { action: "claim", sessionId: "s1" }, now));
        const saved = readLedger(path);
        assert.deepEqual(saved.workstreams.map((w) => w.id).sort(), ["w1", "w2", "w3", "w4", "w5"]);
        assert.equal(saved.orchestrator?.sessionId, "s1");
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
});

test("buildSnapshot puts issues first and links them to workstreams, sessions and PRs", () => {
    const ledger = empty();
    setOrchestrator(ledger, { action: "claim", sessionId: "boss", name: "Issue delivery" }, now);
    upsertWorkstream(ledger, { id: "a", title: "A", status: "active", sessionId: "s1", issues: [10], prs: [1, 3] }, undefined, now);
    upsertWorkstream(ledger, { id: "b", title: "B", status: "blocked", next: "Waiting on the user", sessionId: "s2", issues: [11, 99, 200, 300] }, undefined, now);
    const github = {
        pullRequests: [gate({ number: 1, checks: "failing", failingChecks: ["build"] }, [10]), gate({ number: 2 }, [11]), gate({ number: 4 })],
        merged: [{ number: 3, title: "Done", url: "u3", mergedAt: "", commit: "abc1234" }],
        issues: [issue(10), issue(11), issue(12)],
        openIssueCount: 120,
        trackedIssues: [{ ...issue(99), state: /** @type {const} */ ("CLOSED") }, { ...issue(200), state: /** @type {const} */ ("OPEN") }],
    };
    const snap = buildSnapshot(repo, ledger, github, undefined, now);

    assert.equal(snap.orchestrator?.sessionUrl, "ghapp://sessions/boss");
    assert.deepEqual(snap.counts, { active: 1, waiting: 0, blocked: 1, openPullRequests: 3, readyToMerge: 2, issuesInFlight: 3, openIssues: 120 });
    assert.equal(snap.issuesTruncated, true);
    assert.deepEqual(snap.issuesInFlight.map((i) => [i.number, i.workstream?.sessionUrl, i.pullRequests.map((pr) => pr.number)]), [
        [10, "ghapp://sessions/s1", [1]], [11, "ghapp://sessions/s2", [2]], [200, "ghapp://sessions/s2", []],
    ]);
    assert.deepEqual(snap.backlog.map((i) => i.number), [12]);
    const b = snap.workstreams.find((item) => item.id === "b");
    assert.deepEqual(b?.trackingIssues.map((i) => [i.number, i.state]), [[11, "open"], [99, "closed"], [200, "open"], [300, "unknown"]]);
    assert.deepEqual(b?.pullRequests.map((pr) => pr.number), [2]);
    const a = snap.workstreams.find((item) => item.id === "a");
    assert.deepEqual(a?.pullRequests.map((pr) => [pr.number, pr.state, pr.stage]), [[1, "open", 2], [3, "merged", 5]]);
    assert.equal(snap.pullRequests.find((pr) => pr.number === 2)?.sessionUrl, "ghapp://sessions/s2");
    assert.deepEqual(snap.attention.map((item) => [item.kind, item.title]), [
        ["pr", "#1 t"], ["workstream", "B"], ["unowned", "#4 t"],
    ]);
});

test("kanban places each workstream once and keeps unqueued issues in Backlog", () => {
    const ledger = empty();
    upsertWorkstream(ledger, { id: "queued", title: "Queued", issues: [10] }, undefined, now);
    upsertWorkstream(ledger, { id: "active", title: "Active", status: "active", issues: [11], prs: [1] }, undefined, now);
    upsertWorkstream(ledger, { id: "waiting", title: "Waiting", status: "waiting", issues: [12] }, undefined, now);
    upsertWorkstream(ledger, { id: "blocked", title: "Blocked", status: "blocked", issues: [13] }, undefined, now);
    upsertWorkstream(ledger, { id: "done", title: "Done", status: "done", issues: [14] }, undefined, now);
    const snapshot = buildSnapshot(repo, ledger, {
        issues: [10, 11, 12, 13, 15].map(issue),
        pullRequests: [gate({ number: 2 }, [12])],
        merged: [{ number: 1, title: "Partially delivered", url: "u1", mergedAt: "", commit: "abc1234" }],
    });
    const cards = buildKanban(snapshot);

    assert.deepEqual(Object.fromEntries(Object.entries(cards).map(([column, entries]) => [
        column, entries.map((entry) => entry.kind === "issue" ? entry.item.number : entry.item.id),
    ])), {
        backlog: [15],
        ready: ["queued"],
        inProgress: ["active"],
        inReview: [],
        readyToMerge: [],
        blocked: ["waiting", "blocked"],
        done: ["done"],
    });
});

test("kanban uses the least advanced live PR and leaves draft PRs in progress", () => {
    const ledger = empty();
    upsertWorkstream(ledger, { id: "review", title: "Under review", status: "active", issues: [10], prs: [1, 2], next: "Address review", sessionId: "s1" }, undefined, now);
    const snapshot = buildSnapshot(repo, ledger, {
        issues: [10, 11, 12, 13].map(issue),
        pullRequests: [
            gate({ number: 1 }),
            gate({ number: 2, copilotReviews: 0 }),
            gate({ number: 3, draft: true }, [11]),
            gate({ number: 4 }, [12]),
            gate({ number: 5, mergeState: "DIRTY" }, [13]),
        ],
        merged: [],
    });
    const cards = buildKanban(snapshot);

    assert.deepEqual(cards.inReview, [{ kind: "workstream", item: snapshot.workstreams[0] }]);
    assert.deepEqual(cards.inProgress, [{ kind: "issue", item: snapshot.issuesInFlight[1] }]);
    assert.deepEqual(cards.readyToMerge, [{ kind: "issue", item: snapshot.issuesInFlight[2] }]);
    assert.deepEqual(cards.blocked, [{ kind: "issue", item: snapshot.issuesInFlight[3] }]);
    assert.equal(snapshot.counts.readyToMerge, 2);
});

test("kanban shows a PR on every workstream whose tracking issues it closes", () => {
    const ledger = empty();
    upsertWorkstream(ledger, { id: "a", title: "A", status: "active", issues: [10], prs: [1] }, undefined, now);
    upsertWorkstream(ledger, { id: "b", title: "B", status: "active", issues: [11] }, undefined, now);
    const snapshot = buildSnapshot(repo, ledger, {
        issues: [10, 11].map(issue),
        pullRequests: [gate({ number: 1 }, [10, 11])],
        merged: [],
    });
    const cards = buildKanban(snapshot);

    assert.deepEqual(cards.readyToMerge.map(({ item }) => item.pullRequests.map((pr) => pr.number)), [[1], [1]]);
    assert.deepEqual(cards.inProgress, []);
});