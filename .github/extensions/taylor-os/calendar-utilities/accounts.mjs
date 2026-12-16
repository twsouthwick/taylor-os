import { postForm } from "../personal-mail/device-auth.mjs";

export const calendarScopes = ["offline_access", "User.Read", "Calendars.ReadWrite"];
export const mailScopes = ["offline_access", "Mail.ReadWrite"];
export const connectionScopes = [...calendarScopes, "Mail.ReadWrite"];

const refreshMarginMs = 5 * 60 * 1000;

/** @param {unknown} scope @param {string} permission */
export function hasPermission(scope, permission) {
    return typeof scope === "string" && scope.split(/\s+/).includes(permission);
}

/** @typedef {import("./store.mjs").StoredConnection & {accessToken: string, expiresAt: number, error: string}} CalendarSession */

/** @param {{expires_in?: unknown}} token */
function calendarTokenExpiry(token) {
    return Date.now() + Math.max(60, Number(token.expires_in) || 3600) * 1000;
}

/** @param {import("./store.mjs").Store} store */
export function createCalendarAccounts(store) {
    /** @type {Map<string, CalendarSession>} */
    const sessions = new Map();

    /** @param {unknown} id */
    function get(id) {
        const account = typeof id === "string" ? store.getConnection(id) : undefined;
        return account?.provider === "microsoft" ? account : undefined;
    }

    /** @param {import("./store.mjs").StoredConnection} connection */
    function assertCurrent(connection) {
        if (get(connection.id)?.connectionId !== connection.connectionId) {
            throw new Error("A calendar account was removed or reconnected. Preview the changes again.");
        }
    }

    return {
        get,
        assertCurrent,
        list() {
            const connections = store.listConnections("microsoft");
            const current = new Map(connections.map(({ id, connectionId }) => [id, connectionId]));
            for (const [id, session] of sessions) {
                if (current.get(id) !== session.connectionId) sessions.delete(id);
            }
            return connections.map(({ id, label }) => ({ id, label, error: sessions.get(id)?.error ?? "" }));
        },
        /** @param {string} id */
        remove(id) {
            store.removeAccount(id);
            sessions.delete(id);
        },
        /**
         * @param {import("./store.mjs").StoredAccount} account
         * @param {{access_token: string, refresh_token: string, expires_in?: unknown}} token
         * @param {string} [replacing]
         */
        async save(account, token, replacing) {
            const connectionId = await store.saveAccount({ ...account, refreshToken: token.refresh_token }, replacing);
            sessions.set(account.id, { ...account, connectionId, provider: "microsoft", accessToken: token.access_token, expiresAt: calendarTokenExpiry(token), error: "" });
        },
        /** @param {unknown} id @param {AbortSignal} signal */
        async ready(id, signal) {
            const connection = get(id);
            if (!connection) throw new Error("Select a connected Microsoft account.");
            let session = sessions.get(connection.id);
            if (!session || session.connectionId !== connection.connectionId) {
                session = { ...connection, accessToken: "", expiresAt: 0, error: "" };
                sessions.set(connection.id, session);
            }
            if (session.accessToken && session.expiresAt - refreshMarginMs > Date.now()) return session;
            const credential = await store.loadAccountCredential(session.id);
            assertCurrent(session);
            if (!credential) throw new Error(`Reconnect ${session.label} on the Accounts tab.`);
            const { response, body } = await postForm(`${session.authority}/token`, {
                grant_type: "refresh_token",
                client_id: session.clientId,
                refresh_token: credential.refreshToken,
                scope: calendarScopes.join(" "),
            }, signal);
            if (!response.ok || !body.access_token) {
                session.error = "Sign-in expired. Reconnect this account.";
                throw new Error(`${session.label} needs to be reconnected on the Accounts tab: ${body.error_description ?? body.error ?? "token refresh failed"}`);
            }
            if (!await store.rotateAccountCredential(session.id, credential, body.refresh_token)) {
                throw new Error("The account changed during sign-in. Try again with the current connection.");
            }
            assertCurrent(session);
            Object.assign(session, { accessToken: body.access_token, expiresAt: calendarTokenExpiry(body), error: "" });
            return session;
        },
    };
}

/** @param {import("./store.mjs").Store} store */
export function createMailboxAccounts(store) {
    /** @type {Map<string, {credential: string, accessToken: string, expiresAt: number}>} */
    const tokens = new Map();
    return {
        async list() {
            return store.listConnections("microsoft").map(({ id, label }) => ({ id, alias: id, label }));
        },
        /** @param {{id: string}} mailbox */
        async getAccessToken({ id }) {
            const account = store.getConnection(id);
            if (account?.provider !== "microsoft") throw new Error("This account is no longer connected in Taylor OS.");
            const credential = await store.loadAccountCredential(id);
            const reconnect = `Reconnect ${account.label} in Taylor OS > Accounts to grant Email access.`;
            if (!credential) throw new Error(reconnect);
            const cached = tokens.get(id);
            if (cached?.credential === credential.version && cached.expiresAt > Date.now()) return cached.accessToken;
            const { response, body } = await postForm(`${account.authority}/token`, {
                grant_type: "refresh_token",
                client_id: account.clientId,
                refresh_token: credential.refreshToken,
                scope: mailScopes.join(" "),
            });
            if (!response.ok || !body.access_token || !hasPermission(body.scope, "Mail.ReadWrite")) {
                throw new Error(`${reconnect}${body.error_description ? ` Microsoft: ${body.error_description}` : ""}`);
            }
            const version = await store.rotateAccountCredential(id, credential, body.refresh_token);
            if (!version) throw new Error("The account changed during sign-in. Try again with the current connection.");
            tokens.set(id, {
                credential: version,
                accessToken: body.access_token,
                expiresAt: Date.now() + Math.max(0, (Number(body.expires_in) || 0) - 60) * 1000,
            });
            return body.access_token;
        },
    };
}
