import { randomBytes } from "node:crypto";
import { once } from "node:events";
import { readFile } from "node:fs/promises";
import { createServer } from "node:http";
import { requestAnyAccountDeviceCode, waitForDeviceToken } from "../personal-mail/device-auth.mjs";
import { loadLegacyClientId } from "../personal-mail/storage.mjs";
import { clientIdPattern } from "./store.mjs";
import { applySeries, calendars, createEvent, deleteEvent, graph, previewClear, previewCopy, removeCopy, seriesSummary, summary, updateEvent } from "./calendar.mjs";
import { createMail } from "./mail.mjs";
import { connectionScopes, createCalendarAccounts, hasPermission } from "./accounts.mjs";
import { agenda, refreshAgenda } from "./agenda.mjs";
import { authorizeGoogle, googleAuthority, googleClient } from "./google-auth.mjs";

const maxRequestBytes = 8192;
export const canvasViews = ["today", "dashboard", "accounts", "calendar-agenda", "calendar-import", "calendar-clear", "calendar-settings", "email-clean", "email-activity", "email-learned"];

/** @typedef {import("./accounts.mjs").CalendarSession} CalendarSession */
/** @typedef {import("./store.mjs").StoredConnection} StoredConnection */
/** @typedef {import("./calendar.mjs").Choice} Choice */
/** @typedef {Awaited<ReturnType<typeof calendars>>} Calendars */
/** @typedef {{kind: "copy", id: string, source: CalendarSession, destination: CalendarSession, calendar: Choice, plan: import("./calendar.mjs").CopyPlan}} CopyPreview */
/** @typedef {{kind: "clear", id: string, destination: CalendarSession, events: Awaited<ReturnType<typeof previewClear>>["events"]}} ClearPreview */
/** @typedef {CopyPreview | ClearPreview} Preview */

/** @param {unknown} error */
function message(error) {
    return error instanceof Error ? error.message : "The Taylor OS operation failed.";
}

/** @param {import("node:http").IncomingMessage} req @param {number} [limit] */
async function readInput(req, limit = maxRequestBytes) {
    const chunks = [];
    let size = 0;
    for await (const chunk of req) {
        size += chunk.length;
        if (size > limit) throw new Error("The request is too large.");
        chunks.push(chunk);
    }
    const input = JSON.parse(Buffer.concat(chunks).toString("utf8"));
    if (!input || typeof input !== "object" || Array.isArray(input)) throw new Error("Expected a calendar request object.");
    return input;
}

/**
 * @param {{
 *   store: import("./store.mjs").Store,
 *   calendarAccounts?: ReturnType<typeof createCalendarAccounts>,
 *   mail?: import("./mail.mjs").Mail,
 *   initialView?: string,
 *   workQueue?: ReturnType<import("../work-queue.mjs").createWorkQueue>,
 *   startInboxClassification?: (alias: string) => Promise<unknown>,
 * }} options
 */
export async function startServer({
    store,
    calendarAccounts = createCalendarAccounts(store),
    mail = createMail({ store }),
    initialView = "today",
    workQueue,
    startInboxClassification = async () => { throw new Error("The background Inbox classifier is not available."); },
}) {
    const assets = new Map(await Promise.all(
        ["index.html", "renderer.js", "email-renderer.js", "agenda-renderer.js", "today-renderer.js"].map(async (name) => /** @type {const} */ ([
            name === "index.html" ? "" : name, await readFile(new URL(name, import.meta.url)),
        ])),
    ));
    const key = randomBytes(24).toString("base64url");
    const root = `/${key}/`;
    const lifetime = new AbortController();
    /** @type {Map<string, {connectionId: string, choices: Calendars}>} */
    const accountCalendars = new Map();
    /** @type {Preview | null} */
    let preview = null;
    /** @type {{userCode: string, verificationUri: string} | null} */
    let device = null;
    /** @type {AbortController | null} */
    let signIn = null;
    let signInProvider = "microsoft";
    let googleSignInUrl = "";
    let signInError = "";
    let busy = false;
    /** @type {{id: string, stopping: boolean, completed: number} | null} */
    let activeWrite = null;
    let stoppedPreview = "";
    let view = canvasViews.includes(initialView) ? initialView : "today";
    let origin = "";
    let host = "";
    /** @type {Set<import("node:http").ServerResponse>} */
    const viewListeners = new Set();
    const unsubscribeWorkQueue = workQueue?.subscribe((items) => {
        for (const listener of viewListeners) {
            listener.write(`event: work-items\ndata: ${JSON.stringify(items)}\n\n`);
        }
    });
    const getClientId = () => store.getOrSeedClientId(loadLegacyClientId);

    /** @param {string} id @param {CalendarSession[]} connections @param {AbortSignal} signal */
    function beginWrite(id, connections, signal) {
        const operation = { id, stopping: stoppedPreview === id, completed: 0 };
        activeWrite = operation;
        stoppedPreview = "";
        return {
            signal,
            cancel() {
                operation.stopping = true;
            },
            confirmed: () => ++operation.completed,
            completed: () => operation.completed,
            beforeRequest() {
                if (operation.stopping) throw stopped;
                for (const connection of connections) calendarAccounts.assertCurrent(connection);
            },
        };
    }
    const stopped = new Error("Stopped at your request.");

    /** @param {string} alias @param {string} workItemId */
    async function monitorInboxSync(alias, workItemId) {
        try {
            while (true) {
                const review = await mail.review(alias);
                if (!review.sync.running) {
                    const item = workQueue?.list().find(({ id }) => id === workItemId);
                    const cancelled = item?.cancelRequested;
                    workQueue?.update(workItemId, {
                        status: cancelled ? "stopped" : review.sync.error ? "failed" : "completed",
                        progress: cancelled || review.sync.error ? undefined : 100,
                        detail: cancelled
                            ? "Stopped at your request."
                            : review.sync.error
                                ? `Inbox sync failed: ${review.sync.error}`
                                : `Inbox sync finished; received ${review.sync.progress?.received ?? 0} message(s).`,
                    });
                    return;
                }
                const progress = review.sync.progress;
                workQueue?.update(workItemId, {
                    progress: 0,
                    detail: `Syncing Inbox; received ${progress?.received ?? 0}, removed ${progress?.removed ?? 0}`,
                });
                await new Promise((resolve) => setTimeout(resolve, 500));
            }
        } catch (error) {
            workQueue?.update(workItemId, { status: "failed", detail: message(error) });
        }
    }

    /**
     * @param {CalendarSession} account
     * @param {unknown} id
     * @param {boolean} [writable]
     */
    function selectedCalendar(account, id, writable = false) {
        const cached = accountCalendars.get(account.id);
        if (cached?.connectionId !== account.connectionId) return undefined;
        return cached.choices.find((item) => item.id === id && (!writable || item.canEdit));
    }

    /** @param {string} clientId @param {StoredConnection} [expected] */
    async function connect(clientId, expected) {
        const controller = new AbortController();
        signIn = controller;
        signInProvider = "microsoft";
        const signal = AbortSignal.any([controller.signal, lifetime.signal]);
        signInError = "";
        try {
            const { authority, grant } = await requestAnyAccountDeviceCode(clientId, connectionScopes, signal);
            const verify = new URL(grant.verification_uri);
            if (verify.protocol !== "https:" || !["microsoft.com", "www.microsoft.com", "login.microsoftonline.com"].includes(verify.hostname)) {
                throw new Error("Microsoft returned an unexpected sign-in URL.");
            }
            device = { userCode: grant.user_code, verificationUri: verify.href };
            const token = await waitForDeviceToken(authority, clientId, grant, signal);
            if (!token.access_token || !token.refresh_token) throw new Error("Microsoft did not grant offline access. The account connection was not changed.");
            if (!hasPermission(token.scope, "Calendars.ReadWrite") || !hasPermission(token.scope, "Mail.ReadWrite")) {
                throw new Error("Microsoft did not grant both Calendar and Email permissions. Check the Microsoft application's delegated permissions and try again.");
            }
            const user = await graph(token.access_token, "/v1.0/me?$select=id,displayName,mail,userPrincipalName", { signal });
            if (!user?.id) throw new Error("Microsoft did not identify the signed-in account.");
            if (expected && expected.id !== user.id) throw new Error("That is a different Microsoft account. Reconnect using the original account.");
            const label = `${user.displayName || "Microsoft account"} (${user.mail || user.userPrincipalName || user.id})`;
            await calendarAccounts.save({ id: user.id, label, clientId, authority }, token, expected?.connectionId);
            accountCalendars.delete(user.id);
            preview = null;
        } catch (error) {
            signInError = signal.aborted ? "Sign-in cancelled." : message(error);
        } finally {
            signIn = null;
            device = null;
        }
    }

    /** @param {StoredConnection} [expected] */
    async function connectGoogle(expected) {
        const controller = new AbortController();
        signIn = controller;
        signInProvider = "google";
        const signal = AbortSignal.any([controller.signal, lifetime.signal]);
        signInError = "";
        try {
            let client = await store.loadGoogleClient();
            if (!client && expected) {
                const credential = await store.loadAccountCredential(expected.id, expected.connectionId);
                if (credential) client = { clientId: expected.clientId, clientSecret: credential.clientSecret };
            }
            if (!client) throw new Error("Save a Google Desktop app OAuth client in Accounts before connecting.");
            const user = await authorizeGoogle(client, (url) => { googleSignInUrl = url; }, signal);
            signal.throwIfAborted();
            if (expected && expected.id !== user.id) throw new Error("That is a different Google account. Reconnect using the original account.");
            await store.saveAccount({ ...user, ...client, authority: googleAuthority }, expected?.connectionId);
        } catch (error) {
            signInError = signal.aborted ? "Sign-in cancelled." : message(error);
        } finally {
            signIn = null;
            googleSignInUrl = "";
        }
    }

    const server = createServer(async (req, res) => {
        res.setHeader("Cache-Control", "no-store");
        res.setHeader("Referrer-Policy", "no-referrer");
        res.setHeader("X-Content-Type-Options", "nosniff");
        res.setHeader("Content-Security-Policy", "default-src 'none'; script-src 'self'; style-src 'unsafe-inline'; connect-src 'self'; base-uri 'none'; form-action 'none'");
        /** @param {unknown} value @param {number} [status] */
        function json(value, status = 200) {
            if (res.writableEnded) return;
            res.writeHead(status, { "Content-Type": "application/json" }).end(JSON.stringify(value));
        }

        if (req.headers.host !== host || !req.url?.startsWith(root)) {
            res.writeHead(404).end();
            return;
        }
        const requestUrl = new URL(req.url, "http://localhost");
        const path = requestUrl.pathname.slice(root.length);
        const asset = assets.get(path);
        if (req.method === "GET" && asset) {
            res.writeHead(200, { "Content-Type": path ? "text/javascript; charset=utf-8" : "text/html; charset=utf-8" })
                .end(asset);
            return;
        }

        let ownsBusy = false;
        /** @type {string | undefined} */
        let workItemId;
        /** @param {{title: string, kind: string, detail: string, unique?: boolean}} job */
        async function enqueue(job) {
            if (!workQueue) return true;
            workItemId = workQueue.start({ ...job, status: "queued", detail: "Waiting to start" });
            json({ workItemId, status: "queued" }, 202);
            await new Promise((resolve) => setImmediate(resolve));
            return workQueue.update(workItemId, { status: "running", detail: job.detail });
        }
        let workCompletionStatus = "completed";
        let workCompletionDetail = "Inbox operation completed.";
        try {
            if (req.method === "GET" && path === "agenda") {
                json(await agenda(store, calendarAccounts, false));
                return;
            }
            if (req.method === "GET" && path === "state") {
                json({
                    accounts: [...calendarAccounts.list(), ...store.listConnections("google").map(({ id, label, provider }) => ({ id, label, provider }))],
                    signIn: Boolean(signIn), device, signInError, signInProvider, googleSignInUrl,
                });
                return;
            }
            if (req.method === "GET" && path === "view") {
                json({ view });
                return;
            }
            if (req.method === "GET" && path === "work-items") {
                json(workQueue?.list() ?? []);
                return;
            }
            if (req.method === "GET" && path === "events") {
                res.writeHead(200, {
                    "Content-Type": "text/event-stream",
                    "Connection": "keep-alive",
                });
                res.write(`event: view\ndata: ${JSON.stringify({ view })}\n\n`);
                res.write(`event: work-items\ndata: ${JSON.stringify(workQueue?.list() ?? [])}\n\n`);
                viewListeners.add(res);
                res.on("close", () => viewListeners.delete(res));
                return;
            }
            if (req.method === "GET" && path === "settings") {
                json({ clientId: await getClientId() });
                return;
            }
            if (req.method === "GET" && path === "google-settings") {
                json({ configured: store.hasGoogleClient() });
                return;
            }
            if (req.method === "GET" && path === "email-mailboxes") {
                const mailboxes = await mail.mailboxes();
                json({ mailboxes: mailboxes.map(({ alias, label }) => ({ id: alias, label: label ?? alias })) });
                return;
            }
            if (req.method === "GET" && path === "email-attention") {
                json(await mail.attention(undefined, 10));
                return;
            }
            if (req.method !== "POST" || req.headers.origin !== origin || req.headers["content-type"] !== "application/json") {
                res.writeHead(403).end();
                return;
            }
            if (path === "cancel") {
                signIn?.abort();
                json({});
                return;
            }
            if (path === "agenda-refresh") {
                await readInput(req);
                if (!await enqueue({ title: "Refresh agenda", kind: "agenda-refresh", detail: "Refreshing from Outlook", unique: true })) return;
                const result = await refreshAgenda(store, calendarAccounts);
                const failures = result.accounts.filter((account) => account.error).length;
                if (workItemId) workQueue?.update(workItemId, {
                    status: failures ? "failed" : "completed",
                    progress: 100,
                    detail: failures ? `${failures} account(s) could not refresh. Saved events are still available.` : "Agenda refreshed.",
                });
                json(result);
                return;
            }
            if (path === "work-log") {
                const input = await readInput(req);
                if (typeof input.workItemId !== "string" || !input.workItemId) throw new Error("Choose a Taylor OS job.");
                const afterSeq = typeof input.afterSeq === "number" ? input.afterSeq : undefined;
                json({ lines: workQueue?.logs(input.workItemId, { afterSeq }) ?? [] });
                return;
            }
            if (path === "work-cancel") {
                const input = await readInput(req);
                if (typeof input.workItemId !== "string" || !input.workItemId) throw new Error("Choose a Taylor OS job to cancel.");
                json({ cancelled: await workQueue?.cancel(input.workItemId) ?? false });
                return;
            }
            if (path.startsWith("email-")) {
                const input = await readInput(req, 512 * 1024);
                if (path === "email-review") json(await mail.review(input.alias));
                else if (path === "email-sync") {
                    const account = (await mail.mailboxes()).find(({ alias }) => alias === input.alias);
                    if (!account) throw new Error("Choose a connected Taylor OS account.");
                    if (!await enqueue({ title: `Sync Inbox for ${account.label ?? account.alias}`, kind: "email-sync", detail: "Starting Inbox sync", unique: true })) return;
                    await mail.sync(input.alias);
                    if (workItemId) {
                        workQueue?.setCancelAction(workItemId, () => mail.cancelSync(input.alias));
                        await monitorInboxSync(input.alias, workItemId);
                        return;
                    }
                    json({ workItemId });
                }
                else if (path === "email-keep") json(await mail.keep(input.alias, input.refs));
                else if (path === "email-unkeep") json(await mail.unkeep(input.alias, input.refs));
                else if (path === "email-handled") json(await mail.handled(input.alias, input.refs));
                else if (path === "email-plan") json(await mail.plan(input.alias, input.refs, input.reviewed));
                else if (path === "email-apply") {
                    if (typeof input.planId !== "string" || !input.planId) throw new Error("Review the Inbox changes before confirming.");
                    if (!await enqueue({ title: "Apply Inbox review", kind: "email-apply", detail: "Applying confirmed mail changes" })) return;
                    const applying = mail.apply(input.planId, {
                        onProgress: (completed, total) => {
                            if (workItemId) workQueue?.update(workItemId, {
                                progress: Math.min(95, Math.floor(completed / total * 100)),
                                detail: `Applied ${completed} of ${total} mailbox changes`,
                            });
                        },
                    });
                    if (workItemId) workQueue?.setCancelAction(workItemId, () => mail.cancelApply(input.planId));
                    const result = await applying;
                    workCompletionStatus = result.stopped ? "stopped" : result.failed ? "failed" : "completed";
                    workCompletionDetail = result.stopped
                        ? `Stopped after moving ${result.moved} and deleting ${result.deleted} message(s).`
                        : `Moved ${result.moved} and deleted ${result.deleted} message(s); ${result.failed} failed.`;
                    json(result);
                }
                else if (path === "email-activity") json(await mail.activity(input.alias));
                else if (path === "email-rules") json(await mail.listRules(input.alias));
                else if (path === "email-rule-add") json(await mail.addRule(input.alias, input));
                else if (path === "email-rule-remove") json(await mail.removeRule(input.alias, input.ruleId));
                else if (path === "email-classify") {
                    const account = (await mail.mailboxes()).find(({ alias }) => alias === input.alias);
                    if (!account) throw new Error("Choose a connected Taylor OS account.");
                    json(await startInboxClassification(account.alias));
                } else if (path === "email-preferences" || path === "email-forget") {
                    const account = (await mail.mailboxes()).find(({ alias }) => alias === input.alias);
                    if (!account) throw new Error("Choose a connected Taylor OS account.");
                    if (path === "email-forget") {
                        if (typeof input.pattern !== "string" || !/^[a-f0-9]{64}$/.test(input.pattern)) {
                            throw new Error("Choose a saved email preference to forget.");
                        }
                        store.forgetEmailPreference(account.id, input.pattern);
                    }
                    json({ preferences: await store.listEmailPreferences(account.id) });
                } else {
                    res.writeHead(404).end();
                }
                if (workItemId) {
                    workQueue?.update(workItemId, {
                        status: workCompletionStatus,
                        progress: workCompletionStatus === "completed" ? 100 : undefined,
                        detail: workCompletionDetail,
                    });
                }
                return;
            }
            if (path === "stop-calendar-write") {
                const { previewId } = await readInput(req);
                if (activeWrite?.id === previewId && activeWrite) {
                    activeWrite.stopping = true;
                } else if (preview?.id === previewId && preview) {
                    stoppedPreview = preview.id;
                } else {
                    json({ stopping: false });
                    return;
                }
                json({ stopping: true });
                return;
            }
            if (path === "calendar-write-progress") {
                const { previewId } = await readInput(req);
                json({ completed: activeWrite?.id === previewId && activeWrite ? activeWrite.completed : null });
                return;
            }
            if (busy || signIn) {
                json({ error: "Wait for the current account or calendar operation to finish." }, 409);
                return;
            }
            busy = ownsBusy = true;
            const input = await readInput(req);
            const signal = lifetime.signal;
            if (path === "settings") {
                const clientId = typeof input.clientId === "string" ? input.clientId.trim() : "";
                if (!clientIdPattern.test(clientId)) throw new Error("Enter a valid Microsoft application client ID.");
                store.setSetting("client-id", clientId);
                json({ clientId });
            } else if (path === "google-settings") {
                await store.saveGoogleClient(googleClient(input.clientId, input.clientSecret));
                json({ configured: true });
            } else if (path === "connect-google") {
                const expected = typeof input.accountId === "string" ? store.getConnection(input.accountId) : undefined;
                if (input.accountId !== undefined && expected?.provider !== "google") throw new Error("Choose a saved Google account to reconnect.");
                if (!expected && !store.hasGoogleClient()) throw new Error("Save a Google Desktop app OAuth client in Accounts before connecting.");
                void connectGoogle(expected);
                json({});
            } else if (path === "connect") {
                const account = calendarAccounts.get(input.accountId);
                if (input.accountId !== undefined && !account) throw new Error("Choose a saved Microsoft account to reconnect.");
                const clientId = store.getSetting("client-id") ?? account?.clientId;
                if (!clientId || !clientIdPattern.test(clientId)) throw new Error("Save a Microsoft application client ID on the Accounts tab before connecting.");
                void connect(clientId, account);
                json({});
            } else if (path === "remove-account") {
                const account = typeof input.accountId === "string" ? store.getConnection(input.accountId) : undefined;
                if (!account) throw new Error("Choose a saved account to remove.");
                if (account.provider === "google") {
                    await mail.cancelSync(account.id);
                    store.removeGoogleAccount(account);
                } else {
                    calendarAccounts.remove(account.id);
                    accountCalendars.delete(account.id);
                    preview = null;
                }
                json({});
            } else if (path === "calendars" || path === "agenda-calendars") {
                const account = await calendarAccounts.ready(input.accountId, signal);
                const choices = await calendars(account, signal);
                const calendarIds = path === "agenda-calendars" ? await store.loadAgendaSelection(account) : undefined;
                calendarAccounts.assertCurrent(account);
                accountCalendars.set(account.id, { connectionId: account.connectionId, choices });
                json({ calendars: choices, calendarIds });
            } else if (path === "agenda-calendar-selection") {
                const account = calendarAccounts.get(input.accountId);
                if (!account) throw new Error("Choose a connected Microsoft account.");
                const cached = accountCalendars.get(account.id);
                if (cached?.connectionId !== account.connectionId) throw new Error("Reload the list of calendars before saving.");
                const known = new Set(cached.choices.map(({ id }) => id));
                const { calendarIds } = input;
                if (calendarIds !== null && (!Array.isArray(calendarIds) || !calendarIds.every((id) => known.has(id)))) {
                    throw new Error("Choose calendars from this Microsoft account.");
                }
                await store.saveAgendaSelection(account, calendarIds === null ? null : [...new Set(calendarIds)]);
                json({});
            } else if (path === "preview") {
                preview = null;
                const source = await calendarAccounts.ready(input.sourceId, signal);
                const destination = await calendarAccounts.ready(input.destinationId, signal);
                const fromCalendar = selectedCalendar(source, input.sourceCalendarId);
                const toCalendar = selectedCalendar(destination, input.destinationCalendarId, true);
                if (!fromCalendar || !toCalendar) throw new Error("Choose a source calendar and a writable destination calendar.");
                const plan = await previewCopy(source, fromCalendar, destination, toCalendar, input, signal);
                calendarAccounts.assertCurrent(source);
                calendarAccounts.assertCurrent(destination);
                const id = randomBytes(24).toString("base64url");
                preview = { kind: "copy", id, source, destination, calendar: toCalendar, plan };
                json({
                    id, destination: `${toCalendar.label} in ${destination.label}`,
                    unchanged: plan.unchanged, matched: plan.matched, overlaps: plan.overlaps,
                    events: [
                        ...plan.create.map((copy) => ({ action: "Add", ...summary(copy) })),
                        ...plan.update.map((copy) => ({ action: "Update", ...summary(copy) })),
                        ...plan.series.flatMap((change) => {
                            const details = seriesSummary(change.desired);
                            const masterAction = !change.existingId ? "Add series" : change.overwrite ? "Update series" : null;
                            return [
                                ...(masterAction ? [{ action: masterAction, ...details }] : []),
                                ...change.edits.map(({ original, fields }) => ({
                                    action: `Edit occurrence (original start ${new Date(original).toISOString().slice(0, 16).replace("T", " ")} UTC)`,
                                    subject: fields.subject, start: fields.start.dateTime, isAllDay: fields.isAllDay, zone: fields.start.timeZone,
                                })),
                                ...change.cancellations.map((date) => ({
                                    action: "Cancel occurrence", subject: details.subject, start: date, isAllDay: false, dateOnly: true,
                                })),
                                ...change.retire.map(({ id, expectedTag, ...item }) => ({ action: "Remove earlier series", ...item })),
                                ...change.legacy.map(({ id, expectedTag, ...item }) => ({ action: "Replace earlier standalone copy", ...item })),
                            ];
                        }),
                        ...plan.remove.map(({ id, expectedTag, ...item }) => ({ action: "Remove", ...item })),
                    ],
                });
            } else if (path === "copy") {
                if (!preview || preview.kind !== "copy" || preview.id !== input.previewId) throw new Error("Preview the copy again before confirming.");
                const { source, destination: reviewedDestination, calendar, plan } = preview;
                preview = null;
                calendarAccounts.assertCurrent(source);
                calendarAccounts.assertCurrent(reviewedDestination);
                if (!await enqueue({
                    title: "Import calendar events",
                    kind: "calendar-import",
                    detail: `Applying ${plan.create.length + plan.update.length + plan.series.length + plan.remove.length} planned change(s)`,
                })) return;
                const jobSignal = workItemId ? new AbortController().signal : signal;
                const destination = await calendarAccounts.ready(reviewedDestination.id, jobSignal);
                const request = beginWrite(input.previewId, [source, reviewedDestination], jobSignal);
                if (workItemId) workQueue?.setCancelAction(workItemId, () => request.cancel());
                const done = { added: 0, updated: 0, removed: 0, editedOccurrences: 0, cancelledOccurrences: 0 };
                const counts = () => plan.series.length ? done : { added: done.added, updated: done.updated, removed: done.removed };
                const total = plan.create.length + plan.update.length + plan.series.length + plan.remove.length;
                let completedOperations = 0;
                const confirmed = (/** @type {keyof typeof done} */ kind) => {
                    done[kind]++;
                    request.confirmed();
                };
                const reportProgress = () => {
                    if (!workItemId) return;
                    workQueue?.update(workItemId, {
                        progress: total ? Math.min(95, Math.floor(completedOperations / total * 95)) : 95,
                        detail: `${completedOperations} of ${total} planned step(s) applied`,
                    });
                };
                let incompleteSeries = false;
                try {
                    for (const copy of plan.create) {
                        await createEvent(destination, calendar, copy, request);
                        confirmed("added");
                        completedOperations++;
                        reportProgress();
                    }
                    for (const copy of plan.update) {
                        await updateEvent(destination, copy, request);
                        confirmed("updated");
                        completedOperations++;
                        reportProgress();
                    }
                    for (const change of plan.series) {
                        const before = request.completed();
                        try {
                            await applySeries(destination, calendar, change, request, confirmed);
                            completedOperations++;
                            reportProgress();
                        } catch (error) {
                            incompleteSeries = request.completed() > before;
                            throw error;
                        }
                    }
                    for (const item of plan.remove) {
                        await removeCopy(destination, item, request);
                        confirmed("removed");
                        completedOperations++;
                        reportProgress();
                    }
                    if (workItemId) workQueue?.update(workItemId, { status: "completed", progress: 100,
                        detail: `Added ${done.added}, updated ${done.updated}, removed ${done.removed}; edited ${done.editedOccurrences} and cancelled ${done.cancelledOccurrences} occurrence(s).` });
                    json(counts());
                } catch (error) {
                    const completed = request.completed();
                    if (error === stopped) {
                        if (workItemId) workQueue?.update(workItemId, { status: "stopped", detail: `Stopped after ${completed} confirmed change(s).` });
                        json(incompleteSeries
                            ? { ...counts(), stopped: true, incompleteSeries: true }
                            : { ...counts(), stopped: true });
                    } else {
                        const detail = `${message(error)} Microsoft confirmed ${completed} changes.${incompleteSeries ? " A recurring series was only partly updated." : ""} Preview the import again to finish.`;
                        if (workItemId) workQueue?.update(workItemId, { status: "failed", detail });
                        json({ error: detail }, 502);
                    }
                }
            } else if (path === "preview-clear") {
                preview = null;
                const account = await calendarAccounts.ready(input.destinationId, signal);
                const calendar = selectedCalendar(account, input.destinationCalendarId, true);
                if (!calendar) throw new Error("Choose a writable destination calendar to clear.");
                const { events, meetings } = await previewClear(account, calendar, input, signal);
                calendarAccounts.assertCurrent(account);
                const id = randomBytes(24).toString("base64url");
                preview = { kind: "clear", id, destination: account, events };
                json({
                    id, destination: `${calendar.label} in ${account.label}`, meetings,
                    events: events.map(({ subject, start, isAllDay }) => ({ subject, start, isAllDay })),
                });
            } else if (path === "clear") {
                if (!preview || preview.kind !== "clear" || preview.id !== input.previewId) throw new Error("Preview the clear again before confirming.");
                const { destination: reviewedDestination, events } = preview;
                preview = null;
                calendarAccounts.assertCurrent(reviewedDestination);
                if (!await enqueue({
                    title: "Clear calendar",
                    kind: "calendar-clear",
                    detail: `Deleting ${events.length} selected event(s)`,
                })) return;
                const jobSignal = workItemId ? new AbortController().signal : signal;
                const destination = await calendarAccounts.ready(reviewedDestination.id, jobSignal);
                const request = beginWrite(input.previewId, [reviewedDestination], jobSignal);
                if (workItemId) workQueue?.setCancelAction(workItemId, () => request.cancel());
                try {
                    for (const event of events) {
                        await deleteEvent(destination, event.id, request);
                        request.confirmed();
                        const completed = request.completed();
                        if (workItemId) workQueue?.update(workItemId, {
                            progress: Math.min(95, Math.floor(completed / events.length * 95)),
                            detail: `Deleted ${completed} of ${events.length} event(s)`,
                        });
                    }
                    const completed = request.completed();
                    if (workItemId) workQueue?.update(workItemId, { status: "completed", progress: 100, detail: `Deleted ${completed} event(s).` });
                    json({ completed });
                } catch (error) {
                    const completed = request.completed();
                    if (error === stopped) {
                        if (workItemId) workQueue?.update(workItemId, { status: "stopped", detail: `Stopped after deleting ${completed} event(s).` });
                        json({ completed, stopped: true });
                    } else {
                        const detail = `${message(error)} Microsoft confirmed ${completed} of ${events.length} deletions. Preview the clear again to see what remains.`;
                        if (workItemId) workQueue?.update(workItemId, { status: "failed", detail });
                        json({ error: detail }, 502);
                    }
                }
            } else {
                res.writeHead(404).end();
            }
        } catch (error) {
            if (workItemId) {
                workQueue?.update(workItemId, {
                    status: "failed",
                    detail: message(error),
                });
            }
            json({ error: message(error) }, 400);
        } finally {
            if (ownsBusy) {
                activeWrite = null;
                busy = false;
            }
        }
    });

    server.listen(0, "127.0.0.1");
    await once(server, "listening");
    const address = server.address();
    if (!address || typeof address === "string") {
        server.close();
        throw new Error("Could not start the calendar canvas listener.");
    }
    host = `127.0.0.1:${address.port}`;
    origin = `http://${host}`;
    return {
        url: `${origin}${root}`,
        status: () => ({ connectedAccounts: store.listConnections().length, busy: busy || Boolean(signIn) }),
        workItems: () => workQueue?.list() ?? [],
        cancelWork: (/** @type {string} */ id) => workQueue?.cancel(id) ?? false,
        workLog: (/** @type {string} */ id, /** @type {number | undefined} */ afterSeq) => workQueue?.logs(id, { afterSeq }) ?? [],
        /** @param {string} nextView */
        showView(nextView) {
            if (!canvasViews.includes(nextView)) {
                throw new Error("Choose a supported Taylor OS view.");
            }
            view = nextView;
            for (const listener of viewListeners) {
                if (!listener.write(`event: view\ndata: ${JSON.stringify({ view })}\n\n`)) viewListeners.delete(listener);
            }
            return { view };
        },
        close() {
            lifetime.abort();
            unsubscribeWorkQueue?.();
            viewListeners.clear();
            server.close();
            server.closeAllConnections();
        },
    };
}
