// Personal-mailbox provider adapter for the email cleanup workflows.
//
// Personal mailboxes hold their own Microsoft Graph credentials in this
// extension, so the workflow can call Graph programmatically here rather than
// delegating reads and writes to a subagent. WorkIQ, by contrast, keeps its
// credentials out of extension code, so its provider work runs through
// workflow-owned agents that use the WorkIQ tools (see email-workflows.mjs).

import { graphBatchWithRetry, graphRequest } from "./graph.mjs";

const MESSAGE_SELECT =
    "id,conversationId,subject,from,receivedDateTime,isRead,importance,bodyPreview,parentFolderId,hasAttachments";
const GRAPH_BATCH_SIZE = 20;

/**
 * @typedef {Object} PersonalAccount
 * @property {string} alias
 * @property {string} id
 * @property {string} [address]
 */

/** @typedef {{subject: string, sender: string|import("./graph.mjs").GraphRecipient|null, receivedDateTime: string, previewFingerprint: string}} ExactMessageMatch */

/**
 * Build a folder map from full display path to folder ID by walking the whole
 * mail-folder tree, including child folders. Display names are not globally
 * unique, so destinations are keyed by full path.
 *
 * @param {PersonalAccount} account
 * @param {typeof graphRequest} [request]
 * @returns {Promise<Array<{path: string, id: string, displayName: string}>>}
 */
export async function mapFoldersRecursively(account, request = graphRequest) {
    /** @type {Array<{path: string, id: string, displayName: string}>} */
    const result = [];

    /**
     * @param {string} path
     * @param {string} prefix
     */
    async function walk(path, prefix) {
        let next = path;
        while (next) {
            const body = await request(account, next);
            for (const folder of body.value ?? []) {
                const fullPath = prefix
                    ? `${prefix}/${folder.displayName}`
                    : folder.displayName;
                result.push({ path: fullPath, id: folder.id, displayName: folder.displayName });
                if ((folder.childFolderCount ?? 0) > 0) {
                    await walk(
                        `/me/mailFolders/${encodeURIComponent(folder.id)}/childFolders?$select=id,displayName,childFolderCount&$top=100`,
                        fullPath,
                    );
                }
            }
            next = normalizeNextLink(body["@odata.nextLink"]);
        }
    }

    await walk(
        "/me/mailFolders?$select=id,displayName,childFolderCount&$top=100",
        "",
    );
    return result;
}

/**
 * @param {string|undefined} nextLink
 * @returns {string}
 */
function normalizeNextLink(nextLink) {
    if (!nextLink) {
        return "";
    }
    const url = new URL(nextLink);
    return `${url.pathname.slice("/v1.0".length)}${url.search}`;
}

/**
 * Fetch messages from a source folder oldest-first, following the opaque
 * `@odata.nextLink` cursor. Never uses `$skip`. Stops once at least `minCount`
 * messages have been gathered, but always returns whole pages so the caller can
 * resolve timestamp-boundary collisions.
 *
 * @param {PersonalAccount} account
 * @param {string} folderId
 * @param {number} minCount
 * @param {number} [pageSize]
 * @param {string|null} [afterTimestamp] Only include messages strictly after
 *   this completed review boundary.
 * @returns {Promise<Array<Record<string, any>>>}
 */
export async function fetchOldest(
    account,
    folderId,
    minCount,
    pageSize = 50,
    afterTimestamp = null,
) {
    const query = new URLSearchParams({
        $select: MESSAGE_SELECT,
        $orderby: "receivedDateTime asc",
        $top: String(pageSize),
    });
    if (afterTimestamp) {
        query.set("$filter", `receivedDateTime gt ${afterTimestamp}`);
    }
    let next = `/me/mailFolders/${encodeURIComponent(folderId)}/messages?${query}`;
    /** @type {Array<Record<string, any>>} */
    const messages = [];
    const seen = new Set();
    let boundaryTimestamp = null;

    while (next) {
        const body = await graphRequest(account, next);
        for (const message of body.value ?? []) {
            const id = String(message.id ?? "");
            if (!id || seen.has(id)) {
                continue;
            }
            const received = String(message.receivedDateTime ?? "");
            if (!received) {
                throw new Error("Microsoft Graph returned a message without receivedDateTime.");
            }
            if (boundaryTimestamp && received !== boundaryTimestamp) {
                return messages;
            }

            seen.add(id);
            messages.push(message);
            if (messages.length === minCount) {
                boundaryTimestamp = received;
            }
        }
        next = normalizeNextLink(body["@odata.nextLink"]);
    }
    return messages;
}

/**
 * Fetch bounded source context for response drafting. Full message bodies are
 * never persisted by the workflow; they are supplied only to drafting agents.
 *
 * @param {PersonalAccount} account
 * @param {string[]} messageIds
 * @returns {Promise<Map<string, Record<string, any>>>}
 */
export async function fetchMessageContexts(account, messageIds) {
    const contexts = new Map();
    for (let offset = 0; offset < messageIds.length; offset += GRAPH_BATCH_SIZE) {
        const group = messageIds.slice(offset, offset + GRAPH_BATCH_SIZE);
        const responses = await graphBatchWithRetry(
            account,
            group.map((id, index) => ({
                id: String(index),
                method: "GET",
                url:
                    `/me/messages/${encodeURIComponent(id)}` +
                    "?$select=id,conversationId,subject,from,toRecipients,ccRecipients,body,bodyPreview",
            })),
        );
        for (const response of responses) {
            const id = group[Number(response.id)];
            if (
                !id ||
                response.outcome === "unknown" ||
                response.status < 200 ||
                response.status >= 300
            ) {
                continue;
            }
            const message = response.body ?? {};
            contexts.set(id, {
                subject: message.subject ?? "(no subject)",
                from: message.from?.emailAddress ?? null,
                toRecipients: (message.toRecipients ?? []).map((recipient) => recipient.emailAddress),
                ccRecipients: (message.ccRecipients ?? []).map((recipient) => recipient.emailAddress),
                bodyType: message.body?.contentType ?? null,
                body: String(message.body?.content ?? message.bodyPreview ?? "").slice(
                    0,
                    12_000,
                ),
            });
        }
    }
    return contexts;
}

/**
 * Resolve a source folder to its ID and display name. Accepts a well-known
 * name (such as "inbox") or an exact folder ID.
 *
 * @param {PersonalAccount} account
 * @param {string} folder
 * @returns {Promise<{id: string, folderDisplay: string}>}
 */
export async function resolveSourceFolder(account, folder) {
    const body = await graphRequest(
        account,
        `/me/mailFolders/${encodeURIComponent(folder)}?$select=id,displayName`,
    );
    return { id: body.id, folderDisplay: body.displayName ?? folder };
}

/**
 * Move one message to a destination folder. Returns the new message ID on
 * success. Throws on failure so the workflow can record a definitive outcome.
 *
 * @param {PersonalAccount} account
 * @param {string} messageId
 * @param {string} destinationId
 * @returns {Promise<string|null>}
 */
export async function moveMessage(account, messageId, destinationId) {
    const body = await graphRequest(
        account,
        `/me/messages/${encodeURIComponent(messageId)}/move`,
        {
            method: "POST",
            body: JSON.stringify({ destinationId }),
        },
    );
    return body?.id ?? null;
}

/**
 * Delete one message to Deleted Items.
 *
 * @param {PersonalAccount} account
 * @param {string} messageId
 * @returns {Promise<void>}
 */
export async function deleteMessage(account, messageId) {
    await graphRequest(account, `/me/messages/${encodeURIComponent(messageId)}`, {
        method: "DELETE",
    });
}

/**
 * Unsubscribe a message from a mailing list when the provider exposes that
 * action. Graph returns an empty or accepted response on success.
 *
 * @param {PersonalAccount} account
 * @param {string} messageId
 * @returns {Promise<void>}
 */
export async function unsubscribeMessage(account, messageId) {
    await graphRequest(
        account,
        `/me/messages/${encodeURIComponent(messageId)}/unsubscribe`,
        {
            method: "POST",
            body: JSON.stringify({}),
        },
    );
}

/**
 * Whether a message is still present in the source folder. Used to reconcile
 * ambiguous or response-less writes before a retry and to verify final state.
 *
 * @param {PersonalAccount} account
 * @param {string} folderId
 * @param {string} messageId
 * @returns {Promise<boolean>}
 */
export async function messageInFolder(account, folderId, messageId) {
    try {
        const body = await graphRequest(
            account,
            `/me/messages/${encodeURIComponent(messageId)}?$select=id,parentFolderId`,
        );
        return body?.parentFolderId === folderId;
    } catch (error) {
        if (isNotFound(error)) {
            return false;
        }
        throw error;
    }
}

/**
 * Find exact matches for a reviewed message in a folder using a narrow
 * timestamp query and local stable-field comparison.
 *
 * @param {PersonalAccount} account
 * @param {string} folderId
 * @param {ExactMessageMatch} expected
 * @returns {Promise<Array<{id: string}>>}
 */
export async function findExactInFolder(account, folderId, expected) {
    const query = new URLSearchParams({
        $select: MESSAGE_SELECT,
        $filter: `receivedDateTime eq ${expected.receivedDateTime}`,
        $top: "50",
    });
    const body = await graphRequest(
        account,
        `/me/mailFolders/${encodeURIComponent(folderId)}/messages?${query}`,
    );
    return (body.value ?? [])
        .filter((/** @type {any} */ message) => {
            const sender = message.from?.emailAddress?.address ?? null;
            const fingerprint = String(message.bodyPreview ?? "")
                .replace(/\s+/g, " ")
                .trim()
                .slice(0, 64);
            const expectedSender =
                typeof expected.sender === "string"
                    ? expected.sender
                    : expected.sender?.emailAddress?.address ?? null;
            return (
                String(message.subject ?? "(no subject)") === expected.subject &&
                sender === expectedSender &&
                String(message.receivedDateTime ?? "") === expected.receivedDateTime &&
                fingerprint === expected.previewFingerprint
            );
        })
        .map((/** @type {any} */ message) => ({ id: String(message.id) }));
}

/**
 * Fetch message locations through Microsoft Graph JSON batching.
 *
 * @param {PersonalAccount} account
 * @param {Array<{key: string, id: string}>} probes
 * @returns {Promise<Map<string, {status: "found"|"missing"|"error"|"unknown", parentFolderId: string|null, error: string|null}>>}
 */
export async function getMessageLocations(account, probes) {
    const locations = new Map();
    for (let offset = 0; offset < probes.length; offset += GRAPH_BATCH_SIZE) {
        const group = probes.slice(offset, offset + GRAPH_BATCH_SIZE);
        const responses = await graphBatchWithRetry(
            account,
            group.map((probe, index) => ({
                id: String(index),
                method: "GET",
                url: `/me/messages/${encodeURIComponent(probe.id)}?$select=id,parentFolderId`,
            })),
        );
        for (const response of responses) {
            const probe = group[Number(response.id)];
            if (!probe) {
                continue;
            }
            if (response.outcome === "unknown") {
                locations.set(probe.key, {
                    status: "unknown",
                    parentFolderId: null,
                    error:
                        response.body?.error?.message ??
                        "Microsoft Graph did not report a definitive location.",
                });
            } else if (response.status >= 200 && response.status < 300) {
                locations.set(probe.key, {
                    status: "found",
                    parentFolderId: response.body?.parentFolderId ?? null,
                    error: null,
                });
            } else if (response.status === 404) {
                locations.set(probe.key, {
                    status: "missing",
                    parentFolderId: null,
                    error: null,
                });
            } else {
                locations.set(probe.key, {
                    status: "error",
                    parentFolderId: null,
                    error: response.body?.error?.message ?? `HTTP ${response.status}`,
                });
            }
        }
    }
    return locations;
}

/**
 * Execute up to any number of independent Move/Delete steps using Graph JSON
 * batches of 20. Graph executes each subrequest independently and returns a
 * per-item outcome, including the new ID assigned by Move.
 *
 * @param {PersonalAccount} account
 * @param {Array<{ref: string, id: string, action: "Move"|"Delete", destinationId: string|null}>} steps
 * @param {typeof graphRequest} [request]
 * @param {AbortSignal} [signal]
 * @param {(completed: number, total: number) => void} [onProgress]
 * @returns {Promise<Array<{ref: string, status: string, error: string|null, resolvedMessageId: string|null}>>}
 */
export async function executeMessageSteps(account, steps, request = graphRequest, signal, onProgress) {
    const outcomes = [];
    for (let offset = 0; offset < steps.length; offset += GRAPH_BATCH_SIZE) {
        if (signal?.aborted) {
            outcomes.push(...steps.slice(offset).map((step) => ({
                ref: step.ref,
                status: "cancelled",
                error: "Stopped before this batch was sent.",
                resolvedMessageId: null,
            })));
            onProgress?.(outcomes.length, steps.length);
            break;
        }
        const group = steps.slice(offset, offset + GRAPH_BATCH_SIZE);
        /** @type {typeof graphRequest} */
        const cancellableRequest = (target, path, options = {}) =>
            request(target, path, { ...options, signal });
        const responses = await graphBatchWithRetry(
            account,
            group.map((step, index) => {
                const encodedId = encodeURIComponent(step.id);
                return step.action === "Move"
                    ? {
                          id: String(index),
                          method: "POST",
                          url: `/me/messages/${encodedId}/move`,
                          headers: { "Content-Type": "application/json" },
                          body: { destinationId: step.destinationId },
                      }
                    : {
                          id: String(index),
                          method: "DELETE",
                          url: `/me/messages/${encodedId}`,
                      };
            }),
            cancellableRequest,
        );
        const byRef = new Map();
        for (const response of responses) {
            const step = group[Number(response.id)];
            if (!step) {
                continue;
            }
            const unknown = response.outcome === "unknown";
            const succeeded = response.status >= 200 && response.status < 300;
            byRef.set(step.ref, {
                ref: step.ref,
                status: unknown ? "unresolved" : succeeded ? "success" : "failed",
                error:
                    unknown || !succeeded
                        ? response.body?.error?.message ??
                          (unknown
                              ? "Microsoft Graph did not report a definitive outcome."
                              : `HTTP ${response.status}`)
                        : null,
                resolvedMessageId:
                    succeeded && step.action === "Move" ? response.body?.id ?? null : null,
            });
        }
        outcomes.push(
            ...group.map(
                (step) =>
                    byRef.get(step.ref) ?? {
                        ref: step.ref,
                        status: "unresolved",
                        error: "Microsoft Graph omitted the batch response.",
                        resolvedMessageId: null,
                    },
            ),
        );
        onProgress?.(outcomes.length, steps.length);
    }
    return outcomes;
}

/**
 * @param {unknown} error
 * @returns {boolean}
 */
export function isNotFound(error) {
    const message = error instanceof Error ? error.message : String(error);
    return /\b404\b|ErrorItemNotFound|not found/i.test(message);
}

/**
 * Build a provider object whose method surface matches what the execute workflow
 * needs, bound to one personal account. This keeps the workflow body agnostic to
 * how personal I/O is performed.
 *
 * @param {PersonalAccount} account
 */
export function createPersonalProvider(account) {
    return {
        account,
        mapFolders: () => mapFoldersRecursively(account),
        /**
         * @param {string} folderId
         * @param {number} minCount
         * @param {string|null} [afterTimestamp]
         */
        fetchOldest: (folderId, minCount, afterTimestamp = null) =>
            fetchOldest(account, folderId, minCount, 50, afterTimestamp),
        /** @param {string[]} messageIds */
        fetchContexts: (messageIds) => fetchMessageContexts(account, messageIds),
        /** @param {string} folder */
        resolveSourceFolder: (folder) => resolveSourceFolder(account, folder),
        /**
         * @param {string} messageId
         * @param {string} destinationId
         */
        move: (messageId, destinationId) => moveMessage(account, messageId, destinationId),
        /** @param {string} messageId */
        delete: (messageId) => deleteMessage(account, messageId),
        /**
         * @param {string} folderId
         * @param {string} messageId
         */
        messageInFolder: (folderId, messageId) =>
            messageInFolder(account, folderId, messageId),
        /**
         * @param {string} folderId
         * @param {ExactMessageMatch} expected
         */
        findExactInFolder: (folderId, expected) =>
            findExactInFolder(account, folderId, expected),
        /**
         * @param {Array<{key: string, id: string}>} probes
         */
        messageLocations: (probes) => getMessageLocations(account, probes),
        /**
         * @param {Array<{ref: string, id: string, action: "Move"|"Delete", destinationId: string|null}>} steps
         */
        executeSteps: (steps) => executeMessageSteps(account, steps),
    };
}

/**
 * @param {unknown} value
 * @returns {value is Record<string, any>}
 */
function isObject(value) {
    return typeof value === "object" && value !== null && !Array.isArray(value);
}

/**
 * Build a WorkIQ provider that standardizes the mailbox operations the workflows
 * need without exposing the raw provider-specific details in callers. WorkIQ
 * credentials remain outside this extension, so every method is implemented as a
 * bounded, explicit agent action.
 *
 * @param {import("@microsoft/copilot-sdk/extension").WorkflowContext} ctx
 * @param {{provider: "workiq", alias: string}} [mailbox]
 */
export function createWorkiqProvider(ctx, mailbox = { provider: "workiq", alias: "workiq" }) {
    return {
        mailbox,
        mapFolders: async () => {
            const schema = {
                type: "object",
                required: ["folders"],
                properties: {
                    folders: {
                        type: "array",
                        items: {
                            type: "object",
                            required: ["path", "id"],
                            properties: {
                                path: { type: "string" },
                                id: { type: "string" },
                            },
                        },
                    },
                },
            };
            const output = await ctx.agent(
                [
                    "Using the WorkIQ mail tools, list the full mail-folder tree including child folders.",
                    'Return JSON {"folders":[{"path","id"}]} where path is the full display path from the root',
                    '(for example "Engagements/Contoso") and id is the exact WorkIQ folder id.',
                ].join("\n"),
                { label: "workiq-map-folders", schema },
            );
            if (!isObject(output) || !Array.isArray(output.folders)) {
                return [];
            }
            /** @type {unknown[]} */
            const folders = output.folders;
            return folders
                .filter(/** @returns {folder is {path: string, id: string}} */ (folder) =>
                    isObject(folder) && typeof folder.path === "string" && typeof folder.id === "string",
                )
                .map((folder) => ({ path: folder.path, id: folder.id }));
        },
        /**
         * @param {string} source
         * @param {number} minCount
         * @param {string|null} [afterTimestamp]
         */
        fetchOldest: async (source, minCount, afterTimestamp = null) => {
            const schema = {
                type: "object",
                required: ["messages"],
                properties: {
                    messages: {
                        type: "array",
                        items: {
                            type: "object",
                            required: ["id", "receivedDateTime"],
                            properties: {
                                id: { type: "string" },
                                receivedDateTime: { type: "string" },
                                conversationId: { type: "string" },
                                subject: { type: "string" },
                                from: { type: "string" },
                                bodyPreview: { type: "string" },
                                hasAttachments: { type: "boolean" },
                            },
                        },
                    },
                },
            };
            const output = await ctx.agent(
                [
                    "Using the WorkIQ mail tools, fetch the oldest messages from the source folder.",
                    `Folder: "${source}"`,
                    afterTimestamp
                        ? `Only include messages with receivedDateTime strictly later than ${afterTimestamp}.`
                        : "No lower timestamp boundary.",
                    "Order by receivedDateTime ascending, fetch consecutive pages as needed, and never use $skip.",
                    `Continue until at least ${minCount} unique messages are collected, then include any message sharing the boundary timestamp.`,
                    'Return JSON {"messages":[{"id","receivedDateTime","conversationId?","subject?","from?","bodyPreview?","hasAttachments?"}]}',
                    "where id is the exact WorkIQ message id and from is the sender address.",
                ].join("\n"),
                { label: "workiq-fetch-messages", schema },
            );
            if (!isObject(output) || !Array.isArray(output.messages)) {
                throw new Error("WorkIQ returned no messages for the requested folder.");
            }
            return output.messages.filter((message) => isObject(message));
        },
        /** @param {string[]} messageIds */
        fetchContexts: async (messageIds) => {
            if (!Array.isArray(messageIds) || messageIds.length === 0) {
                return new Map();
            }
            const schema = {
                type: "object",
                required: ["contexts"],
                properties: {
                    contexts: {
                        type: "array",
                        items: {
                            type: "object",
                            required: ["id"],
                            properties: {
                                id: { type: "string" },
                                subject: { type: "string" },
                                from: { type: "string" },
                                body: { type: "string" },
                            },
                        },
                    },
                },
            };
            const output = await ctx.agent(
                [
                    "Using only read-only WorkIQ mail fetches, return the exact message context needed for reply drafting.",
                    "Do not invent fields or fetch unrelated messages.",
                    "Message ids:",
                    JSON.stringify(messageIds),
                    'Return JSON {"contexts":[{"id","subject","from","body"}]}.',
                ].join("\n"),
                { label: "workiq-fetch-contexts", schema },
            );
            const contexts = new Map();
            if (isObject(output) && Array.isArray(output.contexts)) {
                for (const entry of output.contexts) {
                    if (isObject(entry) && typeof entry.id === "string") {
                        contexts.set(entry.id, entry);
                    }
                }
            }
            return contexts;
        },
        /** @param {string} folder */
        resolveSourceFolder: async (folder) => {
            const resolved = String(folder ?? "Inbox");
            const output = await ctx.agent(
                [
                    "Using only read-only WorkIQ mail tools, resolve the source folder by exact name or folder id.",
                    `Requested folder: ${resolved}`,
                    "If the folder is ambiguous, missing, or unsupported, report that explicitly instead of guessing.",
                    'Return JSON {"status":"resolved|ambiguous|unsupported","id?":"...","folderDisplay?":"...","error?":"..."}.',
                ].join("\n"),
                {
                    label: `workiq-resolve-folder:${resolved}`,
                    schema: {
                        type: "object",
                        required: ["status"],
                        properties: {
                            status: {
                                type: "string",
                                enum: ["resolved", "ambiguous", "unsupported"],
                            },
                            id: { type: "string" },
                            folderDisplay: { type: "string" },
                            error: { type: "string" },
                        },
                    },
                },
            );
            if (!isObject(output) || output.status !== "resolved") {
                throw new Error(
                    isObject(output) && typeof output.error === "string"
                        ? output.error
                        : `WorkIQ could not resolve the folder "${resolved}" without ambiguity.`,
                );
            }
            const id = typeof output.id === "string" && output.id.length > 0 ? output.id : resolved;
            return {
                id,
                folderDisplay:
                    typeof output.folderDisplay === "string" && output.folderDisplay.length > 0
                        ? output.folderDisplay
                        : resolved,
            };
        },
        /** @param {string} messageId @param {string} destinationId */
        move: async (messageId, destinationId) => {
            const output = await ctx.agent(
                [
                    "Using WorkIQ mail tools, move one message to the target folder and report only the exact result.",
                    JSON.stringify({ messageId, destinationId }),
                    'Return JSON {"status":"success|failed|already_resolved|unsupported|unresolved","error?":"..."}.',
                ].join("\n"),
                {
                    label: `workiq-move:${messageId}`,
                    schema: {
                        type: "object",
                        required: ["status"],
                        properties: {
                            status: {
                                type: "string",
                                enum: ["success", "failed", "already_resolved", "unsupported", "unresolved"],
                            },
                            error: { type: "string" },
                        },
                    },
                },
            );
            if (!isObject(output) || !["success", "failed", "already_resolved", "unsupported", "unresolved"].includes(output.status)) {
                throw new Error("The WorkIQ move agent did not return a definitive outcome.");
            }
            return output;
        },
        /** @param {string} messageId */
        delete: async (messageId) => {
            const output = await ctx.agent(
                [
                    "Using WorkIQ mail tools, delete one message to Deleted Items and report only the exact result.",
                    JSON.stringify({ messageId }),
                    'Return JSON {"status":"success|failed|already_resolved|unsupported|unresolved","error?":"..."}.',
                ].join("\n"),
                {
                    label: `workiq-delete:${messageId}`,
                    schema: {
                        type: "object",
                        required: ["status"],
                        properties: {
                            status: {
                                type: "string",
                                enum: ["success", "failed", "already_resolved", "unsupported", "unresolved"],
                            },
                            error: { type: "string" },
                        },
                    },
                },
            );
            if (!isObject(output) || !["success", "failed", "already_resolved", "unsupported", "unresolved"].includes(output.status)) {
                throw new Error("The WorkIQ delete agent did not return a definitive outcome.");
            }
            return output;
        },
        /**
         * @param {string} folderId
         * @param {string} messageId
         */
        messageInFolder: async (folderId, messageId) => {
            const output = await ctx.agent(
                [
                    "Using only read-only WorkIQ mail tools, verify whether one message is still present in its source folder.",
                    JSON.stringify({ folderId, messageId }),
                    'Return JSON {"status":"present|absent|ambiguous|unsupported","present?":true|false}.',
                ].join("\n"),
                {
                    label: `workiq-exists:${messageId}`,
                    schema: {
                        type: "object",
                        required: ["status"],
                        properties: {
                            status: {
                                type: "string",
                                enum: ["present", "absent", "ambiguous", "unsupported"],
                            },
                            present: { type: "boolean" },
                        },
                    },
                },
            );
            if (!isObject(output)) {
                return false;
            }
            if (output.status === "ambiguous" || output.status === "unsupported") {
                return false;
            }
            return output.present === true || output.status === "present";
        },
        /**
         * @param {string} folderId
         * @param {{subject: string, sender: string|null, receivedDateTime: string, previewFingerprint: string}} expected
         */
        findExactInFolder: async (folderId, expected) => {
            const output = await ctx.agent(
                [
                    "Using only read-only WorkIQ mail tools, find exact matches by subject, sender, received time, and preview fingerprint in the approved destination folder.",
                    "Return multiple matches only when they are exact same-field duplicates; otherwise report zero matches.",
                    JSON.stringify({ folderId, expected }),
                    'Return JSON {"matches":[{"id":"..."}],"status":"resolved|ambiguous|unsupported"}.',
                ].join("\n"),
                {
                    label: `workiq-find-exact:${expected.subject ?? "message"}`,
                    schema: {
                        type: "object",
                        required: ["matches", "status"],
                        properties: {
                            matches: {
                                type: "array",
                                items: { type: "object", required: ["id"], properties: { id: { type: "string" } } },
                            },
                            status: {
                                type: "string",
                                enum: ["resolved", "ambiguous", "unsupported"],
                            },
                        },
                    },
                },
            );
            if (!isObject(output) || !Array.isArray(output.matches)) {
                return [];
            }
            if (output.status === "ambiguous" || output.status === "unsupported") {
                return [];
            }
            return output.matches.filter((entry) => isObject(entry) && typeof entry.id === "string");
        },
        /**
         * @param {Array<{key: string, id: string}>} probes
         */
        messageLocations: async (probes) => {
            const output = await ctx.agent(
                [
                    "Using read-only WorkIQ mail tools, report the current location of each referenced message.",
                    "Return one entry per probe with status one of found/missing/error/unknown and parentFolderId when found.",
                    "Do not guess when a message cannot be reliably matched; use error or unknown rather than a fabricated folder.",
                    JSON.stringify(probes),
                    'Return JSON {"locations":[{"key":"...","status":"found|missing|error|unknown","parentFolderId?":"...","error?":"..."}]}.',
                ].join("\n"),
                {
                    label: "workiq-message-locations",
                    schema: {
                        type: "object",
                        required: ["locations"],
                        properties: {
                            locations: {
                                type: "array",
                                items: {
                                    type: "object",
                                    required: ["key", "status"],
                                    properties: {
                                        key: { type: "string" },
                                        status: { type: "string", enum: ["found", "missing", "error", "unknown"] },
                                        parentFolderId: { type: "string" },
                                        error: { type: "string" },
                                    },
                                },
                            },
                        },
                    },
                },
            );
            const result = new Map();
            if (isObject(output) && Array.isArray(output.locations)) {
                for (const entry of output.locations) {
                    if (isObject(entry) && typeof entry.key === "string") {
                        result.set(entry.key, {
                            status: ["found", "missing", "error", "unknown"].includes(entry.status)
                                ? entry.status
                                : "unknown",
                            parentFolderId: typeof entry.parentFolderId === "string" ? entry.parentFolderId : null,
                            error: typeof entry.error === "string" ? entry.error : null,
                        });
                    }
                }
            }
            return result;
        },
        /**
         * @param {Array<{ref: string, id: string, action: "Move"|"Delete", destinationId: string|null}>} steps
         */
        executeSteps: async (steps) => {
            if (!Array.isArray(steps) || steps.length === 0) {
                return [];
            }
            const output = await ctx.agent(
                [
                    "Using the WorkIQ mail tools, perform these mailbox mutations one at a time in order.",
                    "Do not issue concurrent writes. For each operation, report already_resolved if the source message is already absent.",
                    "Report unsupported if the action is not valid for that message or the mailbox does not support it.",
                    JSON.stringify(steps),
                    'Return JSON {"outcomes":[{"ref":"...","status":"success|already_resolved|failed|unsupported|unresolved","error?":"..."}]}.',
                ].join("\n"),
                {
                    label: "workiq-execute-steps",
                    schema: {
                        type: "object",
                        required: ["outcomes"],
                        properties: {
                            outcomes: {
                                type: "array",
                                items: {
                                    type: "object",
                                    required: ["ref", "status"],
                                    properties: {
                                        ref: { type: "string" },
                                        status: {
                                            type: "string",
                                            enum: ["success", "already_resolved", "failed", "unsupported", "unresolved"],
                                        },
                                        error: { type: "string" },
                                    },
                                },
                            },
                        },
                    },
                },
            );
            if (!isObject(output) || !Array.isArray(output.outcomes)) {
                return steps.map((step) => ({
                    ref: step.ref,
                    status: "unresolved",
                    error: "The WorkIQ execution agent produced no result.",
                }));
            }
            return output.outcomes
                .filter((entry) => isObject(entry) && typeof entry.ref === "string")
                .map((entry) => ({
                    ref: entry.ref,
                    status: ["success", "already_resolved", "failed", "unsupported", "unresolved"].includes(entry.status)
                        ? entry.status
                        : "unresolved",
                    error: typeof entry.error === "string" ? entry.error : null,
                }));
        },
    };
}
