import { executeMessageSteps, mapFoldersRecursively } from "../personal-mail/email-provider.mjs";
import { graphRequestWithToken } from "../personal-mail/graph.mjs";

const SELECT = "id,subject,from,receivedDateTime,isRead,importance,flag,hasAttachments,conversationId,bodyPreview,body,inferenceClassification";
const INITIAL_DELTA = `/me/mailFolders/inbox/messages/delta?$select=${SELECT}`;
const PREFER = 'odata.maxpagesize=50, outlook.body-content-type="text"';
const MAX_BODY = 200_000;

/** @typedef {{id: string, alias: string, label?: string, provider?: "microsoft", connectionId?: undefined}} OutlookMailbox */
/** @typedef {(account: OutlookMailbox, steps: Parameters<typeof executeMessageSteps>[1], signal: AbortSignal, onProgress?: import("./mail.mjs").ApplyProgress) => ReturnType<typeof executeMessageSteps>} ExecuteCleanup */
/** @typedef {(account: OutlookMailbox, signal: AbortSignal) => Promise<Array<{path: string, id: string}>>} LoadFolders */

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

/**
 * @param {{
 *   accounts: ReturnType<typeof import("./accounts.mjs").createMailboxAccounts>,
 *   graph?: (account: OutlookMailbox, path: string, options?: RequestInit) => Promise<any>,
 *   execute?: ExecuteCleanup, mapFolders?: LoadFolders
 * }} options
 */
export function createOutlookMail({ accounts, graph, execute, mapFolders }) {
    const request = graph ?? ((account, path, options) => graphRequestWithToken(() => accounts.getAccessToken(account), path, options));
    const foldersFor = mapFolders ?? ((account, signal) => mapFoldersRecursively(account, (target, path, options = {}) =>
        request(target, path, { ...options, signal })));
    const executeSteps = execute ?? ((account, steps, signal, onProgress) => executeMessageSteps(account, steps, request, signal, onProgress));

    return {
        mailboxes: accounts.list,
        /** @param {OutlookMailbox} account @returns {import("./mail.mjs").InboxProvider} */
        forAccount(account) {
            return {
                flaggedReason: "Flagged in Outlook",
                async sync(checkpoint, cache, signal) {
                    const folders = (await foldersFor(account, signal)).map(({ path, id }) => ({ path, id }));
                    let next = checkpoint ?? INITIAL_DELTA;
                    let restarted = !checkpoint;
                    let deltaLink = null;
                    while (next) {
                        let body;
                        try {
                            body = await request(account, next, { headers: { Prefer: PREFER }, signal });
                        } catch (error) {
                            if (signal.aborted || restarted || !/\b410\b|syncStateNotFound|resync/i.test(String(error))) throw error;
                            restarted = true;
                            cache.clear();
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
                            if (content.receivedAt) upserts.push({ messageId: String(item.id), content });
                        }
                        await cache.write(upserts, removals);
                        next = body?.["@odata.nextLink"] ? graphPath(body["@odata.nextLink"]) : "";
                        if (body?.["@odata.deltaLink"]) deltaLink = graphPath(body["@odata.deltaLink"]);
                    }
                    return { checkpoint: deltaLink ?? checkpoint, folders };
                },
                apply: (steps, signal, onProgress) => executeSteps(account, steps.map(({ ref, messageId, action, destinationId }) => ({
                    ref: String(ref), id: messageId, action, destinationId,
                })), signal, onProgress),
            };
        },
    };
}
