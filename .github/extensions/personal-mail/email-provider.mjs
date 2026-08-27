// Personal-mailbox provider adapter for the email cleanup factories.
//
// Personal mailboxes hold their own Microsoft Graph credentials in this
// extension, so the factory can call Graph programmatically here rather than
// delegating reads and writes to a subagent. WorkIQ, by contrast, keeps its
// credentials out of extension code, so its provider work runs through
// factory-owned agents that use the WorkIQ tools (see email-factories.mjs).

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

/**
 * Build a folder map from full display path to folder ID by walking the whole
 * mail-folder tree, including child folders. Display names are not globally
 * unique, so destinations are keyed by full path.
 *
 * @param {PersonalAccount} account
 * @returns {Promise<Array<{path: string, id: string, displayName: string}>>}
 */
export async function mapFoldersRecursively(account) {
    /** @type {Array<{path: string, id: string, displayName: string}>} */
    const result = [];

    /**
     * @param {string} path
     * @param {string} prefix
     */
    async function walk(path, prefix) {
        let next = path;
        while (next) {
            const body = await graphRequest(account, next);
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
 * never persisted by the factory; they are supplied only to drafting agents.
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
                toRecipients: (message.toRecipients ?? []).map(
                    (/** @type {any} */ recipient) => recipient.emailAddress,
                ),
                ccRecipients: (message.ccRecipients ?? []).map(
                    (/** @type {any} */ recipient) => recipient.emailAddress,
                ),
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
 * success. Throws on failure so the factory can record a definitive outcome.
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
 * @param {{subject: string, sender: string|null, receivedDateTime: string, previewFingerprint: string}} expected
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
 * @returns {Promise<Array<{ref: string, status: string, error: string|null, resolvedMessageId: string|null}>>}
 */
export async function executeMessageSteps(account, steps) {
    const outcomes = [];
    for (let offset = 0; offset < steps.length; offset += GRAPH_BATCH_SIZE) {
        const group = steps.slice(offset, offset + GRAPH_BATCH_SIZE);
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
 * Build a provider object whose method surface matches what the execute factory
 * needs, bound to one personal account. This keeps the factory body agnostic to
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
         * @param {{subject: string, sender: string|null, receivedDateTime: string, previewFingerprint: string}} expected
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
