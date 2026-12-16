// Clean & organize mirrors the included folders (Inbox by default) using Graph delta queries.

import { createHash, randomUUID } from "node:crypto";
import { applyEmailCleanupRules, EMAIL_CLEANUP_RULES } from "../personal-mail/email-cleanup-rules.mjs";
import { executeMessageSteps, mapFoldersRecursively } from "../personal-mail/email-provider.mjs";
import { graphRequestWithToken } from "../personal-mail/graph.mjs";
import { createMailboxAccounts } from "./accounts.mjs";

const SELECT = "id,subject,from,receivedDateTime,isRead,importance,flag,hasAttachments,conversationId,bodyPreview,body,inferenceClassification";
const INBOX = "inbox";
const PREFER = 'odata.maxpagesize=50, outlook.body-content-type="text"';
const MAX_BODY = 200_000;
const PLAN_LIFETIME_MS = 15 * 60 * 1000;

/** @typedef {{id: string, alias: string, label?: string}} Mailbox */
/** @typedef {import("./store.mjs").Store} Store */
/** @typedef {import("./store.mjs").MailMessage} MailMessage */
/** @typedef {{action: "Move" | "Delete" | "Keep", destination: string | null, rationale: string, source: "rule" | "copilot",
 * protection: string, priority: string, attention: string}} Suggestion */
/** @typedef {{ref: number, messageId: string, folderKey: string, subject: string, action: "Move" | "Delete", destination: string | null, destinationId: string | null}} CleanupStep */
/** @typedef {(completed: number, total: number) => void} ApplyProgress */
/** @typedef {(account: Mailbox, steps: Parameters<typeof executeMessageSteps>[1], signal: AbortSignal, onProgress?: ApplyProgress) => ReturnType<typeof executeMessageSteps>} ExecuteCleanup */
/** @typedef {(account: Mailbox, signal: AbortSignal) => Promise<Array<{path: string, id: string}>>} LoadFolders */

/** @param {string} value */
const hash = (value) => createHash("sha256").update(value).digest("hex");

/** @param {string} id */
const folderKey = (id) => id === INBOX ? INBOX : hash(`mail-folder:${id}`);

/** @param {import("./store.mjs").MailSyncState} state */
function folderOptions(state) {
    const folders = state.folders.map(({ id, path }) => ({ id: id === state.inboxId ? INBOX : id, path }));
    return folders.some(({ id }) => id === INBOX) ? folders : [{ id: INBOX, path: "Inbox" }, ...folders];
}

/** @param {import("./store.mjs").MailSyncState} state @param {MailMessage} item */
const isInDeletedItems = (state, item) => Boolean(state.deletedItemsId && item.folderKey === folderKey(state.deletedItemsId));

/** @param {unknown} error */
const message = (error) => error instanceof Error ? error.message : String(error);

/**
 * Similar mail shares a sender and a subject with standalone numbers replaced by #.
 * @param {string | null} sender @param {string} subject
 */
export function patternFor(sender, subject) {
    const address = sender?.trim().toLowerCase();
    const normalized = subject.trim().toLowerCase().replace(/\s+/g, " ").replace(/\b\d+\b/g, "#");
    return address && /^[^\s@]+@[^\s@]+$/.test(address) && /\p{L}/u.test(normalized)
        ? { key: hash(JSON.stringify([address, normalized])), label: `${address} - ${normalized}` } : null;
}

/** @param {Record<string, any>} item */
function contentFor(item) {
    return {
        subject: String(item.subject ?? "").trim() || "(No subject)",
        sender: item.from?.emailAddress?.address?.toLowerCase() ?? null,
        senderName: item.from?.emailAddress?.name ?? null,
        receivedAt: String(item.receivedDateTime ?? ""),
        isRead: Boolean(item.isRead),
        importance: String(item.importance ?? "normal").toLowerCase(),
        flagged: item.flag?.flagStatus === "flagged",
        hasAttachments: Boolean(item.hasAttachments),
        conversationId: item.conversationId ?? null,
        focused: item.inferenceClassification !== "other",
        preview: String(item.bodyPreview ?? ""),
        body: String(item.body?.content ?? "").slice(0, MAX_BODY),
    };
}

/** @param {string} link */
function graphPath(link) {
    const url = new URL(link, "https://graph.microsoft.com");
    return `${url.pathname.replace(/^\/v1\.0/, "")}${url.search}`;
}

/** @param {Record<string, any>} content @param {string} now @returns {Suggestion | null} */
function ruleSuggestion(content, now) {
    let result;
    try {
        result = applyEmailCleanupRules({ sender: content.sender, subject: content.subject, receivedDateTime: content.receivedAt }, {}, now);
    } catch {
        return null;
    }
    const rule = EMAIL_CLEANUP_RULES.find(({ id }) => id === result.ruleId);
    const action = result.classification.action;
    if (!rule || (action !== "Delete" && action !== "Keep")) return null;
    return {
        action,
        destination: null,
        rationale: result.state === "expired" ? `${rule.description}, older than ${rule.retentionDays} days` : `${rule.description}, still recent`,
        source: "rule",
        protection: String(result.classification.protection ?? "None"),
        priority: String(result.classification.priority ?? "Normal"),
        attention: String(result.classification.attention ?? "None"),
    };
}

/** Why a message is left out of the selectable changes, or null when it can be cleaned up. @param {MailMessage} m @param {Set<string>} learned */
function leftAloneReason(m, learned) {
    const { content: c, suggestion: s } = m;
    if (m.status === "kept") return "You chose to keep this";
    if (c.flagged) return "Flagged in Outlook";
    if (c.importance === "high") return "Marked high importance";
    if (s && s.protection && s.protection !== "None") return s.rationale || "Protected";
    if (s && (s.priority === "High" || s.priority === "Critical" || (s.attention && s.attention !== "None"))) return s.rationale || "Needs your attention";
    if (m.pattern && learned.has(m.pattern)) return "Matches a learned keep pattern";
    if (s?.action === "Keep") return s.rationale || "Suggested to keep";
    return null;
}

/**
 * @param {{store: Store, accounts?: ReturnType<typeof createMailboxAccounts>, graph?: (account: Mailbox, path: string, options?: RequestInit) => Promise<any>,
 * execute?: ExecuteCleanup, mapFolders?: LoadFolders, mailboxes?: () => Promise<Mailbox[]>, now?: () => Date}} options
 */
export function createMail({
    store,
    accounts = createMailboxAccounts(store),
    graph,
    execute,
    mapFolders,
    mailboxes,
    now = () => new Date(),
}) {
    const listMailboxes = mailboxes ?? accounts.list;
    const request = graph ?? ((account, path, options) => graphRequestWithToken(() => accounts.getAccessToken(account), path, options));
    /** @param {Mailbox} account @param {AbortSignal} signal @param {boolean} includesOtherFolders */
    async function loadFolderMap(account, signal, includesOtherFolders) {
        if (mapFolders) {
            const folders = await mapFolders(account, signal);
            return { folders, inboxId: undefined, deletedItemsId: folders.find(({ id }) => id === "deleteditems")?.id };
        }
        const folders = await mapFoldersRecursively(account, (target, path, options = {}) => request(target, path, { ...options, signal }));
        const inbox = await request(account, "/me/mailFolders/inbox?$select=id", { signal });
        if (typeof inbox?.id !== "string" || !inbox.id) throw new Error("Microsoft Graph did not return the Inbox folder ID.");
        if (!includesOtherFolders) return { folders, inboxId: inbox.id, deletedItemsId: undefined };
        const deleted = await request(account, "/me/mailFolders/deleteditems?$select=id", { signal });
        if (typeof deleted?.id !== "string" || !deleted.id) throw new Error("Microsoft Graph did not return the Deleted Items folder ID.");
        return { folders, inboxId: inbox.id, deletedItemsId: deleted.id };
    }
    const executeSteps = execute ?? ((account, steps, signal, onProgress) => executeMessageSteps(account, steps, request, signal, onProgress));
    /** @type {Map<string, {progress: {received: number, removed: number, startedAt: string}, done: Promise<void>, controller: AbortController}>} */
    const syncing = new Map();
    /** @type {Map<string, {alias: string, accountId: string, expiresAt: number, steps: CleanupStep[], skipped: MailMessage[]}>} */
    const plans = new Map();
    let applying = false;
    /** @type {{planId: string, controller: AbortController} | null} */
    let activeApply = null;

    /** @param {unknown} alias */
    async function mailbox(alias) {
        const found = (await listMailboxes()).find((candidate) => candidate.alias === alias);
        if (!found) throw new Error("Choose a connected Taylor OS account.");
        return found;
    }

    /** @param {Mailbox} account */
    async function classifyLocally(account) {
        const time = now().toISOString();
        const updates = [];
        const { state, messages } = await scopedMessages(account);
        for (const m of messages) {
            if (m.status === "kept" || (m.suggestion && m.suggestion.source !== "rule")) continue;
            const suggestion = ruleSuggestion(m.content, time);
            if (suggestion?.action === "Delete" && isInDeletedItems(state, m)) continue;
            if (suggestion && JSON.stringify(suggestion) !== JSON.stringify(m.suggestion)) updates.push({ ...m, suggestion });
        }
        if (updates.length) await store.saveMailSuggestions(account.id, updates);
    }

    /** @param {Mailbox} account @param {{received: number, removed: number}} progress @param {AbortSignal} signal */
    async function runSync(account, progress, signal) {
        let state = await store.getMailSync(account.id);
        try {
            const mapped = { ...state, ...await loadFolderMap(account, signal, state.folderIds.some((id) => id !== INBOX)) };
            signal.throwIfAborted();
            const available = new Set(folderOptions(mapped).map(({ id }) => id));
            const missing = state.folderIds.filter((id) => !available.has(id));
            const folderIds = state.folderIds.filter((id) => available.has(id));
            const links = new Map(state.deltaLinks.filter(([id]) => available.has(id)));
            if (!await store.saveMailSync(account.id, { ...mapped, folderIds, deltaLinks: [...links] }, missing.map(folderKey))) return;
            state = { ...mapped, folderIds, deltaLinks: [...links], revision: state.revision + 1 };
            for (const id of folderIds) {
                const initial = `/me/mailFolders/${encodeURIComponent(id)}/messages/delta?$select=${SELECT}`;
                const key = folderKey(id);
                let next = links.get(id) ?? initial;
                if (next === initial) {
                    // A previous initial scan may have stopped partway through.
                    if (!await store.saveMailSync(account.id, state, [key])) return;
                    state.revision++;
                }
                let restarted = next === initial;
                while (next) {
                    let body;
                    signal.throwIfAborted();
                    try {
                        body = await request(account, next, { headers: { Prefer: PREFER }, signal });
                    } catch (error) {
                        if (signal.aborted || restarted || !/\b410\b|syncStateNotFound|resync/i.test(message(error))) throw error;
                        restarted = true;
                        links.delete(id);
                        if (!await store.saveMailSync(account.id, { ...state, deltaLinks: [...links] }, [key])) return;
                        state = { ...state, deltaLinks: [...links], revision: state.revision + 1 };
                        next = initial;
                        continue;
                    }
                    signal.throwIfAborted();
                    const upserts = [];
                    const removals = [];
                    for (const item of body?.value ?? []) {
                        if (!item?.id) continue;
                        if (item["@removed"]) {
                            removals.push(String(item.id));
                            continue;
                        }
                        const content = contentFor(item);
                        if (!content.receivedAt) continue;
                        upserts.push({ messageId: String(item.id), receivedAt: content.receivedAt, pattern: patternFor(content.sender, content.subject)?.key ?? null, content });
                    }
                    if (!await store.writeMailMessages(account.id, state.revision, key, upserts, removals)) return;
                    progress.received += upserts.length;
                    progress.removed += removals.length;
                    next = body?.["@odata.nextLink"] ? graphPath(body["@odata.nextLink"]) : "";
                    if (body?.["@odata.deltaLink"]) links.set(id, graphPath(body["@odata.deltaLink"]));
                }
                if (!await store.saveMailSync(account.id, { ...state, deltaLinks: [...links] })) return;
                state = { ...state, deltaLinks: [...links], revision: state.revision + 1 };
            }
            await classifyLocally(account);
            await store.saveMailSync(account.id, { ...state, syncedAt: now().toISOString(), error: null });
        } catch (error) {
            if (!signal.aborted) await store.saveMailSync(account.id, { ...state, error: message(error) });
        }
    }

    /** Starts a background folder sync unless one is running. @param {Mailbox} account */
    function startSync(account) {
        let entry = syncing.get(account.id);
        if (!entry) {
            const progress = { received: 0, removed: 0, startedAt: now().toISOString() };
            const controller = new AbortController();
            const done = runSync(account, progress, controller.signal).finally(() => syncing.delete(account.id));
            entry = { progress, done, controller };
            syncing.set(account.id, entry);
        }
        return entry.done;
    }

    /** @param {Mailbox} account */
    async function scopedMessages(account) {
        for (let attempt = 0; attempt < 3; attempt++) {
            const state = await store.getMailSync(account.id);
            const keys = new Set(state.folderIds.map(folderKey));
            const messages = (await store.listMailMessages(account.id)).filter((m) => keys.has(m.folderKey));
            if (store.mailSyncRevision(account.id) === state.revision) return { state, messages };
        }
        throw new Error("Mail sync or folder settings changed. Refresh and try again.");
    }

    /** @param {Mailbox} account */
    async function analyze(account) {
        const { state, messages } = await scopedMessages(account);
        const learned = store.learnedEmailPatterns(account.id);
        /** @type {Map<string, {action: string, destination: string | null, source: string, messages: MailMessage[]}>} */
        const groups = new Map();
        const leftAlone = [];
        const pending = [];
        for (const m of messages) {
            const reason = leftAloneReason(m, learned);
            if (reason) leftAlone.push({ m, reason });
            else if (!m.suggestion || (m.suggestion.action === "Delete" && isInDeletedItems(state, m))) pending.push(m);
            else {
                const s = /** @type {Suggestion} */ (m.suggestion);
                const key = JSON.stringify([m.pattern ?? `ref:${m.ref}`, s.action, s.destination ?? null]);
                const group = groups.get(key) ?? { action: s.action, destination: s.destination ?? null, source: s.source, messages: [] };
                group.messages.push(m);
                groups.set(key, group);
            }
        }
        return { state, messages, groups: [...groups.values()].sort((a, b) => b.messages.length - a.messages.length), leftAlone, pending };
    }

    /** @param {Mailbox} account */
    async function selectableChanges(account) {
        const { state, groups } = await analyze(account);
        const selectable = new Map(groups.flatMap((group) => group.messages.map((m) => /** @type {const} */ ([m.ref, { m, group }]))));
        const folders = new Map(state.folders.map((folder) => [folder.path.toLowerCase(), folder]));
        return {
            revision: state.revision,
            selectable,
            /** @param {number} ref @returns {CleanupStep} */
            step(ref) {
                const item = selectable.get(ref);
                if (!item) throw new Error("Some selected messages changed. Refresh the review and try again.");
                const { m, group: { action, destination } } = item;
                if (action !== "Move" && action !== "Delete") throw new Error("A selected message no longer has a cleanup action. Review the changes again.");
                const destinationId = action === "Move" && destination ? folders.get(destination.toLowerCase())?.id ?? null : null;
                if (action === "Move" && !destinationId) throw new Error(`The folder "${destination}" was not found. Sync again or choose other messages.`);
                if (destinationId && folderKey(destinationId === state.inboxId ? INBOX : destinationId) === m.folderKey) {
                    throw new Error("A selected message is already in its destination folder.");
                }
                return { ref, messageId: m.messageId, folderKey: m.folderKey, subject: m.content.subject, action, destination: action === "Move" ? destination : null, destinationId };
            },
        };
    }

    /** @param {unknown} refs */
    function refList(refs) {
        if (!Array.isArray(refs) || !refs.length || refs.length > 5000 || !refs.every((ref) => Number.isSafeInteger(ref) && ref > 0)) {
            throw new Error("Select at least one message.");
        }
        return /** @type {number[]} */ ([...new Set(refs)]);
    }

    /** @param {Mailbox} account @param {MailMessage[]} skipped @param {string} observation */
    async function recordSkips(account, skipped, observation) {
        const before = store.learnedEmailPatterns(account.id);
        /** @type {Map<string, {label: string, keys: string[]}>} */
        const byPattern = new Map();
        for (const m of skipped) {
            const pattern = patternFor(m.content.sender, m.content.subject);
            if (!pattern) continue;
            const entry = byPattern.get(pattern.key) ?? { label: pattern.label, keys: [] };
            entry.keys.push(hash(m.messageId));
            byPattern.set(pattern.key, entry);
        }
        for (const [key, { label, keys }] of byPattern) await store.recordEmailKeeps(account.id, key, observation, keys, label);
        const after = store.learnedEmailPatterns(account.id);
        return [...byPattern].filter(([key]) => after.has(key) && !before.has(key)).map(([, { label }]) => label);
    }

    /** @param {MailMessage} m */
    const summaryRow = (m) => ({
        ref: m.ref, subject: m.content.subject, sender: m.content.senderName || m.content.sender || "Unknown sender",
        receivedAt: m.receivedAt, preview: String(m.content.preview).slice(0, 180), unread: !m.content.isRead,
    });

    return {
        mailboxes: listMailboxes,

        /** @param {unknown} alias @param {unknown} ids */
        async setScope(alias, ids) {
            const account = await mailbox(alias);
            const state = await store.getMailSync(account.id);
            const available = new Set(folderOptions(state).map(({ id }) => id));
            if (!Array.isArray(ids) || !ids.every((id) => typeof id === "string" && available.has(id))) {
                throw new Error("Choose included folders from the current mailbox folder list.");
            }
            const folderIds = [...new Set(ids)];
            const selected = new Set(folderIds);
            if (folderIds.length === state.folderIds.length && state.folderIds.every((id) => selected.has(id))) return {};
            if (applying) throw new Error("Wait for the current changes to finish.");
            const removed = state.folderIds.filter((id) => !selected.has(id));
            if (!await store.saveMailSync(account.id, {
                ...state, folderIds, deltaLinks: state.deltaLinks.filter(([id]) => selected.has(id)), error: null,
            }, removed.map(folderKey))) throw new Error("Mail sync or folder settings changed. Refresh and try again.");
            const running = syncing.get(account.id);
            if (running) {
                running.controller.abort();
                await running.done;
            }
            void startSync(account);
            return {};
        },

        /** @param {unknown} alias */
        async sync(alias) {
            startSync(await mailbox(alias));
            return {};
        },

        /** @param {unknown} alias */
        async cancelSync(alias) {
            const account = await mailbox(alias);
            const entry = syncing.get(account.id);
            if (!entry) return false;
            entry.controller.abort();
            return true;
        },

        /** Waits for a sync to finish. Used by tests and the background timer. @param {unknown} alias */
        async syncNow(alias) {
            await startSync(await mailbox(alias));
        },

        /**
         * Syncs one or every connected mailbox, waits for completion, and reports each mailbox's sync state.
         * @param {unknown} [alias]
         */
        async syncAll(alias) {
            const targets = alias === undefined ? await listMailboxes() : [await mailbox(alias)];
            await Promise.all(targets.map((account) => startSync(account)));
            return Promise.all(targets.map(async (account) => {
                const { state, pending } = await analyze(account);
                return {
                    mailbox: account.alias,
                    label: account.label ?? account.alias,
                    syncedAt: state.syncedAt,
                    error: state.error,
                    pending: pending.length,
                    includedFolders: folderOptions(state).filter(({ id }) => state.folderIds.includes(id)).map(({ path }) => path),
                };
            }));
        },

        /** Syncs every mailbox that has been synced before; returns a stop function. @param {number} [intervalMs] */
        startAutoSync(intervalMs = 10 * 60 * 1000) {
            const timer = setInterval(async () => {
                try {
                    const known = new Set(store.mailSyncAccounts());
                    for (const account of await listMailboxes()) if (known.has(account.id)) void startSync(account);
                } catch {
                    // Background sync retries on the next tick; errors surface in the canvas sync status.
                }
            }, intervalMs);
            timer.unref?.();
            return () => clearInterval(timer);
        },

        /** @param {unknown} alias */
        async review(alias) {
            const account = await mailbox(alias);
            const { state, messages, groups, leftAlone, pending } = await analyze(account);
            const running = syncing.get(account.id);
            const options = folderOptions(state);
            const paths = new Map(options.map(({ id, path }) => [folderKey(id), path]));
            /** @param {MailMessage} m */
            const row = (m) => ({ ...summaryRow(m), folder: paths.get(m.folderKey) });
            return {
                mailbox: account.label ?? account.alias,
                sync: {
                    running: Boolean(running),
                    progress: running ? { ...running.progress } : null,
                    syncedAt: state.syncedAt,
                    error: state.error,
                },
                total: messages.length,
                pending: pending.length,
                groups: groups.map(({ action, destination, source, messages: rows }) => ({
                    key: rows[0].ref,
                    action,
                    destination,
                    source: source === "rule" ? "Cleanup rule" : "Copilot",
                    sender: rows[0].content.senderName || rows[0].content.sender || "Unknown sender",
                    subject: rows[0].content.subject,
                    rationale: rows[0].suggestion?.rationale ?? "",
                    rows: rows.map((m) => ({ ...row(m), rationale: m.suggestion?.rationale ?? "" })),
                })),
                leftAloneCount: leftAlone.length,
                leftAlone: leftAlone.slice(0, 200).map(({ m, reason }) => ({ ...row(m), reason, kept: m.status === "kept" })),
                folders: state.folders.map(({ path }) => path),
                scope: { folderIds: state.folderIds, options },
            };
        },

        /** Keeps messages in place and out of future suggestions; this counts as one skip of their pattern. @param {unknown} alias @param {unknown} refs */
        async keep(alias, refs) {
            const account = await mailbox(alias);
            const wanted = new Set(refList(refs));
            const chosen = (await scopedMessages(account)).messages.filter(({ ref }) => wanted.has(ref));
            store.setMailStatus(account.id, chosen, "kept");
            return { learned: await recordSkips(account, chosen, `keep-${randomUUID()}`) };
        },

        /** @param {unknown} alias @param {unknown} refs */
        async unkeep(alias, refs) {
            const account = await mailbox(alias);
            const wanted = new Set(refList(refs));
            const chosen = (await scopedMessages(account)).messages.filter(({ ref }) => wanted.has(ref));
            store.setMailStatus(account.id, chosen, "suggested");
            return {};
        },

        /**
         * Prepares exact changes for confirmation. Suggested messages the user saw but did not select are skips.
         * @param {unknown} alias @param {unknown} refs @param {unknown} reviewed
         */
        async plan(alias, refs, reviewed) {
            const account = await mailbox(alias);
            const selected = new Set(refList(refs));
            const seen = new Set(Array.isArray(reviewed) ? reviewed : []);
            const { selectable, step } = await selectableChanges(account);
            const steps = [...selected].map(step);
            const skipped = [...selectable.values()].filter(({ m }) => !selected.has(m.ref) && seen.has(m.ref)).map(({ m }) => m);
            const time = now().getTime();
            for (const [id, plan] of plans) if (plan.expiresAt <= time) plans.delete(id);
            const planId = randomUUID();
            plans.set(planId, { alias: account.alias, accountId: account.id, expiresAt: time + PLAN_LIFETIME_MS, steps, skipped });
            /** @type {Map<string, number>} */
            const moves = new Map();
            for (const step of steps) if (step.destination) moves.set(step.destination, (moves.get(step.destination) ?? 0) + 1);
            return {
                planId,
                moves: [...moves].map(([destination, count]) => ({ destination, count })),
                deletes: steps.filter(({ action }) => action === "Delete").length,
                total: steps.length,
            };
        },

        /**
         * Applies a confirmed plan and removes successful items from their previous local folder.
         * @param {unknown} planId @param {{onProgress?: ApplyProgress}} [options]
         */
        async apply(planId, { onProgress } = {}) {
            if (typeof planId !== "string") throw new Error("This confirmation expired. Review the changes again.");
            const plan = plans.get(planId);
            if (!plan) throw new Error("This confirmation expired. Review the changes again.");
            if (applying) throw new Error("Wait for the current changes to finish.");
            plans.delete(planId);
            applying = true;
            const controller = new AbortController();
            activeApply = { planId, controller };
            try {
                if (plan.expiresAt <= now().getTime()) throw new Error("This confirmation expired. Review the changes again.");
                const account = await mailbox(plan.alias);
                if (account.id !== plan.accountId) throw new Error("The mailbox changed. Review the changes again.");
                const { revision, step } = await selectableChanges(account);
                for (const approved of plan.steps) {
                    const current = step(approved.ref);
                    if (current.messageId !== approved.messageId || current.folderKey !== approved.folderKey || current.subject !== approved.subject || current.action !== approved.action
                        || current.destination !== approved.destination || current.destinationId !== approved.destinationId) {
                        throw new Error("Some selected messages changed. Refresh the review and try again.");
                    }
                }
                if (plan.expiresAt <= now().getTime()) throw new Error("This confirmation expired. Review the changes again.");
                if (store.mailSyncRevision(account.id) !== revision) throw new Error("Mail sync or folder settings changed. Review the changes again.");
                if (!store.mailSourcesMatch(account.id, plan.steps)) throw new Error("Some selected messages changed. Refresh the review and try again.");
                const outcomes = await executeSteps(
                    account,
                    plan.steps.map(({ ref, messageId, action, destinationId }) => ({ ref: String(ref), id: messageId, action, destinationId })),
                    controller.signal,
                    onProgress,
                );
                const byRef = new Map(outcomes.map((outcome) => [outcome.ref, outcome]));
                const succeeded = plan.steps.filter(({ ref }) => byRef.get(String(ref))?.status === "success");
                store.removeAppliedMailMessages(account.id, succeeded);
                const failures = plan.steps.filter(({ ref }) => byRef.get(String(ref))?.status !== "success").map(({ ref, subject }) => ({
                    subject, error: byRef.get(String(ref))?.error ?? "No result was reported.",
                }));
                const learned = await recordSkips(account, plan.skipped, planId);
                const summary = {
                    moved: succeeded.filter(({ action }) => action === "Move").length,
                    deleted: succeeded.filter(({ action }) => action === "Delete").length,
                    failed: failures.length,
                    failures: failures.slice(0, 20),
                    learned,
                    stopped: controller.signal.aborted,
                };
                await store.addMailOperation(account.id, planId, summary);
                // Reconcile anything with an unknown outcome using the folder deltas.
                if (failures.length) void startSync(account);
                return summary;
            } finally {
                applying = false;
                activeApply = null;
            }
        },

        /** @param {unknown} planId */
        async cancelApply(planId) {
            if (!activeApply || activeApply.planId !== planId) return false;
            activeApply.controller.abort();
            return true;
        },

        /** @param {unknown} alias */
        async activity(alias) {
            return { operations: await store.listMailOperations((await mailbox(alias)).id) };
        },

        /** Unclassified messages in included folders. @param {unknown} alias @param {unknown} limit */
        async pending(alias, limit) {
            const account = await mailbox(alias);
            const size = Number.isInteger(limit) ? Math.min(50, Math.max(1, Number(limit))) : 25;
            const { state, pending } = await analyze(account);
            const paths = new Map(folderOptions(state).map(({ id, path }) => [folderKey(id), path]));
            return {
                mailbox: account.alias,
                folders: state.folders.map(({ path }) => path),
                remaining: pending.length,
                messages: pending.slice(0, size).map((m) => ({
                    ref: m.ref,
                    folder: paths.get(m.folderKey),
                    inDeletedItems: isInDeletedItems(state, m),
                    sender: m.content.sender,
                    senderName: m.content.senderName,
                    subject: m.content.subject,
                    receivedAt: m.receivedAt,
                    isRead: m.content.isRead,
                    importance: m.content.importance,
                    focusedInbox: m.content.focused,
                    hasAttachments: m.content.hasAttachments,
                    text: String(m.content.body || m.content.preview).slice(0, 2000),
                })),
            };
        },

        /**
         * Saves Copilot's suggestions locally. Nothing changes in the mailbox.
         * @param {unknown} alias
         * @param {unknown} suggestions
         */
        async suggest(alias, suggestions) {
            const account = await mailbox(alias);
            if (!Array.isArray(suggestions) || !suggestions.length || suggestions.length > 100) throw new Error("Provide 1-100 suggestions.");
            const { state, pending } = await analyze(account);
            const byRef = new Map(pending.map((m) => [m.ref, m]));
            const folders = new Map(state.folders.map((folder) => [folder.path.toLowerCase(), folder]));
            const updates = [];
            const rejected = [];
            for (const entry of suggestions) {
                const m = byRef.get(entry?.ref);
                const action = entry?.important ? "Keep" : entry?.action;
                const destination = action === "Move" ? folders.get(String(entry?.destination ?? "").toLowerCase()) : null;
                if (!m || !["Move", "Delete", "Keep"].includes(action) || (action === "Move" && !destination)) {
                    rejected.push({ ref: entry?.ref ?? null, reason: !m ? "Not a pending message" : action === "Move" ? "Unknown destination folder" : "Invalid action" });
                    continue;
                }
                if (destination && folderKey(destination.id === state.inboxId ? INBOX : destination.id) === m.folderKey) {
                    rejected.push({ ref: m.ref, reason: "Already in the destination folder" });
                    continue;
                }
                if (action === "Delete" && isInDeletedItems(state, m)) {
                    rejected.push({ ref: m.ref, reason: "Already in Deleted Items" });
                    continue;
                }
                updates.push({
                    ...m,
                    suggestion: {
                        action, destination: destination?.path ?? null, source: "copilot",
                        rationale: String(entry.rationale ?? "").slice(0, 300),
                        protection: entry.important ? "Important" : "None", priority: entry.important ? "High" : "Normal", attention: "None",
                    },
                });
            }
            const saved = updates.length ? await store.saveMailSuggestions(account.id, updates) : 0;
            if (saved !== updates.length) throw new Error("Some messages changed while saving suggestions. Refresh the review.");
            return { saved, rejected, remaining: pending.length - saved };
        },
    };
}

/** @typedef {ReturnType<typeof createMail>} Mail */
