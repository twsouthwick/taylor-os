import { randomUUID } from "node:crypto";
import { mkdirSync } from "node:fs";
import { dirname } from "node:path";
import { DatabaseSync } from "node:sqlite";
import { createInboxJobs, inboxJobSchema } from "./inbox-jobs.mjs";

/** @typedef {{id: string, title: string, kind: string, status: string, progress: number, detail: string, canCancel: number, cancelRequested: number, startedAt: string, updatedAt: string, completedAt: string | null, runId: string | null}} JobRow */

/** @param {{path?: string, historyLimit?: number, pollMs?: number, leaseMs?: number}} [options] */
export function createWorkQueue({ path = ":memory:", historyLimit = 25, pollMs = 500, leaseMs = 60_000 } = {}) {
    if (path !== ":memory:") mkdirSync(dirname(path), { recursive: true });
    const db = new DatabaseSync(path);
    db.exec(`
        PRAGMA busy_timeout = 5000;
        CREATE TABLE IF NOT EXISTS work_jobs (
            id TEXT PRIMARY KEY, owner TEXT NOT NULL, lease INTEGER NOT NULL,
            title TEXT NOT NULL, kind TEXT NOT NULL, status TEXT NOT NULL, detail TEXT NOT NULL,
            progress INTEGER NOT NULL DEFAULT 0, canCancel INTEGER NOT NULL DEFAULT 0,
            cancelRequested INTEGER NOT NULL DEFAULT 0, startedAt TEXT NOT NULL, updatedAt TEXT NOT NULL,
            completedAt TEXT, runId TEXT
        );
        ${inboxJobSchema}
    `);
    const owner = randomUUID();
    const inbox = createInboxJobs(db, owner, leaseMs);
    const active = "completedAt IS NULL";
    /** @type {Map<string, () => unknown>} */
    const cancelActions = new Map();
    const dispatched = new Set();
    /** @type {Set<(items: ReturnType<typeof list>) => void>} */
    const listeners = new Set();
    let lastSnapshot = "";

    function list() {
        const now = new Date().toISOString();
        const recoverable = "EXISTS (SELECT 1 FROM inbox_analysis_runs WHERE work_id = work_jobs.id)";
        db.prepare(`UPDATE work_jobs SET
            status = CASE WHEN NOT ${recoverable} THEN 'failed' WHEN cancelRequested = 1 THEN 'stopped' ELSE 'interrupted' END,
            detail = CASE WHEN NOT ${recoverable} THEN 'The owning session stopped reporting. Check for partial changes before retrying.'
                WHEN cancelRequested = 1 THEN 'Stopped at your request.' ELSE 'Waiting to resume Inbox analysis' END,
            completedAt = CASE WHEN ${recoverable} AND cancelRequested = 0 THEN NULL ELSE ? END,
            canCancel = 0, cancelRequested = 0, updatedAt = ?
            WHERE ${active} AND lease <= ? AND status <> 'interrupted'`).run(now, now, Date.now());
        db.prepare(`DELETE FROM work_jobs WHERE id IN (
            SELECT id FROM work_jobs WHERE completedAt IS NOT NULL
            ORDER BY completedAt DESC, rowid DESC LIMIT -1 OFFSET ?
        )`).run(historyLimit);
        const rows = /** @type {JobRow[]} */ (/** @type {unknown} */ (db.prepare(`
            SELECT id, title, kind, status, progress, detail, canCancel, cancelRequested, startedAt, updatedAt, completedAt, runId
            FROM work_jobs ORDER BY completedAt IS NOT NULL, startedAt DESC, rowid DESC
        `).all()));
        const emailRows = /** @type {JobRow[]} */ (/** @type {unknown} */ (db.prepare(`
            SELECT j.id, 'Analyze Inbox email' AS title, 'inbox-email' AS kind,
                CASE j.status WHEN 'skipped' THEN 'completed' ELSE j.status END AS status,
                CASE WHEN j.status IN ('completed', 'skipped') THEN 100 ELSE 0 END AS progress,
                j.detail, 0 AS canCancel, 0 AS cancelRequested, j.updated_at AS startedAt, j.updated_at AS updatedAt,
                CASE WHEN j.status = 'running' THEN NULL ELSE j.updated_at END AS completedAt, NULL AS runId
            FROM inbox_analysis_jobs j JOIN work_jobs w ON w.id = j.work_id
            WHERE (j.status IN ('completed', 'failed', 'skipped')
                OR (j.status = 'running' AND w.completedAt IS NULL AND w.status = 'running'))
            ORDER BY j.status <> 'running', j.updated_at DESC, j.rowid DESC LIMIT ?
        `).all(historyLimit)));
        return [...rows, ...emailRows].map((row) => ({
            ...row, canCancel: row.status === "queued" || row.status === "interrupted" || Boolean(row.canCancel),
            cancelRequested: Boolean(row.cancelRequested),
        }));
    }

    function notify() {
        if (!listeners.size) return;
        const items = list();
        const snapshot = JSON.stringify(items);
        if (snapshot === lastSnapshot) return;
        lastSnapshot = snapshot;
        for (const listener of listeners) listener(items);
    }

    /** @param {string} id */
    async function dispatchCancel(id) {
        const action = cancelActions.get(id);
        if (!action || dispatched.has(id)) return true;
        dispatched.add(id);
        /** @param {string} detail */
        function reset(detail) {
            db.prepare(`UPDATE work_jobs SET cancelRequested = 0, detail = ?, updatedAt = ?
                WHERE id = ? AND owner = ? AND ${active}`).run(detail, new Date().toISOString(), id, owner);
            dispatched.delete(id);
            notify();
        }
        try {
            if (await action() !== false) return true;
            reset("The worker could not stop this operation.");
            return false;
        } catch (error) {
            reset(`Cancellation failed: ${error instanceof Error ? error.message : String(error)}`);
            return false;
        }
    }

    const heartbeat = setInterval(() => {
        const now = Date.now();
        db.prepare(`UPDATE work_jobs SET lease = ? WHERE owner = ? AND ${active} AND lease > ?`)
            .run(now + leaseMs, owner, now);
        for (const { id } of db.prepare(`SELECT id FROM work_jobs WHERE owner = ? AND ${active} AND cancelRequested = 1`).all(owner)) {
            if (typeof id === "string") void dispatchCancel(id);
        }
        notify();
    }, pollMs);
    heartbeat.unref();

    return {
        inbox,
        list,
        /** @param {string} id */
        cancellationRequested(id) {
            return Boolean(db.prepare("SELECT cancelRequested FROM work_jobs WHERE id = ? AND owner = ?").get(id, owner)?.cancelRequested);
        },
        close() {
            clearInterval(heartbeat);
            db.close();
        },
        /** @param {(items: ReturnType<typeof list>) => void} listener */
        subscribe(listener) {
            const items = list();
            if (!listeners.size) lastSnapshot = JSON.stringify(items);
            listeners.add(listener);
            listener(items);
            return () => listeners.delete(listener);
        },
        /** @param {{title: string, kind: string, status?: string, detail?: string, unique?: boolean}} input */
        start({ title, kind, status = "running", detail = "Started", unique = false }) {
            const epoch = Date.now();
            const now = new Date(epoch).toISOString();
            const id = randomUUID();
            const result = db.prepare(`INSERT INTO work_jobs (id, owner, lease, title, kind, status, detail, canCancel, startedAt, updatedAt)
                SELECT ?, ?, ?, ?, ?, ?, ?, 0, ?, ?
                WHERE ? = 0 OR NOT EXISTS (
                    SELECT 1 FROM work_jobs WHERE kind = ? AND title = ? AND ${active} AND lease > ?
                )`).run(id, owner, epoch + leaseMs, title, kind, status, detail,
                now, now, Number(unique), kind, title, epoch);
            if (!result.changes) throw new Error(`${title} is already queued or running.`);
            notify();
            return id;
        },
        /** @param {string} id @param {{status?: string, progress?: number, detail?: string, runId?: string}} update */
        update(id, { status, progress, detail, runId }) {
            const now = new Date().toISOString();
            const done = status === "completed" || status === "failed" || status === "stopped";
            const result = db.prepare(`UPDATE work_jobs SET status = coalesce(?, status), progress = coalesce(?, progress),
                detail = coalesce(?, detail), runId = coalesce(?, runId), updatedAt = ?, completedAt = ?,
                canCancel = CASE WHEN ? THEN 0 ELSE canCancel END,
                cancelRequested = CASE WHEN ? THEN 0 ELSE cancelRequested END
                WHERE id = ? AND owner = ? AND ${active} AND lease > ?`)
                .run(status ?? null, progress === undefined ? null : Math.max(0, Math.min(100, progress)),
                    detail ?? null, runId ?? null, now, done ? now : null, Number(done), Number(done), id, owner, Date.now());
            if (done) {
                cancelActions.delete(id);
                dispatched.delete(id);
            }
            notify();
            return Boolean(result.changes);
        },
        /** @param {string} id @param {() => unknown} action */
        setCancelAction(id, action) {
            const result = db.prepare(`UPDATE work_jobs SET canCancel = 1 WHERE id = ? AND owner = ? AND ${active}`).run(id, owner);
            if (!result.changes) return false;
            cancelActions.set(id, action);
            notify();
            return true;
        },
        /** @param {string} id */
        async cancel(id) {
            const now = new Date().toISOString();
            const result = db.prepare(`UPDATE work_jobs SET
                status = CASE WHEN status IN ('queued', 'interrupted') THEN 'stopped' ELSE status END,
                completedAt = CASE WHEN status IN ('queued', 'interrupted') THEN ? ELSE NULL END,
                canCancel = CASE WHEN status IN ('queued', 'interrupted') THEN 0 ELSE canCancel END,
                cancelRequested = CASE WHEN status IN ('queued', 'interrupted') THEN 0 ELSE 1 END,
                detail = CASE WHEN status = 'queued' THEN 'Cancelled before starting.'
                    WHEN status = 'interrupted' THEN 'Stopped at your request.'
                    ELSE 'Cancellation requested; waiting for the current operation to stop.' END, updatedAt = ?
                WHERE id = ? AND ${active} AND cancelRequested = 0
                    AND (status = 'interrupted' OR (lease > ? AND (status = 'queued' OR canCancel = 1)))`)
                .run(now, now, id, Date.now());
            if (!result.changes) return false;
            notify();
            return dispatchCancel(id);
        },
    };
}
