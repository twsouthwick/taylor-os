import { randomBytes, randomUUID } from "node:crypto";
import {
    mkdir,
    readFile,
    rename,
    rm,
    stat,
    utimes,
    writeFile,
} from "node:fs/promises";
import { homedir } from "node:os";
import { join } from "node:path";
import { spawn } from "node:child_process";

const STATE_DIR = join(
    process.env.LOCALAPPDATA ?? join(homedir(), ".local", "share"),
    "TaylorOS",
    "personal-mail",
);
const CONFIG_PATH = join(STATE_DIR, "config.json");
const MANIFEST_DIR = join(STATE_DIR, "manifests");
const MANIFEST_KEY_PATH = join(STATE_DIR, "manifest.key");
const CONFIG_LOCK_PATH = join(STATE_DIR, "config.lock");
const CONFIG_LOCK_OWNER_PATH = join(CONFIG_LOCK_PATH, "owner");
const LOCK_TIMEOUT_MS = 10_000;
const STALE_LOCK_MS = 30_000;
const MAX_LOCK_AGE_MS = 5 * 60 * 1000;

async function ensureStateDirectories() {
    await mkdir(STATE_DIR, { recursive: true });
}

/** @param {number} milliseconds */
function sleep(milliseconds) {
    return new Promise((resolve) => setTimeout(resolve, milliseconds));
}

/** @param {unknown} error */
function errorCode(error) {
    return error !== null && typeof error === "object" && "code" in error
        ? error.code
        : undefined;
}

async function acquireConfigLock() {
    await ensureStateDirectories();
    const deadline = Date.now() + LOCK_TIMEOUT_MS;

    while (Date.now() < deadline) {
        const owner = { id: randomUUID(), pid: process.pid };
        try {
            await mkdir(CONFIG_LOCK_PATH);
        } catch (error) {
            if (errorCode(error) !== "EEXIST") {
                throw error;
            }
            if (await recoverStaleConfigLock()) {
                continue;
            }
            await sleep(50);
            continue;
        }

        try {
            const ownerTemporaryPath = join(
                CONFIG_LOCK_PATH,
                `owner.${owner.id}.tmp`,
            );
            await writeFile(ownerTemporaryPath, JSON.stringify(owner), {
                encoding: "utf8",
                mode: 0o600,
            });
            await rename(ownerTemporaryPath, CONFIG_LOCK_OWNER_PATH);
            return owner;
        } catch (error) {
            await rm(CONFIG_LOCK_PATH, { recursive: true, force: true });
            throw error;
        }
    }
    throw new Error("Timed out waiting for another mailbox process to update configuration.");
}

/** @param {number} pid */
function isProcessAlive(pid) {
    try {
        process.kill(pid, 0);
        return true;
    } catch (error) {
        return errorCode(error) !== "ESRCH";
    }
}

async function recoverStaleConfigLock() {
    let lockStats;
    let owner = null;
    try {
        lockStats = await stat(CONFIG_LOCK_OWNER_PATH);
        owner = JSON.parse(await readFile(CONFIG_LOCK_OWNER_PATH, "utf8"));
    } catch (error) {
        if (errorCode(error) !== "ENOENT") {
            throw error;
        }
        try {
            lockStats = await stat(CONFIG_LOCK_PATH);
        } catch (lockError) {
            if (errorCode(lockError) === "ENOENT") {
                return true;
            }
            throw lockError;
        }
    }

    const lockAge = Date.now() - lockStats.mtimeMs;
    if (lockAge <= STALE_LOCK_MS) {
        return false;
    }
    if (
        lockAge <= MAX_LOCK_AGE_MS &&
        owner?.pid &&
        isProcessAlive(owner.pid)
    ) {
        return false;
    }

    const stalePath = `${CONFIG_LOCK_PATH}.stale.${randomUUID()}`;
    try {
        await rename(CONFIG_LOCK_PATH, stalePath);
    } catch (error) {
        if (errorCode(error) === "ENOENT") {
            return true;
        }
        throw error;
    }
    await rm(stalePath, { recursive: true, force: true });
    return true;
}

/** @param {string} script @param {string} input @returns {Promise<string>} */
function runPowerShell(script, input) {
    if (process.platform !== "win32") {
        throw new Error("Encrypted token storage currently requires Windows DPAPI.");
    }

    return new Promise((resolve, reject) => {
        const child = spawn(
            "powershell.exe",
            ["-NoProfile", "-NonInteractive", "-Command", script],
            { windowsHide: true },
        );
        let stdout = "";
        let stderr = "";

        child.stdout.setEncoding("utf8");
        child.stderr.setEncoding("utf8");
        child.stdout.on("data", (data) => {
            stdout += data;
        });
        child.stderr.on("data", (data) => {
            stderr += data;
        });
        child.on("error", reject);
        child.on("close", (code) => {
            if (code === 0) {
                resolve(stdout.trim());
                return;
            }
            reject(new Error(`Windows DPAPI failed: ${stderr.trim() || `exit ${code}`}`));
        });
        child.stdin.end(input);
    });
}

/** @param {string} plaintext */
export async function protect(plaintext) {
    const script = [
        "Add-Type -AssemblyName System.Security",
        "[Console]::InputEncoding = [Text.Encoding]::UTF8",
        "[Console]::OutputEncoding = [Text.Encoding]::UTF8",
        "$value = [Console]::In.ReadToEnd()",
        "$bytes = [Text.Encoding]::UTF8.GetBytes($value)",
        "$protected = [Security.Cryptography.ProtectedData]::Protect($bytes, $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)",
        "[Convert]::ToBase64String($protected)",
    ].join("; ");
    return runPowerShell(script, plaintext);
}

/** @param {string} ciphertext */
export async function unprotect(ciphertext) {
    const script = [
        "Add-Type -AssemblyName System.Security",
        "[Console]::InputEncoding = [Text.Encoding]::UTF8",
        "[Console]::OutputEncoding = [Text.Encoding]::UTF8",
        "$value = [Console]::In.ReadToEnd()",
        "$bytes = [Convert]::FromBase64String($value)",
        "$plain = [Security.Cryptography.ProtectedData]::Unprotect($bytes, $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)",
        "[Console]::Write([Text.Encoding]::UTF8.GetString($plain))",
    ].join("; ");
    return runPowerShell(script, ciphertext);
}

export async function loadLegacyClientId() {
    try {
        const { clientId } = JSON.parse(await readFile(CONFIG_PATH, "utf8"));
        return typeof clientId === "string" ? clientId : null;
    } catch (error) {
        if (errorCode(error) === "ENOENT") return null;
        throw error;
    }
}

/** @template T @param {() => Promise<T>} callback */
async function withConfigLock(callback) {
    const owner = await acquireConfigLock();
    let heartbeatError = null;
    const heartbeat = setInterval(async () => {
        try {
            const currentOwner = JSON.parse(
                await readFile(CONFIG_LOCK_OWNER_PATH, "utf8"),
            );
            if (currentOwner.id === owner.id && currentOwner.pid === owner.pid) {
                const now = new Date();
                await utimes(CONFIG_LOCK_OWNER_PATH, now, now);
            }
        } catch (error) {
            if (errorCode(error) !== "ENOENT") {
                heartbeatError = error;
            }
        }
    }, 5_000);
    heartbeat.unref();
    try {
        const result = await callback();
        if (heartbeatError) {
            throw new Error("Failed to maintain the mailbox configuration lock.", {
                cause: heartbeatError,
            });
        }
        return result;
    } finally {
        clearInterval(heartbeat);
        try {
            const currentOwner = JSON.parse(
                await readFile(CONFIG_LOCK_OWNER_PATH, "utf8"),
            );
            if (currentOwner.id === owner.id && currentOwner.pid === owner.pid) {
                await rm(CONFIG_LOCK_PATH, { recursive: true, force: true });
            }
        } catch (error) {
            if (errorCode(error) !== "ENOENT") {
                throw error;
            }
        }
    }
}

/** @type {Promise<Buffer>|null} */
let manifestKeyPromise = null;

/**
 * Load, or lazily create, the 32-byte master key used to encrypt durable
 * manifests. The key itself is protected at rest with Windows DPAPI for the
 * current user (a single PowerShell invocation, cached in memory) so that
 * manifest encryption can use fast in-process AES-GCM instead of spawning
 * PowerShell once per message.
 *
 * @returns {Promise<Buffer>}
 */
export function loadManifestKey() {
    if (!manifestKeyPromise) {
        manifestKeyPromise = (async () => {
            await ensureStateDirectories();
            try {
                const protectedKey = (
                    await readFile(MANIFEST_KEY_PATH, "utf8")
                ).trim();
                const keyBase64 = await unprotect(protectedKey);
                const key = Buffer.from(keyBase64, "base64");
                if (key.length !== 32) {
                    throw new Error("The manifest master key is corrupt.");
                }
                return key;
            } catch (error) {
                if (errorCode(error) !== "ENOENT") {
                    throw error;
                }
            }
            return withConfigLock(async () => {
                try {
                    const protectedKey = (
                        await readFile(MANIFEST_KEY_PATH, "utf8")
                    ).trim();
                    const keyBase64 = await unprotect(protectedKey);
                    const key = Buffer.from(keyBase64, "base64");
                    if (key.length !== 32) {
                        throw new Error("The manifest master key is corrupt.");
                    }
                    return key;
                } catch (error) {
                    if (errorCode(error) !== "ENOENT") {
                        throw error;
                    }
                }
                const key = randomBytes(32);
                const protectedKey = await protect(key.toString("base64"));
                const temporaryPath = `${MANIFEST_KEY_PATH}.${randomUUID()}.tmp`;
                await writeFile(temporaryPath, `${protectedKey}\n`, {
                    encoding: "utf8",
                    mode: 0o600,
                });
                await rename(temporaryPath, MANIFEST_KEY_PATH);
                return key;
            });
        })().catch((error) => {
            manifestKeyPromise = null;
            throw error;
        });
    }
    return manifestKeyPromise;
}

export const manifestDirectory = MANIFEST_DIR;
