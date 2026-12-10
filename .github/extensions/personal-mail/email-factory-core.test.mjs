import assert from "node:assert/strict";
import test from "node:test";
import {
    applyAttentionOutcome,
    approvalKey,
    attachResponseProposals,
    attentionApprovalKey,
    applyOutcome,
    assertMailboxMatch,
    buildManifestRows,
    buildReviewSet,
    DEFAULT_BATCH_SIZE,
    isRowResolved,
    MAX_BATCH_SIZE,
    pendingSteps,
    planAttentionExecution,
    planExecution,
    planWorkiqChunks,
    resolveBatchSize,
    summarizeExecution,
    summarizeForConversation,
    workiqChunkJournalKey,
} from "./email-factory-core.mjs";

/**
 * Assert a value is present and return it non-null. Keeps the strict checkJs
 * typecheck happy when indexing into typed arrays via find().
 *
 * @template T
 * @param {T | undefined} value
 * @returns {T}
 */
function nn(value) {
    assert.ok(value, "expected a value to be present");
    return value;
}

/**
 * Workflow results reject nested undefined values even though JSON.stringify
 * silently drops them.
 *
 * @param {unknown} value
 */
function assertNoUndefined(value) {
    if (Array.isArray(value)) {
        for (const entry of value) {
            assertNoUndefined(entry);
        }
        return;
    }
    if (value && typeof value === "object") {
        for (const [key, entry] of Object.entries(value)) {
            assert.notEqual(entry, undefined, `unexpected undefined at property ${key}`);
            assertNoUndefined(entry);
        }
    }
}

/** @type {import("./email-factory-core.mjs").FolderMapEntry[]} */
const folderMap = [
    { path: "Archive", id: "folder-archive" },
    { path: "Engagements/Contoso", id: "folder-contoso" },
    { path: "Duplicate", id: "folder-dup-a" },
    { path: "Duplicate", id: "folder-dup-b" },
];

/**
 * @param {number} count
 * @param {(index: number) => Record<string, unknown>} [overrides]
 * @returns {import("./email-factory-core.mjs").ReviewMessage[]}
 */
function messages(count, overrides = () => ({})) {
    return Array.from({ length: count }, (_unused, index) => ({
        id: `id-${index + 1}`,
        receivedDateTime: `2024-01-01T00:${String(index % 60).padStart(2, "0")}:00Z`,
        subject: `Subject ${index + 1}`,
        from: `sender${index + 1}@example.com`,
        bodyPreview: `preview ${index + 1}`,
        ...overrides(index),
    }));
}

/**
 * @param {Array<{ref: string, action: string, destinationPath?: string}>} entries
 * @returns {import("./email-factory-core.mjs").Classification[]}
 */
function classify(entries) {
    return /** @type {import("./email-factory-core.mjs").Classification[]} */ (
        entries.map((entry) => ({
            attention: "None",
            priority: "Normal",
            protection: "None",
            confidence: "High",
            summary: `Summary for ${entry.ref}`,
            ...entry,
        }))
    );
}

test("resolveBatchSize applies default and enforces 1-500 bounds", () => {
    assert.equal(resolveBatchSize(undefined), DEFAULT_BATCH_SIZE);
    assert.equal(resolveBatchSize(null), DEFAULT_BATCH_SIZE);
    assert.equal(resolveBatchSize(""), DEFAULT_BATCH_SIZE);
    assert.equal(resolveBatchSize(1), 1);
    assert.equal(resolveBatchSize(MAX_BATCH_SIZE), MAX_BATCH_SIZE);
    assert.equal(resolveBatchSize("250"), 250);
    assert.throws(() => resolveBatchSize(0), /between 1 and 500/);
    assert.throws(() => resolveBatchSize(501), /between 1 and 500/);
    assert.throws(() => resolveBatchSize(2.5), /between 1 and 500/);
});

test("buildReviewSet is oldest-first, dedupes exact IDs, and honors batch size", () => {
    const set = buildReviewSet(messages(5), 3);
    assert.equal(set.rows.length, 3);
    assert.deepEqual(
        set.rows.map((row) => row.id),
        ["id-1", "id-2", "id-3"],
    );
    assert.deepEqual(
        set.rows.map((row) => row.ref),
        ["m1", "m2", "m3"],
    );
    assert.equal(set.firstTimestamp, "2024-01-01T00:00:00Z");
    assert.equal(set.lastTimestamp, "2024-01-01T00:02:00Z");
    assert.equal(set.boundaryCollision, false);
});

test("buildReviewSet normalizes Graph sender objects to an address", () => {
    const set = buildReviewSet(
        messages(1, () => ({
            from: { emailAddress: { name: "Sender", address: "sender@example.com" } },
        })),
        1,
    );
    assert.equal(set.rows[0].sender, "sender@example.com");
});

test("buildReviewSet drops duplicate exact IDs keeping the first occurrence", () => {
    const withDupes = [
        ...messages(2),
        { id: "id-1", receivedDateTime: "2024-01-01T00:00:00Z", subject: "dupe" },
    ];
    const set = buildReviewSet(withDupes, 100);
    assert.equal(set.rows.length, 2);
    assert.equal(set.rows.filter((row) => row.id === "id-1").length, 1);
});

test("buildReviewSet extends past batch size to keep a boundary timestamp intact", () => {
    const collidingBoundary = [
        { id: "a", receivedDateTime: "2024-01-01T00:00:00Z", subject: "a" },
        { id: "b", receivedDateTime: "2024-01-01T00:01:00Z", subject: "b" },
        { id: "c", receivedDateTime: "2024-01-01T00:01:00Z", subject: "c" },
        { id: "d", receivedDateTime: "2024-01-01T00:01:00Z", subject: "d" },
        { id: "e", receivedDateTime: "2024-01-01T00:05:00Z", subject: "e" },
    ];
    const set = buildReviewSet(collidingBoundary, 2);
    // Requested 2, but b/c/d share the boundary timestamp so all are included.
    assert.deepEqual(
        set.rows.map((row) => row.id),
        ["a", "b", "c", "d"],
    );
    assert.equal(set.boundaryCollision, true);
    assert.equal(set.requested, 2);
    assert.equal(set.expectedCount, 4);
});

test("buildReviewSet rejects missing timestamps and non-oldest-first input", () => {
    assert.throws(
        () => buildReviewSet([{ id: "a", receivedDateTime: "" }], 1),
        /missing receivedDateTime/,
    );
    assert.throws(
        () =>
            buildReviewSet(
                [
                    { id: "a", receivedDateTime: "2024-01-02T00:00:00Z" },
                    { id: "b", receivedDateTime: "2024-01-01T00:00:00Z" },
                ],
                2,
            ),
        /oldest-first/,
    );
});

test("buildManifestRows enforces one-classification, counts, Move destination, Delete bucket, Keep non-executable", () => {
    const { rows } = buildReviewSet(messages(3), 3);
    const manifestRows = buildManifestRows(
        rows,
        classify([
            { ref: "m1", action: "Move", destinationPath: "Archive" },
            { ref: "m2", action: "Delete" },
            { ref: "m3", action: "Keep" },
        ]),
        folderMap,
    );
    assert.equal(manifestRows.length, 3);

    const move = nn(manifestRows.find((row) => row.ref === "m1"));
    assert.equal(move.action, "Move");
    assert.equal(move.destinationId, "folder-archive");
    assert.equal(move.executable, true);

    const del = nn(manifestRows.find((row) => row.ref === "m2"));
    assert.equal(del.deletionBucket, "DeletedItems");
    assert.equal(del.destinationId, null);
    assert.equal(del.executable, true);

    const keep = nn(manifestRows.find((row) => row.ref === "m3"));
    assert.equal(keep.executable, false);
});

test("buildManifestRows rejects missing, extra, and duplicate classifications", () => {
    const { rows } = buildReviewSet(messages(2), 2);
    assert.throws(
        () => buildManifestRows(rows, classify([{ ref: "m1", action: "Keep" }]), folderMap),
        /no classification/,
    );
    assert.throws(
        () =>
            buildManifestRows(
                rows,
                classify([
                    { ref: "m1", action: "Keep" },
                    { ref: "m2", action: "Keep" },
                    { ref: "m3", action: "Keep" },
                ]),
                folderMap,
            ),
        /unknown ref/,
    );
    assert.throws(
        () =>
            buildManifestRows(
                rows,
                classify([
                    { ref: "m1", action: "Keep" },
                    { ref: "m1", action: "Keep" },
                ]),
                folderMap,
            ),
        /Duplicate classification/,
    );
});

test("buildManifestRows safely downgrades invalid Move and ignores Delete destination", () => {
    const { rows } = buildReviewSet(messages(1), 1);
    const unknownMove = buildManifestRows(
        rows,
        classify([{ ref: "m1", action: "Move", destinationPath: "Nope" }]),
        folderMap,
    );
    assert.equal(unknownMove[0].action, "Keep");
    assert.equal(unknownMove[0].needsReview, true);
    assert.match(unknownMove[0].safetyAdjustments[0], /not in the folder map/);

    const ambiguousMove = buildManifestRows(
        rows,
        classify([{ ref: "m1", action: "Move", destinationPath: "Duplicate" }]),
        folderMap,
    );
    assert.equal(ambiguousMove[0].action, "Keep");
    assert.match(ambiguousMove[0].safetyAdjustments[0], /ambiguous/);

    const invalidDeleteDestination = buildManifestRows(
        rows,
        classify([{ ref: "m1", action: "Delete", destinationPath: "Archive" }]),
        folderMap,
    );
    assert.equal(invalidDeleteDestination[0].action, "Delete");
    assert.equal(invalidDeleteDestination[0].destinationPath, null);
    assert.match(invalidDeleteDestination[0].safetyAdjustments[0], /invalid destination/);
});

test("buildManifestRows protects sensitive, actionable, and uncertain mail from deletion", () => {
    const { rows } = buildReviewSet(messages(4), 4);
    const manifestRows = buildManifestRows(
        rows,
        classify([
            {
                ref: "m1",
                action: "Delete",
                protection: "SecurityAccount",
            },
            {
                ref: "m2",
                action: "Delete",
                attention: "Reply",
                protection: "HumanConversation",
            },
            {
                ref: "m3",
                action: "Delete",
                confidence: "Medium",
            },
            {
                ref: "m4",
                action: "Delete",
                attention: "Summarize",
            },
        ]),
        folderMap,
    );
    assert.deepEqual(
        manifestRows.map((row) => row.action),
        ["Keep", "Keep", "Keep", "Delete"],
    );
    assert.equal(manifestRows[0].needsReview, true);
    assert.equal(manifestRows[1].attentionStatus, "pending");
});

test("buildManifestRows expires only allowlisted routine Microsoft security notices", () => {
    const { rows } = buildReviewSet(
        messages(3, (index) => ({
            receivedDateTime:
                index === 0
                    ? "2026-01-01T00:00:00Z"
                    : `2026-08-${String(19 + index).padStart(2, "0")}T00:00:00Z`,
            subject:
                index === 2
                    ? "Microsoft account password changed"
                    : "New app(s) connected to your Microsoft account",
            from: "account-security-noreply@accountprotection.microsoft.com",
        })),
        3,
    );
    const manifestRows = buildManifestRows(
        rows,
        classify(
            rows.map((row) => ({
                ref: row.ref,
                action: "Keep",
                attention: "Verify",
                priority: "High",
                protection: "SecurityAccount",
            })),
        ),
        folderMap,
        { reviewedAt: "2026-08-27T00:00:00Z" },
    );

    assert.deepEqual(
        manifestRows.map((row) => ({
            action: row.action,
            attention: row.attention,
            priority: row.priority,
            protection: row.protection,
            confidence: row.confidence,
            cleanupRuleId: row.cleanupRuleId,
            cleanupRuleState: row.cleanupRuleState,
        })),
        [
            {
                action: "Delete",
                attention: "None",
                priority: "Low",
                protection: "None",
                confidence: "High",
                cleanupRuleId: "microsoft-app-access-notice",
                cleanupRuleState: "expired",
            },
            {
                action: "Keep",
                attention: "Verify",
                priority: "High",
                protection: "SecurityAccount",
                confidence: "High",
                cleanupRuleId: "microsoft-app-access-notice",
                cleanupRuleState: "active",
            },
            {
                action: "Keep",
                attention: "Verify",
                priority: "High",
                protection: "SecurityAccount",
                confidence: "High",
                cleanupRuleId: null,
                cleanupRuleState: null,
            },
        ],
    );
});

test("attachResponseProposals keeps only grounded Ready proposals write-ready", () => {
    const { rows } = buildReviewSet(messages(3), 3);
    const manifestRows = buildManifestRows(
        rows,
        classify([
            {
                ref: "m1",
                action: "Keep",
                attention: "Reply",
                protection: "HumanConversation",
            },
            {
                ref: "m2",
                action: "Keep",
                attention: "Reply",
                protection: "HumanConversation",
            },
            { ref: "m3", action: "Keep" },
        ]),
        folderMap,
    );
    const withProposals = attachResponseProposals(manifestRows, [
        {
            ref: "m1",
            status: "Ready",
            body: "Thanks — Tuesday works for me.",
            missingInformation: [],
        },
        {
            ref: "m2",
            status: "Ready",
            body: "I can confirm once I know the date.",
            missingInformation: ["Meeting date"],
        },
        {
            ref: "m3",
            status: "Ready",
            body: "This must be ignored because m3 is not Reply.",
            missingInformation: [],
        },
    ]);
    assert.equal(withProposals[0].responseProposal.status, "Ready");
    assert.equal(withProposals[1].responseProposal.status, "NeedsInput");
    assert.equal(withProposals[2].responseProposal, null);
});

test("assertMailboxMatch binds provider, personal account id, and alias", () => {
    /** @type {import("./email-factory-core.mjs").MailboxIdentity} */
    const personal = { provider: "personal", alias: "work", accountId: "acct-1" };
    assert.doesNotThrow(() => assertMailboxMatch(personal, { ...personal }));
    assert.throws(
        () => assertMailboxMatch(personal, { provider: "workiq", alias: "workiq" }),
        /personal mailbox but the workiq/,
    );
    assert.throws(
        () => assertMailboxMatch(personal, { ...personal, accountId: "acct-2" }),
        /different Microsoft account/,
    );
    assert.throws(
        () => assertMailboxMatch(personal, { ...personal, alias: "other" }),
        /"work" but "other" is selected/,
    );
    /** @type {import("./email-factory-core.mjs").MailboxIdentity} */
    const workiq = { provider: "workiq", alias: "workiq" };
    assert.doesNotThrow(() => assertMailboxMatch(workiq, { ...workiq }));
});

test("planExecution approves all, applies exclusions/overrides, and never executes Keep", () => {
    const { rows } = buildReviewSet(messages(4), 4);
    const manifestRows = buildManifestRows(
        rows,
        classify([
            { ref: "m1", action: "Move", destinationPath: "Archive" },
            { ref: "m2", action: "Delete" },
            { ref: "m3", action: "Keep" },
            { ref: "m4", action: "Delete" },
        ]),
        folderMap,
    );

    const plan = planExecution(
        manifestRows,
        {
            approveAll: true,
            exclusions: ["m4"],
            overrides: [
                { ref: "m3", action: "Move", destinationPath: "Engagements/Contoso" },
            ],
        },
        folderMap,
    );

    // m1 Move + m2 Delete + m3 overridden to Move; m4 excluded; no Keep steps.
    assert.deepEqual(
        plan.steps.map((step) => step.ref).sort(),
        ["m1", "m2", "m3"],
    );
    assert.equal(
        plan.steps.every((step) => String(step.action) !== "Keep"),
        true,
    );
    assert.deepEqual(plan.excludedRefs, ["m4"]);
    const excluded = nn(plan.rows.find((row) => row.ref === "m4"));
    assert.equal(excluded.status, "skipped");
    assert.equal(excluded.executable, false);
    const overridden = nn(plan.steps.find((step) => step.ref === "m3"));
    assert.equal(overridden.destinationId, "folder-contoso");
});

test("planExecution requires explicit approveAll and rejects unknown refs", () => {
    const { rows } = buildReviewSet(messages(1), 1);
    const manifestRows = buildManifestRows(
        rows,
        classify([{ ref: "m1", action: "Keep" }]),
        folderMap,
    );
    assert.throws(() => planExecution(manifestRows, {}, folderMap), /approveAll/);
    assert.throws(
        () => planExecution(manifestRows, { approveAll: true, exclusions: ["zz"] }, folderMap),
        /excludes unknown ref/,
    );
    assert.throws(
        () =>
            planExecution(
                manifestRows,
                { approveAll: true, overrides: [{ ref: "zz", action: "Keep" }] },
                folderMap,
            ),
        /overrides unknown ref/,
    );
    assert.throws(
        () =>
            planExecution(
                manifestRows,
                { approveAll: true, exclusions: ["m1", "m1"] },
                folderMap,
            ),
        /duplicate refs/,
    );
});

test("approvalKey is stable across ordering and changes with semantics", () => {
    const first = approvalKey({
        approveAll: true,
        exclusions: ["m2", "m1"],
        overrides: [
            { ref: "m4", action: "Delete" },
            { ref: "m3", action: "Move", destinationPath: " Archive " },
        ],
    });
    const reordered = approvalKey({
        approveAll: true,
        exclusions: ["m1", "m2"],
        overrides: [
            { ref: "m3", action: "Move", destinationPath: "Archive" },
            { ref: "m4", action: "Delete" },
        ],
    });
    assert.equal(first, reordered);
    assert.notEqual(
        first,
        approvalKey({
            approveAll: true,
            exclusions: ["m1"],
            overrides: [
                { ref: "m3", action: "Move", destinationPath: "Archive" },
                { ref: "m4", action: "Delete" },
            ],
        }),
    );
});

test("attention approval separately plans Ready drafts and tasks", () => {
    const { rows } = buildReviewSet(messages(3), 3);
    let manifestRows = buildManifestRows(
        rows,
        classify([
            {
                ref: "m1",
                action: "Keep",
                attention: "Reply",
                protection: "HumanConversation",
            },
            {
                ref: "m2",
                action: "Keep",
                attention: "Reply",
                protection: "HumanConversation",
            },
            {
                ref: "m3",
                action: "Keep",
                attention: "TakeAction",
                suggestedAction: "Pay the invoice",
            },
        ]),
        folderMap,
    );
    manifestRows = attachResponseProposals(manifestRows, [
        {
            ref: "m1",
            status: "Ready",
            body: "Approved response",
            missingInformation: [],
        },
        {
            ref: "m2",
            status: "NeedsInput",
            missingInformation: ["Preferred date"],
        },
    ]);
    const approval = {
        approveDrafts: true,
        approveTasks: true,
        refs: ["m1", "m2", "m3"],
    };
    const plan = planAttentionExecution(manifestRows, approval);
    assert.deepEqual(
        plan.steps.map((step) => [step.ref, step.type]),
        [
            ["m1", "CreateDraft"],
            ["m3", "CreateTask"],
        ],
    );
    assert.deepEqual(plan.excluded, [
        { ref: "m2", reason: "The response proposal still needs input." },
    ]);
    assert.equal(
        attentionApprovalKey(approval),
        attentionApprovalKey({ ...approval, refs: ["m3", "m2", "m1"] }),
    );
    const completed = applyAttentionOutcome(manifestRows[0], { status: "success" });
    assert.equal(completed.attentionStatus, "success");
    assert.equal(completed.attentionAttempts, 1);
});

test("attention approval also plans unsubscribe actions when supported", () => {
    const { rows } = buildReviewSet(messages(2), 2);
    const manifestRows = buildManifestRows(
        rows,
        classify([
            {
                ref: "m1",
                action: "Keep",
                attention: "TakeAction",
                suggestedAction: "Unsubscribe from this list",
            },
            {
                ref: "m2",
                action: "Keep",
                attention: "TakeAction",
                suggestedAction: "Reply to the sender",
            },
        ]),
        folderMap,
    );
    const approval = {
        approveUnsubscribes: true,
        refs: ["m1", "m2"],
    };
    const plan = planAttentionExecution(manifestRows, approval);
    assert.deepEqual(
        plan.steps.map((step) => [step.ref, step.type]),
        [["m1", "Unsubscribe"]],
    );
    assert.equal(
        attentionApprovalKey(approval),
        attentionApprovalKey({ ...approval, refs: ["m2", "m1"] }),
    );
    assert.equal(plan.excluded.length, 0);
});

test("keep-only plan produces no execution steps", () => {
    const { rows } = buildReviewSet(messages(2), 2);
    const manifestRows = buildManifestRows(
        rows,
        classify([
            { ref: "m1", action: "Keep" },
            { ref: "m2", action: "Keep" },
        ]),
        folderMap,
    );
    const plan = planExecution(manifestRows, { approveAll: true }, folderMap);
    assert.equal(plan.steps.length, 0);
    assert.deepEqual(plan.keepRefs, ["m1", "m2"]);
    assert.equal(plan.rows.every((row) => row.status === "skipped"), true);
});

test("pendingSteps and applyOutcome make resume idempotent", () => {
    const { rows } = buildReviewSet(messages(2), 2);
    const manifestRows = buildManifestRows(
        rows,
        classify([
            { ref: "m1", action: "Delete" },
            { ref: "m2", action: "Delete" },
        ]),
        folderMap,
    );
    const plan = planExecution(manifestRows, { approveAll: true }, folderMap);
    assert.equal(pendingSteps(plan.steps, plan.rows).length, 2);

    const afterFirst = plan.rows.map((row) =>
        row.ref === "m1" ? applyOutcome(row, { status: "success" }) : row,
    );
    const stillPending = pendingSteps(plan.steps, afterFirst);
    assert.deepEqual(
        stillPending.map((step) => step.ref),
        ["m2"],
    );
    assert.equal(isRowResolved(nn(afterFirst.find((row) => row.ref === "m1"))), true);
    assert.equal(nn(afterFirst.find((row) => row.ref === "m1")).attempts, 1);
});

test("planWorkiqChunks yields ordered, sequential, bounded chunks", () => {
    /** @type {import("./email-factory-core.mjs").ExecutionStep[]} */
    const steps = Array.from({ length: 45 }, (_unused, index) => ({
        ref: `m${index + 1}`,
        id: `id-${index + 1}`,
        action: "Delete",
        destinationId: null,
        destinationPath: null,
        subject: `Subject ${index + 1}`,
        sender: `sender${index + 1}@example.com`,
        receivedDateTime: "2024-01-01T00:00:00Z",
        previewFingerprint: "preview",
    }));
    const chunks = planWorkiqChunks(steps, 20);
    assert.equal(chunks.length, 3);
    assert.deepEqual(chunks.map((group) => group.length), [20, 20, 5]);
    // Order is preserved so writes happen sequentially in receive order.
    assert.equal(chunks[0][0].ref, "m1");
    assert.equal(chunks[2][4].ref, "m45");
    assert.equal(planWorkiqChunks([], 20).length, 0);
    assert.equal(planWorkiqChunks(steps, 0).length, 3); // falls back to default 20
    assert.notEqual(
        workiqChunkJournalKey(chunks[0]),
        workiqChunkJournalKey(chunks[1]),
    );
    assert.equal(
        workiqChunkJournalKey(chunks[1]),
        workiqChunkJournalKey(steps.slice(20, 40)),
    );
});

test("summarizeForConversation omits opaque IDs and reports groups/batch/revision", () => {
    const { rows } = buildReviewSet(messages(2), 2);
    const manifestRows = buildManifestRows(
        rows,
        classify([
            { ref: "m1", action: "Move", destinationPath: "Archive" },
            { ref: "m2", action: "Keep" },
        ]),
        folderMap,
    );
    const manifest = {
        batchId: "batch-abc",
        revision: 3,
        mailbox: { provider: "personal", alias: "work", accountId: "acct-1" },
        source: { folderDisplay: "Inbox", folderId: "opaque-folder-id" },
        boundary: { firstTimestamp: "t0", lastTimestamp: "t1" },
        rows: manifestRows,
    };
    const summary = summarizeForConversation(manifest);
    assertNoUndefined(summary);
    assert.equal(summary.batchId, "batch-abc");
    assert.equal(summary.revision, 3);
    assert.equal(summary.counts.Move, 1);
    assert.equal(summary.counts.Keep, 1);
    assert.equal(summary.moveGroups[0].destination, "Archive");
    assert.match(summary.summary, /Recommend moving 1, deleting 0, and keeping 1/);
    assert.match(summary.summary, /No mailbox changes have been applied/);
    assert.equal(summary.nextSteps.length, 5);
    assert.equal(summary.attentionCounts.None, 2);
    assert.equal(summary.priorityCounts.Normal, 2);
    assert.equal(summary.attentionExecutionRequest, null);
    assert.equal(summary.executionRequest.workflow, "email-execute-batch");
    assert.deepEqual(summary.executionRequest.args, {
        batchId: "batch-abc",
        expectedRevision: 3,
        approval: { approveAll: true },
    });

    const serialized = JSON.stringify(summary);
    assert.equal(serialized.includes("id-1"), false);
    assert.equal(serialized.includes("opaque-folder-id"), false);
    assert.equal(serialized.includes("folder-archive"), false);

    const attentionSummary = summarizeForConversation({
        ...manifest,
        rows: [
            {
                ...manifestRows[1],
                attention: "Reply",
                responseProposal: { status: "Ready", body: "Thanks!" },
            },
        ],
    });
    assert.equal(attentionSummary.attentionExecutionRequest.workflow, "email-execute-batch");
    assert.equal(attentionSummary.attentionExecutionRequest.args.attentionApproval.approveDrafts, true);
});

test("summarizeExecution reports partial/failed/unresolved honestly", () => {
    const rows = /** @type {import("./email-factory-core.mjs").ManifestRow[]} */ (
        /** @type {any} */ ([
            { ref: "m1", action: "Delete", subject: "a", status: "success", executable: true, lastError: null },
            { ref: "m2", action: "Move", subject: "b", status: "failed", executable: true, lastError: "boom" },
            { ref: "m3", action: "Delete", subject: "c", status: "unresolved", executable: true, lastError: null },
            { ref: "m4", action: "Keep", subject: "d", status: "pending", executable: false, lastError: null },
        ])
    );
    const summary = summarizeExecution(rows);
    assert.equal(summary.complete, false);
    assert.equal(summary.counts.success, 1);
    assert.equal(summary.counts.failed, 1);
    assert.equal(summary.counts.unresolved, 1);
    assert.equal(summary.counts.pending, 0);
    assert.equal(summary.counts.unverified, 3);
    assert.equal(summary.failed[0].ref, "m2");
    assert.equal(summary.failed[0].error, "boom");
    assert.equal(summary.unresolved[0].ref, "m3");
    assert.match(summary.summary, /Email cleanup is incomplete/);
    assert.deepEqual(summary.nextSteps, [
        "Review the reported failures and unresolved items, then resume this batch.",
    ]);
});

test("summarizeExecution does not treat retained mail as pending or unverified", () => {
    const rows = /** @type {import("./email-factory-core.mjs").ManifestRow[]} */ (
        /** @type {any} */ ([
            {
                ref: "m1",
                action: "Move",
                subject: "moved",
                status: "success",
                executable: true,
                verificationStatus: "verified",
                lastError: null,
            },
            {
                ref: "m2",
                action: "Keep",
                subject: "retained",
                status: "skipped",
                executable: false,
                verificationStatus: null,
                lastError: null,
            },
        ])
    );
    const summary = summarizeExecution(rows);
    assert.equal(summary.complete, true);
    assert.equal(summary.counts.pending, 0);
    assert.equal(summary.counts.unverified, 0);
});
