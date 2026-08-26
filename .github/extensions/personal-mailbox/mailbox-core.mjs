import crypto from "node:crypto";
import fs from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import { execFile } from "node:child_process";
import { promisify } from "node:util";

const execFileAsync = promisify(execFile);

export const GRAPH_ROOT = "https://graph.microsoft.com/v1.0";
export const DEFAULT_SCOPES = ["offline_access", "User.Read", "Mail.ReadWrite"];
const MAX_PAGE_SIZE = 50;
const CURSOR_TTL_MS = 24 * 60 * 60 * 1000;

export function createMailboxSession(options = {}) {
  return new MailboxSession(options);
}

export class MailboxSession {
  constructor(options = {}) {
    this.fetch = options.fetch ?? globalThis.fetch;
    if (typeof this.fetch !== "function") {
      throw new Error("A fetch implementation is required.");
    }
    this.now = options.now ?? (() => Date.now());
    this.sleep = options.sleep ?? ((ms) => new Promise((resolve) => setTimeout(resolve, ms)));
    this.storage = options.storage ?? new DpapiTokenStorage(options.storageDir);
    this.config = options.config ?? new AccountConfig(this.storage.rootDir);
    this.cursorSigner = new CursorSigner(options.cursorSecret ?? crypto.randomBytes(32));
    this.selectedAccountId = null;
    this.pendingConfirmations = new Map();
  }

  async listAccounts() {
    return this.config.read((data) => Object.values(data.accounts ?? {}));
  }

  async selectAccount(selector) {
    const accounts = await this.listAccounts();
    const account = accounts.find((entry) => entry.id === selector || entry.alias === selector || entry.email === selector);
    if (!account) {
      throw new Error(`No registered mailbox matches '${selector}'.`);
    }
    this.selectedAccountId = account.id;
    return account;
  }

  getSelectedAccountId() {
    return this.selectedAccountId;
  }

  requireSelectedAccount(accountId) {
    if (!accountId) {
      throw new Error("Every mailbox tool call must include the explicit accountId for the selected mailbox.");
    }
    if (!this.selectedAccountId) {
      throw new Error("No mailbox is selected. Run /mailbox select <account-id-or-alias> first.");
    }
    if (accountId !== this.selectedAccountId) {
      throw new Error(`Tool requested account '${accountId}', but the selected mailbox is '${this.selectedAccountId}'.`);
    }
  }

  async registerWithDeviceCode({ alias, clientId = process.env.MAILBOX_GRAPH_CLIENT_ID, scopes = DEFAULT_SCOPES }) {
    if (!clientId) {
      throw new Error("Set MAILBOX_GRAPH_CLIENT_ID or pass a clientId before registering a mailbox.");
    }
    const device = await this.requestDeviceCode(clientId, scopes);
    return {
      ...device,
      complete: async () => {
        const token = await this.pollForDeviceToken(clientId, device, scopes);
        const profile = await this.graphRequestWithToken(token.access_token, "/me?$select=id,displayName,mail,userPrincipalName");
        if (!profile.id) {
          throw new Error("Microsoft Graph did not return an immutable account id.");
        }
        const account = {
          id: profile.id,
          alias: alias || profile.mail || profile.userPrincipalName || profile.id,
          email: profile.mail || profile.userPrincipalName || "",
          displayName: profile.displayName || "",
          createdAt: new Date(this.now()).toISOString(),
          scopes,
        };
        await this.storage.writeToken(account.id, token);
        await this.config.update((data) => {
          data.accounts ??= {};
          data.accounts[account.id] = account;
          return data;
        });
        this.selectedAccountId = account.id;
        return account;
      },
    };
  }

  async removeAccount(selector) {
    let removed = null;
    await this.config.update((data) => {
      data.accounts ??= {};
      for (const [id, account] of Object.entries(data.accounts)) {
        if (id === selector || account.alias === selector || account.email === selector) {
          removed = account;
          delete data.accounts[id];
          break;
        }
      }
      return data;
    });
    if (!removed) {
      throw new Error(`No registered mailbox matches '${selector}'.`);
    }
    await this.storage.deleteToken(removed.id);
    if (this.selectedAccountId === removed.id) {
      this.selectedAccountId = null;
    }
    return removed;
  }

  async requestDeviceCode(clientId, scopes) {
    const response = await this.fetch("https://login.microsoftonline.com/consumers/oauth2/v2.0/devicecode", {
      method: "POST",
      headers: { "content-type": "application/x-www-form-urlencoded" },
      body: formBody({ client_id: clientId, scope: scopes.join(" ") }),
    });
    return readJsonResponse(response);
  }

  async pollForDeviceToken(clientId, device, scopes) {
    const expiresAt = this.now() + Number(device.expires_in ?? 900) * 1000;
    let intervalMs = Number(device.interval ?? 5) * 1000;
    while (this.now() < expiresAt) {
      await this.sleep(intervalMs);
      const response = await this.fetch("https://login.microsoftonline.com/consumers/oauth2/v2.0/token", {
        method: "POST",
        headers: { "content-type": "application/x-www-form-urlencoded" },
        body: formBody({
          grant_type: "urn:ietf:params:oauth:grant-type:device_code",
          client_id: clientId,
          device_code: device.device_code,
          scope: scopes.join(" "),
        }),
      });
      const payload = await readJsonResponse(response, { allowError: true });
      if (response.ok) {
        return payload;
      }
      if (payload.error === "authorization_pending") {
        continue;
      }
      if (payload.error === "slow_down") {
        intervalMs += 5000;
        continue;
      }
      throw new Error(payload.error_description || payload.error || `Device-code token request failed (${response.status}).`);
    }
    throw new Error("Device-code sign-in expired before authentication completed.");
  }

  async getAccessToken(accountId) {
    const token = await this.storage.readToken(accountId);
    if (!token?.access_token) {
      throw new Error(`No encrypted token is stored for account '${accountId}'. Run /mailbox add again.`);
    }
    if (token.expires_at && Number(token.expires_at) - this.now() > 120000) {
      return token.access_token;
    }
    if (!token.refresh_token) {
      throw new Error(`The stored token for '${accountId}' cannot be refreshed. Run /mailbox add again.`);
    }
    const account = await this.config.findAccount(accountId);
    const clientId = process.env.MAILBOX_GRAPH_CLIENT_ID;
    if (!clientId) {
      throw new Error("Set MAILBOX_GRAPH_CLIENT_ID to refresh this mailbox token.");
    }
    const response = await this.fetch("https://login.microsoftonline.com/consumers/oauth2/v2.0/token", {
      method: "POST",
      headers: { "content-type": "application/x-www-form-urlencoded" },
      body: formBody({
        grant_type: "refresh_token",
        client_id: clientId,
        refresh_token: token.refresh_token,
        scope: (account?.scopes ?? DEFAULT_SCOPES).join(" "),
      }),
    });
    const refreshed = await readJsonResponse(response);
    const profile = await this.graphRequestWithToken(refreshed.access_token, "/me?$select=id");
    if (profile.id !== accountId) {
      throw new Error("Refreshed token account identity changed; refusing to use it.");
    }
    await this.storage.writeToken(accountId, refreshed);
    return refreshed.access_token;
  }

  async graphRequest(accountId, resource, options = {}) {
    this.requireSelectedAccount(accountId);
    const accessToken = await this.getAccessToken(accountId);
    return this.graphRequestWithToken(accessToken, resource, options);
  }

  async graphRequestWithToken(accessToken, resource, options = {}) {
    const url = resource.startsWith("http") ? resource : `${GRAPH_ROOT}${resource}`;
    const headers = {
      authorization: "Bearer " + accessToken,
      accept: "application/json",
      ...(options.body ? { "content-type": "application/json" } : {}),
      ...(options.headers ?? {}),
    };
    let response = await this.fetch(url, { ...options, headers, body: serializeBody(options.body) });
    if (response.status === 429 && options.retryOnThrottle !== false) {
      const retryAfterMs = parseRetryAfter(response.headers?.get?.("retry-after"), this.now());
      await this.sleep(Math.min(retryAfterMs, 60000));
      response = await this.fetch(url, { ...options, headers, body: serializeBody(options.body) });
    }
    return readJsonResponse(response);
  }

  async listFolders({ accountId, parentFolderId = null, includeChildren = true }) {
    const base = parentFolderId ? `/me/mailFolders/${encodeURIComponent(parentFolderId)}/childFolders` : "/me/mailFolders";
    const expand = includeChildren ? "?$expand=childFolders" : "";
    return this.graphRequest(accountId, `${base}${expand}`);
  }

  async createFolder({ accountId, displayName, parentFolderId = null }) {
    if (!displayName?.trim()) {
      throw new Error("displayName is required.");
    }
    const resource = parentFolderId ? `/me/mailFolders/${encodeURIComponent(parentFolderId)}/childFolders` : "/me/mailFolders";
    return this.graphRequest(accountId, resource, { method: "POST", body: { displayName } });
  }

  async listMessages({ accountId, folderId = "inbox", top = 20, cursor = null }) {
    this.requireSelectedAccount(accountId);
    const pageSize = clampPageSize(top);
    let resource;
    if (cursor) {
      const decoded = this.cursorSigner.verify(cursor, { accountId, now: this.now() });
      resource = decoded.nextLink;
    } else {
      const select = "id,conversationId,subject,from,receivedDateTime,bodyPreview,hasAttachments,isRead";
      resource = `/me/mailFolders/${encodeURIComponent(folderId)}/messages?$select=${select}&$orderby=receivedDateTime desc&$top=${pageSize}`;
    }
    const page = await this.graphRequest(accountId, resource);
    return {
      messages: page.value ?? [],
      cursor: page["@odata.nextLink"] ? this.cursorSigner.sign({ accountId, nextLink: page["@odata.nextLink"], issuedAt: this.now() }) : null,
    };
  }

  async searchMessages({ accountId, query, top = 20, cursor = null }) {
    if (!query?.trim()) {
      throw new Error("A non-empty search query is required.");
    }
    this.requireSelectedAccount(accountId);
    let resource;
    if (cursor) {
      resource = this.cursorSigner.verify(cursor, { accountId, now: this.now() }).nextLink;
    } else {
      const encoded = encodeURIComponent(`\"${query.replaceAll("\"", "")}\"`);
      resource = `/me/messages?$search=${encoded}&$top=${clampPageSize(top)}`;
    }
    const page = await this.graphRequest(accountId, resource, { headers: { ConsistencyLevel: "eventual" } });
    return {
      messages: page.value ?? [],
      cursor: page["@odata.nextLink"] ? this.cursorSigner.sign({ accountId, nextLink: page["@odata.nextLink"], issuedAt: this.now() }) : null,
    };
  }

  async getMessage({ accountId, messageId }) {
    if (!messageId) throw new Error("messageId is required.");
    return this.graphRequest(accountId, `/me/messages/${encodeURIComponent(messageId)}`);
  }

  async updateMessageState({ accountId, messageId, isRead, categories }) {
    if (!messageId) throw new Error("messageId is required.");
    const body = {};
    if (typeof isRead === "boolean") body.isRead = isRead;
    if (Array.isArray(categories)) body.categories = categories;
    if (Object.keys(body).length === 0) {
      throw new Error("Specify isRead or categories to update message state.");
    }
    return this.graphRequest(accountId, `/me/messages/${encodeURIComponent(messageId)}`, { method: "PATCH", body });
  }

  prepareBatch({ accountId, operations }) {
    this.requireSelectedAccount(accountId);
    if (!Array.isArray(operations) || operations.length === 0) {
      throw new Error("At least one batch operation is required.");
    }
    const normalized = operations.map((operation, index) => normalizeOperation(operation, index));
    const confirmationId = crypto.randomUUID();
    const pending = {
      confirmationId,
      accountId,
      createdAt: new Date(this.now()).toISOString(),
      confirmed: false,
      operations: normalized.map((operation) => ({ ...operation, status: "pending" })),
    };
    this.pendingConfirmations.set(confirmationId, pending);
    return pending;
  }

  confirmBatch(confirmationId) {
    const pending = this.pendingConfirmations.get(confirmationId);
    if (!pending) {
      throw new Error(`No pending mailbox batch matches '${confirmationId}'.`);
    }
    pending.confirmed = true;
    pending.confirmedAt = new Date(this.now()).toISOString();
    return pending;
  }

  async executeBatch({ accountId, confirmationId }) {
    this.requireSelectedAccount(accountId);
    const pending = this.pendingConfirmations.get(confirmationId);
    if (!pending || pending.accountId !== accountId) {
      throw new Error(`No pending mailbox batch for account '${accountId}' matches '${confirmationId}'.`);
    }
    if (!pending.confirmed) {
      throw new Error(`Batch '${confirmationId}' is not confirmed. Run /mail confirm ${confirmationId} first.`);
    }

    const outcomes = [];
    for (const operation of pending.operations) {
      if (operation.status === "success") {
        outcomes.push(operation);
        continue;
      }
      operation.status = "in_progress";
      operation.startedAt = new Date(this.now()).toISOString();
      try {
        if (operation.kind === "move") {
          await this.graphRequest(accountId, `/me/messages/${encodeURIComponent(operation.messageId)}/move`, {
            method: "POST",
            retryOnThrottle: false,
            body: { destinationId: operation.destinationFolderId },
          });
        } else if (operation.kind === "delete") {
          await this.graphRequest(accountId, `/me/messages/${encodeURIComponent(operation.messageId)}`, {
            method: "DELETE",
            retryOnThrottle: false,
          });
        }
        operation.status = "success";
        operation.completedAt = new Date(this.now()).toISOString();
      } catch (error) {
        if (error instanceof GraphError && error.status === 429) {
          operation.status = "failed";
          operation.error = error.message;
          operation.retryAfterMs = parseRetryAfter(error.retryAfter, this.now());
          outcomes.push(operation);
          break;
        }
        operation.status = error instanceof GraphError ? "failed" : "unknown";
        operation.error = error.message;
      }
      outcomes.push(operation);
    }
    return { confirmationId, accountId, outcomes };
  }
}

export class CursorSigner {
  constructor(secret) {
    this.secret = Buffer.isBuffer(secret) ? secret : Buffer.from(String(secret));
  }

  sign(payload) {
    const json = JSON.stringify(payload);
    const body = Buffer.from(json, "utf8").toString("base64url");
    const signature = crypto.createHmac("sha256", this.secret).update(body).digest("base64url");
    return `${body}.${signature}`;
  }

  verify(cursor, { accountId, now }) {
    const [body, signature] = String(cursor).split(".");
    if (!body || !signature) throw new Error("Invalid mailbox pagination cursor.");
    const expected = crypto.createHmac("sha256", this.secret).update(body).digest("base64url");
    if (!crypto.timingSafeEqual(Buffer.from(signature), Buffer.from(expected))) {
      throw new Error("Mailbox pagination cursor signature is invalid.");
    }
    const payload = JSON.parse(Buffer.from(body, "base64url").toString("utf8"));
    if (payload.accountId !== accountId) {
      throw new Error("Mailbox pagination cursor belongs to a different account.");
    }
    if (!payload.nextLink || !String(payload.nextLink).startsWith(GRAPH_ROOT)) {
      throw new Error("Mailbox pagination cursor does not contain a Graph nextLink.");
    }
    if (Number(payload.issuedAt ?? 0) + CURSOR_TTL_MS < now) {
      throw new Error("Mailbox pagination cursor has expired.");
    }
    return payload;
  }
}

export class AccountConfig {
  constructor(rootDir) {
    this.rootDir = rootDir;
    this.path = path.join(rootDir, "accounts.json");
  }

  async read(projector = (data) => data) {
    const data = await this.#readFile();
    return projector(data);
  }

  async update(updater) {
    await fs.mkdir(this.rootDir, { recursive: true });
    return withProcessLock(this.rootDir, async () => {
      const current = await this.#readFile();
      const updated = updater(current) ?? current;
      await fs.writeFile(this.path, `${JSON.stringify(updated, null, 2)}\n`, { mode: 0o600 });
      return updated;
    });
  }

  async findAccount(accountId) {
    return this.read((data) => data.accounts?.[accountId] ?? null);
  }

  async #readFile() {
    try {
      return JSON.parse(await fs.readFile(this.path, "utf8"));
    } catch (error) {
      if (error.code === "ENOENT") return { version: 1, accounts: {} };
      throw error;
    }
  }
}

export class DpapiTokenStorage {
  constructor(rootDir = defaultStorageDir()) {
    this.rootDir = rootDir;
    this.tokenDir = path.join(rootDir, "tokens");
  }

  async readToken(accountId) {
    const encrypted = await fs.readFile(this.#tokenPath(accountId), "utf8");
    const json = await dpapiUnprotect(encrypted, accountId);
    return JSON.parse(json);
  }

  async writeToken(accountId, token) {
    await fs.mkdir(this.tokenDir, { recursive: true });
    const expiresIn = Number(token.expires_in ?? 0);
    const material = { ...token, expires_at: expiresIn ? Date.now() + expiresIn * 1000 : token.expires_at };
    const encrypted = await dpapiProtect(JSON.stringify(material), accountId);
    await fs.writeFile(this.#tokenPath(accountId), encrypted, { mode: 0o600 });
  }

  async deleteToken(accountId) {
    await fs.rm(this.#tokenPath(accountId), { force: true });
  }

  #tokenPath(accountId) {
    return path.join(this.tokenDir, `${safeFileName(accountId)}.json.dpapi`);
  }
}

export class GraphError extends Error {
  constructor(message, status, payload, retryAfter) {
    super(message);
    this.name = "GraphError";
    this.status = status;
    this.payload = payload;
    this.retryAfter = retryAfter;
  }
}

export async function readJsonResponse(response, { allowError = false } = {}) {
  const text = await response.text();
  const payload = text ? JSON.parse(text) : null;
  if (!response.ok && !allowError) {
    const message = payload?.error?.message || payload?.error_description || payload?.error || `HTTP ${response.status}`;
    throw new GraphError(message, response.status, payload, response.headers?.get?.("retry-after") ?? null);
  }
  return payload;
}

export function parseRetryAfter(value, now = Date.now()) {
  if (!value) return 1000;
  const seconds = Number(value);
  if (Number.isFinite(seconds)) return Math.max(0, seconds * 1000);
  const date = Date.parse(value);
  if (Number.isFinite(date)) return Math.max(0, date - now);
  return 1000;
}

export async function withProcessLock(rootDir, task, { timeoutMs = 10000, staleMs = 300000 } = {}) {
  const lockPath = path.join(rootDir, "accounts.lock");
  const deadline = Date.now() + timeoutMs;
  while (true) {
    let handle;
    try {
      handle = await fs.open(lockPath, "wx", 0o600);
      await handle.writeFile(JSON.stringify({ pid: process.pid, hostname: os.hostname(), createdAt: Date.now() }));
      try {
        return await task();
      } finally {
        await handle.close();
        await fs.rm(lockPath, { force: true });
      }
    } catch (error) {
      if (handle) await handle.close().catch(() => {});
      if (error.code !== "EEXIST") throw error;
      if (await lockIsStale(lockPath, staleMs)) {
        await fs.rm(lockPath, { force: true });
        continue;
      }
      if (Date.now() > deadline) {
        throw new Error("Timed out waiting for mailbox configuration lock.");
      }
      await new Promise((resolve) => setTimeout(resolve, 100));
    }
  }
}

async function lockIsStale(lockPath, staleMs) {
  try {
    const data = JSON.parse(await fs.readFile(lockPath, "utf8"));
    if (Date.now() - Number(data.createdAt ?? 0) > staleMs) return true;
    if (data.hostname === os.hostname() && Number.isInteger(data.pid)) {
      try {
        process.kill(data.pid, 0);
        return false;
      } catch {
        return true;
      }
    }
    return false;
  } catch {
    return true;
  }
}

function normalizeOperation(operation, index) {
  const kind = operation?.kind;
  const messageId = operation?.messageId;
  if (!messageId) throw new Error(`Batch item ${index + 1} is missing messageId.`);
  if (kind === "move") {
    if (!operation.destinationFolderId) throw new Error(`Move item ${index + 1} is missing destinationFolderId.`);
    return { kind, messageId, destinationFolderId: operation.destinationFolderId, clientReference: operation.clientReference ?? null };
  }
  if (kind === "delete") {
    return { kind, messageId, clientReference: operation.clientReference ?? null };
  }
  throw new Error(`Batch item ${index + 1} must be a move or delete operation.`);
}

function formBody(values) {
  const body = new URLSearchParams();
  for (const [key, value] of Object.entries(values)) {
    body.set(key, Array.isArray(value) ? value.join(" ") : String(value));
  }
  return body;
}

function serializeBody(body) {
  if (body === undefined) return undefined;
  return typeof body === "string" ? body : JSON.stringify(body);
}

function clampPageSize(value) {
  const parsed = Number(value);
  if (!Number.isFinite(parsed) || parsed < 1) return 20;
  return Math.min(MAX_PAGE_SIZE, Math.trunc(parsed));
}

function defaultStorageDir() {
  if (process.platform === "win32") {
    return path.join(process.env.LOCALAPPDATA || path.join(os.homedir(), "AppData", "Local"), "TaylorOS", "CopilotMailbox");
  }
  return path.join(os.homedir(), ".local", "state", "taylor-os", "copilot-mailbox");
}

function safeFileName(value) {
  return crypto.createHash("sha256").update(value).digest("hex");
}

async function dpapiProtect(plainText, entropy) {
  if (process.platform !== "win32") {
    throw new Error("Mailbox token storage requires Windows DPAPI. Register mailboxes from Windows.");
  }
  const script = dpapiScript("Protect");
  const { stdout } = await execFileAsync("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", script], {
    input: JSON.stringify({ text: plainText, entropy }),
    maxBuffer: 1024 * 1024,
  });
  return stdout.trim();
}

async function dpapiUnprotect(cipherText, entropy) {
  if (process.platform !== "win32") {
    throw new Error("Mailbox token storage requires Windows DPAPI. Use this extension from the Windows account that registered the mailbox.");
  }
  const script = dpapiScript("Unprotect");
  const { stdout } = await execFileAsync("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", script], {
    input: JSON.stringify({ text: cipherText, entropy }),
    maxBuffer: 1024 * 1024,
  });
  return stdout;
}

function dpapiScript(mode) {
  const method = mode === "Protect" ? "Protect" : "Unprotect";
  return `
$inputJson = [Console]::In.ReadToEnd() | ConvertFrom-Json
Add-Type -AssemblyName System.Security
$entropy = [Text.Encoding]::UTF8.GetBytes($inputJson.entropy)
if ('${method}' -eq 'Protect') {
  $bytes = [Text.Encoding]::UTF8.GetBytes($inputJson.text)
  $protected = [Security.Cryptography.ProtectedData]::Protect($bytes, $entropy, [Security.Cryptography.DataProtectionScope]::CurrentUser)
  [Convert]::ToBase64String($protected)
} else {
  $bytes = [Convert]::FromBase64String($inputJson.text)
  $plain = [Security.Cryptography.ProtectedData]::Unprotect($bytes, $entropy, [Security.Cryptography.DataProtectionScope]::CurrentUser)
  [Text.Encoding]::UTF8.GetString($plain)
}`;
}
