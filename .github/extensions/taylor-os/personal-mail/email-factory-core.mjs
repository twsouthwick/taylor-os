// Pure, side-effect-free core logic shared by the email cleanup workflows.
//
// Everything here is deterministic and independent of Microsoft Graph, WorkIQ,
// the filesystem, and the workflow runtime so it can be unit tested without a
// live mailbox. The workflows in email-workflows.mjs supply the I/O and call
// into these helpers for bounds, de-duplication, invariant checks, approval,
// execution planning, and resume reconciliation.

import { createHash } from "node:crypto";
import { applyEmailCleanupRules } from "./email-cleanup-rules.mjs";

/**
 * Manifest schema version. Bump when the persisted shape changes so a resume
 * never replays an incompatible manifest.
 */
export const MANIFEST_VERSION = 2;

/** Default review batch size when the caller does not specify one. */
export const DEFAULT_BATCH_SIZE = 100;

/** Smallest review batch size. */
export const MIN_BATCH_SIZE = 1;

/** Largest review batch size. */
export const MAX_BATCH_SIZE = 500;

/** Bucket recorded for every Delete row. Deletes go to Deleted Items. */
export const DELETE_BUCKET = "DeletedItems";

/** Terminal statuses that a resume must never re-execute. */
export const RESOLVED_STATUSES = Object.freeze([
    "success",
    "already_resolved",
    "skipped",
]);

/**
 * Structural JSON schema (WorkflowJsonSchema subset) for one classification
 * subagent. The subagent classifies a small group of messages by their stable
 * short reference, never by opaque mailbox ID.
 *
 * @type {Record<string, unknown>}
 */
export const CLASSIFICATION_SCHEMA = Object.freeze({
    type: "object",
    required: ["classifications"],
    properties: {
        classifications: {
            type: "array",
            items: {
                type: "object",
                required: [
                    "ref",
                    "disposition",
                    "attention",
                    "priority",
                    "protection",
                    "confidence",
                    "summary",
                ],
                properties: {
                    ref: { type: "string" },
                    disposition: { type: "string", enum: ["Move", "Delete", "Keep"] },
                    destinationPath: { type: "string" },
                    attention: {
                        type: "string",
                        enum: ["None", "Summarize", "Reply", "TakeAction", "Verify"],
                    },
                    priority: {
                        type: "string",
                        enum: ["Critical", "High", "Normal", "Low"],
                    },
                    protection: {
                        type: "string",
                        enum: [
                            "None",
                            "SecurityAccount",
                            "Financial",
                            "Medical",
                            "LegalTax",
                            "Receipt",
                            "HumanConversation",
                        ],
                    },
                    confidence: { type: "string", enum: ["High", "Medium", "Low"] },
                    summary: { type: "string" },
                    suggestedAction: { type: "string" },
                    rationale: { type: "string" },
                },
            },
        },
    },
});

/** Structured output for the dedicated response-drafting phase. */
export const RESPONSE_PROPOSAL_SCHEMA = Object.freeze({
    type: "object",
    required: ["proposals"],
    properties: {
        proposals: {
            type: "array",
            items: {
                type: "object",
                required: ["ref", "status", "missingInformation"],
                properties: {
                    ref: { type: "string" },
                    status: { type: "string", enum: ["Ready", "NeedsInput"] },
                    body: { type: "string" },
                    missingInformation: {
                        type: "array",
                        items: { type: "string" },
                    },
                    rationale: { type: "string" },
                },
            },
        },
    },
});

/**
 * @typedef {Object} ReviewMessage
 * @property {string} id Opaque mailbox identifier. Never surfaced to the model.
 * @property {string} receivedDateTime ISO-8601 received timestamp.
 * @property {string|null} [conversationId]
 * @property {string|null} [subject]
 * @property {string|{emailAddress?: {address?: string|null}}|null} [from]
 * @property {string|null} [bodyPreview]
 * @property {boolean|null} [hasAttachments]
 * @property {boolean|null} [isRead]
 * @property {string|null} [parentFolderId]
 */

/**
 * @typedef {Object} ReviewRow
 * @property {string} ref Stable short reference within the batch (e.g. "m1").
 * @property {string} id Opaque mailbox identifier.
 * @property {string} receivedDateTime
 * @property {string|null} conversationId
 * @property {string} subject
 * @property {string|null} sender
 * @property {boolean} hasAttachments
 * @property {string} previewFingerprint
 * @property {string} contentPreview Bounded content supplied to classification,
 *   never persisted in a manifest row.
 */

/**
 * @typedef {Object} ReviewSet
 * @property {ReviewRow[]} rows Ordered oldest-first, de-duplicated by exact ID.
 * @property {string|null} firstTimestamp
 * @property {string|null} lastTimestamp
 * @property {number} expectedCount
 * @property {number} requested Batch size that was requested.
 * @property {boolean} boundaryCollision Whether extra same-timestamp messages
 *   were pulled in past the requested size to keep a timestamp intact.
 */

/**
 * @typedef {Object} Classification
 * @property {string} ref
 * @property {"Move"|"Delete"|"Keep"} [action] Legacy disposition alias.
 * @property {"Move"|"Delete"|"Keep"} [disposition]
 * @property {string} [destinationPath]
 * @property {"None"|"Summarize"|"Reply"|"TakeAction"|"Verify"} [attention]
 * @property {"Critical"|"High"|"Normal"|"Low"} [priority]
 * @property {"None"|"SecurityAccount"|"Financial"|"Medical"|"LegalTax"|"Receipt"|"HumanConversation"} [protection]
 * @property {"High"|"Medium"|"Low"} [confidence]
 * @property {string} [summary]
 * @property {string} [suggestedAction]
 * @property {string} [rationale]
 */

/**
 * @typedef {Object} FolderMapEntry
 * @property {string} path Full display path, e.g. "Engagements/Contoso".
 * @property {string} id Opaque folder identifier.
 */

/**
 * Validate and normalize a requested batch size.
 *
 * @param {unknown} value
 * @returns {number}
 */
export function resolveBatchSize(value) {
    if (value === undefined || value === null || value === "") {
        return DEFAULT_BATCH_SIZE;
    }
    const size = Number(value);
    if (!Number.isInteger(size) || size < MIN_BATCH_SIZE || size > MAX_BATCH_SIZE) {
        throw new Error(
            `batchSize must be an integer between ${MIN_BATCH_SIZE} and ${MAX_BATCH_SIZE}.`,
        );
    }
    return size;
}

/**
 * Short, stable preview fingerprint used for disambiguation and reconciliation
 * without persisting full untrusted body text.
 *
 * @param {string|null|undefined} preview
 * @returns {string}
 */
export function previewFingerprint(preview) {
    const normalized = String(preview ?? "")
        .replace(/\s+/g, " ")
        .trim()
        .slice(0, 64);
    return normalized;
}

/**
 * Assemble the immutable review set from oldest-first pages.
 *
 * The caller passes messages already ordered by receivedDateTime ascending
 * (concatenated pages, never using `$skip`). This:
 *   - de-duplicates by exact message ID (keeping first occurrence),
 *   - takes up to `batchSize` messages, but
 *   - includes every message that shares the boundary (last kept) timestamp so
 *     a timestamp is never split across batches.
 *
 * @param {ReviewMessage[]} messages Oldest-first, may contain duplicates.
 * @param {number} batchSize
 * @returns {ReviewSet}
 */
export function buildReviewSet(messages, batchSize) {
    const size = resolveBatchSize(batchSize);
    /** @type {ReviewRow[]} */
    const rows = [];
    const seen = new Set();
    let boundaryTimestamp = null;
    let boundaryCollision = false;
    let previousTimestamp = null;

    for (const message of messages) {
        const id = String(message.id ?? "");
        if (!id || seen.has(id)) {
            continue;
        }
        const receivedDateTime = String(message.receivedDateTime ?? "");
        if (!receivedDateTime) {
            throw new Error(`Message "${id}" is missing receivedDateTime.`);
        }
        if (previousTimestamp && receivedDateTime < previousTimestamp) {
            throw new Error("Review messages must be ordered oldest-first.");
        }
        previousTimestamp = receivedDateTime;

        if (rows.length >= size) {
            // Past the requested size: only keep messages that share the exact
            // boundary timestamp so a timestamp is not split between batches.
            if (receivedDateTime !== boundaryTimestamp) {
                break;
            }
            boundaryCollision = true;
        }

        seen.add(id);
        const sender =
            typeof message.from === "string"
                ? message.from
                : message.from?.emailAddress?.address ?? null;
        rows.push({
            ref: `m${rows.length + 1}`,
            id,
            receivedDateTime,
            conversationId: message.conversationId ?? null,
            subject: message.subject ?? "(no subject)",
            sender,
            hasAttachments: Boolean(message.hasAttachments),
            previewFingerprint: previewFingerprint(message.bodyPreview),
            contentPreview: String(message.bodyPreview ?? "")
                .replace(/\s+/g, " ")
                .trim()
                .slice(0, 512),
        });
        boundaryTimestamp = receivedDateTime;
    }

    return {
        rows,
        firstTimestamp: rows.length ? rows[0].receivedDateTime : null,
        lastTimestamp: rows.length ? rows[rows.length - 1].receivedDateTime : null,
        expectedCount: rows.length,
        requested: size,
        boundaryCollision,
    };
}

/**
 * Resolve a full display path to exactly one folder ID.
 *
 * @param {FolderMapEntry[]} folderMap
 * @param {string} path
 * @returns {string}
 */
function resolveFolderId(folderMap, path) {
    const normalized = String(path ?? "").trim();
    if (!normalized) {
        throw new Error("A Move destination requires a folder path.");
    }
    const matches = folderMap.filter((entry) => entry.path === normalized);
    if (matches.length === 0) {
        throw new Error(`Destination folder "${normalized}" is not in the folder map.`);
    }
    if (matches.length > 1) {
        throw new Error(
            `Destination folder path "${normalized}" is ambiguous; it maps to multiple folders.`,
        );
    }
    return matches[0].id;
}

/**
 * @typedef {Object} ManifestRow
 * @property {string} ref
 * @property {string} id
 * @property {string|null} conversationId
 * @property {string} subject
 * @property {string|null} sender
 * @property {string} receivedDateTime
 * @property {boolean} hasAttachments
 * @property {string} previewFingerprint
 * @property {string} [contentPreview] Ephemeral review-only content; persisted
 *   manifests omit it.
 * @property {"Move"|"Delete"|"Keep"} action
 * @property {"Move"|"Delete"|"Keep"} disposition
 * @property {string|null} destinationPath
 * @property {string|null} destinationId
 * @property {string|null} deletionBucket
 * @property {"None"|"Summarize"|"Reply"|"TakeAction"|"Verify"} attention
 * @property {"Critical"|"High"|"Normal"|"Low"} priority
 * @property {"None"|"SecurityAccount"|"Financial"|"Medical"|"LegalTax"|"Receipt"|"HumanConversation"} protection
 * @property {"High"|"Medium"|"Low"} confidence
 * @property {string} summary
 * @property {string|null} suggestedAction
 * @property {string|null} rationale
 * @property {string|null} cleanupRuleId
 * @property {"active"|"expired"|null} cleanupRuleState
 * @property {string[]} safetyAdjustments
 * @property {boolean} needsReview
 * @property {{status: "Ready"|"NeedsInput", body: string|null, missingInformation: string[], rationale: string|null}|null} responseProposal
 * @property {{status: "Ready", title: string, notes: string}|null} taskProposal
 * @property {"pending"|"success"|"failed"|"unresolved"|"unsupported"|"not_applicable"} attentionStatus
 * @property {number} attentionAttempts
 * @property {string|null} attentionError
 * @property {string|null} attentionCompletedAt
 * @property {string} status
 * @property {number} attempts
 * @property {string|null} lastError
 * @property {string|null} completedAt
 * @property {string|null} resolvedMessageId
 * @property {boolean} executable
 * @property {string|null} verificationStatus
 * @property {string|null} verificationError
 * @property {string|null} verifiedAt
 */

/**
 * Validate classification against the immutable review set and produce manifest
 * rows. Throws when any invariant is violated.
 *
 * Invariants enforced:
 *   - Every review row has exactly one classification; none missing, none extra.
 *   - Exact message IDs are unique within the batch.
 *   - Invalid or unsafe generated recommendations are downgraded to Keep.
 *   - Protected or actionable rows cannot be automatically deleted.
 *   - Delete requires high classifier confidence.
 *   - Move rows resolve to exactly one destination folder ID or become Keep.
 *   - Keep rows are never executable.
 *   - Move + Delete + Keep equals the review-set size.
 *
 * @param {ReviewRow[]} reviewRows
 * @param {Classification[]} classifications
 * @param {FolderMapEntry[]} folderMap
 * @param {{reviewedAt?: string}} [options]
 * @returns {ManifestRow[]}
 */
export function buildManifestRows(reviewRows, classifications, folderMap, options = {}) {
    const byRef = new Map();
    for (const classification of classifications) {
        const ref = String(classification.ref ?? "");
        if (!ref) {
            throw new Error("A classification is missing its ref.");
        }
        if (byRef.has(ref)) {
            throw new Error(`Duplicate classification for ref "${ref}".`);
        }
        byRef.set(ref, classification);
    }

    const reviewRefs = new Set(reviewRows.map((row) => row.ref));
    for (const ref of byRef.keys()) {
        if (!reviewRefs.has(ref)) {
            throw new Error(`Classification references unknown ref "${ref}".`);
        }
    }

    const seenIds = new Set();
    /** @type {ManifestRow[]} */
    const rows = [];
    let move = 0;
    let del = 0;
    let keep = 0;

    for (const row of reviewRows) {
        if (seenIds.has(row.id)) {
            throw new Error(`Duplicate exact message ID within the batch: ref "${row.ref}".`);
        }
        seenIds.add(row.id);

        const generatedClassification = byRef.get(row.ref);
        if (!generatedClassification) {
            throw new Error(`Review row "${row.ref}" has no classification.`);
        }
        const appliedRule = applyEmailCleanupRules(
            row,
            generatedClassification,
            options.reviewedAt,
        );
        const classification = appliedRule.classification;
        const requestedDisposition = classification.disposition ?? classification.action;
        const allowedDispositions = new Set(["Move", "Delete", "Keep"]);
        const allowedAttention = new Set([
            "None",
            "Summarize",
            "Reply",
            "TakeAction",
            "Verify",
        ]);
        const allowedPriority = new Set(["Critical", "High", "Normal", "Low"]);
        const allowedProtection = new Set([
            "None",
            "SecurityAccount",
            "Financial",
            "Medical",
            "LegalTax",
            "Receipt",
            "HumanConversation",
        ]);
        const allowedConfidence = new Set(["High", "Medium", "Low"]);

        let action = allowedDispositions.has(requestedDisposition)
            ? requestedDisposition
            : "Keep";
        const attention = allowedAttention.has(classification.attention)
            ? classification.attention
            : "Summarize";
        const priority = allowedPriority.has(classification.priority)
            ? classification.priority
            : "Normal";
        const protection = allowedProtection.has(classification.protection)
            ? classification.protection
            : "None";
        const confidence = allowedConfidence.has(classification.confidence)
            ? classification.confidence
            : "Low";
        const safetyAdjustments = [];

        let destinationPath = null;
        let destinationId = null;
        let deletionBucket = null;
        let executable = false;

        if (
            action === "Delete" &&
            (protection !== "None" ||
                ["Reply", "TakeAction", "Verify"].includes(attention) ||
                confidence !== "High")
        ) {
            action = "Keep";
            safetyAdjustments.push(
                protection !== "None"
                    ? `Protected ${protection} mail cannot be automatically deleted.`
                    : attention !== "None" && attention !== "Summarize"
                      ? `Mail requiring ${attention} cannot be automatically deleted.`
                      : "Automatic deletion requires high confidence.",
            );
        }

        if (action === "Move") {
            destinationPath = String(classification.destinationPath ?? "").trim();
            try {
                destinationId = resolveFolderId(folderMap, destinationPath);
                executable = true;
                move += 1;
            } catch (error) {
                safetyAdjustments.push(
                    `Unsafe Move was downgraded to Keep: ${
                        error instanceof Error ? error.message : String(error)
                    }`,
                );
                action = "Keep";
                destinationPath = null;
                destinationId = null;
                keep += 1;
            }
        } else if (action === "Delete") {
            if (classification.destinationPath) {
                safetyAdjustments.push("Ignored an invalid destination on a Delete recommendation.");
            }
            deletionBucket = DELETE_BUCKET;
            executable = true;
            del += 1;
        } else if (action === "Keep") {
            keep += 1;
        } else {
            throw new Error(`Unknown action "${action}" for ref "${row.ref}".`);
        }

        rows.push({
            ref: row.ref,
            id: row.id,
            conversationId: row.conversationId,
            subject: row.subject,
            sender: row.sender,
            receivedDateTime: row.receivedDateTime,
            hasAttachments: row.hasAttachments,
            previewFingerprint: row.previewFingerprint,
            action,
            disposition: action,
            destinationPath,
            destinationId,
            deletionBucket,
            attention,
            priority,
            protection,
            confidence,
            summary: String(classification.summary ?? row.subject).trim() || row.subject,
            suggestedAction:
                String(classification.suggestedAction ?? "").trim() || null,
            rationale: classification.rationale ?? null,
            cleanupRuleId: appliedRule.ruleId,
            cleanupRuleState: appliedRule.state,
            safetyAdjustments,
            needsReview: confidence === "Low" || safetyAdjustments.length > 0,
            responseProposal: null,
            taskProposal:
                attention === "TakeAction"
                    ? {
                          status: "Ready",
                          title: String(classification.suggestedAction ?? row.subject)
                              .trim()
                              .slice(0, 200),
                          notes:
                              String(classification.summary ?? "").trim() ||
                              `Follow up on: ${row.subject}`,
                      }
                    : null,
            attentionStatus: ["Reply", "TakeAction"].includes(attention)
                ? "pending"
                : "not_applicable",
            attentionAttempts: 0,
            attentionError: null,
            attentionCompletedAt: null,
            status: "pending",
            attempts: 0,
            lastError: null,
            completedAt: null,
            resolvedMessageId: null,
            executable,
            verificationStatus: null,
            verificationError: null,
            verifiedAt: null,
        });
    }

    if (rows.length !== reviewRows.length) {
        throw new Error("Every reviewed message must have exactly one manifest row.");
    }
    if (move + del + keep !== reviewRows.length) {
        throw new Error("Move + Delete + Keep must equal the review-set size.");
    }

    return rows;
}

/**
 * Attach validated response proposals to Reply rows. A missing, duplicate, or
 * malformed proposal never becomes a write-ready draft; it becomes NeedsInput.
 *
 * @param {ManifestRow[]} rows
 * @param {Array<{ref: string, status: "Ready"|"NeedsInput", body?: string, missingInformation?: string[], rationale?: string}>} proposals
 * @returns {ManifestRow[]}
 */
export function attachResponseProposals(rows, proposals) {
    const replyRefs = new Set(
        rows.filter((row) => row.attention === "Reply").map((row) => row.ref),
    );
    const byRef = new Map();
    const invalidRefs = new Set();
    for (const proposal of proposals ?? []) {
        const ref = String(proposal?.ref ?? "");
        if (!replyRefs.has(ref)) {
            continue;
        }
        if (byRef.has(ref)) {
            invalidRefs.add(ref);
            continue;
        }
        byRef.set(ref, proposal);
    }

    return rows.map((row) => {
        if (row.attention !== "Reply") {
            return row;
        }
        const proposal = byRef.get(row.ref);
        const body = String(proposal?.body ?? "").trim();
        const missingInformation = Array.isArray(proposal?.missingInformation)
            ? proposal.missingInformation.map(String).filter(Boolean)
            : [];
        const ready =
            !invalidRefs.has(row.ref) &&
            proposal?.status === "Ready" &&
            body.length > 0 &&
            missingInformation.length === 0;
        return {
            ...row,
            responseProposal: {
                status: ready ? "Ready" : "NeedsInput",
                body: ready ? body : body || null,
                missingInformation:
                    missingInformation.length > 0
                        ? missingInformation
                        : ready
                          ? []
                          : [
                                invalidRefs.has(row.ref)
                                    ? "Conflicting response proposals were produced."
                                    : "A grounded response proposal was not produced.",
                            ],
                rationale: String(proposal?.rationale ?? "").trim() || null,
            },
        };
    });
}

/**
 * @typedef {Object} MailboxIdentity
 * @property {"personal"|"workiq"} provider
 * @property {string} alias
 * @property {string|null} [accountId]
 * @property {string|null} [address]
 */

/**
 * Assert two mailbox identities refer to the same provider and account, as
 * strongly as the provider exposes. Personal mailboxes bind to the immutable
 * Microsoft account ID; WorkIQ binds to the provider and alias because its
 * account identity is not available to extension code.
 *
 * @param {MailboxIdentity} manifestMailbox
 * @param {MailboxIdentity} current
 * @returns {void}
 */
export function assertMailboxMatch(manifestMailbox, current) {
    if (manifestMailbox.provider !== current.provider) {
        throw new Error(
            `This batch belongs to the ${manifestMailbox.provider} mailbox but the ${current.provider} mailbox is selected.`,
        );
    }
    if (manifestMailbox.provider === "personal") {
        if (
            manifestMailbox.accountId &&
            manifestMailbox.accountId !== current.accountId
        ) {
            throw new Error(
                "This batch belongs to a different Microsoft account than the selected mailbox.",
            );
        }
    }
    if (manifestMailbox.alias !== current.alias) {
        throw new Error(
            `This batch belongs to mailbox "${manifestMailbox.alias}" but "${current.alias}" is selected.`,
        );
    }
}

/**
 * @typedef {Object} ApprovalPayload
 * @property {boolean} [approveAll] Approve every Move/Delete row not excluded.
 * @property {string[]} [exclusions] Refs to skip (never executed).
 * @property {Array<{ref: string, action: "Move"|"Delete"|"Keep", destinationPath?: string}>} [overrides]
 *   Per-ref action/destination overrides applied before planning.
 */

/**
 * @typedef {Object} ExecutionStep
 * @property {string} ref
 * @property {string} id
 * @property {"Move"|"Delete"} action
 * @property {string|null} destinationId
 * @property {string|null} destinationPath
 * @property {string} subject
 * @property {string|null} sender
 * @property {string} receivedDateTime
 * @property {string} previewFingerprint
 */

/**
 * @typedef {Object} ExecutionPlan
 * @property {ExecutionStep[]} steps Ordered Move/Delete steps. Never Keep.
 * @property {string[]} excludedRefs
 * @property {string[]} keepRefs
 * @property {ManifestRow[]} rows Rows with overrides/exclusions applied.
 */

/**
 * Apply an approval payload to manifest rows and produce a deterministic,
 * sequential execution plan of Move/Delete steps. Keep rows are never included.
 *
 * @param {ManifestRow[]} rows
 * @param {ApprovalPayload} approval
 * @param {FolderMapEntry[]} folderMap
 * @returns {ExecutionPlan}
 */
export function planExecution(rows, approval, folderMap) {
    if (!approval || approval.approveAll !== true) {
        throw new Error(
            "Execution requires an explicit approval payload with approveAll set to true.",
        );
    }
    const exclusionValues = (approval.exclusions ?? []).map(String);
    const overrideValues = approval.overrides ?? [];
    const exclusions = new Set(exclusionValues);
    const overrides = new Map(
        overrideValues.map((override) => [String(override.ref), override]),
    );
    if (exclusions.size !== exclusionValues.length) {
        throw new Error("Approval exclusions must not contain duplicate refs.");
    }
    if (overrides.size !== overrideValues.length) {
        throw new Error("Approval overrides must not contain duplicate refs.");
    }

    const knownRefs = new Set(rows.map((row) => row.ref));
    for (const ref of exclusions) {
        if (!knownRefs.has(ref)) {
            throw new Error(`Approval excludes unknown ref "${ref}".`);
        }
    }
    for (const ref of overrides.keys()) {
        if (!knownRefs.has(ref)) {
            throw new Error(`Approval overrides unknown ref "${ref}".`);
        }
    }

    /** @type {ManifestRow[]} */
    const resolvedRows = [];
    /** @type {ExecutionStep[]} */
    const steps = [];
    const excludedRefs = [];
    const keepRefs = [];

    for (const source of rows) {
        const row = { ...source };
        const override = overrides.get(row.ref);
        if (override) {
            row.action = override.action;
            if (override.action === "Move") {
                row.destinationPath = String(override.destinationPath ?? "").trim();
                row.destinationId = resolveFolderId(folderMap, row.destinationPath);
                row.deletionBucket = null;
                row.executable = true;
            } else if (override.action === "Delete") {
                row.destinationPath = null;
                row.destinationId = null;
                row.deletionBucket = DELETE_BUCKET;
                row.executable = true;
            } else {
                row.destinationPath = null;
                row.destinationId = null;
                row.deletionBucket = null;
                row.executable = false;
            }
        }

        if (exclusions.has(row.ref)) {
            row.status = "skipped";
            row.executable = false;
            excludedRefs.push(row.ref);
            resolvedRows.push(row);
            continue;
        }

        if (row.action === "Keep") {
            row.status = "skipped";
            keepRefs.push(row.ref);
            resolvedRows.push(row);
            continue;
        }

        // Move or Delete row that is not excluded: queue it for execution.
        steps.push({
            ref: row.ref,
            id: row.id,
            action: row.action,
            destinationId: row.destinationId,
            destinationPath: row.destinationPath,
            subject: row.subject,
            sender: row.sender,
            receivedDateTime: row.receivedDateTime,
            previewFingerprint: row.previewFingerprint,
        });
        resolvedRows.push(row);
    }

    return { steps, excludedRefs, keepRefs, rows: resolvedRows };
}

/**
 * Produce a stable key for the exact approval payload recorded on a manifest.
 * Array order is not semantically meaningful, so refs are sorted before
 * serialization. A resumed execution must present this same key.
 *
 * @param {ApprovalPayload} approval
 * @returns {string}
 */
export function approvalKey(approval) {
    if (!approval || approval.approveAll !== true) {
        throw new Error(
            "Execution requires an explicit approval payload with approveAll set to true.",
        );
    }
    const exclusions = [...(approval.exclusions ?? [])].map(String).sort();
    const overrides = [...(approval.overrides ?? [])]
        .map((override) => ({
            ref: String(override.ref),
            action: override.action,
            destinationPath:
                override.action === "Move"
                    ? String(override.destinationPath ?? "").trim()
                    : null,
        }))
        .sort((left, right) => left.ref.localeCompare(right.ref));
    return JSON.stringify({ approveAll: true, exclusions, overrides });
}

/**
 * @typedef {Pick<ManifestRow, "ref"|"id"|"conversationId"|"subject"|"sender"|"receivedDateTime"|"previewFingerprint"> & (
 *   {type: "CreateDraft", proposal: NonNullable<ManifestRow["responseProposal"]>} |
 *   {type: "CreateTask"|"Unsubscribe", proposal: NonNullable<ManifestRow["taskProposal"]>}
 * )} AttentionStep
 */

/** @typedef {{steps: AttentionStep[], excluded: Array<{ref: string, reason: string}>}} AttentionPlan */

/**
 * Plan separately approved attention writes. The caller must choose at least
 * one write type and may narrow it to explicit refs.
 *
 * @param {ManifestRow[]} rows
 * @param {{approveDrafts?: boolean, approveTasks?: boolean, approveUnsubscribes?: boolean, refs?: string[]}} approval
 * @returns {AttentionPlan}
 */
export function planAttentionExecution(rows, approval) {
    if (
        !approval ||
        (approval.approveDrafts !== true &&
            approval.approveTasks !== true &&
            approval.approveUnsubscribes !== true)
    ) {
        throw new Error(
            "Attention execution requires approveDrafts, approveTasks, or approveUnsubscribes set to true.",
        );
    }
    const requestedRefs = approval.refs?.map(String) ?? [];
    const selected = requestedRefs.length > 0 ? new Set(requestedRefs) : null;
    if (selected && selected.size !== requestedRefs.length) {
        throw new Error("Attention approval refs must not contain duplicates.");
    }
    const knownRefs = new Set(rows.map((row) => row.ref));
    for (const ref of selected ?? []) {
        if (!knownRefs.has(ref)) {
            throw new Error(`Attention approval references unknown ref "${ref}".`);
        }
    }

    /** @type {AttentionStep[]} */
    const steps = [];
    const excluded = [];
    for (const row of rows) {
        if (selected && !selected.has(row.ref)) {
            continue;
        }
        if (row.attentionStatus === "success") {
            continue;
        }
        if (row.attention === "Reply" && approval.approveDrafts === true) {
            if (row.responseProposal?.status !== "Ready" || !row.responseProposal.body) {
                excluded.push({
                    ref: row.ref,
                    reason: "The response proposal still needs input.",
                });
                continue;
            }
            steps.push({
                ref: row.ref,
                id: row.resolvedMessageId ?? row.id,
                conversationId: row.conversationId,
                type: "CreateDraft",
                proposal: row.responseProposal,
                subject: row.subject,
                sender: row.sender,
                receivedDateTime: row.receivedDateTime,
                previewFingerprint: row.previewFingerprint,
            });
        } else if (
            row.attention === "TakeAction" &&
            approval.approveTasks === true
        ) {
            if (row.taskProposal?.status !== "Ready") {
                excluded.push({
                    ref: row.ref,
                    reason: "The follow-up task proposal is not ready.",
                });
                continue;
            }
            steps.push({
                ref: row.ref,
                id: row.resolvedMessageId ?? row.id,
                conversationId: row.conversationId,
                type: "CreateTask",
                proposal: row.taskProposal,
                subject: row.subject,
                sender: row.sender,
                receivedDateTime: row.receivedDateTime,
                previewFingerprint: row.previewFingerprint,
            });
        } else if (
            row.attention === "TakeAction" &&
            approval.approveUnsubscribes === true &&
            isUnsubscribeCandidate(row)
        ) {
            /** @type {NonNullable<ManifestRow["taskProposal"]>} */
            const proposal = {
                status: "Ready",
                title: "Unsubscribe from this list",
                notes:
                    row.suggestedAction ||
                    row.taskProposal?.notes ||
                    `Unsubscribe from ${row.sender ?? row.subject}.`,
            };
            steps.push({
                ref: row.ref,
                id: row.resolvedMessageId ?? row.id,
                conversationId: row.conversationId,
                type: "Unsubscribe",
                proposal,
                subject: row.subject,
                sender: row.sender,
                receivedDateTime: row.receivedDateTime,
                previewFingerprint: row.previewFingerprint,
            });
        }
    }
    return { steps, excluded };
}

/**
 * @param {ManifestRow} row
 * @returns {boolean}
 */
export function isUnsubscribeCandidate(row) {
    const text = [
        row.suggestedAction,
        row.taskProposal?.title,
        row.taskProposal?.notes,
        row.summary,
        row.rationale,
    ]
        .filter(Boolean)
        .join(" ");
    return /unsubscribe|opt[- ]?out|optout|remove me from this list/i.test(text);
}

/**
 * Stable identity for a separately approved attention-action payload.
 *
 * @param {{approveDrafts?: boolean, approveTasks?: boolean, approveUnsubscribes?: boolean, refs?: string[]}} approval
 * @returns {string}
 */
export function attentionApprovalKey(approval) {
    if (
        !approval ||
        (approval.approveDrafts !== true &&
            approval.approveTasks !== true &&
            approval.approveUnsubscribes !== true)
    ) {
        throw new Error(
            "Attention execution requires approveDrafts, approveTasks, or approveUnsubscribes set to true.",
        );
    }
    return JSON.stringify({
        approveDrafts: approval.approveDrafts === true,
        approveTasks: approval.approveTasks === true,
        approveUnsubscribes: approval.approveUnsubscribes === true,
        refs: [...(approval.refs ?? [])].map(String).sort(),
    });
}

/**
 * Checkpoint one draft/task outcome without changing mailbox-cleanup state.
 *
 * @param {ManifestRow} row
 * @param {{status: "success"|"failed"|"unresolved"|"unsupported", error?: string|null, completedAt?: string}} outcome
 * @returns {ManifestRow}
 */
export function applyAttentionOutcome(row, outcome) {
    return {
        ...row,
        attentionStatus: outcome.status,
        attentionAttempts: (row.attentionAttempts ?? 0) + 1,
        attentionError: outcome.error ?? null,
        attentionCompletedAt: outcome.completedAt ?? new Date().toISOString(),
    };
}

/** Largest number of WorkIQ mutations handled by one sequential subagent. */
export const WORKIQ_WRITE_CHUNK = 20;

/**
 * Partition execution steps into ordered, fixed-size chunks for WorkIQ writes.
 * The chunks are processed one at a time (never concurrently) to avoid
 * overlapping mailbox mutations; the order returned here defines that sequence.
 *
 * @param {ExecutionStep[]} steps
 * @param {number} [size]
 * @returns {ExecutionStep[][]}
 */
export function planWorkiqChunks(steps, size = WORKIQ_WRITE_CHUNK) {
    const width = Number.isInteger(size) && size > 0 ? size : WORKIQ_WRITE_CHUNK;
    /** @type {ExecutionStep[][]} */
    const chunks = [];
    for (let index = 0; index < steps.length; index += width) {
        chunks.push(steps.slice(index, index + width));
    }

    return chunks;
}

/**
 * Stable journal identity for the exact WorkIQ refs in one execution chunk.
 * It must not depend on the chunk's position because the pending list shrinks
 * after checkpoints and is rebuilt during resume.
 *
 * @param {ExecutionStep[]} steps
 * @returns {string}
 */
export function workiqChunkJournalKey(steps) {
    const digest = createHash("sha256")
        .update(steps.map((step) => step.ref).join("\0"))
        .digest("hex")
        .slice(0, 16);
    return `exec-workiq-chunk-${digest}-v2`;
}

/**
 * Whether a row is in a terminal state that a resume must not re-execute.
 *
 * @param {ManifestRow} row
 * @returns {boolean}
 */
export function isRowResolved(row) {
    return RESOLVED_STATUSES.includes(row.status);
}

/**
 * Select the execution steps that still need work on a fresh or resumed run.
 * A step is skipped when its manifest row is already resolved.
 *
 * @param {ExecutionStep[]} steps
 * @param {ManifestRow[]} rows
 * @returns {ExecutionStep[]}
 */
export function pendingSteps(steps, rows) {
    const byRef = new Map(rows.map((row) => [row.ref, row]));
    return steps.filter((step) => {
        const row = byRef.get(step.ref);
        return row ? !isRowResolved(row) : true;
    });
}

/**
 * Merge a definitive per-item outcome into a row, returning a new row. Used to
 * checkpoint outcomes into the manifest after each write.
 *
 * @param {ManifestRow} row
 * @param {{status: string, error?: string|null, resolvedMessageId?: string|null, completedAt?: string}} outcome
 * @returns {ManifestRow}
 */
export function applyOutcome(row, outcome) {
    return {
        ...row,
        status: outcome.status,
        attempts: row.attempts + 1,
        lastError: outcome.error ?? null,
        resolvedMessageId: outcome.resolvedMessageId ?? row.resolvedMessageId ?? null,
        completedAt: outcome.completedAt ?? new Date().toISOString(),
    };
}

/**
 * Record a post-write verification without changing execution attempts.
 *
 * @param {ManifestRow} row
 * @param {{status: "verified"|"unresolved", error?: string|null}} verification
 * @returns {ManifestRow & {verificationStatus: string, verificationError: string|null, verifiedAt: string}}
 */
export function applyVerification(row, verification) {
    return {
        ...row,
        verificationStatus: verification.status,
        verificationError: verification.error ?? null,
        verifiedAt: new Date().toISOString(),
    };
}

/**
 * Summarize a manifest for the conversation. Deliberately excludes opaque
 * mailbox and folder IDs; the durable manifest on disk is the source of truth.
 *
 * @param {any} manifest
 * @returns {any}
 */
export function summarizeForConversation(manifest) {
    /** @type {ManifestRow[]} */
    const rows = manifest.rows ?? [];
    const byAction = { Move: 0, Delete: 0, Keep: 0 };
    const byAttention = {
        None: 0,
        Summarize: 0,
        Reply: 0,
        TakeAction: 0,
        Verify: 0,
    };
    const byPriority = { Critical: 0, High: 0, Normal: 0, Low: 0 };
    /** @type {Map<string, {destination: string, count: number, sampleRefs: string[]}>} */
    const groups = new Map();
    const moves = [];
    const deletes = [];
    const keeps = [];
    /**
     * @type {Record<Exclude<ManifestRow["attention"], "None">, Array<
     *   Pick<ManifestRow, "ref"|"subject"|"sender"|"priority"|"protection"|"summary"|"suggestedAction"> &
     *   {received: string, responseProposal?: ManifestRow["responseProposal"]}
     * >>}
     */
    const digest = { Verify: [], Reply: [], TakeAction: [], Summarize: [] };
    const protectedItems = [];
    const lowConfidence = [];

    for (const row of rows) {
        byAction[row.action] = (byAction[row.action] ?? 0) + 1;
        const attention = row.attention ?? "None";
        const priority = row.priority ?? "Normal";
        byAttention[attention] = (byAttention[attention] ?? 0) + 1;
        byPriority[priority] = (byPriority[priority] ?? 0) + 1;
        const brief = {
            ref: row.ref,
            subject: row.subject,
            sender: row.sender,
            received: row.receivedDateTime,
        };
        if (row.action === "Move") {
            const key = row.destinationPath ?? "(unspecified)";
            const group = groups.get(key) ?? {
                destination: key,
                count: 0,
                sampleRefs: [],
            };
            group.count += 1;
            if (group.sampleRefs.length < 5) {
                group.sampleRefs.push(row.ref);
            }
            groups.set(key, group);
            moves.push({ ...brief, destinationPath: key });
        } else if (row.action === "Delete") {
            deletes.push(brief);
        } else {
            keeps.push(brief);
        }
        if (attention !== "None" && digest[attention]) {
            digest[attention].push({
                ...brief,
                priority,
                protection: row.protection ?? "None",
                summary: row.summary ?? row.subject,
                suggestedAction: row.suggestedAction ?? null,
                ...(attention === "Reply"
                    ? { responseProposal: row.responseProposal ?? null }
                    : {}),
            });
        }
        if ((row.protection ?? "None") !== "None") {
            protectedItems.push({
                ...brief,
                protection: row.protection,
                disposition: row.action,
            });
        }
        if (row.needsReview || row.confidence === "Low") {
            lowConfidence.push({
                ...brief,
                disposition: row.action,
                attention,
                adjustments: row.safetyAdjustments ?? [],
            });
        }
    }

    const moveGroups = [...groups.values()];
    const destinationSummary = moveGroups
        .map((group) => `${group.destination} (${group.count})`)
        .join(", ");
    const priorityRank = { Critical: 0, High: 1, Normal: 2, Low: 3 };
    for (const entries of Object.values(digest)) {
        entries.sort(
            (left, right) =>
                (priorityRank[left.priority] ?? 9) - (priorityRank[right.priority] ?? 9) ||
                String(left.received).localeCompare(String(right.received)),
        );
    }
    const recommendation =
        `Reviewed ${rows.length} messages. Recommend moving ${byAction.Move}, ` +
        `deleting ${byAction.Delete}, and keeping ${byAction.Keep}.` +
        ` Attention: ${byAttention.Verify} verify, ${byAttention.Reply} reply, ` +
        `${byAttention.TakeAction} take action, and ${byAttention.Summarize} summarize.` +
        (destinationSummary ? ` Move destinations: ${destinationSummary}.` : "") +
        " No mailbox changes have been applied.";
    const cleanupArgs = {
        batchId: manifest.batchId,
        expectedRevision: manifest.revision,
        approval: { approveAll: true },
    };
    const attentionRefs = rows
        .filter(
            (row) =>
                (row.attention === "Reply" &&
                    row.responseProposal?.status === "Ready") ||
                (row.attention === "TakeAction" && row.taskProposal?.status === "Ready"),
        )
        .map((row) => row.ref);
    const attentionArgs = {
        batchId: manifest.batchId,
        expectedRevision: manifest.revision,
        attentionApproval: {
            approveDrafts: rows.some(
                (row) =>
                    row.attention === "Reply" &&
                    row.responseProposal?.status === "Ready",
            ),
            approveTasks: rows.some(
                (row) =>
                    row.attention === "TakeAction" &&
                    row.taskProposal?.status === "Ready",
            ),
            refs: attentionRefs,
        },
    };

    return {
        summary: recommendation,
        nextSteps: [
            "Review the prioritized attention digest and proposed responses.",
            `Review the ${protectedItems.length} protected and ${lowConfidence.length} low-confidence recommendation(s).`,
            "Adjust individual recommendations with approval.exclusions or approval.overrides if needed.",
            `After explicit user approval, run email-execute-batch with ${JSON.stringify(cleanupArgs)} to apply mailbox cleanup.`,
            attentionRefs.length > 0
                ? "Approve drafts/tasks in a separate email-execute-batch invocation; use the latest returned revision if cleanup runs first."
                : "No draft or task proposals are ready for approval.",
        ],
        batchId: manifest.batchId,
        revision: manifest.revision,
        mailbox: { provider: manifest.mailbox?.provider, alias: manifest.mailbox?.alias },
        source: manifest.source?.folderDisplay ?? null,
        dateRange: {
            first: manifest.boundary?.firstTimestamp ?? null,
            last: manifest.boundary?.lastTimestamp ?? null,
        },
        reviewed: rows.length,
        counts: byAction,
        dispositionCounts: byAction,
        attentionCounts: byAttention,
        priorityCounts: byPriority,
        moveGroups,
        moves,
        deletes,
        keptCount: keeps.length,
        digest,
        protectedItems,
        lowConfidence,
        proposedResponses: digest.Reply,
        uncertain: lowConfidence.slice(0, 10),
        executionRequest: {
            workflow: "email-execute-batch",
            args: cleanupArgs,
        },
        attentionExecutionRequest:
            attentionRefs.length > 0
                ? {
                      workflow: "email-execute-batch",
                      args: attentionArgs,
                  }
                : null,
        approval:
            `After explicit user approval, run email-execute-batch with batchId "${manifest.batchId}" and expectedRevision ${manifest.revision} ` +
            "to approve mailbox cleanup. Drafts/tasks require a separate attentionApproval invocation.",
    };
}

/**
 * Summarize execution outcomes honestly, separating success, already-resolved,
 * failed, and unresolved rows.
 *
 * @param {ManifestRow[]} rows
 * @returns {any}
 */
export function summarizeExecution(rows) {
    /** @type {Record<string, Array<Record<string, unknown>>>} */
    const buckets = {
        success: [],
        already_resolved: [],
        failed: [],
        unresolved: [],
        skipped: [],
        pending: [],
    };
    for (const row of rows) {
        const bucket = buckets[row.status] ?? (buckets[row.status] = []);
        bucket.push({
            ref: row.ref,
            action: row.action,
            subject: row.subject,
            error: row.lastError ?? null,
        });
    }
    const executed = rows.filter((row) => row.executable);
    const done = executed.filter((row) => isRowResolved(row)).length;
    const unverified = rows
        .filter((row) => row.executable && row.verificationStatus !== "verified")
        .map((row) => ({
            ref: row.ref,
            action: row.action,
            subject: row.subject,
            error: row.verificationError ?? "Final mailbox state was not verified.",
        }));
    const complete = done === executed.length && unverified.length === 0;
    const counts = {
        success: buckets.success.length,
        already_resolved: buckets.already_resolved.length,
        failed: buckets.failed.length,
        unresolved: buckets.unresolved.length,
        skipped: buckets.skipped.length,
        pending: buckets.pending.filter((row) => row.action !== "Keep").length,
        unverified: unverified.length,
    };
    return {
        summary: complete
            ? `Completed the approved email cleanup: ${counts.success} succeeded, ` +
              `${counts.already_resolved} were already resolved, and ${counts.skipped} were skipped.`
            : `Email cleanup is incomplete: ${counts.failed} failed, ${counts.unresolved} are unresolved, ` +
              `${counts.pending} are pending, and ${counts.unverified} are unverified.`,
        nextSteps: complete
            ? ["No further action is required for this batch."]
            : ["Review the reported failures and unresolved items, then resume this batch."],
        complete,
        counts: {
            ...counts,
        },
        failed: buckets.failed,
        unresolved: buckets.unresolved,
        unverified,
    };
}

/**
 * Summarize separately approved draft/task outcomes and retain unsupported or
 * unresolved items in a visible action queue.
 *
 * @param {ManifestRow[]} rows
 * @param {Array<{ref: string, reason: string}>} [excluded]
 * @returns {any}
 */
export function summarizeAttentionExecution(rows, excluded = []) {
    const relevant = rows.filter((row) =>
        ["Reply", "TakeAction"].includes(row.attention),
    );
    /** @type {Record<Exclude<ManifestRow["attentionStatus"], "not_applicable">, number> & {not_applicable?: number}} */
    const counts = {
        success: 0,
        failed: 0,
        unresolved: 0,
        unsupported: 0,
        pending: 0,
    };
    const actionQueue = [];
    for (const row of relevant) {
        const status = row.attentionStatus ?? "pending";
        counts[status] = (counts[status] ?? 0) + 1;
        if (status !== "success") {
            actionQueue.push({
                ref: row.ref,
                attention: row.attention,
                subject: row.subject,
                priority: row.priority ?? "Normal",
                status,
                error: row.attentionError ?? null,
                proposal:
                    row.attention === "Reply"
                        ? row.responseProposal
                        : row.taskProposal,
            });
        }
    }
    const complete =
        counts.failed === 0 &&
        counts.unresolved === 0 &&
        counts.unsupported === 0 &&
        counts.pending === 0;
    return {
        summary: complete
            ? `Completed approved attention actions: ${counts.success} succeeded.`
            : `Attention actions remain queued: ${counts.unsupported} unsupported, ` +
              `${counts.failed} failed, ${counts.unresolved} unresolved, and ${counts.pending} pending.`,
        complete,
        counts,
        excluded,
        actionQueue,
    };
}
