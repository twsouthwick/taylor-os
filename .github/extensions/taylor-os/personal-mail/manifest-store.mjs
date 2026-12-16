// Durable, encrypted storage for email cleanup manifests.
//
// Manifests are the source of truth for an approved batch. They live under the
// existing TaylorOS personal-mail state directory and are encrypted at rest.
// Encryption uses a single DPAPI-protected 32-byte master key plus in-process
// AES-256-GCM, so persisting a large manifest never spawns PowerShell per item.
// Writes are atomic (temp file + rename) and guarded by an optimistic revision
// check so a stale caller cannot clobber a newer manifest.

import { createCipheriv, createDecipheriv, randomBytes, randomUUID } from "node:crypto";
import { mkdir, readFile, readdir, rename, rm, stat, writeFile } from "node:fs/promises";
import { join } from "node:path";

const FILE_VERSION = 1;
const ALGORITHM = "aes-256-gcm";
const BATCH_ID_PATTERN = /^[a-z0-9][a-z0-9-]{0,63}$/i;
const LOCK_TIMEOUT_MS = 10_000;
const STALE_LOCK_MS = 60_000;

/**
 * @param {unknown} error
 * @returns {string|undefined}
 */
function errorCode(error) {
    return error && typeof error === "object" && "code" in error
        ? String(/** @type {{code?: unknown}} */ (error).code)
        : undefined;
}

/**
 * @param {string} batchId
 * @returns {string}
 */
function assertBatchId(batchId) {
    if (!BATCH_ID_PATTERN.test(String(batchId ?? ""))) {
        throw new Error("A manifest batch ID must be 1-64 URL-safe characters.");
    }
    return String(batchId);
}

/**
 * @param {Buffer} key
 * @param {unknown} value
 * @returns {string}
 */
function encrypt(key, value) {
    const iv = randomBytes(12);
    const cipher = createCipheriv(ALGORITHM, key, iv);
    const plaintext = Buffer.from(JSON.stringify(value), "utf8");
    const data = Buffer.concat([cipher.update(plaintext), cipher.final()]);
    const tag = cipher.getAuthTag();
    return `${JSON.stringify({
        v: FILE_VERSION,
        alg: ALGORITHM,
        iv: iv.toString("base64"),
        tag: tag.toString("base64"),
        data: data.toString("base64"),
    })}\n`;
}

/**
 * @param {Buffer} key
 * @param {string} contents
 * @returns {any}
 */
function decrypt(key, contents) {
    const envelope = JSON.parse(contents);
    if (envelope.v !== FILE_VERSION || envelope.alg !== ALGORITHM) {
        throw new Error("Unsupported manifest encryption envelope.");
    }
    const decipher = createDecipheriv(
        ALGORITHM,
        key,
        Buffer.from(envelope.iv, "base64"),
    );
    decipher.setAuthTag(Buffer.from(envelope.tag, "base64"));
    const plaintext = Buffer.concat([
        decipher.update(Buffer.from(envelope.data, "base64")),
        decipher.final(),
    ]);
    return JSON.parse(plaintext.toString("utf8"));
}

/**
 * @typedef {Object} ManifestStore
 * @property {(manifest: any) => Promise<any>} create Persist a new manifest at
 *   its declared revision. Rejects if one already exists for the batch ID.
 * @property {(batchId: string) => Promise<any>} load Read and decrypt a manifest.
 * @property {(manifest: any, expectedRevision: number) => Promise<any>} save
 *   Atomically persist a manifest, bumping its revision, only when the on-disk
 *   revision still equals expectedRevision.
 * @property {() => Promise<string[]>} list List stored batch IDs.
 */

/**
 * Create a manifest store bound to a directory and a master-key provider. The
 * key provider is injected so tests can supply a fixed key without DPAPI.
 *
 * @param {{directory: string, keyProvider: () => Promise<Buffer>}} options
 * @returns {ManifestStore}
 */
export function createManifestStore({ directory, keyProvider }) {
    /** @type {Map<string, Promise<void>>} */
    const locks = new Map();

    /**
     * Serialize read-check-write operations for one batch within this extension
     * process so concurrent factory invocations cannot lose checkpoints.
     *
     * @template T
     * @param {string} batchId
     * @param {() => Promise<T>} action
     * @returns {Promise<T>}
     */
    async function withBatchLock(batchId, action) {
        const previous = locks.get(batchId) ?? Promise.resolve();
        /** @type {() => void} */
        let release = () => {};
        /** @type {Promise<void>} */
        const gate = new Promise((resolve) => {
            release = () => resolve();
        });
        const queued = previous.then(() => gate);
        locks.set(batchId, queued);
        await previous;
        const lockPath = `${pathFor(batchId)}.lock`;
        const deadline = Date.now() + LOCK_TIMEOUT_MS;
        try {
            await ensureDirectory();
            while (true) {
                try {
                    await mkdir(lockPath);
                    break;
                } catch (error) {
                    if (errorCode(error) !== "EEXIST") {
                        throw error;
                    }
                    let age;
                    try {
                        age = Date.now() - (await stat(lockPath)).mtimeMs;
                    } catch (statError) {
                        if (errorCode(statError) === "ENOENT") {
                            continue;
                        }
                        throw statError;
                    }
                    if (age > STALE_LOCK_MS) {
                        await rm(lockPath, { recursive: true, force: true });
                        continue;
                    }
                    if (Date.now() >= deadline) {
                        throw new Error(
                            `Timed out waiting to update manifest "${batchId}".`,
                        );
                    }
                    await new Promise((resolve) => setTimeout(resolve, 50));
                }
            }
            try {
                return await action();
            } finally {
                await rm(lockPath, { recursive: true, force: true });
            }
        } finally {
            release();
            if (locks.get(batchId) === queued) {
                locks.delete(batchId);
            }
        }
    }

    /**
     * @param {string} batchId
     * @returns {string}
     */
    function pathFor(batchId) {
        return join(directory, `${assertBatchId(batchId)}.manifest`);
    }

    async function ensureDirectory() {
        await mkdir(directory, { recursive: true });
    }

    /**
     * @param {string} path
     * @param {string} contents
     */
    async function writeAtomic(path, contents) {
        await ensureDirectory();
        const temporaryPath = `${path}.${randomUUID()}.tmp`;
        await writeFile(temporaryPath, contents, { encoding: "utf8", mode: 0o600 });
        await rename(temporaryPath, path);
    }

    /**
     * @param {string} batchId
     * @returns {Promise<any|null>}
     */
    async function readIfExists(batchId) {
        const key = await keyProvider();
        try {
            const contents = await readFile(pathFor(batchId), "utf8");
            return decrypt(key, contents);
        } catch (error) {
            if (errorCode(error) === "ENOENT") {
                return null;
            }
            throw error;
        }
    }

    return {
        async create(manifest) {
            const batchId = assertBatchId(manifest.batchId);
            return withBatchLock(batchId, async () => {
                const existing = await readIfExists(batchId);
                if (existing) {
                    throw new Error(`A manifest for batch "${batchId}" already exists.`);
                }
                const key = await keyProvider();
                await writeAtomic(pathFor(batchId), encrypt(key, manifest));
                return manifest;
            });
        },

        async load(batchId) {
            const manifest = await readIfExists(assertBatchId(batchId));
            if (!manifest) {
                throw new Error(`No manifest found for batch "${batchId}".`);
            }
            return manifest;
        },

        async save(manifest, expectedRevision) {
            const batchId = assertBatchId(manifest.batchId);
            return withBatchLock(batchId, async () => {
                const current = await readIfExists(batchId);
                if (!current) {
                    throw new Error(`No manifest found for batch "${batchId}".`);
                }
                if (current.revision !== expectedRevision) {
                    throw new Error(
                        `Manifest revision changed (expected ${expectedRevision}, found ${current.revision}). Reload before saving.`,
                    );
                }
                const next = {
                    ...manifest,
                    revision: expectedRevision + 1,
                    updatedAt: new Date().toISOString(),
                };
                const key = await keyProvider();
                await writeAtomic(pathFor(batchId), encrypt(key, next));
                return next;
            });
        },

        async list() {
            try {
                const entries = await readdir(directory);
                return entries
                    .filter((name) => name.endsWith(".manifest"))
                    .map((name) => name.slice(0, -".manifest".length));
            } catch (error) {
                if (errorCode(error) === "ENOENT") {
                    return [];
                }
                throw error;
            }
        },
    };
}
