import { createHash, randomBytes, randomUUID } from "node:crypto";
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
const TOKEN_DIR = join(STATE_DIR, "tokens");
const MANIFEST_DIR = join(STATE_DIR, "manifests");
const MANIFEST_KEY_PATH = join(STATE_DIR, "manifest.key");
const CONFIG_LOCK_PATH = join(STATE_DIR, "config.lock");
const CONFIG_LOCK_OWNER_PATH = join(CONFIG_LOCK_PATH, "owner");
const LOCK_TIMEOUT_MS = 10_000;
const STALE_LOCK_MS = 30_000;
const MAX_LOCK_AGE_MS = 5 * 60 * 1000;

async function ensureStateDirectories() {
    await mkdir(TOKEN_DIR, { recursive: true });
}

async function readJson(path, fallback) {
    try {
        return JSON.parse(await readFile(path, "utf8"));
    } catch (error) {
        if (error?.code === "ENOENT") {
            return fallback;
        }
        throw error;
    }
}

async function writeJsonAtomic(path, value) {
    await ensureStateDirectories();
    const temporaryPath = `${path}.${randomUUID()}.tmp`;
    await writeFile(temporaryPath, `${JSON.stringify(value, null, 2)}\n`, {
        encoding: "utf8",
        mode: 0o600,
    });
    await rename(temporaryPath, path);
}

function sleep(milliseconds) {
    return new Promise((resolve) => setTimeout(resolve, milliseconds));
}

async function acquireConfigLock() {
    await ensureStateDirectories();
    const deadline = Date.now() + LOCK_TIMEOUT_MS;

    while (Date.now() < deadline) {
        const owner = { id: randomUUID(), pid: process.pid };
        try {
            await mkdir(CONFIG_LOCK_PATH);
        } catch (error) {
            if (error?.code !== "EEXIST") {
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

function isProcessAlive(pid) {
    try {
        process.kill(pid, 0);
        return true;
    } catch (error) {
        return error?.code !== "ESRCH";
    }
}

async function recoverStaleConfigLock() {
    let lockStats;
    let owner = null;
    try {
        lockStats = await stat(CONFIG_LOCK_OWNER_PATH);
        owner = JSON.parse(await readFile(CONFIG_LOCK_OWNER_PATH, "utf8"));
    } catch (error) {
        if (error?.code !== "ENOENT") {
            throw error;
        }
        try {
            lockStats = await stat(CONFIG_LOCK_PATH);
        } catch (lockError) {
            if (lockError?.code === "ENOENT") {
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
        if (error?.code === "ENOENT") {
            return true;
        }
        throw error;
    }
    await rm(stalePath, { recursive: true, force: true });
    return true;
}

function assertAlias(alias) {
    if (!/^[a-z0-9][a-z0-9_-]{0,31}$/i.test(alias)) {
        throw new Error(
            "Mailbox aliases must contain 1-32 letters, numbers, underscores, or hyphens.",
        );
    }
}

function tokenPath(accountId) {
    if (!accountId) {
        throw new Error("A Microsoft account ID is required for token storage.");
    }
    const digest = createHash("sha256").update(String(accountId)).digest("hex");
    return join(TOKEN_DIR, `${digest}.dpapi`);
}

function legacyTokenPath(alias) {
    assertAlias(alias);
    return join(TOKEN_DIR, `${alias.toLowerCase()}.dpapi`);
}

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

export async function loadConfig() {
    return readJson(CONFIG_PATH, { clientId: null, accounts: [] });
}

export async function saveConfig(config) {
    await writeJsonAtomic(CONFIG_PATH, config);
}

export async function withConfigLock(callback) {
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
            if (error?.code !== "ENOENT") {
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
            if (error?.code !== "ENOENT") {
                throw error;
            }
        }
    }
}

export async function saveToken(accountId, token) {
    const encrypted = await protect(JSON.stringify(token));
    await ensureStateDirectories();
    const path = tokenPath(accountId);
    const temporaryPath = `${path}.${randomUUID()}.tmp`;
    await writeFile(temporaryPath, `${encrypted}\n`, {
        encoding: "utf8",
        mode: 0o600,
    });
    await rename(temporaryPath, path);
}

export async function loadToken(accountId) {
    const encrypted = (await readFile(tokenPath(accountId), "utf8")).trim();
    return JSON.parse(await unprotect(encrypted));
}

export async function removeToken(accountId) {
    await rm(tokenPath(accountId), { force: true });
}

export async function removeLegacyToken(alias) {
    await rm(legacyTokenPath(alias), { force: true });
}

export function normalizeAlias(alias) {
    assertAlias(alias);
    return alias.toLowerCase();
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
                if (
                    !(error && typeof error === "object" && "code" in error) ||
                    /** @type {{code?: unknown}} */ (error).code !== "ENOENT"
                ) {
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
                    if (
                        !(error && typeof error === "object" && "code" in error) ||
                        /** @type {{code?: unknown}} */ (error).code !== "ENOENT"
                    ) {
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

export const stateDirectory = STATE_DIR;
export const manifestDirectory = MANIFEST_DIR;
