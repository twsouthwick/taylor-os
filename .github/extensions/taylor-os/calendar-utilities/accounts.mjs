import { postForm } from "../personal-mail/device-auth.mjs";

export const calendarScopes = ["offline_access", "User.Read", "Calendars.ReadWrite"];
export const mailScopes = ["offline_access", "Mail.ReadWrite"];
export const connectionScopes = [...calendarScopes, "Mail.ReadWrite"];

/** @param {unknown} scope @param {string} permission */
export function hasPermission(scope, permission) {
    return typeof scope === "string" && scope.split(/\s+/).includes(permission);
}

/** @param {import("./store.mjs").Store} store */
export function createMailboxAccounts(store) {
    /** @type {Map<string, {credential: string, accessToken: string, expiresAt: number}>} */
    const tokens = new Map();
    return {
        async list() {
            return store.listAccounts().map(({ id, label }) => ({ id, alias: id, label }));
        },
        /** @param {{id: string}} mailbox */
        async getAccessToken({ id }) {
            const account = store.listAccounts().find((candidate) => candidate.id === id);
            if (!account) throw new Error("This account is no longer connected in Taylor OS.");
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
