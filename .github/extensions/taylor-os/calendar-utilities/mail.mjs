// Local Inbox mirror for Clean & organize. The Inbox is synced into tayos.db with Graph delta queries so
// grouping, rules, learned preferences, and Copilot classification work on local data. Only messages that are
// currently in the Inbox are kept: anything moved or deleted, here or in Outlook, is dropped from the database.

import { createHash, randomUUID } from "node:crypto";
import { applyEmailCleanupRules, EMAIL_CLEANUP_RULES } from "../personal-mail/email-cleanup-rules.mjs";
import { executeMessageSteps, mapFoldersRecursively } from "../personal-mail/email-provider.mjs";
import { graphRequestWithToken } from "../personal-mail/graph.mjs";
import { createMailboxAccounts } from "./accounts.mjs";

const SELECT = "id,subject,from,receivedDateTime,isRead,importance,flag,hasAttachments,conversationId,bodyPreview,body,inferenceClassification";
const INITIAL_DELTA = `/me/mailFolders/inbox/messages/delta?$select=${SELECT}`;
const PREFER = 'odata.maxpagesize=50, outlook.body-content-type="text"';
const MAX_BODY = 200_000;
const PLAN_LIFETIME_MS = 15 * 60 * 1000;
const DAY_MS = 24 * 60 * 60 * 1000;

/** @typedef {{id: string, alias: string, label?: string}} Mailbox */
/** @typedef {import("./store.mjs").Store} Store */
/** @typedef {import("./store.mjs").MailMessage} MailMessage */
/** @typedef {{action: "Move" | "Delete" | "Keep", destination: string | null, rationale: string, source: "rule" | "copilot",
 * protection: string, priority: string, attention: string, ruleId?: string, previousSuggestion?: Suggestion | null}} Suggestion */
/** @typedef {{id: string, sender: string, subject: string, action: "Move" | "Delete" | "Keep", destination: string | null, afterDays: number, createdAt: string}} EmailCleanupRule */
/** @typedef {{ref: number, messageId: string, subject: string, action: "Move" | "Delete", destination: string | null, destinationId: string | null}} CleanupStep */
/** @typedef {(completed: number, total: number) => void} ApplyProgress */
/** @typedef {(account: Mailbox, steps: Parameters<typeof executeMessageSteps>[1], signal: AbortSignal, onProgress?: ApplyProgress) => ReturnType<typeof executeMessageSteps>} ExecuteCleanup */
/** @typedef {(account: Mailbox, signal: AbortSignal) => Promise<Array<{path: string, id: string}>>} LoadFolders */

/** @param {string} value */
const hash = (value) => createHash("sha256").update(value).digest("hex");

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

/** @param {string} value */
function normalizeSubject(value) {
    return value.trim().replace(/\s+/g, " ").toLowerCase();
}

/**
 * @param {Record<string, any>} content
 * @param {EmailCleanupRule} rule
 * @param {string} time
 * @param {Suggestion | null} [previousSuggestion]
 * @returns {Suggestion | null}
 */
function userRuleSuggestion(content, rule, time, previousSuggestion = null) {
    if (content.sender?.trim().toLowerCase() !== rule.sender || normalizeSubject(content.subject) !== normalizeSubject(rule.subject)) {
        return null;
    }
    const received = Date.parse(content.receivedAt);
    const reviewed = Date.parse(time);
    if (!Number.isFinite(received) || !Number.isFinite(reviewed)) return null;
    const expired = reviewed - received >= rule.afterDays * DAY_MS;
    const action = rule.action === "Keep" || expired ? rule.action : "Keep";
    return {
        action,
        destination: action === "Move" ? rule.destination : null,
        rationale: rule.action === "Keep"
            ? "Your saved Taylor OS rule says to keep this message"
            : expired
                ? `Your saved Taylor OS rule: ${rule.action.toLowerCase()} after ${rule.afterDays} day(s)`
                : `Your saved Taylor OS rule: keep until ${rule.afterDays} day(s) have passed`,
        source: "rule",
        protection: "None",
        priority: "Normal",
        attention: "None",
        ruleId: rule.id,
        previousSuggestion,
    };
}

export const ATTENTION_TYPES = ["None", "Reply", "TakeAction", "Verify", "Read"];
export const PRIORITIES = ["Low", "Normal", "High"];
const ATTENTION_LABELS = /** @type {Record<string, string>} */ ({
    Reply: "Needs a reply", TakeAction: "Needs action", Verify: "Verify", Read: "Worth reading", Flagged: "Flagged", Important: "Important",
});
const ATTENTION_ORDER = ["Reply", "TakeAction", "Verify", "Flagged", "Important", "Read"];

/** Why a message needs the user, or null. Kept and handled messages never need attention. @param {MailMessage} m */
function attentionFor(m) {
    const { content: c, suggestion: s } = m;
    if (m.status === "kept" || m.status === "handled") return null;
    if (s?.attention && ATTENTION_LABELS[s.attention]) return { attention: s.attention, reason: s.rationale || ATTENTION_LABELS[s.attention] };
    if (c.flagged) return { attention: "Flagged", reason: "Flagged in Outlook" };
    if (s && (s.priority === "High" || s.priority === "Critical")) return { attention: "Important", reason: s.rationale || "High priority" };
    if (c.importance === "high") return { attention: "Important", reason: "Marked high importance" };
    return null;
}

/** Why a message is left out of the selectable changes, or null when it can be cleaned up. @param {MailMessage} m @param {Set<string>} learned */
function leftAloneReason(m, learned) {
    const { suggestion: s } = m;
    if (m.status === "kept") return "You chose to keep this";
    if (m.status === "handled") return "You marked this handled";
    if (s && s.protection && s.protection !== "None") return s.rationale || "Protected";
    if (m.pattern && learned.has(m.pattern)) return "Matches a learned keep pattern";
    if (s?.action === "Keep") return s.rationale || "Suggested to keep";
    return null;
}

/** @param {MailMessage} m */
function classificationInput(m) {
    return {
        ref: m.ref,
        sender: m.content.sender,
        senderName: m.content.senderName,
        subject: m.content.subject,
        receivedAt: m.receivedAt,
        isRead: m.content.isRead,
        importance: m.content.importance,
        focusedInbox: m.content.focused,
        hasAttachments: m.content.hasAttachments,
        text: String(m.content.body || m.content.preview).slice(0, 2000),
    };
}

/** @param {{action?: unknown, destination?: unknown, important?: unknown, rationale?: unknown, attention?: unknown, priority?: unknown, group?: unknown}} entry @param {Map<string, string>} folders */
function classifierSuggestion(entry, folders) {
    const attention = ATTENTION_TYPES.find((value) => value === entry.attention) ?? "None";
    const priority = PRIORITIES.find((value) => value === entry.priority) ?? (entry.important ? "High" : "Normal");
    // Mail that needs the user is never offered for cleanup.
    const action = entry.important || attention !== "None" ? "Keep" : entry.action;
    const destination = action === "Move" ? folders.get(String(entry.destination ?? "").toLowerCase()) : null;
    if (!["Move", "Delete", "Keep"].some((value) => value === action) || (action === "Move" && !destination)) return null;
    const group = typeof entry.group === "string" ? entry.group.trim().replace(/\s+/g, " ").slice(0, 60) : "";
    return {
        action, destination: destination ?? null, source: "copilot",
        rationale: String(entry.rationale ?? "").slice(0, 300),
        protection: entry.important ? "Important" : "None", priority, attention,
        ...(group ? { group } : {}),
    };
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
    const foldersFor = mapFolders ?? ((account, signal) => mapFoldersRecursively(account, (target, path, options = {}) =>
        request(target, path, { ...options, signal })));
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

    /** @param {string} accountId @param {MailMessage[]} messages */
    async function relatedMessages(accountId, messages) {
        return store.findSimilarMailMessages(accountId, messages.map((m) => ({
            messageId: m.messageId,
            query: `${m.content.sender ?? ""} ${m.content.subject} ${m.content.preview} ${String(m.content.body).slice(0, 1200)}`,
        })));
    }

    /** @param {Mailbox} account */
    async function classifyLocally(account) {
        const time = now().toISOString();
        const customRules = await store.listEmailCleanupRules(account.id);
        const updates = [];
        for (const m of await store.listMailMessages(account.id)) {
            if (m.status === "kept" || m.status === "handled") continue;
            const matchingRule = customRules.find((rule) =>
                m.content.sender?.trim().toLowerCase() === rule.sender &&
                normalizeSubject(m.content.subject) === normalizeSubject(rule.subject));
            let suggestion;
            if (matchingRule) {
                const previous = m.suggestion?.ruleId === matchingRule.id
                    ? m.suggestion.previousSuggestion ?? null
                    : m.suggestion;
                suggestion = userRuleSuggestion(m.content, matchingRule, time, previous);
            } else if (m.suggestion?.ruleId) {
                suggestion = m.suggestion.previousSuggestion ?? ruleSuggestion(m.content, time);
            } else if (m.suggestion && m.suggestion.source !== "rule") {
                continue;
            } else {
                suggestion = ruleSuggestion(m.content, time);
            }
            if (JSON.stringify(suggestion) !== JSON.stringify(m.suggestion)) {
                updates.push({ messageId: m.messageId, suggestion });
            }
        }
        if (updates.length) await store.saveMailSuggestions(account.id, updates);
    }

    /** @param {Mailbox} account @param {{received: number, removed: number}} progress @param {AbortSignal} signal */
    async function runSync(account, progress, signal) {
        const previous = await store.getMailSync(account.id);
        const state = previous ?? { deltaLink: null, folders: [], syncedAt: null, error: null };
        try {
            const folders = (await foldersFor(account, signal)).map(({ path, id }) => ({ path, id }));
            let next = state.deltaLink ?? INITIAL_DELTA;
            let restarted = !state.deltaLink;
            let deltaLink = null;
            while (next) {
                let body;
                try {
                    body = await request(account, next, { headers: { Prefer: PREFER }, signal });
                } catch (error) {
                    if (signal.aborted) throw error;
                    // An expired delta token means a full resync: start over from an empty mirror.
                    if (restarted || !/\b410\b|syncStateNotFound|resync/i.test(message(error))) throw error;
                    restarted = true;
                    store.clearMailMessages(account.id);
                    next = INITIAL_DELTA;
                    continue;
                }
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
                await store.writeMailMessages(account.id, upserts, removals);
                progress.received += upserts.length;
                progress.removed += removals.length;
                next = body?.["@odata.nextLink"] ? graphPath(body["@odata.nextLink"]) : "";
                if (body?.["@odata.deltaLink"]) deltaLink = graphPath(body["@odata.deltaLink"]);
            }
            await classifyLocally(account);
            await store.saveMailSync(account.id, { deltaLink: deltaLink ?? state.deltaLink, folders, syncedAt: now().toISOString(), error: null });
        } catch (error) {
            if (!signal.aborted) await store.saveMailSync(account.id, { ...state, error: message(error) });
        }
    }

    /** Starts a background Inbox sync unless one is running. @param {Mailbox} account */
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
    async function analyze(account) {
        const [state, messages] = await Promise.all([store.getMailSync(account.id), store.listMailMessages(account.id)]);
        const learned = store.learnedEmailPatterns(account.id);
        /** @type {Map<string, {action: string, destination: string | null, source: string, messages: MailMessage[]}>} */
        const groups = new Map();
        const leftAlone = [];
        const needsYou = [];
        const pending = [];
        for (const m of messages) {
            const attention = attentionFor(m);
            const reason = attention ? null : leftAloneReason(m, learned);
            if (attention) needsYou.push({ m, ...attention });
            else if (reason) leftAlone.push({ m, reason });
            else if (!m.suggestion) pending.push(m);
            else {
                const s = /** @type {Suggestion} */ (m.suggestion);
                const label = typeof s.group === "string" ? s.group.trim().toLowerCase() : "";
                const key = JSON.stringify([label ? `topic:${label}` : m.pattern ?? `ref:${m.ref}`, s.action, s.destination ?? null]);
                const group = groups.get(key) ?? {
                    action: s.action, destination: s.destination ?? null, source: s.source, label: s.group ?? null, messages: [],
                };
                group.messages.push(m);
                groups.set(key, group);
            }
        }
        const rank = (/** @type {{m: MailMessage, attention: string}} */ { m, attention }) =>
            (m.suggestion?.priority === "High" || m.suggestion?.priority === "Critical" ? 0 : 10) + ATTENTION_ORDER.indexOf(attention);
        needsYou.sort((a, b) => rank(a) - rank(b) || b.m.receivedAt.localeCompare(a.m.receivedAt));
        return { state, messages, groups: [...groups.values()].sort((a, b) => b.messages.length - a.messages.length), leftAlone, needsYou, pending };
    }

    /** @param {Mailbox} account */
    async function selectableChanges(account) {
        const { state, groups } = await analyze(account);
        const selectable = new Map(groups.flatMap((group) => group.messages.map((m) => /** @type {const} */ ([m.ref, { m, group }]))));
        const folders = new Map((state?.folders ?? []).map(({ path, id }) => [path.toLowerCase(), id]));
        return {
            selectable,
            /** @param {number} ref @returns {CleanupStep} */
            step(ref) {
                const item = selectable.get(ref);
                if (!item) throw new Error("Some selected messages changed. Refresh the review and try again.");
                const { m, group: { action, destination } } = item;
                if (action !== "Move" && action !== "Delete") throw new Error("A selected message no longer has a cleanup action. Review the changes again.");
                const destinationId = action === "Move" && destination ? folders.get(destination.toLowerCase()) ?? null : null;
                if (action === "Move" && !destinationId) throw new Error(`The folder "${destination}" was not found. Sync again or choose other messages.`);
                return { ref, messageId: m.messageId, subject: m.content.subject, action, destination: action === "Move" ? destination : null, destinationId };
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

    /** @param {{m: MailMessage, attention: string, reason: string}} entry */
    const attentionRow = ({ m, attention, reason }) => ({
        ...summaryRow(m), attention, label: ATTENTION_LABELS[attention], reason, priority: String(m.suggestion?.priority ?? "Normal"),
    });

    return {
        mailboxes: listMailboxes,

        /** Lists custom cleanup rules for a selected mailbox. @param {unknown} alias */
        async listRules(alias) {
            const account = await mailbox(alias);
            return { mailbox: account.label ?? account.alias, rules: await store.listEmailCleanupRules(account.id) };
        },

        /**
         * Saves an exact sender-and-subject rule. Suggestions remain review-only.
         * @param {unknown} alias
         * @param {{sender?: unknown, subject?: unknown, action?: unknown, destination?: unknown, afterDays?: unknown}} input
         */
        async addRule(alias, input) {
            const account = await mailbox(alias);
            const sender = typeof input.sender === "string" ? input.sender.trim().toLowerCase() : "";
            const subject = typeof input.subject === "string" ? input.subject.trim() : "";
            const action = input.action;
            const afterDays = input.afterDays === undefined ? 0 : input.afterDays;
            if (sender.length > 254 || !/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(sender)) {
                throw new Error("Provide an exact sender email address.");
            }
            if (!subject || subject.length > 300 || /[\r\n]/.test(subject)) {
                throw new Error("Provide one exact subject of 1 to 300 characters.");
            }
            if (!["Move", "Delete", "Keep"].includes(String(action))) {
                throw new Error("Choose Move, Delete, or Keep for the rule action.");
            }
            if (!Number.isInteger(afterDays) || Number(afterDays) < 0 || Number(afterDays) > 3650) {
                throw new Error("afterDays must be a whole number from 0 to 3650.");
            }
            if (action === "Keep" && afterDays !== 0) {
                throw new Error("Keep rules do not use afterDays.");
            }
            const existing = await store.listEmailCleanupRules(account.id);
            if (existing.some((rule) =>
                rule.sender === sender && normalizeSubject(rule.subject) === normalizeSubject(subject))) {
                throw new Error("A rule already exists for that exact sender and subject. Remove it before adding a replacement.");
            }
            let destination = null;
            if (action === "Move") {
                if (typeof input.destination !== "string" || !input.destination.trim()) {
                    throw new Error("Choose a destination folder for a Move rule.");
                }
                const state = await store.getMailSync(account.id);
                destination = state?.folders.find(({ path }) => path.toLowerCase() === input.destination.trim().toLowerCase())?.path ?? null;
                if (!destination) throw new Error("Choose a folder returned by Taylor OS Inbox sync.");
            }
            const rule = {
                id: randomUUID(),
                sender,
                subject,
                action: /** @type {"Move" | "Delete" | "Keep"} */ (action),
                destination,
                afterDays: Number(afterDays),
                createdAt: now().toISOString(),
            };
            await store.saveEmailCleanupRule(account.id, rule);
            await classifyLocally(account);
            return {
                mailbox: account.label ?? account.alias,
                rule,
                note: "The rule is saved in Taylor OS and only creates Inbox suggestions. Review and apply changes in the canvas to affect Outlook.",
            };
        },

        /** Removes a saved rule and restores its previous local suggestions where available. @param {unknown} alias @param {unknown} ruleId */
        async removeRule(alias, ruleId) {
            const account = await mailbox(alias);
            if (typeof ruleId !== "string" || !ruleId) throw new Error("Choose a saved rule ID to remove.");
            if (!await store.removeEmailCleanupRule(account.id, ruleId)) throw new Error("That cleanup rule was not found.");
            await classifyLocally(account);
            return { mailbox: account.label ?? account.alias, removed: ruleId };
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

        /** Syncs every connected mailbox, waits for completion, and reports each mailbox's sync state. */
        async syncAll() {
            const targets = await listMailboxes();
            await Promise.all(targets.map((account) => startSync(account)));
            return Promise.all(targets.map(async (account) => {
                const { state, pending } = await analyze(account);
                return {
                    mailbox: account.alias,
                    label: account.label ?? account.alias,
                    syncedAt: state?.syncedAt ?? null,
                    error: state?.error ?? null,
                    pending: pending.length,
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
            const { state, messages, groups, leftAlone, needsYou, pending } = await analyze(account);
            const running = syncing.get(account.id);
            return {
                mailbox: account.label ?? account.alias,
                sync: {
                    running: Boolean(running),
                    progress: running ? { ...running.progress } : null,
                    syncedAt: state?.syncedAt ?? null,
                    error: state?.error ?? null,
                },
                total: messages.length,
                pending: pending.length,
                groups: groups.map(({ action, destination, source, messages: rows }) => ({
                    key: rows[0].ref,
                    group: rows[0].suggestion?.group ?? null,
                    action,
                    destination,
                    source: source === "rule" ? "Cleanup rule" : "Copilot",
                    sender: rows[0].content.senderName || rows[0].content.sender || "Unknown sender",
                    subject: rows[0].content.subject,
                    rationale: rows[0].suggestion?.rationale ?? "",
                    rows: rows.map((m) => ({ ...summaryRow(m), rationale: m.suggestion?.rationale ?? "" })),
                })),
                needsYouCount: needsYou.length,
                needsYouByType: ATTENTION_ORDER.map((attention) => ({
                    attention,
                    label: ATTENTION_LABELS[attention],
                    count: needsYou.filter((entry) => entry.attention === attention).length,
                })).filter(({ count }) => count > 0),
                needsYou: needsYou.slice(0, 100).map(attentionRow),
                leftAloneCount: leftAlone.length,
                leftAlone: leftAlone.slice(0, 200).map(({ m, reason }) => ({
                    ...summaryRow(m), reason, kept: m.status === "kept", handled: m.status === "handled",
                })),
                folders: (state?.folders ?? []).map(({ path }) => path),
            };
        },

        /**
         * Mail that needs the user, across one mailbox or all of them. Read-only and local.
         * @param {unknown} [alias] @param {unknown} [limit]
         */
        async attention(alias, limit) {
            const size = Number.isInteger(limit) ? Math.min(100, Math.max(1, Number(limit))) : 20;
            const targets = alias === undefined || alias === null || alias === "" ? await listMailboxes() : [await mailbox(alias)];
            return {
                mailboxes: await Promise.all(targets.map(async (account) => {
                    const { state, needsYou, pending } = await analyze(account);
                    return {
                        mailbox: account.alias,
                        label: account.label ?? account.alias,
                        syncedAt: state?.syncedAt ?? null,
                        syncing: syncing.has(account.id),
                        error: state?.error ?? null,
                        pending: pending.length,
                        count: needsYou.length,
                        items: needsYou.slice(0, size).map(attentionRow),
                    };
                })),
            };
        },

        /** Marks mail handled in Taylor OS so it leaves Needs you. Outlook is not changed. @param {unknown} alias @param {unknown} refs */
        async handled(alias, refs) {
            const account = await mailbox(alias);
            store.setMailStatus(account.id, refList(refs), "handled");
            return {};
        },

        /** Keeps messages in the Inbox and out of future suggestions; this counts as one skip of their pattern. @param {unknown} alias @param {unknown} refs */
        async keep(alias, refs) {
            const account = await mailbox(alias);
            const wanted = new Set(refList(refs));
            const chosen = (await store.listMailMessages(account.id)).filter(({ ref }) => wanted.has(ref));
            store.setMailStatus(account.id, chosen.map(({ ref }) => ref), "kept");
            return { learned: await recordSkips(account, chosen, `keep-${randomUUID()}`) };
        },

        /** @param {unknown} alias @param {unknown} refs */
        async unkeep(alias, refs) {
            const account = await mailbox(alias);
            store.setMailStatus(account.id, refList(refs), "suggested");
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
         * Applies a confirmed plan. Messages that leave the Inbox are removed from the local database.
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
                const { step } = await selectableChanges(account);
                for (const approved of plan.steps) {
                    const current = step(approved.ref);
                    if (current.messageId !== approved.messageId || current.subject !== approved.subject || current.action !== approved.action
                        || current.destination !== approved.destination || current.destinationId !== approved.destinationId) {
                        throw new Error("Some selected messages changed. Refresh the review and try again.");
                    }
                }
                if (plan.expiresAt <= now().getTime()) throw new Error("This confirmation expired. Review the changes again.");
                const outcomes = await executeSteps(
                    account,
                    plan.steps.map(({ ref, messageId, action, destinationId }) => ({ ref: String(ref), id: messageId, action, destinationId })),
                    controller.signal,
                    onProgress,
                );
                const byRef = new Map(outcomes.map((outcome) => [outcome.ref, outcome]));
                const succeeded = plan.steps.filter(({ ref }) => byRef.get(String(ref))?.status === "success");
                await store.writeMailMessages(account.id, [], succeeded.map(({ messageId }) => messageId));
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
                // Reconcile anything with an unknown outcome; delta reports messages that left the Inbox.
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

        /** Unclassified Inbox messages for Copilot to classify. @param {unknown} alias @param {unknown} limit */
        async pending(alias, limit) {
            const account = await mailbox(alias);
            const size = Number.isInteger(limit) ? Math.min(50, Math.max(1, Number(limit))) : 25;
            const { state, pending } = await analyze(account);
            const messages = pending.slice(0, size);
            const related = await relatedMessages(account.id, messages);
            return {
                mailbox: account.alias,
                folders: (state?.folders ?? []).map(({ path }) => path),
                remaining: pending.length,
                messages: messages.map((message) => ({
                    ...classificationInput(message),
                    related: related.get(message.messageId) ?? [],
                })),
            };
        },

        /** @param {string} alias */
        async inboxAnalysisSnapshot(alias) {
            const account = await mailbox(alias);
            const connectionId = store.getConnection(account.id)?.connectionId ?? null;
            const { pending } = await analyze(account);
            if ((store.getConnection(account.id)?.connectionId ?? null) !== connectionId) {
                throw new Error("The mailbox connection changed. Start a new Inbox analysis.");
            }
            return { accountId: account.id, connectionId, messageIds: pending.map(({ messageId }) => messageId) };
        },

        /** @param {string} alias @param {{accountId: string, connectionId: string | null}} identity @param {string[]} messageIds */
        async loadInboxAnalysis(alias, { accountId, connectionId }, messageIds) {
            const account = await mailbox(alias);
            if (account.id !== accountId) throw new Error("The mailbox selection changed. Start a new Inbox analysis.");
            const [state, messages] = await Promise.all([store.getMailSync(accountId), store.listMailMessages(accountId, messageIds)]);
            if ((store.getConnection(accountId)?.connectionId ?? null) !== connectionId) {
                throw new Error("The mailbox connection changed. Start a new Inbox analysis.");
            }
            const learned = store.learnedEmailPatterns(accountId);
            const candidates = messages.filter((m) => !m.suggestion && !attentionFor(m) && !leftAloneReason(m, learned));
            const related = await relatedMessages(accountId, candidates);
            return {
                folders: (state?.folders ?? []).map(({ path }) => path),
                messages: new Map(candidates.map((m) => [m.messageId, {
                    input: classificationInput(m),
                    version: m.version,
                    related: related.get(m.messageId) ?? [],
                }])),
            };
        },

        /**
         * @param {import("../inbox-jobs.mjs").InboxClaim} claim
         * @param {{input: ReturnType<typeof classificationInput>, version?: string}} message
         * @param {string[]} folders
         * @param {unknown} result
         */
        async saveInboxAnalysis(claim, message, folders, result) {
            if (!result || typeof result !== "object" || !("ref" in result) || result.ref !== message.input.ref
                || !("action" in result) || !["Move", "Delete", "Keep"].some((action) => "action" in result && result.action === action)
                || !("rationale" in result) || typeof result.rationale !== "string" || !result.rationale.trim()
                || !("group" in result) || typeof result.group !== "string" || !result.group.trim() || result.group.length > 60
                || ("important" in result && typeof result.important !== "boolean")
                || ("attention" in result && !ATTENTION_TYPES.some((value) => value === result.attention))
                || ("priority" in result && !PRIORITIES.some((value) => value === result.priority))
                || ("destination" in result && typeof result.destination !== "string")) {
                return "invalid";
            }
            const suggestion = classifierSuggestion(result, new Map(folders.map((path) => [path.toLowerCase(), path])));
            if (!suggestion) return "invalid";
            if (!message.version) throw new Error("The Inbox message version was not loaded.");
            return await store.saveInboxAnalysis(claim, { ref: message.input.ref, version: message.version }, suggestion)
                ? "saved" : "inactive";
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
            const folders = new Map((state?.folders ?? []).map(({ path }) => [path.toLowerCase(), path]));
            const updates = [];
            const rejected = [];
            for (const entry of suggestions) {
                const m = byRef.get(entry?.ref);
                const suggestion = classifierSuggestion(entry ?? {}, folders);
                if (!m || !suggestion) {
                    rejected.push({ ref: entry?.ref ?? null, reason: !m ? "Not a pending message" : entry?.action === "Move" ? "Unknown destination folder" : "Invalid action" });
                    continue;
                }
                updates.push({ messageId: m.messageId, suggestion });
            }
            if (updates.length) await store.saveMailSuggestions(account.id, updates);
            return { saved: updates.length, rejected, remaining: pending.length - updates.length };
        },
    };
}

/** @typedef {ReturnType<typeof createMail>} Mail */
