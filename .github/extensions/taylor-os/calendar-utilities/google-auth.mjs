import { createHash, randomBytes } from "node:crypto";
import { addAbortListener, once } from "node:events";
import { createServer } from "node:http";

export const googleAuthority = "https://oauth2.googleapis.com";
const gmailScope = "https://www.googleapis.com/auth/gmail.modify";

/** @typedef {{clientId: string, clientSecret?: string}} GoogleClient */

/**
 * Google treats Desktop app clients as public and PKCE protects the code exchange, so the secret is optional.
 * @param {unknown} id @param {unknown} secret @returns {GoogleClient}
 */
export function googleClient(id, secret) {
    const clientId = typeof id === "string" ? id.trim() : "";
    const clientSecret = typeof secret === "string" ? secret.trim() : "";
    if (!/^[\w-]{1,250}\.apps\.googleusercontent\.com$/.test(clientId)) {
        throw new Error("Enter the client ID of a Google Desktop app OAuth client.");
    }
    if (clientSecret && !/^[\w-]{1,250}$/.test(clientSecret)) throw new Error("The Google client secret is not valid.");
    return clientSecret ? { clientId, clientSecret } : { clientId };
}

export class GoogleHttpError extends Error {
    /** @param {number} status @param {string} detail @param {string} reason */
    constructor(status, detail, reason) {
        super(`Google request failed (HTTP ${status})${detail ? `: ${detail}` : "."}`);
        this.status = status;
        this.reason = reason;
    }
}

/** @param {string | URL} url @param {RequestInit} options */
export async function googleJson(url, options) {
    const deadline = AbortSignal.timeout(30_000);
    const signal = options.signal ? AbortSignal.any([options.signal, deadline]) : deadline;
    const response = await fetch(url, { ...options, signal, redirect: "error" });
    if (response.ok) return response.json();
    const mediaType = response.headers.get("content-type");
    const body = mediaType?.includes("application/json") ? await response.json() : null;
    throw new GoogleHttpError(response.status, body?.error_description ?? body?.error?.message ?? "",
        typeof body?.error === "string" ? body.error : body?.error?.errors?.[0]?.reason ?? "");
}

/**
 * @param {GoogleClient} client
 * @param {Record<string, string>} parameters
 * @param {AbortSignal} signal
 * @returns {Promise<{access_token: string, refresh_token?: string, expires_in: number}>}
 */
export async function googleToken(client, parameters, signal) {
    const token = await googleJson(`${googleAuthority}/token`, {
        method: "POST",
        headers: { "Content-Type": "application/x-www-form-urlencoded" },
        body: new URLSearchParams({ client_id: client.clientId, ...(client.clientSecret ? { client_secret: client.clientSecret } : {}), ...parameters }),
        signal,
    });
    if (typeof token?.access_token !== "string" || !token.access_token || !Number.isFinite(token.expires_in) || token.expires_in <= 0) {
        throw new Error("Google did not return a usable access token.");
    }
    if ((parameters.grant_type === "authorization_code" || token.scope !== undefined)
        && (typeof token.scope !== "string" || !token.scope.split(/\s+/).includes(gmailScope))) {
        throw new Error("Google did not grant Gmail access. Reconnect and allow Gmail access.");
    }
    return token;
}

/**
 * @param {GoogleClient} client
 * @param {(url: string) => void} showLink
 * @param {AbortSignal} signal
 */
export async function authorizeGoogle(client, showLink, signal) {
    const state = randomBytes(32).toString("base64url");
    const verifier = randomBytes(32).toString("base64url");
    const challenge = createHash("sha256").update(verifier).digest("base64url");
    const { promise: result, resolve, reject } = Promise.withResolvers();
    let host = "";
    let received = false;
    const server = createServer((req, res) => {
        const url = new URL(`http://127.0.0.1${req.url?.startsWith("/") ? req.url : "/invalid"}`);
        res.setHeader("Cache-Control", "no-store");
        res.setHeader("Referrer-Policy", "no-referrer");
        res.setHeader("Content-Security-Policy", "default-src 'none'; frame-ancestors 'none'");
        if (received || req.method !== "GET" || req.headers.host !== host || url.pathname !== "/" || url.searchParams.get("state") !== state) {
            res.writeHead(400).end("Not a pending Taylor OS Google sign-in.");
            return;
        }
        received = true;
        const code = url.searchParams.get("code");
        res.writeHead(200, { "Content-Type": "text/plain; charset=utf-8" })
            .end("Return to Taylor OS to see the result of your Google sign-in.", () => {
                if (!url.searchParams.has("error") && code) resolve(code);
                else reject(new Error("Google sign-in was not approved."));
            });
    });
    try {
        server.listen(0, "127.0.0.1");
        await once(server, "listening", { signal });
        const address = server.address();
        if (!address || typeof address === "string") throw new Error("Could not start the Google sign-in listener.");
        host = `127.0.0.1:${address.port}`;
        const redirectUri = `http://${host}/`;
        const authorize = new URL("https://accounts.google.com/o/oauth2/v2/auth");
        authorize.search = new URLSearchParams({
            client_id: client.clientId, redirect_uri: redirectUri, response_type: "code",
            scope: `openid email ${gmailScope}`, state, code_challenge: challenge, code_challenge_method: "S256",
            access_type: "offline", prompt: "consent select_account",
        }).toString();
        const abort = addAbortListener(signal, () => reject(signal.reason));
        const timer = setTimeout(() => reject(new Error("Google sign-in expired. Start a new sign-in in Accounts.")), 5 * 60 * 1000);
        let code;
        try {
            showLink(authorize.href);
            code = await result;
        } finally {
            clearTimeout(timer);
            abort[Symbol.dispose]();
        }
        const token = await googleToken(client, { grant_type: "authorization_code", code, code_verifier: verifier, redirect_uri: redirectUri }, signal);
        if (typeof token.refresh_token !== "string" || !token.refresh_token) {
            throw new Error("Google did not grant offline access. The account connection was not changed.");
        }
        const user = await googleJson("https://openidconnect.googleapis.com/v1/userinfo", {
            headers: { Authorization: `Bearer ${token.access_token}` }, signal,
        });
        if (typeof user?.sub !== "string" || !user.sub || typeof user.email !== "string" || !user.email || user.email_verified !== true) {
            throw new Error("Google did not identify a verified email account.");
        }
        return { id: `google:${user.sub}`, label: user.email, refreshToken: token.refresh_token };
    } finally {
        server.close();
        server.closeAllConnections();
    }
}
