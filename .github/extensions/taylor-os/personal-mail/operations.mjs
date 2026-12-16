import { randomUUID } from "node:crypto";

/** @typedef {import("./email-provider.mjs").PersonalAccount} PersonalAccount */
/** @typedef {"move"|"delete"|"permanent-delete"} MessageBatchAction */
/** @typedef {{messageIds: string[], destinationFolderId?: string}} MessageBatchPayload */
/** @typedef {{folderId: string}} FolderDeletePayload */
/**
 * @typedef {Object} OperationResult
 * @property {string} [mailbox]
 * @property {MessageBatchAction|"delete-folder"} [action]
 * @property {string} [folderId]
 * @property {string} [status]
 * @property {string} [error]
 * @property {Array<{messageId: string, status: string, newMessageId?: string|null, error?: string|null}>} [results]
 */
/**
 * @typedef {Object} OperationRecord
 * @property {string} id
 * @property {string} mailboxAlias
 * @property {string} accountId
 * @property {unknown} preview
 * @property {"pending"|"executing"|"needs-review"|"completed"} state
 * @property {OperationResult|null} result
 * @property {number} createdAt
 * @property {number} expiresAt
 * @property {number} [completedAt]
 */
/** @typedef {OperationRecord & ({action: MessageBatchAction, payload: MessageBatchPayload} | {action: "delete-folder", payload: FolderDeletePayload})} PreparedOperation */

/** @type {Map<string, PreparedOperation>} */
const pendingOperations = new Map();
const OPERATION_TTL_MS = 5 * 60 * 1000;
const RESULT_TTL_MS = 30 * 60 * 1000;

/** @param {PreparedOperation} operation @param {PersonalAccount} selectedAccount */
function assertOperationAccount(operation, selectedAccount) {
    if (
        operation.mailboxAlias !== selectedAccount.alias ||
        operation.accountId !== selectedAccount.id
    ) {
        throw new Error(
            `Operation belongs to mailbox "${operation.mailboxAlias}" and cannot run against the currently selected account.`,
        );
    }
}

/**
 * @overload
 * @param {PersonalAccount} account
 * @param {MessageBatchAction} action
 * @param {MessageBatchPayload} payload
 * @param {unknown} preview
 * @returns {PreparedOperation}
 */
/**
 * @overload
 * @param {PersonalAccount} account
 * @param {"delete-folder"} action
 * @param {FolderDeletePayload} payload
 * @param {unknown} preview
 * @returns {PreparedOperation}
 */
/**
 * @param {PersonalAccount} account
 * @param {PreparedOperation["action"]} action
 * @param {PreparedOperation["payload"]} payload
 * @param {unknown} preview
 */
export function prepareOperation(account, action, payload, preview) {
    pruneOperations();
    const id = randomUUID();
    const operation = /** @type {PreparedOperation} */ ({
        id,
        mailboxAlias: account.alias,
        accountId: account.id,
        action,
        payload,
        preview,
        state: "pending",
        result: null,
        createdAt: Date.now(),
        expiresAt: Date.now() + OPERATION_TTL_MS,
    });
    pendingOperations.set(id, operation);
    return operation;
}

/** @param {string} id @param {PersonalAccount} selectedAccount */
export function beginOperation(id, selectedAccount) {
    pruneOperations();
    const operation = pendingOperations.get(id);
    if (!operation) {
        throw new Error("That operation does not exist or has expired.");
    }
    assertOperationAccount(operation, selectedAccount);
    if (operation.state !== "pending") {
        throw new Error(
            `Operation ${id} is already ${operation.state}. Use /mail status ${id}.`,
        );
    }
    operation.state = "executing";
    operation.expiresAt = Date.now() + RESULT_TTL_MS;
    return operation;
}

/** @param {string} id @param {OperationResult} result */
export function finishOperation(id, result) {
    const operation = pendingOperations.get(id);
    if (!operation || operation.state !== "executing") {
        throw new Error(`Operation ${id} is not executing.`);
    }
    const hasUnknown = Array.isArray(result.results)
        ? result.results.some((item) => item.status === "unknown")
        : result.status === "unknown";
    operation.state = hasUnknown ? "needs-review" : "completed";
    operation.result = result;
    operation.completedAt = Date.now();
    operation.expiresAt = Date.now() + RESULT_TTL_MS;
    return operation;
}

/** @param {string} id @param {unknown} error */
export function failOperation(id, error) {
    const operation = pendingOperations.get(id);
    if (!operation) {
        return null;
    }
    if (operation.state !== "executing") {
        return operation;
    }
    operation.state = "needs-review";
    operation.result = {
        mailbox: operation.mailboxAlias,
        action: operation.action,
        status: "unknown",
        error: error instanceof Error ? error.message : String(error),
    };
    operation.completedAt = Date.now();
    operation.expiresAt = Date.now() + RESULT_TTL_MS;
    return operation;
}

/** @param {string} id @param {PersonalAccount} selectedAccount */
export function getOperationStatus(id, selectedAccount) {
    pruneOperations();
    const operation = pendingOperations.get(id);
    if (!operation) {
        throw new Error("That operation does not exist or has expired.");
    }
    assertOperationAccount(operation, selectedAccount);
    return {
        id: operation.id,
        mailbox: operation.mailboxAlias,
        action: operation.action,
        state: operation.state,
        createdAt: new Date(operation.createdAt).toISOString(),
        expiresAt: new Date(operation.expiresAt).toISOString(),
        result: operation.result,
    };
}

/** @param {string} id @param {PersonalAccount} selectedAccount */
export function cancelOperation(id, selectedAccount) {
    pruneOperations();
    const operation = pendingOperations.get(id);
    if (!operation) {
        return false;
    }
    assertOperationAccount(operation, selectedAccount);
    if (operation.state !== "pending") {
        throw new Error(`Only pending operations can be canceled; this one is ${operation.state}.`);
    }
    return pendingOperations.delete(id);
}

export function pruneOperations(now = Date.now()) {
    for (const [id, operation] of pendingOperations) {
        if (operation.state !== "executing" && operation.expiresAt <= now) {
            pendingOperations.delete(id);
        }
    }
}
