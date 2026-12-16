import { randomUUID } from "node:crypto";

const pendingOperations = new Map();
const OPERATION_TTL_MS = 5 * 60 * 1000;
const RESULT_TTL_MS = 30 * 60 * 1000;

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

export function prepareOperation(account, action, payload, preview) {
    pruneOperations();
    const id = randomUUID();
    const operation = {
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
    };
    pendingOperations.set(id, operation);
    return operation;
}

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
