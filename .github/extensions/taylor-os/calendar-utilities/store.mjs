import { createCipheriv, createDecipheriv, createHash, randomBytes, randomUUID } from "node:crypto";
import { existsSync, mkdirSync, realpathSync, statSync } from "node:fs";
import { homedir } from "node:os";
import { dirname, isAbsolute, join, resolve } from "node:path";
import { DatabaseSync } from "node:sqlite";
import { fileURLToPath, pathToFileURL } from "node:url";
import { protect, unprotect } from "../personal-mail/storage.mjs";
import { settleInboxJob } from "../inbox-jobs.mjs";
import { googleAuthority, googleClient } from "./google-auth.mjs";

const extensionCheckout = fileURLToPath(new URL("../../../../", import.meta.url));
const stateDirectory = () => resolve(process.env.LOCALAPPDATA ?? join(homedir(), ".local", "share"), "TaylorOS");
const retiredClientFingerprint = "149bad5dcb53163262ecce7211f1ec607a2d0b2c6aa21e7f66f4be6976165404";
const retiredClientPlaceholder = "00000000-0000-0000-0000-000000000000";
export const clientIdPattern = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i;

/** @param {string} checkoutPath */
function testStoreKey(checkoutPath) {
    const marker = statSync(join(checkoutPath, ".tayos-test-db"), { throwIfNoEntry: false });
    if (!marker) return undefined;
    if (!marker.isFile()) throw new Error(".tayos-test-db must be a file.");
    return createHash("sha256").update(realpathSync.native(checkoutPath)).digest("hex");
}

// Keep the eager job queue and the lazy account store on the same database until extension reload.
const extensionTestKey = testStoreKey(extensionCheckout);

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

/** @param {boolean} [repair] */
function agendaSchema(repair = false) {
    const ifMissing = repair ? "IF NOT EXISTS " : "";
    return `CREATE TABLE ${ifMissing}calendar_agenda (
         account_id TEXT PRIMARY KEY REFERENCES accounts(id) ON DELETE CASCADE,
         started_at INTEGER NOT NULL,
         content TEXT NOT NULL
     );
     CREATE TRIGGER ${ifMissing}clear_agenda_on_reconnect AFTER UPDATE OF connection_id ON accounts
     WHEN OLD.connection_id <> NEW.connection_id
     BEGIN
         DELETE FROM calendar_agenda WHERE account_id = OLD.id;
     END;`;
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
       WHERE is_retired_calendar_client(client_id)
         AND ((id = 'source' AND label = 'Microsoft account (source)')
           OR (id = 'destination' AND label = 'Microsoft account (destination)'));
     DELETE FROM settings
       WHERE key = 'client-id' AND is_retired_calendar_client(value);`,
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
    agendaSchema(),
    // Some databases report version 6 without the agenda table or its reconnect trigger.
    agendaSchema(true),
];

/** @typedef {{id: string, label: string, clientId: string, authority: string}} StoredAccount */
/** @typedef {"microsoft" | "google"} AccountProvider */
/** @typedef {StoredAccount & {connectionId: string, provider: AccountProvider}} StoredConnection */
/** @typedef {{id: string, label: string, client_id: string, authority: string, connection_id: string}} AccountRow */
/** @typedef {{deltaLink: string | null, folders: Array<{path: string, id: string}>, syncedAt: string | null, error: string | null}} MailSyncState */
/**
 * @typedef {{ref: number, messageId: string, receivedAt: string, pattern: string | null,
 * status: "new" | "suggested" | "kept" | "handled", content: Record<string, any>, suggestion: Record<string, any> | null}} MailMessage
 */

/** @param {string} [checkoutPath] @param {string} [explicitPath] */
function storeConfiguration(checkoutPath, explicitPath) {
    const directory = stateDirectory();
    const sharedPath = join(directory, "tayos.db");
    const legacyPath = join(directory, "calendar-utilities", "utilities.db");
    if (explicitPath !== undefined) return { path: explicitPath, legacyPath: explicitPath === sharedPath ? legacyPath : undefined };

    const testKey = checkoutPath === undefined ? extensionTestKey : testStoreKey(checkoutPath);
    if (testKey) return { path: join(directory, "schema-tests", `${testKey}.db`) };

    const requested = process.env.TAYOS_DB_PATH?.trim();
    if (requested && !isAbsolute(requested)) throw new Error("TAYOS_DB_PATH must be an absolute path.");
    const path = requested ? resolve(requested) : sharedPath;
    const isShared = process.platform === "win32" ? path.toLowerCase() === sharedPath.toLowerCase() : path === sharedPath;
    return isShared
        ? { path: sharedPath, legacyPath }
        : { path, seedPath: sharedPath, seedAccounts: process.env.TAYOS_SEED_ACCOUNTS === "1" };
}

/** @param {string} [checkoutPath] */
export function configuredStorePath(checkoutPath) {
    return storeConfiguration(checkoutPath).path;
}

/**
 * Opens the TaylorOS datastore. Refresh tokens are encrypted with AES-256-GCM using a key
 * that is itself protected for the current Windows user with DPAPI.
 * @param {{path?: string, checkoutPath?: string, legacyPath?: string, seedPath?: string, seedAccounts?: boolean, protectKey?: (value: string) => Promise<string>, unprotectKey?: (value: string) => Promise<string>}} [options]
 */
export function openStore(options = {}) {
    const config = storeConfiguration(options.checkoutPath, options.path);
    const {
        path = config.path,
        legacyPath = config.legacyPath,
        seedPath = config.seedPath,
        seedAccounts = config.seedAccounts ?? false,
        protectKey = protect,
        unprotectKey = unprotect,
    } = options;
    if (path !== ":memory:") mkdirSync(dirname(path), { recursive: true });
    const db = new DatabaseSync(path);
    try {
        // Match the old registration without embedding its ID in the migration.
        db.function("is_retired_calendar_client", { deterministic: true }, value =>
            Number(typeof value === "string" && (value === retiredClientPlaceholder ||
                createHash("sha256").update(value).digest("hex") === retiredClientFingerprint)));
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
        return { id, label, clientId: client_id, authority, connectionId: connection_id, provider: authority === googleAuthority ? "google" : "microsoft" };
    }

    /** @param {AccountProvider} [provider] */
    function listConnections(provider) {
        return /** @type {AccountRow[]} */ (
            db.prepare("SELECT id, label, client_id, authority, connection_id FROM accounts ORDER BY label").all()
        ).map(toConnection).filter((account) => !provider || account.provider === provider);
    }

    /** @param {string} id @param {string | undefined} connectionId */
    function assertMailConnection(id, connectionId) {
        if (connectionId !== undefined && !db.prepare("SELECT 1 FROM accounts WHERE id = ? AND connection_id = ?").get(id, connectionId)) {
            throw new Error("The mailbox connection changed. Sync or review again.");
        }
    }

    return {
        getSetting,
        getOrSeedClientId,
        setSetting,
        hasGoogleClient: () => Boolean(getSetting("google-client")),
        async loadGoogleClient() {
            const value = getSetting("google-client");
            if (!value) return null;
            const client = JSON.parse(await open(value, "google-client"));
            return googleClient(client.clientId, client.clientSecret);
        },
        /** @param {import("./google-auth.mjs").GoogleClient} client */
        async saveGoogleClient(client) {
            setSetting("google-client", await seal(JSON.stringify(client), "google-client"));
        },
        /** @returns {StoredAccount[]} */
        listAccounts() {
            return listConnections().map(({ connectionId, provider, ...account }) => account);
        },
        listConnections,
        /** @param {StoredConnection} account @returns {Promise<string[] | null>} */
        async loadAgendaSelection(account) {
            const key = `agenda-selection:${account.id}`;
            const saved = getSetting(key);
            return saved === null ? null : JSON.parse(await open(saved, key));
        },
        /** @param {StoredConnection} account @param {string[] | null} calendarIds */
        async saveAgendaSelection(account, calendarIds) {
            const key = `agenda-selection:${account.id}`;
            const value = await seal(JSON.stringify(calendarIds), key);
            const { changes } = db.prepare(`INSERT INTO settings (key, value)
                SELECT ?, ? FROM accounts WHERE id = ? AND connection_id = ?
                ON CONFLICT(key) DO UPDATE SET value = excluded.value`)
                .run(key, value, account.id, account.connectionId);
            if (!changes) throw new Error("The account changed. Choose calendars again for the current connection.");
        },
        /** @param {StoredConnection} account @returns {Promise<import("./agenda.mjs").AgendaSnapshot | null>} */
        async loadAgenda(account) {
            const row = db.prepare(`SELECT content FROM calendar_agenda JOIN accounts ON accounts.id = account_id
                WHERE account_id = ? AND connection_id = ?`).get(account.id, account.connectionId);
            return row && typeof row.content === "string"
                ? JSON.parse(await open(row.content, `agenda:${account.connectionId}`)) : null;
        },
        /** @param {StoredConnection} account @param {number} startedAt @param {import("./agenda.mjs").AgendaSnapshot} snapshot */
        async saveAgenda(account, startedAt, snapshot) {
            const content = await seal(JSON.stringify(snapshot), `agenda:${account.connectionId}`);
            db.prepare(`INSERT INTO calendar_agenda (account_id, started_at, content)
                SELECT id, ?, ? FROM accounts WHERE id = ? AND connection_id = ?
                ON CONFLICT(account_id) DO UPDATE SET started_at = excluded.started_at, content = excluded.content
                WHERE excluded.started_at >= calendar_agenda.started_at`)
                .run(startedAt, content, account.id, account.connectionId);
        },
        /** @param {string} id */
        getConnection(id) {
            const row = /** @type {AccountRow | undefined} */ (
                db.prepare("SELECT id, label, client_id, authority, connection_id FROM accounts WHERE id = ?").get(id)
            );
            return row ? toConnection(row) : undefined;
        },
        /** @param {StoredAccount & {refreshToken: string, clientSecret?: string}} account @param {string} [replacing] */
        async saveAccount({ id, label, clientId, authority, refreshToken, clientSecret }, replacing) {
            // Google credentials are JSON so an optional legacy client secret can travel with the refresh token.
            const sealed = await seal(authority === googleAuthority ? JSON.stringify({ refreshToken, clientSecret }) : refreshToken, `account:${id}`);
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
            return (await this.loadAccountCredential(id))?.refreshToken ?? null;
        },
        /** @param {string} id @param {string} [connectionId] */
        async loadAccountCredential(id, connectionId) {
            const row = /** @type {{refresh_token: string, authority: string} | undefined} */ (db.prepare(
                "SELECT refresh_token, authority FROM accounts WHERE id = ? AND (? IS NULL OR connection_id = ?)"
            ).get(id, connectionId ?? null, connectionId ?? null));
            if (!row) return null;
            const value = await open(row.refresh_token, `account:${id}`);
            if (row.authority === googleAuthority) {
                const { refreshToken, clientSecret } = JSON.parse(value);
                if (typeof refreshToken !== "string" || !refreshToken || (clientSecret !== undefined && typeof clientSecret !== "string")) {
                    throw new Error("The Google connection is missing credentials. Reconnect in Accounts.");
                }
                return { version: row.refresh_token, refreshToken, clientSecret: clientSecret || undefined, google: true };
            }
            return { version: row.refresh_token, refreshToken: value };
        },
        /** @param {string} id @param {{version: string, refreshToken: string, clientSecret?: string, google?: boolean}} current @param {string | undefined} replacement */
        async rotateAccountCredential(id, current, replacement) {
            if (!replacement || replacement === current.refreshToken) {
                return db.prepare("SELECT 1 FROM accounts WHERE id = ? AND refresh_token = ?").get(id, current.version) ? current.version : null;
            }
            const value = current.google ? JSON.stringify({ refreshToken: replacement, clientSecret: current.clientSecret }) : replacement;
            const sealed = await seal(value, `account:${id}`);
            const result = db.prepare("UPDATE accounts SET refresh_token = ?, updated_at = ? WHERE id = ? AND refresh_token = ?")
                .run(sealed, new Date().toISOString(), id, current.version);
            return result.changes ? sealed : null;
        },
        /** @param {string} id */
        removeAccount(id) {
            db.exec("BEGIN IMMEDIATE");
            try {
                db.prepare("DELETE FROM accounts WHERE id = ?").run(id);
                db.prepare("DELETE FROM settings WHERE key = ?").run(`agenda-selection:${id}`);
                db.prepare("DELETE FROM settings WHERE key = ?").run(`email-cleanup-rules:${id}`);
                db.exec("COMMIT");
            } catch (error) {
                db.exec("ROLLBACK");
                throw error;
            }
        },
        /** @param {string} accountId */
        async listEmailCleanupRules(accountId) {
            const stored = getSetting(`email-cleanup-rules:${accountId}`);
            if (!stored) return [];
            const rules = JSON.parse(await open(stored, `email-cleanup-rules:${accountId}`));
            if (!Array.isArray(rules)) throw new Error("Stored email cleanup rules are corrupt.");
            return rules;
        },
        /** @param {string} accountId @param {Record<string, unknown>} rule */
        async saveEmailCleanupRule(accountId, rule) {
            const key = `email-cleanup-rules:${accountId}`;
            const existing = getSetting(key);
            const rules = existing ? JSON.parse(await open(existing, key)) : [];
            if (!Array.isArray(rules)) throw new Error("Stored email cleanup rules are corrupt.");
            const stored = await seal(JSON.stringify([...rules, rule]), key);
            setSetting(key, stored);
        },
        /** @param {string} accountId @param {string} ruleId */
        async removeEmailCleanupRule(accountId, ruleId) {
            const key = `email-cleanup-rules:${accountId}`;
            const stored = getSetting(key);
            const rules = stored ? JSON.parse(await open(stored, key)) : [];
            if (!Array.isArray(rules)) throw new Error("Stored email cleanup rules are corrupt.");
            const updated = rules.filter((/** @type {{id?: string}} */ rule) => rule.id !== ruleId);
            if (updated.length === rules.length) return false;
            if (updated.length) setSetting(key, await seal(JSON.stringify(updated), key));
            else db.prepare("DELETE FROM settings WHERE key = ?").run(key);
            return true;
        },
        /** @param {StoredConnection} account */
        removeGoogleAccount({ id, connectionId }) {
            db.exec("BEGIN IMMEDIATE");
            try {
                const removed = db.prepare("DELETE FROM accounts WHERE id = ? AND connection_id = ? AND authority = ?")
                    .run(id, connectionId, googleAuthority);
                if (!removed.changes) throw new Error("The Google connection changed. Refresh Accounts and try again.");
                for (const table of ["mail_sync", "mail_messages", "mail_operations", "email_keep_observations"]) {
                    db.prepare(`DELETE FROM ${table} WHERE account_id = ?`).run(id);
                }
                db.prepare("DELETE FROM settings WHERE key = ?").run(`agenda-selection:${id}`);
                db.prepare("DELETE FROM settings WHERE key = ?").run(`email-cleanup-rules:${id}`);
                db.exec("COMMIT");
            } catch (error) {
                db.exec("ROLLBACK");
                throw error;
            }
        },
        /** @param {string} accountId @returns {Set<string>} */
        learnedEmailPatterns(accountId) {
            const rows = /** @type {Array<{pattern: string}>} */ (db.prepare(`
                SELECT pattern FROM email_keep_observations WHERE account_id = ?
                GROUP BY pattern HAVING COUNT(DISTINCT batch_id) >= 2
            `).all(accountId));
            return new Set(rows.map(({ pattern }) => pattern));
        },
        /** @param {string} accountId @param {string} pattern @param {string} batchId @param {string[]} messageKeys @param {string} label @param {string} [connectionId] */
        async recordEmailKeeps(accountId, pattern, batchId, messageKeys, label, connectionId) {
            const sealed = await seal(label, `email-keep:${accountId}:${pattern}`);
            const insert = db.prepare(`
                INSERT INTO email_keep_observations (account_id, pattern, batch_id, message_key, label)
                VALUES (?, ?, ?, ?, ?) ON CONFLICT DO NOTHING
            `);
            db.exec("BEGIN IMMEDIATE");
            try {
                assertMailConnection(accountId, connectionId);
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
        /** Sync state (delta link and folder map) for one mailbox's Inbox mirror. @param {string} accountId */
        async getMailSync(accountId) {
            const row = /** @type {{state: string} | undefined} */ (db.prepare("SELECT state FROM mail_sync WHERE account_id = ?").get(accountId));
            return row ? /** @type {MailSyncState} */ (JSON.parse(await open(row.state, `mail-sync:${accountId}`))) : null;
        },
        /** @param {string} accountId @param {MailSyncState} state @param {string} [connectionId] */
        async saveMailSync(accountId, state, connectionId) {
            const sealed = await seal(JSON.stringify(state), `mail-sync:${accountId}`);
            assertMailConnection(accountId, connectionId);
            db.prepare("INSERT INTO mail_sync (account_id, state) VALUES (?, ?) ON CONFLICT(account_id) DO UPDATE SET state = excluded.state")
                .run(accountId, sealed);
        },
        /** @returns {string[]} */
        mailSyncAccounts() {
            return /** @type {Array<{account_id: string}>} */ (db.prepare("SELECT account_id FROM mail_sync").all()).map(({ account_id }) => account_id);
        },
        /** @param {string} accountId */
        listMailMessageIds(accountId) {
            return /** @type {Array<{message_id: string}>} */ (
                db.prepare("SELECT message_id FROM mail_messages WHERE account_id = ?").all(accountId)
            ).map(({ message_id }) => message_id);
        },
        /**
         * Inserts or refreshes Inbox messages and drops ones that left the Inbox, in one transaction.
         * Refreshing a message keeps its suggestion and status.
         * @param {string} accountId
         * @param {Array<{messageId: string, receivedAt: string, pattern: string | null, content: Record<string, unknown>}>} upserts
         * @param {string[]} removals
         * @param {string} [connectionId]
         */
        async writeMailMessages(accountId, upserts, removals = [], connectionId) {
            const sealed = await Promise.all(upserts.map(async (message) => ({
                ...message, content: await seal(JSON.stringify(message.content), `mail:${accountId}:${message.messageId}`),
            })));
            const upsert = db.prepare(`
                INSERT INTO mail_messages (account_id, message_id, received_at, pattern, content) VALUES (?, ?, ?, ?, ?)
                ON CONFLICT(account_id, message_id) DO UPDATE SET
                    received_at = excluded.received_at, pattern = excluded.pattern, content = excluded.content
            `);
            const remove = db.prepare("DELETE FROM mail_messages WHERE account_id = ? AND message_id = ?");
            db.exec("BEGIN IMMEDIATE");
            try {
                assertMailConnection(accountId, connectionId);
                for (const { messageId, receivedAt, pattern, content } of sealed) upsert.run(accountId, messageId, receivedAt, pattern, content);
                for (const messageId of removals) remove.run(accountId, messageId);
                db.exec("COMMIT");
            } catch (error) {
                db.exec("ROLLBACK");
                throw error;
            }
        },
        /** @param {string} accountId */
        clearMailMessages(accountId) {
            db.prepare("DELETE FROM mail_messages WHERE account_id = ?").run(accountId);
        },
        /** @param {string} accountId @param {string[]} [messageIds] */
        async listMailMessages(accountId, messageIds) {
            const rows = /** @type {Array<{ref: number, message_id: string, received_at: string, pattern: string | null, content: string, suggestion: string | null, status: string}>} */ (
                db.prepare(`SELECT ref, message_id, received_at, pattern, content, suggestion, status
                    FROM mail_messages WHERE account_id = ?
                    ${messageIds ? "AND message_id IN (SELECT value FROM json_each(?))" : ""}
                    ORDER BY received_at DESC`).all(accountId, ...(messageIds ? [JSON.stringify(messageIds)] : []))
            );
            return Promise.all(rows.map(async (row) => ({
                ref: row.ref,
                messageId: row.message_id,
                receivedAt: row.received_at,
                pattern: row.pattern,
                status: /** @type {MailMessage["status"]} */ (row.status),
                content: JSON.parse(await open(row.content, `mail:${accountId}:${row.message_id}`)),
                suggestion: row.suggestion ? JSON.parse(await open(row.suggestion, `mail-suggestion:${accountId}:${row.message_id}`)) : null,
                ...(messageIds ? { version: row.content } : {}),
            })));
        },
        /**
         * Lexically retrieves the strongest related Inbox examples for each query without exposing
         * the full encrypted mailbox corpus to callers.
         * @param {string} accountId
         * @param {Array<{messageId: string, query: string}>} queries
         * @param {number} [limit]
         */
        async findSimilarMailMessages(accountId, queries, limit = 3) {
            if (!queries.length) return new Map();
            const stopWords = new Set([
                "about", "after", "again", "also", "and", "are", "because", "been", "before", "being",
                "but", "can", "could", "from", "have", "here", "into", "just", "more", "most", "not",
                "only", "other", "our", "out", "please", "same", "some", "than", "that", "the", "their",
                "them", "then", "there", "these", "they", "this", "those", "through", "under", "very",
                "was", "were", "what", "when", "where", "which", "while", "will", "with", "would", "your",
            ]);
            /** @param {string} text */
            const terms = (text) => new Set(
                (text.toLowerCase().match(/[\p{L}\p{N}]{3,}/gu) ?? []).filter((word) => !stopWords.has(word)),
            );
            const targets = queries.map(({ messageId, query }) => ({ messageId, terms: terms(query) }))
                .filter(({ terms: queryTerms }) => queryTerms.size > 0);
            /** @type {Map<string, Array<{score: number, messageId: string, receivedAt: string, sender: string, subject: string, snippet: string, group: string|null}>>} */
            const matches = new Map(targets.map(({ messageId }) => [messageId, []]));
            const rows = /** @type {Iterable<{message_id: string, received_at: string, content: string, suggestion: string|null}>} */ (db.prepare(`
                SELECT message_id, received_at, content, suggestion
                FROM mail_messages WHERE account_id = ? ORDER BY received_at DESC
            `).iterate(accountId));
            for (const row of rows) {
                const content = JSON.parse(await open(row.content, `mail:${accountId}:${row.message_id}`));
                const candidateTerms = terms([
                    content.senderName, content.sender, content.subject, content.preview, String(content.body ?? "").slice(0, 1200),
                ].filter(Boolean).join(" "));
                if (!candidateTerms.size) continue;
                const suggestion = row.suggestion
                    ? JSON.parse(await open(row.suggestion, `mail-suggestion:${accountId}:${row.message_id}`))
                    : null;
                for (const target of targets) {
                    if (target.messageId === row.message_id) continue;
                    let overlap = 0;
                    for (const term of target.terms) if (candidateTerms.has(term)) overlap++;
                    const score = overlap / Math.sqrt(target.terms.size * candidateTerms.size);
                    if (score < 0.08) continue;
                    const list = matches.get(target.messageId);
                    list.push({
                        score,
                        messageId: row.message_id,
                        receivedAt: row.received_at,
                        sender: content.senderName || content.sender || "Unknown sender",
                        subject: content.subject,
                        snippet: String(content.body || content.preview).replace(/\s+/g, " ").slice(0, 360),
                        group: typeof suggestion?.group === "string" ? suggestion.group : null,
                    });
                    list.sort((a, b) => b.score - a.score || b.receivedAt.localeCompare(a.receivedAt));
                    if (list.length > limit) list.length = limit;
                }
            }
            return new Map([...matches].map(([messageId, list]) => [
                messageId,
                list.map(({ score, ...example }) => example),
            ]));
        },
        /**
         * @param {import("../inbox-jobs.mjs").InboxClaim} claim
         * @param {{ref: number, version: string}} message
         * @param {Record<string, unknown>} suggestion
         */
        async saveInboxAnalysis(claim, message, suggestion) {
            const value = await seal(JSON.stringify(suggestion), `mail-suggestion:${claim.accountId}:${claim.messageId}`);
            return settleInboxJob(db, claim, "completed", "Suggestion saved for review", { ...message, value });
        },
        /** @param {string} accountId @param {Array<{messageId: string, suggestion: Record<string, unknown>}>} suggestions @param {string} [connectionId] */
        async saveMailSuggestions(accountId, suggestions, connectionId) {
            const sealed = await Promise.all(suggestions.map(async ({ messageId, suggestion }) => ({
                messageId, suggestion: await seal(JSON.stringify(suggestion), `mail-suggestion:${accountId}:${messageId}`),
            })));
            const update = db.prepare("UPDATE mail_messages SET suggestion = ?, status = CASE WHEN status IN ('kept', 'handled') THEN status ELSE 'suggested' END WHERE account_id = ? AND message_id = ?");
            db.exec("BEGIN IMMEDIATE");
            try {
                assertMailConnection(accountId, connectionId);
                for (const { messageId, suggestion } of sealed) update.run(suggestion, accountId, messageId);
                db.exec("COMMIT");
            } catch (error) {
                db.exec("ROLLBACK");
                throw error;
            }
        },
        /** @param {string} accountId @param {number[]} refs @param {"kept" | "handled" | "suggested" | "new"} status */
        setMailStatus(accountId, refs, status) {
            const update = db.prepare(`UPDATE mail_messages SET status = CASE WHEN ? = 'suggested' AND suggestion IS NULL THEN 'new' ELSE ? END
                WHERE account_id = ? AND ref = ?`);
            for (const ref of refs) update.run(status, status, accountId, ref);
        },
        /** @param {string} accountId @param {string} id @param {Record<string, unknown>} summary @param {string} [connectionId] */
        async addMailOperation(accountId, id, summary, connectionId) {
            const createdAt = new Date().toISOString();
            const sealed = await seal(JSON.stringify(summary), `mail-operation:${accountId}:${id}`);
            assertMailConnection(accountId, connectionId);
            db.prepare("INSERT INTO mail_operations (id, account_id, created_at, summary) VALUES (?, ?, ?, ?)")
                .run(id, accountId, createdAt, sealed);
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
