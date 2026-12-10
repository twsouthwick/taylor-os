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

const AUTHORITY = "https://login.microsoftonline.com/consumers/oauth2/v2.0";
const GRAPH_ROOT = "https://graph.microsoft.com/v1.0";
const SCOPES = [
    "openid",
    "profile",
    "offline_access",
    "User.Read",
    "Mail.ReadWrite",
];
const refreshPromises = new Map();

async function postForm(url, values) {
    let response;
    try {
        response = await fetch(url, {
            method: "POST",
            headers: { "Content-Type": "application/x-www-form-urlencoded" },
            body: new URLSearchParams(values),
        });
    } catch (error) {
        const cause = error instanceof Error ? error.cause : null;
        const detail = cause instanceof Error && cause.message
            ? cause.message
            : error instanceof Error ? error.message : String(error);
        throw new Error(`Microsoft sign-in request failed: ${detail}`, { cause: error });
    }
    const body = await response.json();
    return { response, body };
}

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

function sleep(milliseconds) {
    return new Promise((resolve) => setTimeout(resolve, milliseconds));
}

function authorizationError(body, fallback) {
    const message = body.error_description ?? body.error ?? fallback;
    if (String(message).includes("AADSTS70002")) {
        return new Error(
            `${message}\nIn the Entra app registration, open Authentication, add the Mobile and desktop applications platform with https://login.microsoftonline.com/common/oauth2/nativeclient, enable Allow public client flows, and save.`,
        );
    }
    return new Error(message);
}

export async function authenticateMailbox(alias, log) {
    const normalizedAlias = normalizeAlias(alias);
    const config = await loadConfig();
    if (!config.clientId) {
        throw new Error(
            "No Microsoft application is configured. Run /mailbox configure <client-id> first.",
        );
    }

    const { response, body } = await postForm(`${AUTHORITY}/devicecode`, {
        client_id: config.clientId,
        scope: SCOPES.join(" "),
    });
    if (!response.ok) {
        throw authorizationError(body, "Microsoft device authorization failed.");
    }

    await log(
        `${body.message}\nWaiting for sign-in to complete for mailbox alias "${normalizedAlias}".`,
    );

    let interval = Number(body.interval ?? 5);
    const deadline = Date.now() + Number(body.expires_in) * 1000;
    let tokenBody;

    while (Date.now() < deadline) {
        await sleep(interval * 1000);
        const tokenResponse = await postForm(`${AUTHORITY}/token`, {
            grant_type: "urn:ietf:params:oauth:grant-type:device_code",
            client_id: config.clientId,
            device_code: body.device_code,
        });

        if (tokenResponse.response.ok) {
            tokenBody = tokenResponse.body;
            break;
        }
        if (tokenResponse.body.error === "authorization_pending") {
            continue;
        }
        if (tokenResponse.body.error === "slow_down") {
            interval += 5;
            continue;
        }
        throw authorizationError(
            tokenResponse.body,
            "Microsoft sign-in was not completed.",
        );
    }

    if (!tokenBody) {
        throw new Error("Microsoft sign-in expired before it was completed.");
    }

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
