import assert from "node:assert/strict";
import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import {
    assessPullRequest, buildSnapshot, fetchGitHub, parseRepository, readLedger, sessionUrl, setOrchestrator, toGate, upsertWorkstream, writeLedger,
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

test("fetchGitHub passes the repository to gh and shapes the result", async () => {
    /** @type {string[]} */
    let seen = [];
    const data = await fetchGitHub(repo, {
        gh: "gh",
        exec: async (_file, args) => {
            seen = args;
            return JSON.stringify({ data: { repository: {
                open: { nodes: [] },
                merged: { nodes: [{ number: 3, title: "M", url: "u3", mergedAt: "2026-01-01T00:00:00Z", mergeCommit: { oid: "abcdef1234" } }] },
                issues: { nodes: [{ number: 9, title: "I", url: "u9", updatedAt: "x", labels: { nodes: [{ name: "epic" }] } }] },
            } } });
        },
    });
    assert.ok(seen.includes("owner=octo") && seen.includes("name=app"));
    assert.deepEqual(data.merged[0], { number: 3, title: "M", url: "u3", mergedAt: "2026-01-01T00:00:00Z", commit: "abcdef1" });
    assert.deepEqual(data.issues[0].labels, ["epic"]);
});

test("buildSnapshot puts issues first and links them to workstreams, sessions and PRs", () => {
    const ledger = empty();
    setOrchestrator(ledger, { action: "claim", sessionId: "boss", name: "Issue delivery" }, now);
    upsertWorkstream(ledger, { id: "a", title: "A", status: "active", sessionId: "s1", issues: [10], prs: [1, 3] }, undefined, now);
    upsertWorkstream(ledger, { id: "b", title: "B", status: "blocked", next: "Waiting on the user", sessionId: "s2", issues: [11, 99] }, undefined, now);
    /** @param {Partial<import("./board.mjs").PullRequestFacts>} f @param {number[]} closes */
    const gate = (f, closes = []) => ({ ...facts(f), ...assessPullRequest(facts(f)), closes });
    const issue = (/** @type {number} */ number) => ({ number, title: `I${number}`, url: `u${number}`, updatedAt: "", labels: [] });
    const github = {
        pullRequests: [gate({ number: 1, checks: "failing", failingChecks: ["build"] }), gate({ number: 2 }, [11]), gate({ number: 4 })],
        merged: [{ number: 3, title: "Done", url: "u3", mergedAt: "", commit: "abc1234" }],
        issues: [issue(10), issue(11), issue(12)],
    };
    const snap = buildSnapshot(repo, ledger, github, undefined, now);

    assert.equal(snap.orchestrator?.sessionUrl, "ghapp://sessions/boss");
    assert.deepEqual(snap.counts, { active: 1, waiting: 0, blocked: 1, openPullRequests: 3, readyToMerge: 2, issuesInFlight: 2, openIssues: 3 });
    assert.deepEqual(snap.issuesInFlight.map((i) => [i.number, i.workstream?.sessionUrl, i.pullRequests.map((pr) => pr.number)]), [
        [10, "ghapp://sessions/s1", [1]], [11, "ghapp://sessions/s2", [2]],
    ]);
    assert.deepEqual(snap.backlog.map((i) => i.number), [12]);
    const b = snap.workstreams.find((item) => item.id === "b");
    assert.deepEqual(b?.trackingIssues.map((i) => [i.number, i.state]), [[11, "open"], [99, "closed"]]);
    const a = snap.workstreams.find((item) => item.id === "a");
    assert.deepEqual(a?.pullRequests.map((pr) => [pr.number, pr.state, pr.stage]), [[1, "open", 2], [3, "merged", 5]]);
    assert.equal(snap.pullRequests.find((pr) => pr.number === 2)?.sessionUrl, "ghapp://sessions/s2");
    assert.deepEqual(snap.attention.map((item) => [item.kind, item.title]), [
        ["pr", "#1 t"], ["workstream", "B"], ["unowned", "#4 t"],
    ]);
});