// Personal-mailbox provider adapter for the email cleanup factories.
//
// Personal mailboxes hold their own Microsoft Graph credentials in this
// extension, so the factory can call Graph programmatically here rather than
// delegating reads and writes to a subagent. WorkIQ, by contrast, keeps its
// credentials out of extension code, so its provider work runs through
// factory-owned agents that use the WorkIQ tools (see email-factories.mjs).

import { graphRequest } from "./graph.mjs";

const MESSAGE_SELECT =
    "id,conversationId,subject,from,receivedDateTime,isRead,importance,bodyPreview,parentFolderId,hasAttachments";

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
 * @returns {Promise<Array<Record<string, any>>>}
 */
export async function fetchOldest(account, folderId, minCount, pageSize = 50) {
    const query = new URLSearchParams({
        $select: MESSAGE_SELECT,
        $orderby: "receivedDateTime asc",
        $top: String(pageSize),
    });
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
            return (
                String(message.subject ?? "(no subject)") === expected.subject &&
                sender === expected.sender &&
                String(message.receivedDateTime ?? "") === expected.receivedDateTime &&
                fingerprint === expected.previewFingerprint
            );
        })
        .map((/** @type {any} */ message) => ({ id: String(message.id) }));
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
         */
        fetchOldest: (folderId, minCount) => fetchOldest(account, folderId, minCount),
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
    };
}
