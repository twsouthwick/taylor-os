import {
    loadConfig,
    loadToken,
    normalizeAlias,
    removeLegacyToken,
    removeToken,
    saveConfig,
    saveToken,
    withConfigLock,
} from "./storage.mjs";

import { requestDeviceCode, waitForDeviceToken, postForm, authorizationError, deviceAuthority } from "./device-auth.mjs";

const AUTHORITY = deviceAuthority("consumers");
const GRAPH_ROOT = "https://graph.microsoft.com/v1.0";
const SCOPES = [
    "openid",
    "profile",
    "offline_access",
    "User.Read",
    "Mail.ReadWrite",
];
const refreshPromises = new Map();

function tokenRecord(body) {
    if (!body.access_token || !body.refresh_token) {
        throw new Error("Microsoft did not return the required access and refresh tokens.");
    }
    return {
        accessToken: body.access_token,
        refreshToken: body.refresh_token,
        expiresAt: Date.now() + Math.max(60, body.expires_in - 60) * 1000,
        scopes: String(body.scope ?? "").split(" ").filter(Boolean),
    };
}

export async function authenticateMailbox(alias, log) {
    const normalizedAlias = normalizeAlias(alias);
    const config = await loadConfig();
    if (!config.clientId) {
        throw new Error(
            "No Microsoft application is configured. Run /mailbox configure <client-id> first.",
        );
    }

    const body = await requestDeviceCode(AUTHORITY, config.clientId, SCOPES);

    await log(
        `${body.message}\nWaiting for sign-in to complete for mailbox alias "${normalizedAlias}".`,
    );

    const tokenBody = await waitForDeviceToken(AUTHORITY, config.clientId, body);
    const token = tokenRecord(tokenBody);
    const profileResponse = await fetch(
        `${GRAPH_ROOT}/me?$select=id,displayName,mail,userPrincipalName`,
        { headers: { Authorization: `Bearer ${token.accessToken}` } },
    );
    if (!profileResponse.ok) {
        throw new Error(`Microsoft Graph profile lookup failed (${profileResponse.status}).`);
    }
    const profile = await profileResponse.json();
    const account = {
        alias: normalizedAlias,
        id: profile.id,
        address: profile.mail ?? profile.userPrincipalName,
        displayName: profile.displayName ?? null,
        grantedScopes: token.scopes,
        lastAuthenticatedAt: new Date().toISOString(),
    };
    token.accountId = account.id;

    await withConfigLock(async () => {
        const latestConfig = await loadConfig();
        if (latestConfig.clientId !== config.clientId) {
            throw new Error(
                "The Microsoft application configuration changed during sign-in. Start again.",
            );
        }
        const existingIndex = latestConfig.accounts.findIndex(
            (candidate) => candidate.alias === normalizedAlias,
        );
        if (
            existingIndex >= 0 &&
            latestConfig.accounts[existingIndex].id !== account.id
        ) {
            throw new Error(
                `Alias "${normalizedAlias}" is already assigned to another Microsoft account.`,
            );
        }

        let previousToken = null;
        if (
            latestConfig.accounts.some(
                (candidate) => candidate.id === account.id,
            )
        ) {
            try {
                previousToken = await loadToken(account.id);
            } catch (error) {
                if (error?.code !== "ENOENT") {
                    throw error;
                }
            }
        }
        if (existingIndex >= 0) {
            latestConfig.accounts[existingIndex] = account;
        } else {
            latestConfig.accounts.push(account);
        }

        await saveToken(account.id, token);
        try {
            await saveConfig(latestConfig);
        } catch (error) {
            if (previousToken) {
                await saveToken(account.id, previousToken);
            } else {
                await removeToken(account.id);
            }
            throw error;
        }
        await removeLegacyToken(normalizedAlias);
    });
    return account;
}

async function refreshAccessToken(account, clientId, token) {
    const { response, body } = await postForm(`${AUTHORITY}/token`, {
        grant_type: "refresh_token",
        client_id: clientId,
        refresh_token: token.refreshToken,
        scope: SCOPES.join(" "),
    });
    if (!response.ok) {
        throw new Error(
            `Mailbox "${account.alias}" requires reauthentication: ${
                body.error_description ?? body.error ?? "token refresh failed"
            }`,
        );
    }

    const refreshed = tokenRecord({
        ...body,
        refresh_token: body.refresh_token ?? token.refreshToken,
    });
    refreshed.accountId = account.id;
    await saveToken(account.id, refreshed);
    return refreshed.accessToken;
}

export async function getAccessToken(account) {
    const config = await loadConfig();
    if (!config.clientId) {
        throw new Error("Microsoft application client ID is not configured.");
    }

    const registeredAccount = config.accounts.find(
        (candidate) =>
            candidate.alias === account.alias && candidate.id === account.id,
    );
    if (!registeredAccount) {
        throw new Error(
            `Mailbox "${account.alias}" is no longer registered to the selected Microsoft account.`,
        );
    }

    let token;
    try {
        token = await loadToken(account.id);
    } catch (error) {
        if (error?.code === "ENOENT") {
            throw new Error(
                `Mailbox "${account.alias}" has no account-bound credentials. Run /mailbox add ${account.alias} to reauthenticate.`,
            );
        }
        throw error;
    }
    if (token.accountId !== account.id) {
        throw new Error("Stored credentials do not match the selected Microsoft account.");
    }
    if (token.expiresAt > Date.now()) {
        return token.accessToken;
    }

    const existingRefresh = refreshPromises.get(account.id);
    if (existingRefresh) {
        return existingRefresh;
    }

    const refresh = refreshAccessToken(account, config.clientId, token).finally(() => {
        if (refreshPromises.get(account.id) === refresh) {
            refreshPromises.delete(account.id);
        }
    });
    refreshPromises.set(account.id, refresh);
    return refresh;
}

export async function configureClient(clientId) {
    if (!/^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(clientId)) {
        throw new Error("The Microsoft application client ID must be a valid UUID.");
    }
    await withConfigLock(async () => {
        const config = await loadConfig();
        if (
            config.clientId &&
            config.clientId !== clientId &&
            config.accounts.length > 0
        ) {
            throw new Error(
                "Remove all registered mailboxes before changing the Microsoft application client ID.",
            );
        }
        config.clientId = clientId;
        await saveConfig(config);
    });
}
