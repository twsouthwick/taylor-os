import { randomUUID } from "node:crypto";
import { mkdirSync } from "node:fs";
import { dirname } from "node:path";
import { DatabaseSync } from "node:sqlite";
import { createInboxJobs, inboxJobSchema } from "./inbox-jobs.mjs";

/** @typedef {{id: string, title: string, kind: string, status: string, progress: number, detail: string, canCancel: number, cancelRequested: number, startedAt: string, updatedAt: string, completedAt: string | null, runId: string | null, sessionId: string | null, resumable: number | null, logSummary: string | null, logCount: number}} JobRow */
/** @typedef {{seq: number, recordedAt: number, kind: string, text: string}} JobLogLine */
/** @typedef {{lineCount: number, firstAt: number, lastAt: number, phases: string[], notes: string[]}} JobLogSummary */

/** @param {{path?: string, historyLimit?: number, pollMs?: number, leaseMs?: number, logLimit?: number, logGraceMs?: number}} [options] */
export function createWorkQueue({ path = ":memory:", historyLimit = 25, pollMs = 500, leaseMs = 60_000, logLimit = 500, logGraceMs = 30_000 } = {}) {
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
        CREATE TABLE IF NOT EXISTS work_job_log_lines (
            id INTEGER PRIMARY KEY AUTOINCREMENT, jobId TEXT NOT NULL, runId TEXT NOT NULL, runSeq INTEGER NOT NULL,
            recordedAt INTEGER NOT NULL, kind TEXT NOT NULL, text TEXT NOT NULL, UNIQUE (jobId, runId, runSeq)
        );
        ${inboxJobSchema}
    `);
    const columns = new Set(db.prepare("PRAGMA table_info(work_jobs)").all().map(({ name }) => name));
    if (!columns.has("sessionId")) db.exec("ALTER TABLE work_jobs ADD COLUMN sessionId TEXT");
    if (!columns.has("resumable")) db.exec("ALTER TABLE work_jobs ADD COLUMN resumable INTEGER");
    if (!columns.has("logSummary")) db.exec("ALTER TABLE work_jobs ADD COLUMN logSummary TEXT");
    const owner = randomUUID();
    /** @type {string | null} */
    let sessionId = null;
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
        db.prepare("DELETE FROM work_job_log_lines WHERE jobId NOT IN (SELECT id FROM work_jobs)").run();
        const settled = new Date(Date.now() - logGraceMs).toISOString();
        for (const { id } of db.prepare(`SELECT id FROM work_jobs WHERE completedAt IS NOT NULL AND completedAt <= ?
            AND logSummary IS NULL AND EXISTS (SELECT 1 FROM work_job_log_lines WHERE jobId = work_jobs.id)`).all(settled)) {
            if (typeof id === "string") compactLog(id);
        }
        const rows = /** @type {JobRow[]} */ (/** @type {unknown} */ (db.prepare(`
            SELECT id, title, kind, status, progress, detail, canCancel, cancelRequested, startedAt, updatedAt, completedAt, runId,
                sessionId, resumable, logSummary, (SELECT count(*) FROM work_job_log_lines WHERE jobId = work_jobs.id) AS logCount
            FROM work_jobs ORDER BY completedAt IS NOT NULL, startedAt DESC, rowid DESC
        `).all()));
        const emailRows = /** @type {JobRow[]} */ (/** @type {unknown} */ (db.prepare(`
            SELECT j.id, 'Analyze Inbox email' AS title, 'inbox-email' AS kind,
                CASE j.status WHEN 'skipped' THEN 'completed' ELSE j.status END AS status,
                CASE WHEN j.status IN ('completed', 'skipped') THEN 100 ELSE 0 END AS progress,
                j.detail, 0 AS canCancel, 0 AS cancelRequested, j.updated_at AS startedAt, j.updated_at AS updatedAt,
                CASE WHEN j.status = 'running' THEN NULL ELSE j.updated_at END AS completedAt, NULL AS runId,
                w.sessionId, NULL AS resumable, NULL AS logSummary, 0 AS logCount
            FROM inbox_analysis_jobs j JOIN work_jobs w ON w.id = j.work_id
            WHERE (j.status IN ('completed', 'failed', 'skipped')
                OR (j.status = 'running' AND w.completedAt IS NULL AND w.status = 'running'))
            ORDER BY j.status <> 'running', j.updated_at DESC, j.rowid DESC LIMIT ?
        `).all(historyLimit)));
        return [...rows, ...emailRows].map((row) => ({
            ...row,
            canCancel: row.status === "queued" || row.status === "interrupted" || Boolean(row.canCancel),
            cancelRequested: Boolean(row.cancelRequested),
            resumable: row.resumable === null ? null : Boolean(row.resumable),
            logSummary: row.logSummary ? /** @type {JobLogSummary} */ (JSON.parse(row.logSummary)) : null,
            isCurrentSession: Boolean(sessionId) && row.sessionId === sessionId,
        }));
    }

    /**
     * Replaces a finished job's cached log lines with a compact summary so history doesn't grow.
     * @param {string} id
     */
    function compactLog(id) {
        db.exec("BEGIN IMMEDIATE");
        try {
            const lines = /** @type {JobLogLine[]} */ (/** @type {unknown} */ (db.prepare(`SELECT id AS seq, recordedAt, kind, text
                FROM work_job_log_lines WHERE jobId = ? ORDER BY id`).all(id)));
            let changed = false;
            if (lines.length) {
                /** @type {JobLogSummary} */
                const summary = {
                    lineCount: lines.length,
                    firstAt: lines[0].recordedAt,
                    lastAt: lines[lines.length - 1].recordedAt,
                    phases: [...new Set(lines.filter(({ kind }) => kind === "phase").map(({ text }) => text))],
                    notes: lines.filter(({ kind }) => kind === "log").slice(-5).map(({ text }) => text),
                };
                changed = Boolean(db.prepare(`UPDATE work_jobs SET logSummary = ?
                    WHERE id = ? AND completedAt IS NOT NULL AND logSummary IS NULL`).run(JSON.stringify(summary), id).changes);
                if (changed) db.prepare("DELETE FROM work_job_log_lines WHERE jobId = ?").run(id);
            }
            db.exec("COMMIT");
            return changed;
        } catch (error) {
            db.exec("ROLLBACK");
            throw error;
        }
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
        inbox: {
            ...inbox,
            /** @param {string} alias @param {string} [resumeId] */
            acquire(alias, resumeId) {
                const result = inbox.acquire(alias, resumeId);
                if (result.claimed) {
                    db.prepare("UPDATE work_jobs SET sessionId = ?, resumable = NULL WHERE id = ? AND owner = ?")
                        .run(sessionId, result.workItemId, owner);
                }
                return result;
            },
        },
        list,
        /** Associates this queue's jobs with the Copilot session that owns them. @param {string} id */
        setSessionId(id) {
            sessionId = id;
            db.prepare(`UPDATE work_jobs SET sessionId = ? WHERE owner = ? AND sessionId IS NOT ?`).run(id, owner, id);
            notify();
        },
        get sessionId() {
            return sessionId;
        },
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
            const result = db.prepare(`INSERT INTO work_jobs (id, owner, lease, title, kind, status, detail, canCancel, startedAt, updatedAt, sessionId)
                SELECT ?, ?, ?, ?, ?, ?, ?, 0, ?, ?, ?
                WHERE ? = 0 OR NOT EXISTS (
                    SELECT 1 FROM work_jobs WHERE kind = ? AND title = ? AND ${active} AND lease > ?
                )`).run(id, owner, epoch + leaseMs, title, kind, status, detail,
                now, now, sessionId, Number(unique), kind, title, epoch);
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
        /**
         * Records the outcome of a settled job that this session owns, even after it completes.
         * @param {string} id @param {{resumable: boolean}} outcome
         */
        recordOutcome(id, { resumable }) {
            const result = db.prepare(`UPDATE work_jobs SET resumable = ?, updatedAt = ? WHERE id = ? AND owner = ?`)
                .run(Number(resumable), new Date().toISOString(), id, owner);
            notify();
            return Boolean(result.changes);
        },
        /**
         * Appends one workflow run's log lines to a job this session owns until its log is summarized.
         * Lines are keyed by run and sequence, so replays are ignored.
         * @param {string} id @param {string} runId @param {JobLogLine[]} lines
         */
        appendLogs(id, runId, lines) {
            if (!lines.length || !db.prepare("SELECT 1 FROM work_jobs WHERE id = ? AND owner = ? AND logSummary IS NULL").get(id, owner)) return 0;
            const insert = db.prepare(`INSERT OR IGNORE INTO work_job_log_lines (jobId, runId, runSeq, recordedAt, kind, text)
                VALUES (?, ?, ?, ?, ?, ?)`);
            let added = 0;
            db.exec("BEGIN");
            try {
                for (const { seq, recordedAt, kind, text } of lines) {
                    added += Number(insert.run(id, runId, seq, recordedAt, kind, text).changes);
                }
                db.prepare(`DELETE FROM work_job_log_lines WHERE jobId = ? AND id NOT IN (
                    SELECT id FROM work_job_log_lines WHERE jobId = ? ORDER BY id DESC LIMIT ?
                )`).run(id, id, logLimit);
                db.exec("COMMIT");
            } catch (error) {
                db.exec("ROLLBACK");
                throw error;
            }
            if (added) notify();
            return added;
        },
        /** Summarizes a finished job's log and drops its cached lines. @param {string} id */
        compactLog(id) {
            const changed = compactLog(id);
            if (changed) notify();
            return changed;
        },
        /** Reads a job's cached log from any session. @param {string} id @param {{afterSeq?: number, limit?: number}} [options] */
        logs(id, { afterSeq = -1, limit = 200 } = {}) {
            const capped = Math.max(1, Math.min(logLimit, Math.floor(limit)));
            return /** @type {JobLogLine[]} */ (/** @type {unknown} */ (db.prepare(`
                SELECT id AS seq, recordedAt, kind, text FROM work_job_log_lines WHERE jobId = ? AND id > ? ORDER BY id LIMIT ?
            `).all(id, afterSeq, capped)));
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
