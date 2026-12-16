import { randomUUID } from "node:crypto";

const terminalStatuses = new Set(["completed", "failed", "stopped"]);

/**
 * Creates a session-scoped activity queue shared by Taylor OS canvas instances.
 * @param {{historyLimit?: number}} [options]
 */
export function createWorkQueue({ historyLimit = 25 } = {}) {
    /** @type {Array<{id: string, title: string, kind: string, status: string, progress: number, detail: string, canCancel: boolean, cancelRequested: boolean, startedAt: string, updatedAt: string, completedAt?: string}>} */
    let items = [];
    const listeners = new Set();
    const cancelActions = new Map();

    function snapshot() {
        return items.map((item) => ({ ...item }));
    }

    function notify() {
        const current = snapshot();
        for (const listener of listeners) listener(current);
    }

    function trimHistory() {
        let terminalCount = 0;
        items = items.filter((item) => !terminalStatuses.has(item.status) || ++terminalCount <= historyLimit);
    }

    return {
        list: snapshot,
        /** @param {(items: ReturnType<typeof snapshot>) => void} listener */
        subscribe(listener) {
            listeners.add(listener);
            listener(snapshot());
            return () => listeners.delete(listener);
        },
        /** @param {{title: string, kind: string, status?: string, detail?: string}} input */
        start({ title, kind, status = "running", detail = "Started" }) {
            const now = new Date().toISOString();
            const item = {
                id: randomUUID(),
                title,
                kind,
                status,
                progress: 0,
                canCancel: false,
                cancelRequested: false,
                detail,
                startedAt: now,
                updatedAt: now,
            };
            items.unshift(item);
            trimHistory();
            notify();
            return item.id;
        },
        /** @param {string} id @param {{status?: string, progress?: number, detail?: string}} update */
        update(id, { status, progress, detail }) {
            const item = items.find((entry) => entry.id === id);
            if (!item) return false;
            if (status !== undefined) item.status = status;
            if (progress !== undefined) item.progress = Math.max(0, Math.min(100, progress));
            if (detail !== undefined) item.detail = detail;
            item.updatedAt = new Date().toISOString();
            if (terminalStatuses.has(item.status)) item.completedAt = item.updatedAt;
            if (terminalStatuses.has(item.status)) {
                item.canCancel = false;
                item.cancelRequested = false;
                cancelActions.delete(id);
            }
            trimHistory();
            notify();
            return true;
        },
        /** @param {string} id @param {() => Promise<unknown> | unknown} action */
        setCancelAction(id, action) {
            const item = items.find((entry) => entry.id === id);
            if (!item || terminalStatuses.has(item.status)) return false;
            cancelActions.set(id, action);
            item.canCancel = true;
            item.updatedAt = new Date().toISOString();
            notify();
            return true;
        },
        /** @param {string} id */
        async cancel(id) {
            const item = items.find((entry) => entry.id === id);
            const action = cancelActions.get(id);
            if (!item || terminalStatuses.has(item.status) || item.cancelRequested || !action) return false;
            item.cancelRequested = true;
            item.detail = "Cancellation requested; waiting for the current operation to stop.";
            item.updatedAt = new Date().toISOString();
            notify();
            try {
                const result = await action();
                if (result === false) {
                    item.cancelRequested = false;
                    item.detail = "The operation had already finished.";
                    item.updatedAt = new Date().toISOString();
                    notify();
                    return false;
                }
                return true;
            } catch (error) {
                item.cancelRequested = false;
                item.detail = `Cancellation failed: ${error instanceof Error ? error.message : String(error)}`;
                item.updatedAt = new Date().toISOString();
                notify();
                throw error;
            }
        },
    };
}
