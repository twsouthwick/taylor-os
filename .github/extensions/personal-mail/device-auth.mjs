import { setTimeout as sleep } from "node:timers/promises";

/** @param {"common" | "consumers"} tenant */
export function deviceAuthority(tenant) {
    return `https://login.microsoftonline.com/${tenant}/oauth2/v2.0`;
}

/**
 * @param {string} url
 * @param {Record<string, string>} values
 * @param {AbortSignal} [signal]
 */
export async function postForm(url, values, signal) {
    let response;
    try {
        response = await fetch(url, {
            method: "POST",
            headers: { "Content-Type": "application/x-www-form-urlencoded" },
            body: new URLSearchParams(values),
            redirect: "error",
            signal,
        });
    } catch (error) {
        if (signal?.aborted) throw error;
        const cause = error instanceof Error ? error.cause : null;
        const detail = cause instanceof Error && cause.message
            ? cause.message
            : error instanceof Error ? error.message : String(error);
        throw new Error(`Microsoft sign-in request failed: ${detail}`, { cause: error });
    }
    return { response, body: await response.json() };
}

/**
 * @param {{error_description?: string, error?: string}} body
 * @param {string} fallback
 */
export function authorizationError(body, fallback) {
    const message = body.error_description ?? body.error ?? fallback;
    if (message.includes("AADSTS70002")) {
        return new Error(
            `${message}\nIn the Entra app registration, open Authentication, add the Mobile and desktop applications platform with https://login.microsoftonline.com/common/oauth2/nativeclient, enable Allow public client flows, and save.`,
        );
    }
    return new Error(message);
}

/** @typedef {{device_code: string, user_code: string, verification_uri: string, interval?: number, expires_in: number, message: string}} DeviceGrant */

/**
 * @param {string} authority
 * @param {string} clientId
 * @param {string[]} scopes
 * @param {AbortSignal} [signal]
 * @returns {Promise<DeviceGrant>}
 */
export async function requestDeviceCode(authority, clientId, scopes, signal) {
    const { response, body } = await postForm(`${authority}/devicecode`, {
        client_id: clientId,
        scope: scopes.join(" "),
    }, signal);
    if (!response.ok) throw authorizationError(body, "Microsoft device authorization failed.");
    if (!body.device_code || !body.user_code || !body.verification_uri || !(body.expires_in > 0)) {
        throw new Error("Microsoft returned an incomplete device sign-in request.");
    }
    return body;
}

/**
 * Starts device sign-in on /common, retrying on /consumers when the app only accepts personal Microsoft accounts.
 * @param {string} clientId
 * @param {string[]} scopes
 * @param {AbortSignal} [signal]
 * @returns {Promise<{authority: string, grant: DeviceGrant}>}
 */
export async function requestAnyAccountDeviceCode(clientId, scopes, signal) {
    const common = deviceAuthority("common");
    try {
        return { authority: common, grant: await requestDeviceCode(common, clientId, scopes, signal) };
    } catch (error) {
        if (!(error instanceof Error) || !error.message.includes("AADSTS9002346")) throw error;
        const consumers = deviceAuthority("consumers");
        return { authority: consumers, grant: await requestDeviceCode(consumers, clientId, scopes, signal) };
    }
}

/**
 * @param {string} authority
 * @param {string} clientId
 * @param {DeviceGrant} grant
 * @param {AbortSignal} [signal]
 */
export async function waitForDeviceToken(authority, clientId, grant, signal) {
    let interval = Math.max(1, Number(grant.interval ?? 5));
    const deadline = Date.now() + Number(grant.expires_in) * 1000;
    while (Date.now() + interval * 1000 < deadline) {
        await sleep(interval * 1000, undefined, { signal });
        const { response, body } = await postForm(`${authority}/token`, {
            grant_type: "urn:ietf:params:oauth:grant-type:device_code",
            client_id: clientId,
            device_code: grant.device_code,
        }, signal);
        if (response.ok) return body;
        if (body.error === "authorization_pending") continue;
        if (body.error === "slow_down") {
            interval += 5;
            continue;
        }
        throw authorizationError(body, "Microsoft sign-in was not completed.");
    }
    throw new Error("Microsoft sign-in expired before it was completed.");
}
