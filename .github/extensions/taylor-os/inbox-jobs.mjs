import { randomUUID } from "node:crypto";

/** @typedef {import("node:sqlite").DatabaseSync} Database */
/** @typedef {{workItemId: string, owner: string, jobId: string, accountId: string, messageId: string}} InboxClaim */

export const inboxJobSchema = `
    CREATE TABLE IF NOT EXISTS inbox_analysis_runs (
        work_id TEXT PRIMARY KEY REFERENCES work_jobs(id) ON DELETE CASCADE,
        alias TEXT NOT NULL, account_id TEXT, connection_id TEXT
    );
    CREATE TABLE IF NOT EXISTS inbox_analysis_jobs (
        id TEXT PRIMARY KEY, work_id TEXT NOT NULL REFERENCES inbox_analysis_runs(work_id) ON DELETE CASCADE,
        message_id TEXT NOT NULL, status TEXT NOT NULL DEFAULT 'queued',
        detail TEXT NOT NULL DEFAULT 'Waiting for analysis', updated_at TEXT NOT NULL,
        UNIQUE (work_id, message_id)
    );
    CREATE INDEX IF NOT EXISTS inbox_analysis_job_status ON inbox_analysis_jobs(work_id, status);
`;

/** @template T @param {Database} db @param {() => T} operation */
function transaction(db, operation) {
    db.exec("BEGIN IMMEDIATE");
    try {
        const result = operation();
        db.exec("COMMIT");
        return result;
    } catch (error) {
        db.exec("ROLLBACK");
        throw error;
    }
}

/**
 * @param {Database} db
 * @param {InboxClaim} claim
 * @param {"completed" | "skipped" | "failed"} status
 * @param {string} detail
 * @param {{value: string, ref: number, version: string}} [sealedSuggestion]
 */
export function settleInboxJob(db, claim, status, detail, sealedSuggestion) {
    return transaction(db, () => {
        const { workItemId, owner, jobId, accountId, messageId } = claim;
        const running = db.prepare(`
            SELECT 1 FROM inbox_analysis_jobs j
            JOIN inbox_analysis_runs r ON r.work_id = j.work_id
            JOIN work_jobs w ON w.id = j.work_id
            WHERE j.id = ? AND j.work_id = ? AND r.account_id = ? AND j.message_id = ?
                AND j.status = 'running' AND w.owner = ? AND w.lease > ?
                AND w.completedAt IS NULL AND w.cancelRequested = 0
        `).get(jobId, workItemId, accountId, messageId, owner, Date.now());
        if (!running) return false;
        if (sealedSuggestion !== undefined) {
            const result = db.prepare(`UPDATE mail_messages SET suggestion = ?, status = 'suggested'
                WHERE account_id = ? AND message_id = ? AND ref = ? AND content = ?
                AND suggestion IS NULL AND status = 'new'
                AND EXISTS (
                    SELECT 1 FROM inbox_analysis_runs r WHERE r.work_id = ?
                        AND (r.connection_id IS NULL OR EXISTS (
                            SELECT 1 FROM accounts a WHERE a.id = r.account_id AND a.connection_id = r.connection_id
                        ))
                )
                AND NOT EXISTS (
                    SELECT COUNT(*) FROM email_keep_observations p WHERE p.account_id = mail_messages.account_id
                        AND p.pattern = mail_messages.pattern HAVING COUNT(DISTINCT p.batch_id) >= 2
                )`).run(sealedSuggestion.value, accountId, messageId, sealedSuggestion.ref, sealedSuggestion.version, workItemId);
            if (!result.changes) {
                status = "skipped";
                detail = "Message changed or is no longer pending";
            }
        }
        db.prepare("UPDATE inbox_analysis_jobs SET status = ?, detail = ?, updated_at = ? WHERE id = ?")
            .run(status, detail, new Date().toISOString(), jobId);
        return true;
    });
}

/** @param {Database} db @param {string} owner @param {number} leaseMs */
export function createInboxJobs(db, owner, leaseMs) {
    /** @param {string} workItemId */
    const active = (workItemId) => db.prepare(`SELECT id FROM work_jobs
        WHERE id = ? AND owner = ? AND lease > ? AND completedAt IS NULL AND cancelRequested = 0`)
        .get(workItemId, owner, Date.now());

    return {
        active,
        /**
         * @param {string} alias
         * @param {string} [resumeId]
         */
        acquire(alias, resumeId) {
            return transaction(db, () => {
                const epoch = Date.now();
                const now = new Date(epoch).toISOString();
                const existing = /** @type {{id: string, owner: string, lease: number, runId: string | null, cancelRequested: number} | undefined} */ (
                    db.prepare(`SELECT w.id, w.owner, w.lease, w.runId, w.cancelRequested FROM work_jobs w
                        JOIN inbox_analysis_runs r ON r.work_id = w.id
                        WHERE r.alias = ? AND w.completedAt IS NULL AND (? IS NULL OR w.id = ?)`)
                        .get(alias, resumeId ?? null, resumeId ?? null)
                );
                if (existing) {
                    if (existing.lease > epoch || existing.cancelRequested || existing.owner === owner) {
                        return { workItemId: existing.id, claimed: false, runId: existing.runId };
                    }
                    db.prepare(`UPDATE work_jobs SET owner = ?, lease = ?, status = 'queued',
                        runId = NULL, canCancel = 0, detail = 'Resuming Inbox analysis', updatedAt = ? WHERE id = ?`)
                        .run(owner, epoch + leaseMs, now, existing.id);
                    db.prepare(`UPDATE inbox_analysis_jobs SET status = 'queued', detail = 'Waiting to resume', updated_at = ?
                        WHERE work_id = ? AND status = 'running'`).run(now, existing.id);
                    return { workItemId: existing.id, claimed: true, runId: null };
                }
                if (resumeId) return { workItemId: resumeId, claimed: false, runId: null };
                const id = randomUUID();
                db.prepare(`INSERT INTO work_jobs (id, owner, lease, title, kind, status, detail, startedAt, updatedAt)
                    VALUES (?, ?, ?, ?, 'inbox-classify', 'queued', 'Waiting for a background agent', ?, ?)`)
                    .run(id, owner, epoch + leaseMs, `Classify Inbox for ${alias}`, now, now);
                db.prepare("INSERT INTO inbox_analysis_runs (work_id, alias) VALUES (?, ?)").run(id, alias);
                return { workItemId: id, claimed: true, runId: null };
            });
        },
        interrupted() {
            return /** @type {Array<{id: string, alias: string}>} */ (
                db.prepare(`SELECT w.id, r.alias FROM work_jobs w JOIN inbox_analysis_runs r ON r.work_id = w.id
                    WHERE w.completedAt IS NULL AND w.cancelRequested = 0 AND w.lease <= ? AND w.owner <> ?
                    ORDER BY w.startedAt`).all(Date.now(), owner)
            );
        },
        /** @param {string} workItemId */
        account(workItemId) {
            const row = db.prepare("SELECT account_id, connection_id FROM inbox_analysis_runs WHERE work_id = ?").get(workItemId);
            return typeof row?.account_id === "string" ? {
                accountId: row.account_id,
                connectionId: typeof row.connection_id === "string" ? row.connection_id : null,
            } : undefined;
        },
        /** @param {string} workItemId @param {{accountId: string, connectionId: string | null, messageIds: string[]}} snapshot */
        seed(workItemId, { accountId, connectionId, messageIds }) {
            return transaction(db, () => {
                if (!active(workItemId)) return false;
                const updated = db.prepare(`UPDATE inbox_analysis_runs SET account_id = ?, connection_id = ?
                    WHERE work_id = ? AND account_id IS NULL`).run(accountId, connectionId, workItemId);
                if (!updated.changes) return false;
                const insert = db.prepare("INSERT INTO inbox_analysis_jobs (id, work_id, message_id, updated_at) VALUES (?, ?, ?, ?)");
                const now = new Date().toISOString();
                for (const messageId of messageIds) insert.run(randomUUID(), workItemId, messageId, now);
                return true;
            });
        },
        /** @param {string} workItemId @param {number} limit */
        claim(workItemId, limit) {
            return transaction(db, () => {
                if (!active(workItemId)) return [];
                const jobs = /** @type {InboxClaim[]} */ (
                    db.prepare(`SELECT j.work_id AS workItemId, ? AS owner, j.id AS jobId, j.message_id AS messageId, r.account_id AS accountId
                        FROM inbox_analysis_jobs j JOIN inbox_analysis_runs r ON r.work_id = j.work_id
                        WHERE j.work_id = ? AND j.status = 'queued' ORDER BY j.rowid LIMIT ?`).all(owner, workItemId, limit)
                );
                const update = db.prepare("UPDATE inbox_analysis_jobs SET status = 'running', detail = 'Analyzing email', updated_at = ? WHERE id = ?");
                const now = new Date().toISOString();
                for (const { jobId } of jobs) update.run(now, jobId);
                return jobs;
            });
        },
        /** @param {string} workItemId */
        counts(workItemId) {
            const counts = { queued: 0, running: 0, completed: 0, skipped: 0, failed: 0 };
            for (const { status, count } of db.prepare(`SELECT status, count(*) AS count FROM inbox_analysis_jobs
                WHERE work_id = ? GROUP BY status`).all(workItemId)) {
                if (status === "queued" || status === "running" || status === "completed" || status === "skipped" || status === "failed") {
                    counts[status] = Number(count);
                }
            }
            return counts;
        },
        /** @param {InboxClaim} claim @param {"skipped" | "failed"} status @param {string} detail */
        settle(claim, status, detail) {
            return settleInboxJob(db, claim, status, detail);
        },
    };
}
