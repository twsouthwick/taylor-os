import { randomBytes } from "node:crypto";
import { once } from "node:events";
import { readFile } from "node:fs/promises";
import { createServer } from "node:http";
import { requestAnyAccountDeviceCode, waitForDeviceToken, postForm } from "../personal-mail/device-auth.mjs";
import { loadLegacyClientId } from "../personal-mail/storage.mjs";
import { clientIdPattern } from "./store.mjs";
import { applySeries, calendars, createEvent, deleteEvent, graph, previewClear, previewCopy, removeCopy, seriesSummary, summary, updateEvent } from "./calendar.mjs";
import { classifyPrompt, createMail } from "./mail.mjs";
import { calendarScopes, connectionScopes, hasPermission } from "./accounts.mjs";

const maxRequestBytes = 8192;
const refreshMarginMs = 5 * 60 * 1000;

/** @typedef {import("./calendar.mjs").Account} Account */
/** @typedef {import("./store.mjs").StoredAccount & {accessToken: string, expiresAt: number, error: string}} Session */
/** @typedef {import("./calendar.mjs").Choice} Choice */
/** @typedef {Awaited<ReturnType<typeof calendars>>} Calendars */
/** @typedef {{kind: "copy", id: string, destination: Account, calendar: Choice, plan: import("./calendar.mjs").CopyPlan}} CopyPreview */
/** @typedef {{kind: "clear", id: string, destination: Account, calendar: Choice, events: Awaited<ReturnType<typeof previewClear>>["events"]}} ClearPreview */
/** @typedef {CopyPreview | ClearPreview} Preview */

/** @param {unknown} error */
function message(error) {
    return error instanceof Error ? error.message : "The calendar operation failed.";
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
 * @param {{store: import("./store.mjs").Store, mail?: import("./mail.mjs").Mail, sendToChat?: (prompt: string) => Promise<void>}} options
 */
export async function startServer({
    store,
    mail = createMail({ store }),
    sendToChat = async () => { throw new Error("Copilot chat is not available to this canvas."); },
}) {
    const assets = new Map(await Promise.all(
        ["index.html", "renderer.js", "email-renderer.js"].map(async (name) => /** @type {const} */ ([
            name === "index.html" ? "" : name, await readFile(new URL(name, import.meta.url)),
        ])),
    ));
    const key = randomBytes(24).toString("base64url");
    const root = `/${key}/`;
    const lifetime = new AbortController();
    /** @type {Map<string, Session>} */
    const accounts = new Map(store.listAccounts().map((account) => [account.id, { ...account, accessToken: "", expiresAt: 0, error: "" }]));
    /** @type {Map<string, Calendars>} */
    const accountCalendars = new Map();
    /** @type {Preview | null} */
    let preview = null;
    /** @type {{userCode: string, verificationUri: string} | null} */
    let device = null;
    /** @type {AbortController | null} */
    let signIn = null;
    let signInError = "";
    let busy = false;
    /** @type {{id: string, stopping: boolean, completed: number} | null} */
    let activeWrite = null;
    let stoppedPreview = "";
    let origin = "";
    let host = "";
    const getClientId = () => store.getOrSeedClientId(loadLegacyClientId);

    /** @param {string} id */
    function beginWrite(id) {
        const operation = { id, stopping: stoppedPreview === id, completed: 0 };
        activeWrite = operation;
        stoppedPreview = "";
        return {
            signal: lifetime.signal,
            confirmed: () => ++operation.completed,
            completed: () => operation.completed,
            beforeRequest() {
                if (operation.stopping) throw stopped;
            },
        };
    }
    const stopped = new Error("Stopped at your request.");

    /**
     * Returns the account with a current access token, using the saved refresh token when needed.
     * @param {unknown} id
     * @returns {Promise<Account>}
     */
    async function ready(id) {
        const session = typeof id === "string" ? accounts.get(id) : undefined;
        if (!session) throw new Error("Select a connected Microsoft account.");
        if (session.accessToken && session.expiresAt - refreshMarginMs > Date.now()) return session;
        const credential = await store.loadAccountCredential(session.id);
        if (!credential) throw new Error(`Reconnect ${session.label} on the Accounts tab.`);
        const { response, body } = await postForm(`${session.authority}/token`, {
            grant_type: "refresh_token",
            client_id: session.clientId,
            refresh_token: credential.refreshToken,
            scope: calendarScopes.join(" "),
        }, lifetime.signal);
        if (!response.ok || !body.access_token) {
            session.error = "Sign-in expired. Reconnect this account.";
            throw new Error(`${session.label} needs to be reconnected on the Accounts tab: ${body.error_description ?? body.error ?? "token refresh failed"}`);
        }
        if (!await store.rotateAccountCredential(session.id, credential, body.refresh_token)) {
            throw new Error("The account changed during sign-in. Try again with the current connection.");
        }
        Object.assign(session, { accessToken: body.access_token, expiresAt: expiry(body), error: "" });
        return session;
    }

    /** @param {{expires_in?: unknown}} body */
    function expiry(body) {
        return Date.now() + Math.max(60, Number(body.expires_in) || 3600) * 1000;
    }

    /** @param {string} clientId @param {string} [expectedId] */
    async function connect(clientId, expectedId) {
        const controller = new AbortController();
        signIn = controller;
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
            if (expectedId && expectedId !== user.id) throw new Error("That is a different Microsoft account. Reconnect using the original account.");
            const label = `${user.displayName || "Microsoft account"} (${user.mail || user.userPrincipalName || user.id})`;
            const session = { id: user.id, label, clientId, authority, accessToken: token.access_token, expiresAt: expiry(token), error: "" };
            await store.saveAccount({ ...session, refreshToken: token.refresh_token });
            accounts.set(user.id, session);
            accountCalendars.delete(user.id);
            preview = null;
        } catch (error) {
            signInError = signal.aborted ? "Sign-in cancelled." : message(error);
        } finally {
            signIn = null;
            device = null;
        }
    }

    const server = createServer(async (req, res) => {
        res.setHeader("Cache-Control", "no-store");
        res.setHeader("Referrer-Policy", "no-referrer");
        res.setHeader("X-Content-Type-Options", "nosniff");
        res.setHeader("Content-Security-Policy", "default-src 'none'; script-src 'self'; style-src 'unsafe-inline'; connect-src 'self'; base-uri 'none'; form-action 'none'");
        /** @param {unknown} value @param {number} [status] */
        function json(value, status = 200) {
            res.writeHead(status, { "Content-Type": "application/json" }).end(JSON.stringify(value));
        }

        if (req.headers.host !== host || !req.url?.startsWith(root)) {
            res.writeHead(404).end();
            return;
        }
        const path = req.url.slice(root.length);
        const asset = assets.get(path);
        if (req.method === "GET" && asset) {
            res.writeHead(200, { "Content-Type": path ? "text/javascript; charset=utf-8" : "text/html; charset=utf-8" })
                .end(asset);
            return;
        }

        let ownsBusy = false;
        try {
            if (req.method === "GET" && path === "state") {
                json({
                    accounts: Array.from(accounts.values(), ({ id, label, error }) => ({ id, label, error })),
                    signIn: Boolean(signIn), device, signInError,
                });
                return;
            }
            if (req.method === "GET" && path === "settings") {
                json({ clientId: await getClientId() });
                return;
            }
            if (req.method === "GET" && path === "email-mailboxes") {
                const mailboxes = await mail.mailboxes();
                json({ mailboxes: mailboxes.map(({ alias, label }) => ({ id: alias, label: label ?? alias })) });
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
            if (path.startsWith("email-")) {
                const input = await readInput(req, 512 * 1024);
                if (path === "email-review") json(await mail.review(input.alias));
                else if (path === "email-sync") json(await mail.sync(input.alias));
                else if (path === "email-keep") json(await mail.keep(input.alias, input.refs));
                else if (path === "email-unkeep") json(await mail.unkeep(input.alias, input.refs));
                else if (path === "email-plan") json(await mail.plan(input.alias, input.refs, input.reviewed));
                else if (path === "email-apply") json(await mail.apply(input.planId));
                else if (path === "email-activity") json(await mail.activity(input.alias));
                else if (path === "email-classify") {
                    const account = (await mail.mailboxes()).find(({ alias }) => alias === input.alias);
                    if (!account) throw new Error("Choose a connected Taylor OS account.");
                    await sendToChat(classifyPrompt(account.alias));
                    json({});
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
                json({ error: "Wait for the current calendar operation to finish." }, 409);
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
            } else if (path === "connect") {
                const account = typeof input.accountId === "string" ? accounts.get(input.accountId) : undefined;
                if (input.accountId !== undefined && !account) throw new Error("Choose a saved Microsoft account to reconnect.");
                const clientId = store.getSetting("client-id") ?? account?.clientId;
                if (!clientId || !clientIdPattern.test(clientId)) throw new Error("Save a Microsoft application client ID on the Accounts tab before connecting.");
                void connect(clientId, account?.id);
                json({});
            } else if (path === "remove-account") {
                if (typeof input.accountId !== "string" || !accounts.has(input.accountId)) throw new Error("Choose a saved account to remove.");
                store.removeAccount(input.accountId);
                accounts.delete(input.accountId);
                accountCalendars.delete(input.accountId);
                preview = null;
                json({});
            } else if (path === "calendars") {
                const account = await ready(input.accountId);
                const choices = await calendars(account, signal);
                accountCalendars.set(account.id, choices);
                json({ calendars: choices });
            } else if (path === "preview") {
                preview = null;
                const source = await ready(input.sourceId);
                const destination = await ready(input.destinationId);
                const fromCalendar = accountCalendars.get(source.id)?.find((item) => item.id === input.sourceCalendarId);
                const toCalendar = accountCalendars.get(destination.id)?.find((item) => item.id === input.destinationCalendarId && item.canEdit);
                if (!fromCalendar || !toCalendar) throw new Error("Choose a source calendar and a writable destination calendar.");
                const plan = await previewCopy(source, fromCalendar, destination, toCalendar, input, signal);
                const id = randomBytes(24).toString("base64url");
                preview = { kind: "copy", id, destination, calendar: toCalendar, plan };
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
                const { destination, calendar, plan } = preview;
                preview = null;
                const request = beginWrite(input.previewId);
                const done = { added: 0, updated: 0, removed: 0, editedOccurrences: 0, cancelledOccurrences: 0 };
                const counts = () => plan.series.length ? done : { added: done.added, updated: done.updated, removed: done.removed };
                const confirmed = (/** @type {keyof typeof done} */ kind) => {
                    done[kind]++;
                    request.confirmed();
                };
                let incompleteSeries = false;
                try {
                    for (const copy of plan.create) {
                        await createEvent(destination, calendar, copy, request);
                        confirmed("added");
                    }
                    for (const copy of plan.update) {
                        await updateEvent(destination, copy, request);
                        confirmed("updated");
                    }
                    for (const change of plan.series) {
                        const before = request.completed();
                        try {
                            await applySeries(destination, calendar, change, request, confirmed);
                        } catch (error) {
                            incompleteSeries = request.completed() > before;
                            throw error;
                        }
                    }
                    for (const item of plan.remove) {
                        await removeCopy(destination, item, request);
                        confirmed("removed");
                    }
                    json(counts());
                } catch (error) {
                    const completed = request.completed();
                    if (error === stopped) json(incompleteSeries
                        ? { ...counts(), stopped: true, incompleteSeries: true }
                        : { ...counts(), stopped: true });
                    else json({ error: `${message(error)} Microsoft confirmed ${completed} changes.${incompleteSeries ? " A recurring series was only partly updated." : ""} Preview the import again to finish.` }, 502);
                }
            } else if (path === "preview-clear") {
                preview = null;
                const account = await ready(input.destinationId);
                const calendar = accountCalendars.get(account.id)?.find((item) => item.id === input.destinationCalendarId && item.canEdit);
                if (!calendar) throw new Error("Choose a writable destination calendar to clear.");
                const { events, meetings } = await previewClear(account, calendar, input, signal);
                const id = randomBytes(24).toString("base64url");
                preview = { kind: "clear", id, destination: account, calendar, events };
                json({
                    id, destination: `${calendar.label} in ${account.label}`, meetings,
                    events: events.map(({ subject, start, isAllDay }) => ({ subject, start, isAllDay })),
                });
            } else if (path === "clear") {
                if (!preview || preview.kind !== "clear" || preview.id !== input.previewId) throw new Error("Preview the clear again before confirming.");
                const { destination, events } = preview;
                preview = null;
                const request = beginWrite(input.previewId);
                try {
                    for (const event of events) {
                        await deleteEvent(destination, event.id, request);
                        request.confirmed();
                    }
                    json({ completed: request.completed() });
                } catch (error) {
                    const completed = request.completed();
                    if (error === stopped) json({ completed, stopped: true });
                    else json({ error: `${message(error)} Microsoft confirmed ${completed} of ${events.length} deletions. Preview the clear again to see what remains.` }, 502);
                }
            } else {
                res.writeHead(404).end();
            }
        } catch (error) {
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
        status: () => ({ connectedAccounts: accounts.size, busy: busy || Boolean(signIn) }),
        close() {
            lifetime.abort();
            server.close();
            server.closeAllConnections();
        },
    };
}
