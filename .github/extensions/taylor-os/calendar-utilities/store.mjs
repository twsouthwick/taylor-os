import { createCipheriv, createDecipheriv, randomBytes, randomUUID } from "node:crypto";
import { existsSync, mkdirSync } from "node:fs";
import { homedir } from "node:os";
import { dirname, isAbsolute, join, resolve } from "node:path";
import { DatabaseSync } from "node:sqlite";
import { pathToFileURL } from "node:url";
import { protect, unprotect } from "../personal-mail/storage.mjs";

const stateDirectory = join(
    process.env.LOCALAPPDATA ?? join(homedir(), ".local", "share"),
    "TaylorOS",
);
export const defaultStorePath = join(stateDirectory, "tayos.db");
const legacyStorePath = join(stateDirectory, "calendar-utilities", "utilities.db");
export const clientIdPattern = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i;

/** @param {DatabaseSync} db @param {string} key */
function readSetting(db, key) {
    const row = /** @type {{value: string} | undefined} */ (db.prepare("SELECT value FROM settings WHERE key = ?").get(key));
    return row?.value ?? null;
}

/** @param {string | undefined} path */
function readClientIdSeed(path) {
    if (!path || !existsSync(path)) return null;
    const db = new DatabaseSync(path, { readOnly: true });
    try {
        // Read the setting directly: an isolated database may run an older schema than the shared database.
        const settings = db.prepare("SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = 'settings'").get();
        return settings ? readSetting(db, "client-id") : null;
    } finally {
        db.close();
    }
}

/** Each entry upgrades the schema by one version; append new migrations, never edit old ones. */
const migrations = [
    `CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
     CREATE TABLE accounts (
         id TEXT PRIMARY KEY,
         label TEXT NOT NULL,
         client_id TEXT NOT NULL,
         authority TEXT NOT NULL,
         refresh_token TEXT NOT NULL,
         updated_at TEXT NOT NULL
     );`,
    `DELETE FROM accounts
       WHERE client_id = '12345678-0000-0000-0000-123456789abc'
         AND ((id = 'source' AND label = 'Microsoft account (source)')
           OR (id = 'destination' AND label = 'Microsoft account (destination)'));
     DELETE FROM settings
       WHERE key = 'client-id' AND value = '12345678-0000-0000-0000-123456789abc';`,
    `CREATE TABLE email_keep_observations (
         account_id TEXT NOT NULL,
         pattern TEXT NOT NULL,
         message_key TEXT NOT NULL,
         batch_id TEXT NOT NULL,
         label TEXT NOT NULL,
         PRIMARY KEY (account_id, pattern, message_key)
     );`,
    `CREATE TABLE mail_sync (
         account_id TEXT PRIMARY KEY,
         state TEXT NOT NULL
     );
     CREATE TABLE mail_messages (
         ref INTEGER PRIMARY KEY AUTOINCREMENT,
         account_id TEXT NOT NULL,
         message_id TEXT NOT NULL,
         received_at TEXT NOT NULL,
         pattern TEXT,
         content TEXT NOT NULL,
         suggestion TEXT,
         status TEXT NOT NULL DEFAULT 'new',
         UNIQUE (account_id, message_id)
     );
     CREATE TABLE mail_operations (
         id TEXT PRIMARY KEY,
         account_id TEXT NOT NULL,
         created_at TEXT NOT NULL,
         summary TEXT NOT NULL
     );
     CREATE TABLE email_keep_observations_v2 (
         account_id TEXT NOT NULL,
         pattern TEXT NOT NULL,
         message_key TEXT NOT NULL,
         batch_id TEXT NOT NULL,
         label TEXT NOT NULL,
         PRIMARY KEY (account_id, pattern, batch_id, message_key)
     );
     INSERT INTO email_keep_observations_v2 (account_id, pattern, message_key, batch_id, label)
         SELECT account_id, pattern, message_key, batch_id, label FROM email_keep_observations;
     DROP TABLE email_keep_observations;
     ALTER TABLE email_keep_observations_v2 RENAME TO email_keep_observations;`,
    `ALTER TABLE accounts ADD COLUMN connection_id TEXT NOT NULL DEFAULT '';
     UPDATE accounts SET connection_id = lower(hex(randomblob(16)));`,
    `ALTER TABLE mail_messages ADD COLUMN folder_key TEXT NOT NULL DEFAULT 'inbox';
     CREATE INDEX mail_messages_by_folder ON mail_messages (account_id, folder_key);
     ALTER TABLE mail_sync ADD COLUMN revision INTEGER NOT NULL DEFAULT 1;`,
];

/** @typedef {{id: string, label: string, clientId: string, authority: string}} StoredAccount */
/** @typedef {StoredAccount & {connectionId: string}} StoredConnection */
/** @typedef {{id: string, label: string, client_id: string, authority: string, connection_id: string}} AccountRow */
/** @typedef {{revision: number, folderIds: string[], deltaLinks: Array<[string, string]>,
 * folders: Array<{path: string, id: string}>, inboxId?: string, deletedItemsId?: string, syncedAt: string | null, error: string | null}} MailSyncState */
/**
 * @typedef {{ref: number, messageId: string, folderKey: string, receivedAt: string, pattern: string | null,
 * status: "new" | "suggested" | "kept", content: Record<string, any>, suggestion: Record<string, any> | null}} MailMessage
 */

/**
 * Opens the TaylorOS datastore. Refresh tokens are encrypted with AES-256-GCM using a key
 * that is itself protected for the current Windows user with DPAPI.
 * @param {{path?: string, legacyPath?: string, seedPath?: string, seedAccounts?: boolean, protectKey?: (value: string) => Promise<string>, unprotectKey?: (value: string) => Promise<string>}} [options]
 */
export function openStore(options = {}) {
    const requested = !options.path && process.env.TAYOS_DB_PATH?.trim();
    if (requested && !isAbsolute(requested)) throw new Error("TAYOS_DB_PATH must be an absolute path.");
    const override = requested ? resolve(requested) : undefined;
    const sharedPath = resolve(defaultStorePath);
    const isShared = !override || (process.platform === "win32"
        ? override.toLowerCase() === sharedPath.toLowerCase() : override === sharedPath);
    const {
        path = !isShared && override ? override : defaultStorePath,
        legacyPath = path === defaultStorePath ? legacyStorePath : undefined,
        seedPath = !options.path && !isShared ? defaultStorePath : undefined,
        seedAccounts = !options.path && process.env.TAYOS_SEED_ACCOUNTS === "1",
        protectKey = protect,
        unprotectKey = unprotect,
    } = options;
    if (path !== ":memory:") mkdirSync(dirname(path), { recursive: true });
    const db = new DatabaseSync(path);
    try {
        db.exec("PRAGMA busy_timeout = 5000; PRAGMA journal_mode = WAL;");
        db.exec("BEGIN IMMEDIATE");
        let attachedLegacy = false;
        let attachedSeed = false;
        try {
            const version = Number(db.prepare("PRAGMA user_version").get()?.user_version);
            if (version > migrations.length) throw new Error("tayos.db was created by a newer version of TaylorOS.");
            for (let next = version; next < migrations.length; next++) {
                db.exec(migrations[next]);
                if (next === 0 && legacyPath && existsSync(legacyPath)) {
                    // Copy the encrypted tokens and their DPAPI-protected key together, including committed WAL data.
                    db.prepare("ATTACH DATABASE ? AS legacy").run(`${pathToFileURL(legacyPath).href}?mode=ro`);
                    attachedLegacy = true;
                    db.exec(`INSERT INTO main.settings (key, value) SELECT key, value FROM legacy.settings;
                             INSERT INTO main.accounts (id, label, client_id, authority, refresh_token, updated_at)
                                 SELECT id, label, client_id, authority, refresh_token, updated_at FROM legacy.accounts;`);
                }
                db.exec(`PRAGMA user_version = ${next + 1}`);
            }
            if (version === 0 && !attachedLegacy && seedAccounts && seedPath && existsSync(seedPath)) {
                db.prepare("ATTACH DATABASE ? AS seed").run(`${pathToFileURL(seedPath).href}?mode=ro`);
                attachedSeed = true;
                // The token rows and the DPAPI-protected key must come from the same snapshot.
                if (db.prepare("SELECT 1 FROM seed.accounts LIMIT 1").get() &&
                    !db.prepare("SELECT 1 FROM seed.settings WHERE key = 'encryption-key' AND length(value) > 0").get()) {
                    throw new Error("The shared TaylorOS database has accounts but is missing their encryption key.");
                }
                db.exec(`INSERT INTO main.settings (key, value)
                            SELECT key, value FROM seed.settings WHERE key = 'encryption-key'
                              AND EXISTS (SELECT 1 FROM seed.accounts);
                         INSERT INTO main.accounts (id, label, client_id, authority, refresh_token, updated_at, connection_id)
                            SELECT id, label, client_id, authority, refresh_token, updated_at, lower(hex(randomblob(16))) FROM seed.accounts;`);
            }
            db.exec("COMMIT");
        } catch (error) {
            db.exec("ROLLBACK");
            throw error;
        }
        if (attachedLegacy) db.exec("DETACH DATABASE legacy");
        if (attachedSeed) db.exec("DETACH DATABASE seed");
    } catch (error) {
        db.close();
        throw error;
    }

    /** @param {string} key */
    function getSetting(key) {
        return readSetting(db, key);
    }
    /** @param {string} key @param {string} value */
    function setSetting(key, value) {
        db.prepare("INSERT INTO settings (key, value) VALUES (?, ?) ON CONFLICT(key) DO UPDATE SET value = excluded.value").run(key, value);
    }

    /** @param {() => Promise<unknown>} fallback */
    async function getOrSeedClientId(fallback) {
        const saved = getSetting("client-id");
        if (saved && clientIdPattern.test(saved)) return saved;
        const configured = process.env.GRAPH_CLIENT_ID?.trim();
        const shared = configured && clientIdPattern.test(configured) ? configured : readClientIdSeed(seedPath)?.trim();
        const candidate = shared && clientIdPattern.test(shared) ? shared : await fallback();
        if (typeof candidate !== "string" || !clientIdPattern.test(candidate.trim())) return null;
        // The fallback can yield to another request saving an explicit choice.
        const current = getSetting("client-id");
        if (current && clientIdPattern.test(current)) return current;
        setSetting("client-id", candidate.trim());
        return candidate.trim();
    }

    /** @type {Promise<Buffer> | null} */
    let keyPromise = null;
    function encryptionKey() {
        keyPromise ??= (async () => {
            let stored = getSetting("encryption-key");
            if (!stored) {
                const key = randomBytes(32);
                const protectedKey = await protectKey(key.toString("base64"));
                const { changes } = db.prepare("INSERT INTO settings (key, value) VALUES ('encryption-key', ?) ON CONFLICT(key) DO NOTHING").run(protectedKey);
                if (changes) return key;
                stored = getSetting("encryption-key");
            }
            if (!stored) throw new Error("The TaylorOS encryption key is missing.");
            const key = Buffer.from(await unprotectKey(stored), "base64");
            if (key.length !== 32) throw new Error("The TaylorOS encryption key is corrupt.");
            return key;
        })().catch((error) => {
            keyPromise = null;
            throw error;
        });
        return keyPromise;
    }

    /** @param {string} plaintext @param {string} context */
    async function seal(plaintext, context) {
        const iv = randomBytes(12);
        const cipher = createCipheriv("aes-256-gcm", await encryptionKey(), iv).setAAD(Buffer.from(context));
        const data = Buffer.concat([cipher.update(plaintext, "utf8"), cipher.final()]);
        return ["v1", iv, cipher.getAuthTag(), data].map((part) => typeof part === "string" ? part : part.toString("base64url")).join(".");
    }
    /** @param {string} sealed @param {string} context */
    async function open(sealed, context) {
        const [format, iv, tag, data] = sealed.split(".");
        if (format !== "v1" || !iv || !tag || !data) throw new Error("A stored credential is corrupt.");
        const decipher = createDecipheriv("aes-256-gcm", await encryptionKey(), Buffer.from(iv, "base64url"))
            .setAAD(Buffer.from(context))
            .setAuthTag(Buffer.from(tag, "base64url"));
        return Buffer.concat([decipher.update(Buffer.from(data, "base64url")), decipher.final()]).toString("utf8");
    }

    /** @param {AccountRow} row @returns {StoredConnection} */
    function toConnection({ id, label, client_id, authority, connection_id }) {
        return { id, label, clientId: client_id, authority, connectionId: connection_id };
    }

    function listConnections() {
        return /** @type {AccountRow[]} */ (
            db.prepare("SELECT id, label, client_id, authority, connection_id FROM accounts ORDER BY label").all()
        ).map(toConnection);
    }

    return {
        getSetting,
        getOrSeedClientId,
        setSetting,
        /** @returns {StoredAccount[]} */
        listAccounts() {
            return listConnections().map(({ connectionId, ...account }) => account);
        },
        listConnections,
        /** @param {string} id */
        getConnection(id) {
            const row = /** @type {AccountRow | undefined} */ (
                db.prepare("SELECT id, label, client_id, authority, connection_id FROM accounts WHERE id = ?").get(id)
            );
            return row ? toConnection(row) : undefined;
        },
        /** @param {StoredAccount & {refreshToken: string}} account @param {string} [replacing] */
        async saveAccount({ id, label, clientId, authority, refreshToken }, replacing) {
            const sealed = await seal(refreshToken, `account:${id}`);
            const connectionId = randomUUID();
            const updatedAt = new Date().toISOString();
            const result = replacing === undefined
                ? db.prepare(`INSERT INTO accounts (id, label, client_id, authority, refresh_token, updated_at, connection_id) VALUES (?, ?, ?, ?, ?, ?, ?)
                    ON CONFLICT(id) DO UPDATE SET label = excluded.label, client_id = excluded.client_id, authority = excluded.authority,
                    refresh_token = excluded.refresh_token, updated_at = excluded.updated_at, connection_id = excluded.connection_id`)
                    .run(id, label, clientId, authority, sealed, updatedAt, connectionId)
                : db.prepare(`UPDATE accounts SET label = ?, client_id = ?, authority = ?, refresh_token = ?, updated_at = ?, connection_id = ?
                    WHERE id = ? AND connection_id = ?`)
                    .run(label, clientId, authority, sealed, updatedAt, connectionId, id, replacing);
            if (!result.changes) throw new Error("The account changed during sign-in. Try again with the current connection.");
            return connectionId;
        },
        /** @param {string} id */
        async loadRefreshToken(id) {
            const row = /** @type {{refresh_token: string} | undefined} */ (db.prepare("SELECT refresh_token FROM accounts WHERE id = ?").get(id));
            return row ? open(row.refresh_token, `account:${id}`) : null;
        },
        /** @param {string} id */
        async loadAccountCredential(id) {
            const row = /** @type {{refresh_token: string} | undefined} */ (db.prepare("SELECT refresh_token FROM accounts WHERE id = ?").get(id));
            return row ? { version: row.refresh_token, refreshToken: await open(row.refresh_token, `account:${id}`) } : null;
        },
        /** @param {string} id @param {{version: string, refreshToken: string}} current @param {string | undefined} replacement */
        async rotateAccountCredential(id, current, replacement) {
            if (!replacement || replacement === current.refreshToken) {
                return db.prepare("SELECT 1 FROM accounts WHERE id = ? AND refresh_token = ?").get(id, current.version) ? current.version : null;
            }
            const sealed = await seal(replacement, `account:${id}`);
            const result = db.prepare("UPDATE accounts SET refresh_token = ?, updated_at = ? WHERE id = ? AND refresh_token = ?")
                .run(sealed, new Date().toISOString(), id, current.version);
            return result.changes ? sealed : null;
        },
        /** @param {string} id */
        removeAccount(id) {
            db.prepare("DELETE FROM accounts WHERE id = ?").run(id);
        },
        /** @param {string} accountId @returns {Set<string>} */
        learnedEmailPatterns(accountId) {
            const rows = /** @type {Array<{pattern: string}>} */ (db.prepare(`
                SELECT pattern FROM email_keep_observations WHERE account_id = ?
                GROUP BY pattern HAVING COUNT(DISTINCT batch_id) >= 2
            `).all(accountId));
            return new Set(rows.map(({ pattern }) => pattern));
        },
        /** @param {string} accountId @param {string} pattern @param {string} batchId @param {string[]} messageKeys @param {string} label */
        async recordEmailKeeps(accountId, pattern, batchId, messageKeys, label) {
            const sealed = await seal(label, `email-keep:${accountId}:${pattern}`);
            const insert = db.prepare(`
                INSERT INTO email_keep_observations (account_id, pattern, batch_id, message_key, label)
                VALUES (?, ?, ?, ?, ?) ON CONFLICT DO NOTHING
            `);
            db.exec("BEGIN IMMEDIATE");
            try {
                for (const key of messageKeys) insert.run(accountId, pattern, batchId, key, sealed);
                db.exec("COMMIT");
            } catch (error) {
                db.exec("ROLLBACK");
                throw error;
            }
        },
        /** @param {string} accountId */
        async listEmailPreferences(accountId) {
            const rows = /** @type {Array<{pattern: string, label: string, batches: number}>} */ (db.prepare(`
                SELECT pattern, MIN(label) AS label, COUNT(DISTINCT batch_id) AS batches
                FROM email_keep_observations WHERE account_id = ? GROUP BY pattern ORDER BY batches DESC, pattern
            `).all(accountId));
            return Promise.all(rows.map(async ({ pattern, label, batches }) => ({
                pattern, batches, label: await open(label, `email-keep:${accountId}:${pattern}`),
            })));
        },
        /** @param {string} accountId @param {string} pattern */
        forgetEmailPreference(accountId, pattern) {
            db.prepare("DELETE FROM email_keep_observations WHERE account_id = ? AND pattern = ?").run(accountId, pattern);
        },
        /** @param {string} accountId */
        mailSyncRevision(accountId) {
            return Number(db.prepare("SELECT revision FROM mail_sync WHERE account_id = ?").get(accountId)?.revision ?? 0);
        },
        /** Scope, folder map and delta cursors for one mailbox. @param {string} accountId @returns {Promise<MailSyncState>} */
        async getMailSync(accountId) {
            const row = /** @type {{state: string, revision: number} | undefined} */ (
                db.prepare("SELECT state, revision FROM mail_sync WHERE account_id = ?").get(accountId)
            );
            const { deltaLink, deltaLinks, folderIds, ...rest } = row
                ? JSON.parse(await open(row.state, `mail-sync:${accountId}`))
                : { folders: [], syncedAt: null, error: null };
            return {
                ...rest,
                revision: row?.revision ?? 0,
                folderIds: folderIds ?? ["inbox"],
                deltaLinks: deltaLinks ?? (deltaLink ? [["inbox", deltaLink]] : []),
            };
        },
        /** @param {string} accountId @param {MailSyncState} snapshot @param {string[]} [clearFolders] */
        async saveMailSync(accountId, { revision, ...state }, clearFolders = []) {
            const sealed = await seal(JSON.stringify(state), `mail-sync:${accountId}`);
            db.exec("BEGIN IMMEDIATE");
            try {
                const changed = revision === 0
                    ? db.prepare("INSERT INTO mail_sync (account_id, state) VALUES (?, ?) ON CONFLICT(account_id) DO NOTHING").run(accountId, sealed)
                    : db.prepare("UPDATE mail_sync SET state = ?, revision = revision + 1 WHERE account_id = ? AND revision = ?").run(sealed, accountId, revision);
                if (changed.changes) {
                    const clear = db.prepare("DELETE FROM mail_messages WHERE account_id = ? AND folder_key = ?");
                    for (const key of clearFolders) clear.run(accountId, key);
                }
                db.exec("COMMIT");
                return Boolean(changed.changes);
            } catch (error) {
                db.exec("ROLLBACK");
                throw error;
            }
        },
        /** @returns {string[]} */
        mailSyncAccounts() {
            return /** @type {Array<{account_id: string}>} */ (db.prepare("SELECT account_id FROM mail_sync").all()).map(({ account_id }) => account_id);
        },
        /**
         * Applies a folder delta page only if the sync snapshot is still current.
         * @param {string} accountId
         * @param {number} revision
         * @param {string} folderKey
         * @param {Array<{messageId: string, receivedAt: string, pattern: string | null, content: Record<string, unknown>}>} upserts
         * @param {string[]} removals
         */
        async writeMailMessages(accountId, revision, folderKey, upserts, removals) {
            const sealed = await Promise.all(upserts.map(async (message) => ({
                ...message, content: await seal(JSON.stringify(message.content), `mail:${accountId}:${message.messageId}`),
            })));
            const upsert = db.prepare(`
                INSERT INTO mail_messages (account_id, message_id, received_at, pattern, content, folder_key) VALUES (?, ?, ?, ?, ?, ?)
                ON CONFLICT(account_id, message_id) DO UPDATE SET
                    received_at = excluded.received_at, pattern = excluded.pattern, content = excluded.content
            `);
            const removePrevious = db.prepare("DELETE FROM mail_messages WHERE account_id = ? AND message_id = ? AND folder_key <> ?");
            const remove = db.prepare("DELETE FROM mail_messages WHERE account_id = ? AND message_id = ? AND folder_key = ?");
            db.exec("BEGIN IMMEDIATE");
            try {
                const current = this.mailSyncRevision(accountId) === revision;
                if (current) {
                    for (const { messageId, receivedAt, pattern, content } of sealed) {
                        // A message found in a different folder needs a fresh review ref.
                        removePrevious.run(accountId, messageId, folderKey);
                        upsert.run(accountId, messageId, receivedAt, pattern, content, folderKey);
                    }
                    for (const messageId of removals) remove.run(accountId, messageId, folderKey);
                }
                db.exec("COMMIT");
                return current;
            } catch (error) {
                db.exec("ROLLBACK");
                throw error;
            }
        },
        /** @param {string} accountId @param {Array<{ref: number, folderKey: string}>} messages */
        removeAppliedMailMessages(accountId, messages) {
            const remove = db.prepare("DELETE FROM mail_messages WHERE account_id = ? AND ref = ? AND folder_key = ?");
            for (const { ref, folderKey } of messages) remove.run(accountId, ref, folderKey);
        },
        /** @param {string} accountId @param {Array<{ref: number, folderKey: string, messageId: string}>} messages */
        mailSourcesMatch(accountId, messages) {
            const find = db.prepare("SELECT 1 FROM mail_messages WHERE account_id = ? AND ref = ? AND folder_key = ? AND message_id = ?");
            return messages.every(({ ref, folderKey, messageId }) => Boolean(find.get(accountId, ref, folderKey, messageId)));
        },
        /** @param {string} accountId @returns {Promise<MailMessage[]>} */
        async listMailMessages(accountId) {
            const rows = /** @type {Array<{ref: number, message_id: string, folder_key: string, received_at: string, pattern: string | null, content: string, suggestion: string | null, status: string}>} */ (
                db.prepare("SELECT ref, message_id, folder_key, received_at, pattern, content, suggestion, status FROM mail_messages WHERE account_id = ? ORDER BY received_at DESC").all(accountId)
            );
            return Promise.all(rows.map(async (row) => ({
                ref: row.ref,
                messageId: row.message_id,
                folderKey: row.folder_key,
                receivedAt: row.received_at,
                pattern: row.pattern,
                status: /** @type {MailMessage["status"]} */ (row.status),
                content: JSON.parse(await open(row.content, `mail:${accountId}:${row.message_id}`)),
                suggestion: row.suggestion ? JSON.parse(await open(row.suggestion, `mail-suggestion:${accountId}:${row.message_id}`)) : null,
            })));
        },
        /** @param {string} accountId @param {Array<{ref: number, folderKey: string, messageId: string, suggestion: Record<string, unknown>}>} suggestions */
        async saveMailSuggestions(accountId, suggestions) {
            const sealed = await Promise.all(suggestions.map(async ({ ref, folderKey, messageId, suggestion }) => ({
                ref, folderKey, suggestion: await seal(JSON.stringify(suggestion), `mail-suggestion:${accountId}:${messageId}`),
            })));
            const update = db.prepare("UPDATE mail_messages SET suggestion = ?, status = CASE status WHEN 'kept' THEN 'kept' ELSE 'suggested' END WHERE account_id = ? AND ref = ? AND folder_key = ?");
            db.exec("BEGIN IMMEDIATE");
            try {
                let saved = 0;
                for (const { ref, folderKey, suggestion } of sealed) saved += Number(update.run(suggestion, accountId, ref, folderKey).changes);
                db.exec("COMMIT");
                return saved;
            } catch (error) {
                db.exec("ROLLBACK");
                throw error;
            }
        },
        /** @param {string} accountId @param {Array<{ref: number, folderKey: string}>} messages @param {"kept" | "suggested" | "new"} status */
        setMailStatus(accountId, messages, status) {
            const update = db.prepare(`UPDATE mail_messages SET status = CASE WHEN ? = 'suggested' AND suggestion IS NULL THEN 'new' ELSE ? END
                WHERE account_id = ? AND ref = ? AND folder_key = ?`);
            for (const { ref, folderKey } of messages) update.run(status, status, accountId, ref, folderKey);
        },
        /** @param {string} accountId @param {string} id @param {Record<string, unknown>} summary */
        async addMailOperation(accountId, id, summary) {
            const createdAt = new Date().toISOString();
            db.prepare("INSERT INTO mail_operations (id, account_id, created_at, summary) VALUES (?, ?, ?, ?)")
                .run(id, accountId, createdAt, await seal(JSON.stringify(summary), `mail-operation:${accountId}:${id}`));
        },
        /** @param {string} accountId @param {number} [limit] */
        async listMailOperations(accountId, limit = 10) {
            const rows = /** @type {Array<{id: string, created_at: string, summary: string}>} */ (
                db.prepare("SELECT id, created_at, summary FROM mail_operations WHERE account_id = ? ORDER BY created_at DESC LIMIT ?").all(accountId, limit)
            );
            return Promise.all(rows.map(async ({ id, created_at, summary }) => ({
                id, createdAt: created_at, ...JSON.parse(await open(summary, `mail-operation:${accountId}:${id}`)),
            })));
        },
        close() {
            db.close();
        },
    };
}

/** @typedef {ReturnType<typeof openStore>} Store */
