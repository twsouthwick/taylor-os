import { setTimeout as sleep } from "node:timers/promises";
import { GoogleHttpError, googleJson, googleToken } from "./google-auth.mjs";

const gmailBase = "https://gmail.googleapis.com/gmail/v1/users/me";
const maxBody = 200_000;

/** @typedef {{id: string, alias: string, label: string, provider: "google", connectionId: string}} GmailMailbox */
/** @typedef {{mimeType?: string, filename?: string, headers?: {name: string, value: string}[], body?: {data?: string, attachmentId?: string}, parts?: GmailPart[]}} GmailPart */
/** @typedef {{id: string, internalDate: string, snippet?: string, labelIds?: string[], threadId?: string, payload?: GmailPart}} GmailMessage */
/** @typedef {{message: {id: string}}} HistoryChange */

/** @param {GmailPart | undefined} part @returns {string} */
function plainBody(part) {
    if (!part || part.filename) return "";
    if (part.mimeType === "text/plain" && part.body?.data) {
        return Buffer.from(part.body.data.slice(0, maxBody * 4), "base64url").toString("utf8").slice(0, maxBody);
    }
    return (part.parts ?? []).map(plainBody).find(Boolean) ?? "";
}

/** @param {GmailPart | undefined} part @returns {boolean} */
function hasAttachments(part) {
    return Boolean(part && (part.filename || part.parts?.some(hasAttachments)));
}

/** @param {GmailMessage} item */
function contentFor(item) {
    const time = typeof item.internalDate === "string" && item.internalDate ? new Date(Number(item.internalDate)) : new Date(NaN);
    if (!Number.isFinite(time.getTime())) throw new Error("Gmail returned a message without a valid received date.");
    /** @param {string} name */
    const header = (name) => item.payload?.headers?.find((value) => value.name.toLowerCase() === name)?.value?.trim() ?? "";
    const from = header("from");
    const match = /^(.*?)\s*<([^<>]+)>$/.exec(from);
    const address = match?.[2] ?? from;
    const labels = item.labelIds ?? [];
    return {
        subject: header("subject") || "(No subject)",
        sender: /^[^\s@]+@[^\s@]+$/.test(address) ? address.toLowerCase() : null,
        senderName: match?.[1].replace(/^"|"$/g, "") || null,
        receivedAt: time.toISOString(),
        isRead: !labels.includes("UNREAD"),
        importance: labels.includes("IMPORTANT") ? "high" : "normal",
        flagged: labels.includes("STARRED"),
        hasAttachments: hasAttachments(item.payload),
        conversationId: item.threadId ?? null,
        focused: labels.includes("CATEGORY_PERSONAL"),
        preview: item.snippet ?? "",
        body: plainBody(item.payload),
    };
}

/** @param {import("./store.mjs").Store} store */
export function createGmail(store) {
    /** @type {Map<string, {connectionId: string, token: Promise<{value: string, expiresAt: number}>}>} */
    const tokens = new Map();

    /** @param {GmailMailbox} mailbox */
    function current(mailbox) {
        const account = store.getConnection(mailbox.id);
        if (account?.provider !== "google" || account.connectionId !== mailbox.connectionId) {
            throw new Error("The Gmail connection changed. Sync or review again.");
        }
        return account;
    }

    /** @param {GmailMailbox} mailbox @param {AbortSignal} signal */
    async function accessToken(mailbox, signal) {
        const account = current(mailbox);
        let cached = tokens.get(account.id);
        if (cached?.connectionId === account.connectionId) {
            const token = await cached.token;
            signal.throwIfAborted();
            current(mailbox);
            if (token.expiresAt > Date.now()) return token.value;
            cached = tokens.get(account.id);
            if (cached?.connectionId === account.connectionId && (await cached.token).expiresAt > Date.now()) {
                return (await cached.token).value;
            }
        }
        const refresh = (async () => {
            const credential = await store.loadAccountCredential(account.id, account.connectionId);
            if (!credential) throw new Error("Reconnect this Gmail account in Taylor OS > Accounts.");
            try {
                const token = await googleToken({ clientId: account.clientId, clientSecret: credential.clientSecret },
                    { grant_type: "refresh_token", refresh_token: credential.refreshToken }, signal);
                if (!await store.rotateAccountCredential(account.id, credential, token.refresh_token)) current(mailbox);
                return { value: token.access_token, expiresAt: Date.now() + Math.max(0, token.expires_in - 60) * 1000 };
            } catch (error) {
                if (error instanceof GoogleHttpError && ["invalid_grant", "invalid_client"].includes(error.reason)) {
                    throw new Error("Gmail sign-in expired or was revoked. Reconnect in Taylor OS > Accounts.", { cause: error });
                }
                throw error;
            }
        })();
        tokens.set(account.id, { connectionId: account.connectionId, token: refresh });
        try {
            return (await refresh).value;
        } catch (error) {
            if (tokens.get(account.id)?.token === refresh) tokens.delete(account.id);
            throw error;
        }
    }

    /** @param {GmailMailbox} mailbox @param {string} path @param {AbortSignal} signal @param {RequestInit} [options] */
    async function request(mailbox, path, signal, options) {
        const token = await accessToken(mailbox, signal);
        for (let attempt = 0; ; attempt++) {
            signal.throwIfAborted();
            current(mailbox);
            try {
                return await googleJson(`${gmailBase}${path}`, {
                    ...options, signal, headers: { Authorization: `Bearer ${token}`, ...(options?.headers ?? {}) },
                });
            } catch (error) {
                // Retry quota/transient responses only for reads. Never replay a mutation with an uncertain result.
                if (options?.method || attempt >= 4 || !(error instanceof GoogleHttpError)
                    || !(error.status === 429 || error.status >= 500 || ["rateLimitExceeded", "userRateLimitExceeded"].includes(error.reason))) throw error;
                await sleep(1000 * 2 ** attempt + Math.random() * 250, undefined, { signal });
            }
        }
    }

    /** @param {GmailMailbox} account @param {string} startHistoryId @param {AbortSignal} signal */
    async function history(account, startHistoryId, signal) {
        const ids = new Set(/** @type {string[]} */ ([]));
        const query = new URLSearchParams({ startHistoryId, maxResults: "500" });
        let historyId;
        do {
            /** @type {{historyId?: string, nextPageToken?: string, history?: {messagesAdded?: HistoryChange[], messagesDeleted?: HistoryChange[], labelsAdded?: HistoryChange[], labelsRemoved?: HistoryChange[]}[]}} */
            const page = await request(account, `/history?${query}`, signal);
            for (const change of page.history ?? []) {
                for (const { message } of [...change.messagesAdded ?? [], ...change.messagesDeleted ?? [], ...change.labelsAdded ?? [], ...change.labelsRemoved ?? []]) {
                    ids.add(message.id);
                }
            }
            historyId = page.historyId;
            if (!page.nextPageToken) break;
            query.set("pageToken", page.nextPageToken);
        } while (true);
        if (!historyId) throw new Error("Gmail did not return an Inbox history checkpoint.");
        return { historyId, ids, full: false };
    }

    /** @param {GmailMailbox} account @param {AbortSignal} signal */
    async function labels(account, signal) {
        /** @type {{labels?: {id: string, name: string, type: string}[]}} */
        const body = await request(account, "/labels", signal);
        return (body.labels ?? []).filter(({ type }) => type === "user").map(({ id, name }) => ({ id, path: name }));
    }

    /** @param {GmailMailbox} account @param {string | null} checkpoint @param {AbortSignal} signal */
    async function changes(account, checkpoint, signal) {
        if (checkpoint) {
            try {
                return await history(account, checkpoint, signal);
            } catch (error) {
                if (!(error instanceof GoogleHttpError) || error.status !== 404) throw error;
            }
        }
        // Capture the checkpoint before listing so changes during the scan can be replayed.
        const { historyId } = await request(account, "/profile", signal);
        if (typeof historyId !== "string" || !historyId) throw new Error("Gmail did not return an Inbox history checkpoint.");
        const query = new URLSearchParams({ labelIds: "INBOX", maxResults: "500" });
        const ids = new Set(/** @type {string[]} */ ([]));
        do {
            /** @type {{messages?: {id: string}[], nextPageToken?: string}} */
            const page = await request(account, `/messages?${query}`, signal);
            for (const { id } of page.messages ?? []) ids.add(id);
            if (!page.nextPageToken) break;
            query.set("pageToken", page.nextPageToken);
        } while (true);
        return { historyId, ids, full: true };
    }

    /** @param {GmailMailbox} account @param {string} id @param {AbortSignal} signal @param {boolean} checkLabelFirst */
    async function readInboxMessage(account, id, signal, checkLabelFirst) {
        try {
            const path = `/messages/${encodeURIComponent(id)}`;
            if (checkLabelFirst) {
                const { labelIds } = await request(account, `${path}?format=minimal`, signal);
                if (!labelIds?.includes("INBOX")) return null;
            }
            /** @type {GmailMessage} */
            const item = await request(account, `${path}?format=full`, signal);
            return item.labelIds?.includes("INBOX") ? contentFor(item) : null;
        } catch (error) {
            if (error instanceof GoogleHttpError && error.status === 404) return null;
            throw error;
        }
    }

    /**
     * @param {GmailMailbox} account
     * @param {import("./mail.mjs").CleanupStep[]} steps
     * @param {AbortSignal} signal
     * @param {import("./mail.mjs").ApplyProgress} [onProgress]
     */
    async function apply(account, steps, signal, onProgress) {
        const outcomes = [];
        const destinations = steps.some(({ action }) => action === "Move")
            ? new Map((await labels(account, signal)).map(({ id, path }) => [id, path]))
            : new Map();
        for (const { ref, messageId, action, destinationId, destination } of steps) {
            let sent = false;
            try {
                signal.throwIfAborted();
                if (action === "Move" && (!destinationId || destinations.get(destinationId) !== destination)) {
                    throw new Error("The Gmail label changed. Sync and review again.");
                }
                const path = `/messages/${encodeURIComponent(messageId)}`;
                const { labelIds } = await request(account, `${path}?format=minimal`, signal);
                if (!labelIds?.includes("INBOX") || labelIds.includes("STARRED") || labelIds.includes("IMPORTANT")) {
                    throw new Error("This message left the Inbox or now needs attention. Sync and review again.");
                }
                sent = true;
                await request(account, `${path}/${action === "Move" ? "modify" : "trash"}`, signal, action === "Move" ? {
                    method: "POST",
                    headers: { "Content-Type": "application/json" },
                    body: JSON.stringify({ addLabelIds: [destinationId], removeLabelIds: ["INBOX"] }),
                } : { method: "POST" });
                outcomes.push({ ref: String(ref), status: "success", error: null });
            } catch (error) {
                const detail = signal.aborted && !sent ? "Stopped before this change was sent."
                    : error instanceof Error ? error.message : String(error);
                outcomes.push({ ref: String(ref), status: "failed",
                    error: sent && (!(error instanceof GoogleHttpError) || error.status >= 500) ? `Gmail outcome is unknown: ${detail}` : detail });
            }
            onProgress?.(outcomes.length, steps.length);
        }
        return outcomes;
    }

    return {
        /** @returns {GmailMailbox[]} */
        mailboxes() {
            const accounts = store.listConnections("google");
            for (const id of tokens.keys()) if (!accounts.some((account) => account.id === id)) tokens.delete(id);
            return accounts.map(({ id, label, connectionId }) => ({ id, alias: id, label, provider: "google", connectionId }));
        },
        /** @param {GmailMailbox} account @returns {import("./mail.mjs").InboxProvider} */
        forAccount(account) {
            return {
                flaggedReason: "Starred in Gmail",
                async sync(checkpoint, cache, signal) {
                    const [folders, { historyId, ids, full }] = await Promise.all([labels(account, signal), changes(account, checkpoint, signal)]);
                    const stale = full ? cache.ids().filter((id) => !ids.has(id)) : [];
                    const changed = [...ids];
                    for (let offset = 0; offset < changed.length; offset += 8) {
                        const batch = await Promise.all(changed.slice(offset, offset + 8).map(async (messageId) => ({
                            messageId, content: await readInboxMessage(account, messageId, signal, !full),
                        })));
                        const upserts = batch.flatMap(({ messageId, content }) => content ? [{ messageId, content }] : []);
                        const removals = batch.filter(({ content }) => !content).map(({ messageId }) => messageId);
                        await cache.write(upserts, removals);
                    }
                    if (stale.length) await cache.write([], stale);
                    return { checkpoint: historyId, folders };
                },
                apply: (steps, signal, onProgress) => apply(account, steps, signal, onProgress),
            };
        },
    };
}
